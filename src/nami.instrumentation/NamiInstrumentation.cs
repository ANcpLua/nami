using System.Collections;
using System.Diagnostics.Metrics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
    private const string ProtocolVariable = "OTEL_EXPORTER_OTLP_PROTOCOL";

    /// <summary>How long a process that is ending waits for a collector that does not answer.</summary>
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(5);

    private static readonly Lock s_gate = new();

    // Held for the life of the process: a registration that is collected stops listening.
    private static readonly List<PosixSignalRegistration> s_signals = [];
    private static OpenTelemetrySdk? s_sdk;
    private static bool s_started;

    /// <summary>
    ///     Called once by the module initializer that nami's generator adds to the application, before
    ///     <c>Main</c>. Endpoint, headers, protocol and service name follow the OpenTelemetry environment
    ///     variables, the general ones (<c>OTEL_EXPORTER_OTLP_ENDPOINT</c>) and those of one signal
    ///     (<c>OTEL_EXPORTER_OTLP_TRACES_ENDPOINT</c>); without a protocol the export is OTLP/HTTP protobuf, to a
    ///     local nami on port 4318. A setting the exporter rejects costs the telemetry and is named on standard
    ///     error; the application starts.
    /// </summary>
    /// <param name="serviceName">The application's assembly name, used when the environment names no service.</param>
    /// <param name="serviceVersion">The application's assembly version.</param>
    public static void Start(string serviceName, string serviceVersion)
    {
        lock (s_gate)
        {
            if (s_started) return;
            s_started = true;
            try
            {
                s_sdk = OpenTelemetrySdk.Create(builder => Listen(builder, serviceName, serviceVersion));
                AppDomain.CurrentDomain.ProcessExit += static (_, _) => Stop();
                // ProcessExit is not raised after an unhandled exception, nor when a signal ends the process
                // (.NET 11.0.1, 2026-12-16): without these the failing run is the one that leaves no trace.
                AppDomain.CurrentDomain.UnhandledException += static (_, _) => Flush();
                ReadOnlySpan<PosixSignal> endings = [PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP];
                foreach (var ending in endings) s_signals.Add(PosixSignalRegistration.Create(ending, OnSignal));
            }
            catch (Exception failure)
            {
                // Thrown out of a module initializer, this would end the application before Main.
                // The message may quote a setting, and headers carry keys: only names are written.
                Console.Error.WriteLine($"nami exports no telemetry of {serviceName}: {failure.GetType().Name} while reading " +
                                        $"the OpenTelemetry settings. Set here: {string.Join(", ", SettingNames())}");
            }
        }
    }

    /// <summary>Flushes what is still queued and stops listening. Runs at process exit; a second call does nothing.</summary>
    public static void Stop()
    {
        lock (s_gate)
        {
            if (s_sdk is not { } sdk) return;
            s_sdk = null;
            foreach (var signal in s_signals) signal.Dispose();
            s_signals.Clear();
            Bounded(sdk.Dispose);
        }
    }

    private static void Listen(IOpenTelemetryBuilder builder, string serviceName, string serviceVersion)
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        // Set here and not on the exporter's options, so that the variable of one signal still comes first.
        if (string.IsNullOrEmpty(configuration[ProtocolVariable])) configuration[ProtocolVariable] = "http/protobuf";
        builder.Services.AddSingleton<IConfiguration>(configuration);
        // With a certificate of its own the exporter makes a client nami cannot rebuild from public members.
        if (!SettingNames().Any(static name => name is "OTEL_EXPORTER_OTLP_CERTIFICATE"
                or "OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE" or "OTEL_EXPORTER_OTLP_CLIENT_KEY"))
            builder.Services.ConfigureAll<OtlpExporterOptions>(static options =>
                options.HttpClientFactory = () => ExportMeters.CreateClient(options));
        // "*" subscribes to every ActivitySource and Meter, also of a library or version nobody has tried:
        // its telemetry is passed on as the library reports it.
        builder.ConfigureResource(resource => resource.Clear()
                .AddTelemetrySdk()
                .AddService(serviceName, serviceVersion: serviceVersion)
                .AddEnvironmentVariableDetector())
            .WithTracing(static tracing => tracing.AddSource("*"))
            .WithMetrics(static metrics => metrics.AddMeter("*")
                .AddView(static instrument => instrument.Meter.Scope is ExportMeters ? MetricStreamConfiguration.Drop : null))
            // AddOtlpExporter reads the general variables only (OpenTelemetry 1.22.0).
            .UseOtlpExporter();
    }

    private static IEnumerable<string> SettingNames() =>
        Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .Where(static setting => setting.Value is string { Length: > 0 })
            .Select(static setting => (string)setting.Key)
            .Where(static name => name.StartsWith("OTEL_", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

    /// <summary>The application's own handlers have run before this one; a signal they took does not end the process.</summary>
    private static void OnSignal(PosixSignalContext signal)
    {
        if (!signal.Cancel) Flush();
    }

    private static void Flush()
    {
        if (Volatile.Read(ref s_sdk) is not { } sdk) return;
        Bounded(() =>
        {
            sdk.TracerProvider.ForceFlush();
            sdk.MeterProvider.ForceFlush();
        });
    }

    /// <summary>
    ///     The SDK's own timeouts do not cover the export of the metrics, which waits for the collector's answer.
    ///     The thread is a background thread: the process ends without it when the collector takes too long.
    /// </summary>
    private static void Bounded(Action export)
    {
        var thread = new Thread(() => export()) { IsBackground = true, Name = "nami export" };
        thread.Start();
        thread.Join(s_patience);
    }

    /// <summary>
    ///     The meters of the exporter's own HTTP client, told apart by their scope: "*" hears them too, and an agent
    ///     would read nami's export as traffic of the application.
    /// </summary>
    private sealed class ExportMeters : IMeterFactory
    {
        // One handler for the exports of every signal, for the life of the process.
        private static readonly HttpClientHandler s_handler = new()
        {
            AllowAutoRedirect = false, UseCookies = false, MeterFactory = new ExportMeters()
        };

        public Meter Create(MeterOptions options)
        {
            options.Scope = this;
            return new Meter(options);
        }

        public void Dispose()
        {
        }

        /// <summary>
        ///     The client the exporter makes by default (OpenTelemetry 1.22.0), with these meters. Its one addition is left
        ///     out: after a server refuses HTTP/2 the exporter replaces its own client, and not one it was given.
        /// </summary>
        public static HttpClient CreateClient(OtlpExporterOptions options) => new(s_handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromMilliseconds(options.TimeoutMilliseconds),
            MaxResponseContentBufferSize = options.MaxResponseSizeBytes
        };
    }
}
