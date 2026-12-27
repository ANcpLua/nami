using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Nami.Collector.Ingestion.Configuration;
using Nami.Hosting;
using Nami.SemanticConventions;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Nami.Telemetry;

internal static partial class NamiTelemetry
{
    public const string ServiceName = "nami";
    public static readonly ActivitySource Source = new(ServiceName, BuildVersion.ProductVersion);
    internal static readonly ActivitySource[] ActivitySources = [Source];
    private static readonly Meter s_meter = new(ServiceName, BuildVersion.ProductVersion);

    public static readonly Histogram<double> Duration = s_meter.CreateHistogram<double>(
        Metrics.McpServerOperationDuration.Name, "s");

    /// <summary>
    ///     Starts an internal child phase span beneath the active tool span (for example <c>tools/query</c> or
    ///     <c>tools/format</c>), or returns null when no parent tool span is active.
    /// </summary>
    public static Activity? StartPhase(string phaseName, string toolName)
    {
        if (Activity.Current is null) return null;
        var activity = Source.StartActivity(phaseName, ActivityKind.Internal);
        activity?.SetTag("gen_ai.tool.name", toolName);
        return activity;
    }

    /// <summary>
    ///     A failed tool call in nami's own telemetry: the span event and the log line hold the type of the exception
    ///     and its stack frames, and those of every exception inside it (<see cref="OtlpFailureLog.Describe" />).
    ///     The message is left out of both: an exception met while a tool reads the store can repeat received text.
    /// </summary>
    public static void RecordException(Exception error, ILogger logger)
    {
        var failure = OtlpFailureLog.Describe(error);
        Activity.Current?.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection
        {
            [ExceptionAttributes.Type] = error.GetType().FullName,
            [ExceptionAttributes.Stacktrace] = failure
        }));
        ToolFailed(logger, failure);
    }

    [LoggerMessage(EventId = 1, EventName = "exception", Level = LogLevel.Error, Message = "Nami tool failed: {Failure}")]
    private static partial void ToolFailed(ILogger logger, string failure);
}

internal static partial class NamiSelfTelemetry
{
    internal const int DefaultMetricExportIntervalMs = 30_000;

    internal static IReadOnlyList<string> FindUnregisteredSources(IEnumerable<ActivitySource> sources) =>
        [.. sources.Where(static source => !source.HasListeners()).Select(static source => source.Name)];

    public static void AddNamiSelfTelemetry(this IServiceCollection services,
        IConfiguration configuration)
    {
        var credential = new SelfTelemetryCredential();
        services.AddSingleton(credential);
        // A hosted copy records nothing of its own: nobody there holds a key to read it, and the calls it would describe
        // are other people's.
        if (configuration.IsHosted()) return;
        // Parse ports and bind address defensively so invalid configuration still reaches ValidateOnStart().
        var rawPort = configuration[CollectorConfigurationKeys.OtlpPort];
        var port = rawPort is null ? 4318
            : int.TryParse(rawPort, CultureInfo.InvariantCulture, out var parsedPort) ? parsedPort : -1;
        // The exporters need the port when the host is built, before any listener is bound: with a port the
        // operating system chooses (0), nami does not export its own telemetry.
        if (port is <= 0 or > 65535) return;
        var rawBind = configuration[CollectorConfigurationKeys.BindAddress] ?? "127.0.0.1";
        if (!IPAddress.TryParse(rawBind, out var bindAddress)) return;
        var loopback = bindAddress.AddressFamily == AddressFamily.InterNetworkV6 ? "[::1]" : "127.0.0.1";
        var resource = ResourceBuilder.CreateDefault()
            .AddService(NamiTelemetry.ServiceName, serviceVersion: BuildVersion.ProductVersion)
            .AddAttributes([new KeyValuePair<string, object>(NamiAttributes.ProjectId, NamiTelemetry.ServiceName)]);
        var headers = $"{OtlpConstants.ApiKeyHeaderName}={credential.Key}";
        services.PostConfigure<MetricReaderOptions>(reader =>
            reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds ??= DefaultMetricExportIntervalMs);
        services.AddOpenTelemetry()
            .WithTracing(tracing =>
            {
                tracing.SetResourceBuilder(resource);
                foreach (var source in NamiTelemetry.ActivitySources)
                    tracing.AddSource(source.Name);
                tracing.AddOtlpExporter(options => Configure(options, loopback, port, "/v1/traces", headers));
            })
            .WithMetrics(metrics => metrics.SetResourceBuilder(resource)
                .AddMeter(NamiTelemetry.ServiceName, CollectorSemanticAttributeCatalog.InstrumentationScope)
                .AddOtlpExporter((options, reader) =>
                {
                    Configure(options, loopback, port, "/v1/metrics", headers);
                    reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds ??= DefaultMetricExportIntervalMs;
                }));
        services.AddLogging(logging =>
        {
            // Prevent self-amplifying feedback loops (I18): ingestion endpoint warnings and storage write failures
            // still go to stderr, never back into /v1/logs via OpenTelemetryLoggerProvider.
            logging.AddFilter<OpenTelemetryLoggerProvider>("OtlpLogsEndpoint", LogLevel.None);
            logging.AddFilter<OpenTelemetryLoggerProvider>("OtlpTracesEndpoint", LogLevel.None);
            logging.AddFilter<OpenTelemetryLoggerProvider>("OtlpMetricsEndpoint", LogLevel.None);
            logging.AddFilter<OpenTelemetryLoggerProvider>("Nami.Collector.Storage", LogLevel.None);
            logging.AddOpenTelemetry(options =>
            {
                options.SetResourceBuilder(resource);
                options.IncludeFormattedMessage = true;
                options.IncludeScopes = true;
                options.AddOtlpExporter(exporter => Configure(exporter, loopback, port, "/v1/logs", headers));
            });
        });
    }

    /// <summary>
    ///     Verifies after <see cref="TracerProvider" /> startup that every <see cref="ActivitySource" /> declared in
    ///     <see cref="NamiTelemetry.ActivitySources" /> has an active listener, logging an error if any were missed.
    /// </summary>
    internal static void VerifyActivitySourcesRegistered(IServiceProvider services)
    {
        if (services.GetService<TracerProvider>() is null) return;
        var missing = FindUnregisteredSources(NamiTelemetry.ActivitySources);
        if (missing.Count > 0)
        {
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(NamiSelfTelemetry));
            UnregisteredActivitySources(logger, string.Join(", ", missing));
        }
    }

    private static void Configure(OtlpExporterOptions options, string loopback, int port, string path, string headers)
    {
        options.Protocol = OtlpExportProtocol.HttpProtobuf;
        options.Endpoint = new Uri($"http://{loopback}:{port}{path}");
        options.Headers = headers;
    }

    [LoggerMessage(EventId = 2, EventName = "unregistered_activity_source", Level = LogLevel.Error,
        Message = "Nami self-telemetry ActivitySource has no active listener after TracerProvider startup: {Sources}")]
    private static partial void UnregisteredActivitySources(ILogger logger, string sources);
}

/// <summary>Process-local credential for loopback self-export; never persisted or returned to clients.</summary>
internal sealed class SelfTelemetryCredential
{
    private const int KeyLength = 64;
    private readonly byte[] _keyBytes;

    public SelfTelemetryCredential()
    {
        Key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _keyBytes = Encoding.ASCII.GetBytes(Key);
    }

    public string Key { get; }

    public bool Matches(string? supplied)
    {
        if (supplied is not { Length: KeyLength }) return false;
        Span<byte> suppliedBytes = stackalloc byte[KeyLength];
        _ = Encoding.ASCII.GetBytes(supplied, suppliedBytes);
        return CryptographicOperations.FixedTimeEquals(_keyBytes, suppliedBytes);
    }
}
