using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Trace.V1;

namespace Nami.IntegrationTests.Compilation;

/// <summary>An OTLP/HTTP endpoint that keeps every request's bytes by path.</summary>
internal sealed class OtlpCollector : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<(string Path, byte[] Body)> _requests = new();

    private OtlpCollector(WebApplication app) => _app = app;

    public string Endpoint => _app.Urls.First();

    public static async Task<OtlpCollector> StartAsync(CancellationToken cancellationToken)
    {
        var builder = LoopbackHost.CreateBuilder();
        builder.WebHost.ConfigureKestrel(static kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, static http => http.Protocols = HttpProtocols.Http1));
        var collector = new OtlpCollector(builder.Build());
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
        .. Bodies("/v1/logs").SelectMany(static body => ExportLogsServiceRequest.Parser.ParseFrom(body).ResourceLogs)
            .SelectMany(static resource => resource.ScopeLogs).SelectMany(static scope => scope.LogRecords)
    ];

    public ValueTask DisposeAsync() => _app.StopAndDisposeAsync(CancellationToken.None);

    public ResourceMetrics[] Metrics() =>
    [
        .. Bodies("/v1/metrics").SelectMany(static body => ExportMetricsServiceRequest.Parser.ParseFrom(body).ResourceMetrics)
    ];

    public ResourceSpans[] Traces() =>
    [
        .. Bodies("/v1/traces").SelectMany(static body => ExportTraceServiceRequest.Parser.ParseFrom(body).ResourceSpans)
    ];
}
