#:sdk Microsoft.NET.Sdk.Web
#:package OpenTelemetry.Extensions.Hosting@1.22.0
#:package OpenTelemetry.Exporter.OpenTelemetryProtocol@1.22.0
#:package OpenTelemetry.Instrumentation.AspNetCore@1.21.0
#:property PublishAot=false
#:property PathMap=$(MSBuildProjectDirectory)=/src

// A shop that records its exceptions in every way an ASP.NET Core service does. The telemetry is set up as the service
// defaults of a new .NET solution do it, with RecordException on. Each address says what happens there.
using OpenTelemetry;
using OpenTelemetry.Trace;
using Shop;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(LogLevel.Debug).AddFilter("Microsoft", LogLevel.Warning);
builder.Logging.AddOpenTelemetry(static logging => logging.IncludeFormattedMessage = true);
builder.Services.AddOpenTelemetry()
    .WithTracing(static tracing => tracing.AddAspNetCoreInstrumentation(static options => options.RecordException = true))
    .UseOtlpExporter();
var app = builder.Build();

// The exception is caught and logged, and the customer gets 200 OK.
app.MapPost("/caught/{id:int}", static (int id, ILogger<Program> log) =>
{
    try { Warehouse.Send(id); }
    catch (StockMissingException exception) { log.LogError(exception, "Order {Order} could not be sent to the warehouse", id); }
    return Results.Ok(new { id, status = "accepted" });
});
// Nobody catches it: the span has it, and so has the web server's log.
app.MapPost("/unhandled/{id:int}", static (int id) => { Warehouse.Send(id); return Results.Ok(); });
// Logged by the shop, thrown on, logged again by the web server, and on the span.
app.MapPost("/rethrown/{id:int}", static (int id, ILogger<Program> log) =>
{
    try { Warehouse.Send(id); }
    catch (StockMissingException exception) { log.LogError(exception, "Order {Order} could not be sent to the warehouse", id); throw; }
    return Results.Ok();
});
// Three parcels of one request fail alike.
app.MapPost("/parcels", static (ILogger<Program> log) =>
{
    for (var parcel = 1; parcel <= 3; parcel++)
    {
        try { Warehouse.Book(); }
        catch (TimeoutException exception) { log.LogError(exception, "Parcel {Parcel} was not booked", parcel); }
    }
    return Results.Ok();
});
// A line at ERROR without an exception, a warning with one, and one the program itself calls no error.
app.MapPost("/lines", static (ILogger<Program> log) =>
{
    log.LogError("The price list is missing, prices are those of yesterday");
    try { Warehouse.Book(); } catch (TimeoutException exception) { log.LogWarning(exception, "Booking failed, trying again"); }
    try { throw new OperationCanceledException(); } catch (OperationCanceledException exception) { log.LogDebug(exception, "The customer closed the page"); }
    return Results.Ok();
});
app.Run();

namespace Shop
{
    sealed class StockMissingException(int order) : Exception($"Warehouse has no stock record for order {order}");

    static class Warehouse
    {
        public static void Send(int order) => throw new StockMissingException(order);

        public static void Book() => throw new TimeoutException("The carrier did not answer within 4 s");
    }
}
