using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Nami.Instrumentation;

/// <summary>
///     Listens to everything the process reports and exports it over OTLP. It creates no span and no metric of
///     its own: every operation stays with the library that reports it.
/// </summary>
public static class NamiInstrumentation
{
    private static readonly Lock s_gate = new();
    private static TracerProvider? s_tracerProvider;
    private static MeterProvider? s_meterProvider;
    private static bool s_started;

    /// <summary>
    ///     Called once by the module initializer that nami's generator adds to the application, before
    ///     <c>Main</c>. The endpoint, headers and service name follow the OpenTelemetry environment variables
    ///     (<c>OTEL_EXPORTER_OTLP_ENDPOINT</c>, <c>OTEL_EXPORTER_OTLP_HEADERS</c>, <c>OTEL_SERVICE_NAME</c>);
    ///     without <c>OTEL_EXPORTER_OTLP_PROTOCOL</c> the export is OTLP/HTTP protobuf, to a local nami on port 4318.
    /// </summary>
    /// <param name="serviceName">The application's assembly name, used when the environment names no service.</param>
    /// <param name="serviceVersion">The application's assembly version.</param>
    public static void Start(string serviceName, string serviceVersion)
    {
        lock (s_gate)
        {
            if (s_started) return;
            s_started = true;

            var resource = ResourceBuilder.CreateEmpty()
                .AddTelemetrySdk()
                .AddService(serviceName, serviceVersion: serviceVersion)
                .AddEnvironmentVariableDetector();
            // "*" subscribes to every ActivitySource and Meter, also of a library or version nobody has tried:
            // its telemetry is passed on as the library reports it.
            s_tracerProvider = Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(resource)
                .AddSource("*")
                .AddOtlpExporter(ConfigureExporter)
                .Build();
            s_meterProvider = Sdk.CreateMeterProviderBuilder()
                .SetResourceBuilder(resource)
                .AddMeter("*")
                .AddOtlpExporter(ConfigureExporter)
                .Build();
            AppDomain.CurrentDomain.ProcessExit += static (_, _) => Stop();
        }
    }

    /// <summary>Flushes what is still queued and stops listening. Runs at process exit; a second call does nothing.</summary>
    public static void Stop()
    {
        lock (s_gate)
        {
            s_tracerProvider?.Dispose();
            s_tracerProvider = null;
            s_meterProvider?.Dispose();
            s_meterProvider = null;
        }
    }

    private static void ConfigureExporter(OtlpExporterOptions options)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_PROTOCOL")))
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
    }
}
