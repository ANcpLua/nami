using System.Collections;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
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
    private const string LogsExporterVariable = "OTEL_LOGS_EXPORTER";

    // The runtime settings the package's targets write after the compile (NamiBuildDiagnostics), and what separates the
    // entries of a list.
    private const string BuildDiagnosticCountSetting = "Nami.Instrumentation.BuildDiagnosticCount";
    private const string BuildDiagnosticsSetting = "Nami.Instrumentation.BuildDiagnostics";
    private const string BuildProjectCountSetting = "Nami.Instrumentation.BuildProjectCount";
    private const string BuildProjectsSetting = "Nami.Instrumentation.BuildProjects";
    private const char BuildSettingSeparator = '\u001e';
    private static readonly EventId s_unhandledExceptionEvent = new(0, "exception");

    /// <summary>How long a process that is ending waits for a collector that does not answer.</summary>
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(5);

    private static readonly Lock s_gate = new();

    // Held for the life of the process: a registration that is collected stops listening.
    private static readonly List<PosixSignalRegistration> s_signals = [];
    private static OpenTelemetrySdk? s_sdk;
    private static bool s_started;

    // The meter whose instruments WithoutMetrics keeps out while it makes something on this thread; null otherwise.
    [ThreadStatic] private static string? t_withoutMetricsOf;

    // The application's loggers hand their records to this provider; null while nami exports no logs. Volatile: Flush
    // reads it on a signal or crash thread, outside the lock its writers hold.
    private static volatile LogsProvider? s_logs;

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
            OpenTelemetrySdk? sdk = null;
            try
            {
                var logs = !string.Equals(Environment.GetEnvironmentVariable(LogsExporterVariable), "none",
                    StringComparison.OrdinalIgnoreCase);
                sdk = OpenTelemetrySdk.Create(builder => Listen(builder, serviceName, serviceVersion, logs));
                var logsProvider = logs ? new LogsProvider(sdk.GetLoggerFactory()) : null;
                s_sdk = sdk;
                s_logs = logsProvider;
                AppDomain.CurrentDomain.ProcessExit += static (_, _) => Stop();
                // ProcessExit is not raised after an unhandled exception, nor when a signal ends the process
                // (.NET 11.0.1, 2026-12-16): without these the failing run is the one that leaves no trace.
                AppDomain.CurrentDomain.UnhandledException += static (_, args) => OnUnhandledException(args);
            }
            catch (Exception failure)
            {
                if (sdk is not null)
                {
                    s_sdk = null;
                    s_logs = null;
                    SafeDispose(sdk);
                }

                // Thrown out of a module initializer, this would end the application before Main.
                // The message may quote a setting, and headers carry keys: only names are written.
                Console.Error.WriteLine($"nami exports no telemetry of {serviceName}: {failure.GetType().Name} while reading " +
                                        $"the OpenTelemetry settings. Set here: {string.Join(", ", SettingNames())}");
                return;
            }

            RegisterSignals();
        }
    }

    /// <summary>
    ///     Called by the interceptors nami's generator adds where the application builds its host, its service provider
    ///     or its logger factory, after the application's own logging setup (also a <c>ClearProviders</c>): the
    ///     application's loggers then also hand their records to nami's export, with their message, their state, their
    ///     scopes and the span they are written in. The logging stays the application's: its levels and filters decide
    ///     what is written. Does nothing when nami exports no logs (<c>OTEL_LOGS_EXPORTER=none</c>, or no export
    ///     started) or when the services already send logs through OpenTelemetry, from this project or another; adds
    ///     nami once however often it is called for one service collection.
    /// </summary>
    /// <param name="logging">The application's logging.</param>
    public static void AddLogging(ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(logging);
        AddLogging(logging.Services);
    }

    /// <inheritdoc cref="AddLogging(ILoggingBuilder)" />
    /// <param name="services">The services the application adds its logging to.</param>
    public static void AddLogging(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (s_logs is not { } logs) return;
        // One owner per signal: logs the application sends through OpenTelemetry itself are its own.
        // Registered as a logger provider, or as itself behind one that a factory resolves.
        if (services.Any(static service => service.ServiceType == typeof(OpenTelemetryLoggerProvider) ||
                                           (service.ServiceType == typeof(ILoggerProvider) &&
                                            ImplementationOf(service) == typeof(OpenTelemetryLoggerProvider)))) return;
        // An instance: the container that holds it does not dispose it, and nami's export outlives every container.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider>(logs));
    }

    /// <summary>
    ///     The type a registration makes. A factory's is its delegate's result type, as Microsoft.Extensions.DependencyInjection
    ///     reads it for TryAddEnumerable; OpenTelemetry 1.22.0 registers its logger provider with a factory.
    /// </summary>
    private static Type? ImplementationOf(ServiceDescriptor service) =>
        service.IsKeyedService
            ? null
            : service.ImplementationType ?? service.ImplementationInstance?.GetType() ??
              service.ImplementationFactory?.GetType().GenericTypeArguments[^1];

    /// <summary>
    ///     Makes a telemetry object of a library whose spans nami wants and whose metrics it does not: the instruments it
    ///     creates are dropped from nami's export. The meter listener applies views as an instrument is published, on the
    ///     thread that creates it (OpenTelemetry 1.22.0). Used by nami's generated code for Microsoft.Agents.AI's
    ///     OpenTelemetryAgent, which records the chat metrics of a run a second time, tagged chat, on its own meter
    ///     (Microsoft.Agents.AI 1.29.0, measured 2026-12-17); the chat call's own telemetry keeps them. An application's own
    ///     OpenTelemetryAgent keeps its metrics.
    /// </summary>
    /// <param name="meterName">The meter whose instruments stay out; any other meter made meanwhile is exported.</param>
    /// <param name="create">Makes the object, on this thread.</param>
    /// <typeparam name="T">What it makes.</typeparam>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static T WithoutMetrics<T>(string meterName, Func<T> create)
    {
        ArgumentNullException.ThrowIfNull(meterName);
        ArgumentNullException.ThrowIfNull(create);
        var outer = t_withoutMetricsOf;
        t_withoutMetricsOf = meterName;
        try
        {
            return create();
        }
        finally
        {
            t_withoutMetricsOf = outer;
        }
    }

    /// <summary>
    ///     Meters the runtime marks private to itself: .NET 11.0.1 names its networking diagnostics
    ///     <c>Private.InternalDiagnostics.*</c> (32 instruments of <c>Private.InternalDiagnostics.System.Net.Quic.MsQuic</c>
    ///     on ANcpLua/Paperless, 2026-12-16). OpenTelemetry 1.22.0's <c>otel.sdk.experimental</c> stays: its processor
    ///     counters carry <c>error.type=queue_full</c> when spans or logs are dropped before export, the one sign of loss.
    /// </summary>
    private static bool IsInternalMeter(string name) =>
        name.StartsWith("Private.InternalDiagnostics.", StringComparison.Ordinal);

    /// <summary>
    ///     Who exports, and what the application's build said about nami's coverage: <c>telemetry.distro.*</c> name this
    ///     package, and the runtime settings that buildTransitive/Nami.Instrumentation.targets writes from the compiler's
    ///     error logs of the application and the projects it references become the attributes of
    ///     <see cref="BuildReportAttributes" />, generated from registry/source/nami.
    ///     Without the count the build left no report, and no <c>nami.build.*</c> attribute is set: a reader tells "the build
    ///     reported none" (a count of 0) from "nothing was reported" (no count).
    /// </summary>
    private static IEnumerable<KeyValuePair<string, object>> BuildReport()
    {
        yield return new KeyValuePair<string, object>("telemetry.distro.name", "Nami.Instrumentation");
        yield return new KeyValuePair<string, object>("telemetry.distro.version", BuildVersion.ProductVersion);
        if (CountSetting(BuildDiagnosticCountSetting) is not { } count) yield break;
        yield return new KeyValuePair<string, object>(BuildReportAttributes.BuildDiagnosticCount, count);
        if (ListSetting(BuildDiagnosticsSetting) is { } diagnostics)
            yield return new KeyValuePair<string, object>(BuildReportAttributes.BuildDiagnostics, diagnostics);
        if (CountSetting(BuildProjectCountSetting) is { } projectCount)
            yield return new KeyValuePair<string, object>(BuildReportAttributes.BuildProjectCount, projectCount);
        if (ListSetting(BuildProjectsSetting) is { } projects)
            yield return new KeyValuePair<string, object>(BuildReportAttributes.BuildProjects, projects);
    }

    private static long? CountSetting(string name) =>
        long.TryParse(AppContext.GetData(name)?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;

    private static string[]? ListSetting(string name) =>
        AppContext.GetData(name)?.ToString() is { Length: > 0 } entries ? entries.Split(BuildSettingSeparator) : null;

    /// <summary>Flushes what is still queued and stops listening. Runs at process exit; a second call does nothing.</summary>
    public static void Stop()
    {
        lock (s_gate)
        {
            if (s_sdk is not { } sdk) return;
            var hasLogs = s_logs is not null;
            s_sdk = null;
            s_logs = null;
            try
            {
                FlushAndDispose(sdk, hasLogs, s_patience);
            }
            finally
            {
                // Keep signal handlers registered until FlushAndDispose completes so a late SIGTERM/SIGINT
                // blocks on s_gate rather than killing the process mid-flush.
                foreach (var signal in s_signals) signal.Dispose();
                s_signals.Clear();
            }
        }
    }

    private static void Listen(IOpenTelemetryBuilder builder, string serviceName, string serviceVersion, bool logs)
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
                .AddAttributes(BuildReport())
                .AddEnvironmentVariableDetector())
            .WithTracing(static tracing => tracing.AddSource("*"))
            .WithMetrics(static metrics => metrics.AddMeter("*")
                .AddView(static instrument => instrument.Meter.Scope is ExportMeters
                                              || instrument.Meter.Name == t_withoutMetricsOf
                                              || IsInternalMeter(instrument.Meter.Name)
                    ? MetricStreamConfiguration.Drop
                    : null))
            // AddOtlpExporter reads the general variables only (OpenTelemetry 1.22.0).
            .UseOtlpExporter();
        // UseOtlpExporter exports every signal that has a provider and does not read OTEL_LOGS_EXPORTER itself.
        if (!logs) return;
        builder.WithLogging(static _ => { }, static options =>
        {
            options.IncludeFormattedMessage = true;
            options.IncludeScopes = true;
        });
        // The application's factory has filtered every record nami gets; the SDK's own factory would drop what is
        // below Information again.
        builder.Services.PostConfigure<LoggerFilterOptions>(static filter =>
        {
            filter.MinLevel = LogLevel.Trace;
            filter.Rules.Clear();
        });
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

    /// <summary>
    ///     Records the unhandled exception as an OTLP log event named <c>exception</c> (which nami's
    ///     <c>errors_recent</c> counts as a <c>log_event</c>) before flushing every buffered signal. Without this,
    ///     a crash outside an instrumented library leaves no error record in nami.
    /// </summary>
    private static void OnUnhandledException(UnhandledExceptionEventArgs args)
    {
        try
        {
            RecordUnhandledException(args.ExceptionObject);
        }
        finally
        {
            Flush();
        }
    }

    private static void RecordUnhandledException(object? exceptionObject)
    {
        if (s_logs is not { } logs || exceptionObject is null) return;
        var typeName = exceptionObject.GetType().FullName ?? exceptionObject.GetType().Name;
        var logger = logs.CreateLogger(typeof(NamiInstrumentation).FullName ?? nameof(NamiInstrumentation));
        try
        {
            switch (exceptionObject)
            {
                case RuntimeWrappedException wrapped:
                    logger.Log(LogLevel.Critical, s_unhandledExceptionEvent,
                        wrapped.WrappedException?.ToString() ?? wrapped.Message, wrapped,
                        static (state, _) => state);
                    break;
                case Exception exception:
                    logger.Log(LogLevel.Critical, s_unhandledExceptionEvent,
                        exception.Message, exception,
                        static (state, _) => state);
                    break;
                default:
                    logger.Log(LogLevel.Critical, s_unhandledExceptionEvent,
                        exceptionObject.ToString() ?? typeName,
                        null,
                        static (state, _) => state);
                    break;
            }
        }
        catch (ObjectDisposedException)
        {
            // Stop() already disposed the SDK concurrently while the process was ending.
        }
        catch (Exception formattingFailure)
        {
            // A user-overridden Message or ToString() threw while formatting the crash; record the type name alone
            // without attaching the failing exception so the crash still reaches nami before Flush().
            try
            {
                logger.Log(LogLevel.Critical, s_unhandledExceptionEvent,
                    $"{typeName} (unhandled exception formatting failed with {formattingFailure.GetType().Name})",
                    null,
                    static (state, _) => state);
            }
            catch (ObjectDisposedException)
            {
                // Stop() already disposed the SDK concurrently while the process was ending.
            }
        }
    }

    private static void RegisterSignals()
    {
        ReadOnlySpan<PosixSignal> endings = [PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP];
        foreach (var ending in endings)
        {
            try
            {
                s_signals.Add(PosixSignalRegistration.Create(ending, OnSignal));
            }
            catch (Exception failure) when (failure is PlatformNotSupportedException or IOException or TypeInitializationException)
            {
                // An unsupported platform or restricted environment may reject a signal handler while the SDK
                // itself is active and exporting; keep ProcessExit and UnhandledException active without claiming
                // no telemetry is exported.
            }
        }
    }

    private static void Flush()
    {
        if (!s_gate.TryEnter(s_patience)) return;
        try
        {
            if (s_sdk is not { } sdk) return;
            FlushProviders(sdk, s_logs is not null, includeMetrics: true, s_patience, Stopwatch.GetTimestamp());
        }
        finally
        {
            s_gate.Exit();
        }
    }

    private static void FlushAndDispose(OpenTelemetrySdk sdk, bool hasLogs, TimeSpan patience)
    {
        var started = Stopwatch.GetTimestamp();
        // Flush logs and traces first on parallel threads; MeterProvider.Dispose inside sdk.Dispose()
        // performs the single final cumulative metric export (flushing metrics beforehand would export twice).
        FlushProviders(sdk, hasLogs, includeMetrics: false, patience, started);
        // Dispose on a background thread within the remaining patience budget so a hung exporter
        // cannot block process exit beyond s_patience or throw unhandled on a worker thread.
        var disposeThread = StartExportThread("nami export dispose", sdk.Dispose);
        JoinRemaining(disposeThread, started, patience);
    }

    /// <summary>
    ///     Flushes active providers on parallel background threads with an explicit timeout budget (logs first)
    ///     so a slow or hung trace/metric exporter cannot consume the entire patience window and drop a crash log.
    ///     The SDK's own timeouts do not cover the export of the metrics, which waits for the collector's answer;
    ///     the threads are background threads so the process ends without them when the collector takes too long.
    /// </summary>
    private static void FlushProviders(OpenTelemetrySdk sdk, bool hasLogs, bool includeMetrics, TimeSpan patience, long started)
    {
        var timeoutMs = Math.Max(1, (int)patience.TotalMilliseconds);
        var threads = new List<Thread>(3);
        if (hasLogs) threads.Add(StartExportThread("nami export logs", () => sdk.LoggerProvider.ForceFlush(timeoutMs)));
        threads.Add(StartExportThread("nami export traces", () => sdk.TracerProvider.ForceFlush(timeoutMs)));
        if (includeMetrics) threads.Add(StartExportThread("nami export metrics", () => sdk.MeterProvider.ForceFlush(timeoutMs)));
        foreach (var thread in threads) JoinRemaining(thread, started, patience);
    }

    private static Thread StartExportThread(string name, Action export)
    {
        var thread = new Thread(() =>
        {
            try
            {
                export();
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                // Background export/disposal work must never throw unhandled on a worker thread
                // (for example, ObjectDisposedException if Stop() disposes after a timed-out Flush(),
                // or exporter transport failures during process exit or crash).
            }
        }) { IsBackground = true, Name = name };
        thread.Start();
        return thread;
    }

    private static void JoinRemaining(Thread thread, long started, TimeSpan patience)
    {
        var remaining = patience - Stopwatch.GetElapsedTime(started);
        if (remaining > TimeSpan.Zero) thread.Join(remaining);
    }

    private static void SafeDispose(OpenTelemetrySdk sdk)
    {
        try
        {
            sdk.Dispose();
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // Startup cleanup when partial initialization failed; never mask the original startup failure.
        }
    }

    /// <summary>
    ///     What the application's logging factories get from nami: each category's logger of nami's own OpenTelemetry
    ///     SDK. Records are handed on synchronously, in the span they are written in. One instance for the process.
    /// </summary>
    private sealed class LogsProvider(ILoggerFactory logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logs.CreateLogger(categoryName);

        // A factory of the application that ends does not end nami's export: Stop does.
        public void Dispose()
        {
        }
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
