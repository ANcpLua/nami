using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Exporter;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Logs.V1;

namespace Nami.IntegrationTests.Compilation;

/// <summary>
///     The application's own logging, written to nami's export by the provider nami's generator adds where the
///     application builds its loggers (docs/specs/instrumentation.md): with the message, the state, the scopes and the
///     span a record is written in, after the application's own setup, and only where nobody else exports the logs.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed partial class InstrumentationLogsTests(TestContext context)
{
    private const string Logs = "/v1/logs";
    private const string Shipped = "Order 42 shipped to Lisbon";

    private const string LogsProgram = """
                                       using System.Diagnostics;
                                       using Microsoft.Extensions.DependencyInjection;
                                       using Microsoft.Extensions.Hosting;
                                       using Microsoft.Extensions.Logging;

                                       var source = new ActivitySource("Fixture");
                                       IHost? host = null;
                                       ILoggerFactory factory;
                                       if (args[0] == "host")
                                       {
                                           var builder = Host.CreateApplicationBuilder();
                                           // Set up after nami could have added itself when the builder was made.
                                           builder.Logging.ClearProviders();
                                           builder.Logging.SetMinimumLevel(LogLevel.Debug);
                                           host = builder.Build();
                                           factory = host.Services.GetRequiredService<ILoggerFactory>();
                                       }
                                       else
                                       {
                                           factory = LoggerFactory.Create(static logging => logging.SetMinimumLevel(LogLevel.Debug));
                                       }

                                       var logger = factory.CreateLogger("Fixture.Orders");
                                       using (var activity = source.StartActivity("work"))
                                       using (logger.BeginScope(new Dictionary<string, object> { ["tenant"] = "acme" }))
                                       {
                                           logger.LogDebug("Order {OrderId} shipped to {City}", 42, "Lisbon");
                                           logger.LogTrace("below the application's level");
                                           Console.WriteLine($"span {activity?.TraceId.ToHexString()} {activity?.SpanId.ToHexString()}");
                                       }

                                       Console.WriteLine("started");
                                       if (args[0] == "signal")
                                           using (Process.Start("/bin/kill", ["-TERM", $"{Environment.ProcessId}"])) Thread.Sleep(TimeSpan.FromSeconds(30));
                                       host?.Dispose();
                                       factory.Dispose();
                                       """;

    // WebApplication.Create and new LoggerFactory in WebProgram.
    private static readonly string[] s_unreachedLines = ["5", "6"];

    private const string WebProgram = """
                                      using Microsoft.AspNetCore.Builder;
                                      using Microsoft.Extensions.Logging;

                                      if (args.Length > 0)
                                          _ = WebApplication.Create(args);
                                      using var own = new LoggerFactory();
                                      var app = WebApplication.CreateBuilder(args).Build();
                                      app.Logger.LogWarning("Order {OrderId} shipped to {City}", 42, "Lisbon");
                                      Console.WriteLine("started");
                                      """;

    private const string OwnLogsProgram = """
                                          using Microsoft.Extensions.DependencyInjection;
                                          using Microsoft.Extensions.Hosting;
                                          using Microsoft.Extensions.Logging;
                                          using OpenTelemetry.Logs;

                                          var builder = Host.CreateApplicationBuilder();
                                          builder.Logging.AddOpenTelemetry(static logging => logging.AddOtlpExporter());
                                          using var host = builder.Build();
                                          host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Fixture.Orders")
                                              .LogWarning("Order {OrderId} shipped to {City}", 42, "Lisbon");
                                          Console.WriteLine("started");
                                          """;

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task ApplicationLogs_ArriveWithTheirSpanStateAndScopes_HoweverTheyAreBuilt_UnderNativeAot()
    {
        await using var project = new FixtureProject("Logs");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddPackageReference("Microsoft.Extensions.Hosting", InstrumentationGeneratorTests.PackageVersion(typeof(Host)))
            .AddSource("Program.cs", LogsProgram)
            .PublishAsync(true, context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        await using var collector = await Collector.StartAsync(context.CancellationToken);

        foreach (var (mode, exitCode) in new[] { ("factory", 0), ("host", 0), ("signal", 143) })
        {
            var (run, records) = await RunAsync(mode, exitCode);
            var record = Assert.ContainsSingle(records, $"{mode}: {run.Output}");
            Assert.AreEqual(Shipped, record.Body.StringValue, mode);
            Assert.AreEqual(SeverityNumber.Debug, record.SeverityNumber, mode);
            var attributes = record.Attributes.ToDictionary(static a => a.Key, static a => a.Value);
            Assert.AreEqual(42L, attributes["OrderId"].IntValue, mode);
            Assert.AreEqual("Lisbon", attributes["City"].StringValue, mode);
            // The scope the application opened around the record.
            Assert.AreEqual("acme", attributes["tenant"].StringValue, mode);
            // The span the record was written in.
            var span = run.Output.Split('\n').Single(static line => line.StartsWith("span ", StringComparison.Ordinal)).Split(' ');
            Assert.AreEqual(span[1], Convert.ToHexStringLower(record.TraceId.ToByteArray()), mode);
            Assert.AreEqual(span[2].Trim(), Convert.ToHexStringLower(record.SpanId.ToByteArray()), mode);
            // nami's export of these logs is not the application's HTTP traffic.
            foreach (var metrics in collector.Bodies("/v1/metrics"))
                Assert.DoesNotContain("System.Net.Http", System.Text.Encoding.UTF8.GetString(metrics), mode);
        }

        var (_, none) = await RunAsync("factory", 0, ("OTEL_LOGS_EXPORTER", "none"));
        Assert.IsEmpty(none);
        Assert.IsNotEmpty(collector.Bodies("/v1/traces"), "Only the logs are turned off.");

        async Task<((int ExitCode, string Output, string Error) Run, LogRecord[] Records)> RunAsync(string mode, int expectedExit,
            params (string Name, string Value)[] settings)
        {
            collector.Clear();
            var start = new ProcessStartInfo(build.NativePath, mode);
            start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Endpoint;
            foreach (var (name, value) in settings) start.Environment[name] = value;
            var run = await ChildProcess.RunAsync(start, $"the application ({mode})", context.CancellationToken);
            Assert.AreEqual(expectedExit, run.ExitCode, run.Output + run.Error);
            Assert.Contains("started", run.Output);
            return (run, collector.LogRecords());
        }
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task WebApplication_LogsArrive_AndTheShapesNamiCannotReachAreNamed()
    {
        await using var project = new FixtureProject("WebLogs");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddFrameworkReference("Microsoft.AspNetCore.App")
            .WithProperty("TreatWarningsAsErrors", "false")
            .AddSource("Program.cs", WebProgram)
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.AreSequenceEqual(s_unreachedLines,
            ReachedLines().Matches(build.Output).Select(static match => match.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToArray(),
            build.Output);

        await using var collector = await Collector.StartAsync(context.CancellationToken);
        var start = new ProcessStartInfo(ChildProcess.DotnetHost, build.AssemblyPath);
        start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Endpoint;
        var run = await ChildProcess.RunAsync(start, "the application", context.CancellationToken);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);

        var record = Assert.ContainsSingle(collector.LogRecords(), run.Output);
        Assert.AreEqual(Shipped, record.Body.StringValue);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task ApplicationThatExportsItsOwnLogs_GetsNoSecondCopy()
    {
        await using var project = new FixtureProject("OwnLogs");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddPackageReference("Microsoft.Extensions.Hosting", InstrumentationGeneratorTests.PackageVersion(typeof(Host)))
            .AddPackageReference("OpenTelemetry.Exporter.OpenTelemetryProtocol",
                InstrumentationGeneratorTests.PackageVersion(typeof(OtlpExporterOptions)))
            .AddSource("Program.cs", OwnLogsProgram)
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        // Logs alone are the application's; its spans and metrics are still nami's to export.
        Assert.DoesNotContain("NAMI003", build.Output);

        await using var collector = await Collector.StartAsync(context.CancellationToken);
        var start = new ProcessStartInfo(ChildProcess.DotnetHost, build.AssemblyPath);
        start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Endpoint;
        start.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
        var run = await ChildProcess.RunAsync(start, "the application", context.CancellationToken);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);

        var record = Assert.ContainsSingle(collector.LogRecords(), run.Output);
        // The application's own provider formats no message unless asked: the record is its, not nami's.
        Assert.AreEqual("Order {OrderId} shipped to {City}", record.Body.StringValue);
    }

    [GeneratedRegex(@"Program\.cs\((\d+),\d+\): warning NAMI005: Logs not reported by nami")]
    private static partial Regex ReachedLines();

    /// <summary>An OTLP/HTTP endpoint that keeps every request's bytes by path.</summary>
    private sealed class Collector : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentQueue<(string Path, byte[] Body)> _requests = new();

        private Collector(WebApplication app) => _app = app;

        public string Endpoint => _app.Urls.First();

        public static async Task<Collector> StartAsync(CancellationToken cancellationToken)
        {
            var builder = LoopbackHost.CreateBuilder();
            builder.WebHost.ConfigureKestrel(static kestrel =>
                kestrel.Listen(IPAddress.Loopback, 0, static http => http.Protocols = HttpProtocols.Http1));
            var collector = new Collector(builder.Build());
            collector._app.MapPost("/{**path}", async http =>
            {
                using var body = new MemoryStream();
                await http.Request.Body.CopyToAsync(body, http.RequestAborted);
                collector._requests.Enqueue((http.Request.Path, body.ToArray()));
            });
            await collector._app.StartAsync(cancellationToken);
            return collector;
        }

        public void Clear() => _requests.Clear();

        public byte[][] Bodies(string path) =>
            [.. _requests.Where(request => request.Path == path).Select(static request => request.Body)];

        public LogRecord[] LogRecords() =>
        [
            .. Bodies(Logs).SelectMany(static body => ExportLogsServiceRequest.Parser.ParseFrom(body).ResourceLogs)
                .SelectMany(static resource => resource.ScopeLogs).SelectMany(static scope => scope.LogRecords)
        ];

        public ValueTask DisposeAsync() => _app.StopAndDisposeAsync(CancellationToken.None);
    }
}
