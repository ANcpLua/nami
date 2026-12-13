using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nami.SemanticConventions;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Nami.Samples.Common;

internal static class NamiSampleTelemetry
{
    public static HostApplicationBuilder AddNamiSampleTelemetry(
        this HostApplicationBuilder builder,
        string sourceName,
        NamiSampleOptions options)
    {
        var resource = ResourceBuilder.CreateDefault()
            .AddService(sourceName, serviceVersion: "0.1.0")
            .AddAttributes([new KeyValuePair<string, object>(NamiAttributes.ProjectId, options.ResourceProjectId)]);

        // AOT-safe telemetry: Nami.SemanticConventions + ActivitySource/Meter.
        // OpenTelemetry.Exporter.OpenTelemetryProtocol is the single OTel package exception.
        builder.Services.AddOpenTelemetry()
            .WithTracing(tracing => tracing
                .SetResourceBuilder(resource)
                .AddSource(sourceName)
                .AddSource(NamiSampleOptions.AnthropicSdkSource)
                .AddOtlpExporter(exporter => ConfigureOtlp(exporter, options, "/v1/traces")))
            .WithMetrics(metrics => metrics
                .SetResourceBuilder(resource)
                .AddMeter(sourceName)
                .AddOtlpExporter(exporter => ConfigureOtlp(exporter, options, "/v1/metrics")));

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.SetResourceBuilder(resource);
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
            logging.AddOtlpExporter(exporter => ConfigureOtlp(exporter, options, "/v1/logs"));
        });

        return builder;
    }

    public static void ForceFlushTelemetry(this IHost host, int timeoutMilliseconds = 5000)
    {
        _ = host.Services.GetService<TracerProvider>()?.ForceFlush(timeoutMilliseconds);
        _ = host.Services.GetService<MeterProvider>()?.ForceFlush(timeoutMilliseconds);
    }

    private static void ConfigureOtlp(OtlpExporterOptions exporter, NamiSampleOptions options, string path)
    {
        exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
        exporter.Endpoint = new Uri(options.OtlpBaseUri, path);

        var headers = new List<string>(2);
        if (options.OtlpApiKey is not null)
        {
            headers.Add($"{NamiSampleOptions.OtlpApiKeyHeader}={options.OtlpApiKey}");
        }

        if (options.ExplicitProjectId is not null)
        {
            headers.Add($"{NamiSampleOptions.ProjectHeader}={options.ExplicitProjectId}");
        }

        if (headers.Count > 0)
        {
            exporter.Headers = string.Join(",", headers);
        }
    }
}
