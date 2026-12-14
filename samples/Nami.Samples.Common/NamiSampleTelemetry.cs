using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nami.SemanticConventions;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Nami.Samples.Common;

internal static class NamiSampleTelemetry
{
    private static readonly string s_serviceVersion =
        typeof(NamiSampleTelemetry).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    public static HostApplicationBuilder AddNamiSampleTelemetry(
        this HostApplicationBuilder builder,
        string sourceName,
        NamiSampleOptions options)
    {
        var otlpHeaders = BuildOtlpHeaders(options);

        // AOT-safe telemetry: Nami.SemanticConventions + ActivitySource/Meter.
        // OpenTelemetry.Exporter.OpenTelemetryProtocol is the single OTel package exception.
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource =>
            {
                resource.AddService(sourceName, serviceVersion: s_serviceVersion);
                if (options.ExplicitProjectId is not null)
                {
                    resource.AddAttributes([new KeyValuePair<string, object>(NamiAttributes.ProjectId, options.ExplicitProjectId)]);
                }
            })
            .WithTracing(tracing => tracing
                .AddSource(sourceName)
                .AddSource(NamiSampleOptions.AnthropicSdkSource)
                .AddSource(NamiSampleOptions.AgentFrameworkSource)
                .AddOtlpExporter(exporter => ConfigureOtlp(exporter, options.OtlpBaseUri, "v1/traces", otlpHeaders)))
            .WithMetrics(metrics => metrics
                .AddMeter(sourceName)
                .AddMeter(NamiSampleOptions.AgentFrameworkSource)
                .AddOtlpExporter(exporter => ConfigureOtlp(exporter, options.OtlpBaseUri, "v1/metrics", otlpHeaders)))
            .WithLogging(
                logging => logging.AddOtlpExporter(exporter =>
                    ConfigureOtlp(exporter, options.OtlpBaseUri, "v1/logs", otlpHeaders)),
                loggingOptions =>
                {
                    loggingOptions.IncludeFormattedMessage = true;
                    loggingOptions.IncludeScopes = true;
                });

        return builder;
    }

    public static void ForceFlushTelemetry(this IHost host, int timeoutMilliseconds = 5000)
    {
        _ = host.Services.GetService<TracerProvider>()?.ForceFlush(timeoutMilliseconds);
        _ = host.Services.GetService<MeterProvider>()?.ForceFlush(timeoutMilliseconds);
        _ = host.Services.GetService<LoggerProvider>()?.ForceFlush(timeoutMilliseconds);
    }

    private static void ConfigureOtlp(
        OtlpExporterOptions exporter,
        Uri baseUri,
        string signalPath,
        string? headers)
    {
        exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
        exporter.Endpoint = AppendSignalPath(baseUri, signalPath);

        if (headers is not null)
        {
            exporter.Headers = headers;
        }
    }

    private static readonly string[] s_knownSignalSuffixes = ["/v1/traces", "/v1/metrics", "/v1/logs"];

    private static Uri AppendSignalPath(Uri baseUri, string signalPath)
    {
        var builder = new UriBuilder(baseUri);
        var normalizedBase = builder.Path.TrimEnd('/');
        foreach (var suffix in s_knownSignalSuffixes)
        {
            if (normalizedBase.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                normalizedBase = normalizedBase[..^suffix.Length];
                break;
            }
        }

        builder.Path = $"{normalizedBase}/{signalPath}";
        return builder.Uri;
    }

    private static string? BuildOtlpHeaders(NamiSampleOptions options)
    {
        var headers = new List<string>(2);
        if (options.OtlpApiKey is not null)
        {
            headers.Add($"{NamiSampleOptions.OtlpApiKeyHeader}={Uri.EscapeDataString(options.OtlpApiKey)}");
        }

        if (options.ExplicitProjectId is not null)
        {
            headers.Add($"{NamiSampleOptions.ProjectHeader}={Uri.EscapeDataString(options.ExplicitProjectId)}");
        }

        return headers.Count > 0 ? string.Join(",", headers) : null;
    }
}
