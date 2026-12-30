#:sdk Microsoft.NET.Sdk.Web
#:package OpenTelemetry.Extensions.Hosting@1.22.0
#:package OpenTelemetry.Exporter.OpenTelemetryProtocol@1.22.0
#:package OpenTelemetry.Instrumentation.AspNetCore@1.22.0
#:package OpenTelemetry.Instrumentation.Http@1.22.0
#:package Quartz.Extensions.Hosting@4.10.2
#:package Npgsql@10.0.4
#:property TargetFramework=net10.0
#:property PublishAot=false
#:property PathMap=$(MSBuildProjectDirectory)=/src

// An ordinary business application on .NET 10, as three programs in one file: a REST API with controllers and raw SQL
// (api), a Blazor front end that calls it (web), and a job that imports a file (import). None of them knows nami: they
// send plain OpenTelemetry. The database, the ERP and the payment provider are stand-ins of partners.py.
using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Quartz;

var role = args[0];
var builder = WebApplication.CreateBuilder(args[1..]);
builder.Logging.ClearProviders();
builder.Logging.AddOpenTelemetry(static logging => { logging.IncludeFormattedMessage = true; logging.IncludeScopes = true; });
builder.Services.AddOpenTelemetry()
    .WithTracing(static tracing => tracing.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation()
        .AddSource("Npgsql").AddSource("Quartz").AddSource("Office.*").AddSource("Microsoft.AspNetCore.Components*"))
    .WithMetrics(static metrics => metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation())
    .UseOtlpExporter();

// Every partner has a name of its own and lives on this machine, or, for one that is down, on a port nobody listens on.
HttpClient Partner(string address, int port) => new(new SocketsHttpHandler
{
    ConnectCallback = async (_, token) =>
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync("127.0.0.1", port, token);
        return new NetworkStream(socket, ownsSocket: true);
    }
}) { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(3) };

int Port(string name) => int.Parse(Environment.GetEnvironmentVariable(name) ?? "1");
builder.Services.AddKeyedSingleton("erp", (_, _) => Partner("http://erp.example.com", Port("ERP_PORT")));
builder.Services.AddKeyedSingleton("payments", (_, _) => Partner("http://payments.example.com", Port("PAYMENTS_PORT")));
builder.Services.AddKeyedSingleton("api", (_, _) => new HttpClient { BaseAddress = new Uri($"http://localhost:{Port("API_PORT")}") });
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
    $"Host=127.0.0.1;Port={Port("DB_PORT")};Database=office;Username=office;Server Compatibility Mode=NoTypeLoading;SSL Mode=Disable;GSS Encryption Mode=Disable;Timeout=3"));

switch (role)
{
    case "api":
        builder.Services.AddControllers();
        var api = builder.Build();
        api.MapControllers();
        api.Run();
        break;
    case "web":
        builder.Services.AddRazorComponents();
        var web = builder.Build();
        web.UseAntiforgery();
        web.MapRazorComponents<Page>();
        web.Run();
        break;
    default:
        builder.Services.AddQuartz(static quartz =>
        {
            quartz.ScheduleJob<PriceImport>(static trigger => trigger.StartNow().WithSimpleSchedule(static every => every.WithInterval(TimeSpan.FromSeconds(5)).WithRepeatCount(1)),
                static job => job.WithIdentity("price-import", "nightly"));
        });
        builder.Services.AddQuartzHostedService(static options => options.WaitForJobsToComplete = true);
        builder.Services.AddHostedService<StockImport>();
        builder.Build().Run();
        break;
}

public sealed record Order(int Article, int Quantity);

[ApiController, Microsoft.AspNetCore.Mvc.Route("api")]
public sealed class OrdersController(NpgsqlDataSource database, ILogger<OrdersController> log,
    [FromKeyedServices("erp")] HttpClient erp, [FromKeyedServices("payments")] HttpClient payments) : ControllerBase
{
    [HttpGet("articles")]
    public async Task<IActionResult> Articles(CancellationToken token) => Ok(await Read("SELECT id FROM articles WHERE active", token));

    [HttpGet("orders/{id:int}")]
    public async Task<IActionResult> Get(int id, CancellationToken token) => Ok(await Read("SELECT id FROM orders WHERE id = 7", token));

    // The ERP gets every order. When it says no, the exception goes up and the caller reads 500.
    [HttpPost("orders")]
    public async Task<IActionResult> Create(Order order, CancellationToken token)
    {
        await Write("INSERT INTO orders (article, quantity) VALUES (11, 2)", token);
        using var answer = await erp.PostAsJsonAsync("/orders", order, token);
        answer.EnsureSuccessStatusCode();
        return Ok();
    }

    // The payment provider cannot be reached; the program notes it and says 202, because somebody tries again later.
    [HttpPost("payments")]
    public async Task<IActionResult> Pay(Order order, CancellationToken token)
    {
        try
        {
            using var answer = await payments.PostAsJsonAsync("/v1/charges", order, token);
            answer.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException exception) { log.LogError(exception, "Payment for article {Article} was not taken", order.Article); }
        return Accepted();
    }

    [HttpPost("sync")]
    public async Task<IActionResult> Sync(CancellationToken token)
    {
        await Write("INSERT INTO visits (id) VALUES (1)", token);
        await Task.Delay(int.Parse(Request.Headers["x-delay"].FirstOrDefault() ?? "0"), CancellationToken.None);
        return Ok();
    }

    // A table that is locked: the database says so.
    [HttpPost("stock")]
    public async Task<IActionResult> Stock(CancellationToken token)
    {
        await Write("UPDATE stock SET quantity = 0 WHERE id = 3", token);
        return Ok();
    }

    private async Task<int> Read(string sql, CancellationToken token)
    {
        await using var command = database.CreateCommand(sql);
        return Convert.ToInt32(await command.ExecuteScalarAsync(token));
    }

    private async Task Write(string sql, CancellationToken token)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(token);
    }
}

public sealed class Page : ComponentBase
{
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<Microsoft.AspNetCore.Components.Routing.Router>(0);
        builder.AddComponentParameter(1, "AppAssembly", typeof(Page).Assembly);
        builder.AddComponentParameter(2, "Found", (RenderFragment<Microsoft.AspNetCore.Components.RouteData>)(static data => inner =>
        {
            inner.OpenComponent<RouteView>(0);
            inner.AddComponentParameter(1, "RouteData", data);
            inner.CloseComponent();
        }));
        builder.CloseComponent();
    }
}

[Microsoft.AspNetCore.Components.Route("/articles")]
public sealed class ArticlesPage : ComponentBase
{
    private string _text = "";
    [Inject(Key = "api")] public required HttpClient Api { get; set; }
    protected override async Task OnInitializedAsync() => _text = await Api.GetStringAsync("/api/articles");
    protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, _text);
}

[Microsoft.AspNetCore.Components.Route("/new-order")]
public sealed class NewOrderPage : ComponentBase
{
    private string _text = "";
    [Inject(Key = "api")] public required HttpClient Api { get; set; }
    protected override async Task OnInitializedAsync()
    {
        using var answer = await Api.PostAsJsonAsync("/api/orders", new Order(11, 2));
        _text = answer.StatusCode.ToString();
    }
    protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, _text);
}

// A scheduled job with a library that reports its runs.
public sealed class PriceImport(NpgsqlDataSource database) : IJob
{
    private static int s_runs;
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken token)
    {
        await using var command = database.CreateCommand("INSERT INTO prices (id) VALUES (1)");
        await command.ExecuteNonQueryAsync(token);
        if (++s_runs == 2) throw new FileNotFoundException("The price list of the day is not there", "/import/prices.csv");
    }
}

// A job as most programs have it: a loop with a span of its own, and a catch that writes a line and goes on.
public sealed class StockImport(NpgsqlDataSource database, ILogger<StockImport> log) : BackgroundService
{
    private static readonly ActivitySource s_source = new("Office.Import");
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        for (var run = 1; run <= 2; run++)
        {
            using (s_source.StartActivity("stock-import"))
            {
                try
                {
                    await using var command = database.CreateCommand("INSERT INTO stock (id) VALUES (1)");
                    await command.ExecuteNonQueryAsync(stoppingToken);
                    if (run == 2) throw new FileNotFoundException("The stock list of the day is not there", "/import/stock.csv");
                }
                catch (FileNotFoundException exception) { log.LogError(exception, "The import of the stock list failed"); }
            }
            await Task.Delay(TimeSpan.FromSeconds(4), stoppingToken);
        }
    }
}
