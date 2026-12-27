using Nami.Api.Contracts.Common;

namespace Nami.Collector.Storage;

/// <summary>
///     Time window bounds resolved against the snapshot's captured clock so relative windows stay deterministic
///     on snapshot replays even across engine restarts.
/// </summary>
internal readonly record struct WindowSpec(
    DateTimeOffset? AbsoluteStart,
    TimeSpan? RelativeOffset,
    string? Service,
    IReadOnlyList<AttributeFilter>? Attributes = null,
    string? SessionIdFilter = null)
{
    internal const string InvalidSinceMessage =
        "Expected a past RFC 3339 timestamp or relative time such as -15m or PT15M.";

    public DateTimeOffset ResolveStart(DateTimeOffset capturedAt)
    {
        if (RelativeOffset is { } offset)
        {
            // Compared before it is subtracted: a duration can reach back past the first year of the calendar.
            return offset >= capturedAt - DateTimeOffset.UnixEpoch ? DateTimeOffset.UnixEpoch : capturedAt - offset;
        }

        var absolute = AbsoluteStart ?? DateTimeOffset.UnixEpoch;
        return absolute < DateTimeOffset.UnixEpoch ? DateTimeOffset.UnixEpoch : absolute;
    }

    public bool IsAbsoluteAfter(DateTimeOffset capturedAt) =>
        AbsoluteStart is { } absolute && absolute > capturedAt;
}

/// <param name="VisibleSequence">The number of the last write before the snapshot: it reads the rows stored up to it.</param>
internal sealed record SnapshotHandle(
    string Id,
    string ProjectId,
    DateTimeOffset CapturedAt,
    IReadOnlyList<SignalWatermarkRow> Signals,
    ulong VisibleSequence);

internal sealed record SourcesStatusQuery(WindowSpec Window);

internal sealed record ErrorsRecentQuery(WindowSpec Window);

internal sealed record TracesSlowestQuery(WindowSpec Window, string? Operation, int Limit);

/// <summary>
///     A search of the log records that reads one page: the hits from <paramref name="Offset" /> (the cursor's position
///     among all hits) on, at most <paramref name="Capacity" /> of them, and the number of all hits. A hit holds
///     <paramref name="Query" />, when there is one, in its body or in its exception.
/// </summary>
/// <param name="MinSeverityNumber">The lowest OTLP severity number of a hit, or null for every record. A record without a number has that of its text.</param>
/// <param name="WithStackTraces">Whether the hits bring the stack traces of their exceptions.</param>
/// <param name="WithAttributes">Whether the hits bring their structured log attributes.</param>
/// <param name="WithService">Whether the hits bring their <c>service_name</c>.</param>
internal sealed record LogsSearchQuery(WindowSpec Window, string? Query, byte? MinSeverityNumber, bool WithStackTraces,
    bool WithAttributes, int Offset, int Capacity, bool WithService = true);

internal sealed record ChangesRecentQuery(WindowSpec Window);

internal sealed record TracesGetQuery(WindowSpec Window, string TraceId);

internal sealed record SessionsSearchQuery(WindowSpec Window, string? AgentName);

internal sealed record SessionsGetQuery(WindowSpec Window, string SessionId);

/// <summary>The attribute keys and metric names the services sent in the window.</summary>
internal sealed record NamesSentQuery(WindowSpec Window);

/// <summary>Observed OTLP instrumentation scopes, telemetry SDKs, and signal activity for one service.</summary>
internal sealed record InstrumentationStatusQuery(WindowSpec Window, string? Signal, string? ScopePrefix);

/// <summary>C# 15 union describing the analytical query of one read tool executed on DuckDB.</summary>
internal readonly union AnalyticalQuery(
    SourcesStatusQuery,
    ErrorsRecentQuery,
    TracesSlowestQuery,
    LogsSearchQuery,
    ChangesRecentQuery,
    TracesGetQuery,
    SessionsSearchQuery,
    SessionsGetQuery,
    NamesSentQuery,
    InstrumentationStatusQuery);

internal sealed record SignalActivity(
    string ServiceName,
    string Signal,
    ulong LastSeenUnixNano);

/// <summary>A log record that carries an exception.</summary>
/// <param name="AttributesJson">
///     The attributes an error is told by, in their stored form; all of them where SQL left the filters to the engine.
/// </param>
/// <param name="Logger">The scope of the record: its logger, in the SDKs of most languages.</param>
/// <param name="SeverityNumber">The number that was sent, or the one its severity text stands for; 0 where neither says anything.</param>
internal sealed record ErrorLogCandidate(
    string? TraceId,
    string? SpanId,
    ulong? TimeUnixNano,
    ulong? ObservedTimeUnixNano,
    ulong? ReceivedTimeUnixNano,
    string? EventName,
    string? AttributesJson,
    string? SpanName,
    string? ServiceName,
    string? Logger,
    byte SeverityNumber,
    bool VerifiedInSql = true,
    string? SessionId = null,
    string? ResourceJson = null);

internal sealed record ErrorSpanCandidate(
    string TraceId,
    string SpanId,
    string Name,
    ulong StartTimeUnixNano,
    ulong EndTimeUnixNano,
    byte StatusCode,
    string? AttributesJson,
    string? EventsJson,
    string? ServiceName,
    bool VerifiedInSql = true,
    string? SessionId = null,
    string? ResourceJson = null);

internal sealed record SlowTraceCandidate(
    string TraceId,
    string Operation,
    ulong ElapsedNs,
    ulong StartTimeUnixNano,
    string Status,
    bool RootMissing,
    long RootCount = 0);

/// <param name="ExceptionJson">The attributes an error is told by, in their stored form; null when the record carries no exception.</param>
/// <param name="AttributesJson">The full stored attributes JSON when requested by <see cref="LogsSearchQuery.WithAttributes" />; null otherwise.</param>
internal sealed record LogSearchCandidate(
    string LogId,
    string? TraceId,
    string? SpanId,
    ulong? TimeUnixNano,
    ulong? ObservedTimeUnixNano,
    ulong? ReceivedTimeUnixNano,
    byte SeverityNumber,
    string? SeverityText,
    string? Body,
    string? ServiceName,
    string? ExceptionJson,
    string? ExceptionStackTraceJson,
    string? AttributesJson = null);

/// <param name="ErrorRecords">
///     Per service and signal, how many records of the window tell of an error. A pair without a record in the window is absent: a signal is
///     active by the time its records arrived, and what arrived late says nothing about the window.
/// </param>
internal sealed record SourcesStatusQueryResult(
    SnapshotHandle Snapshot,
    string[] Services,
    long EvidenceCount,
    IReadOnlyDictionary<(string Service, string Signal), long> ErrorRecords,
    IReadOnlyList<SignalActivity>? FilteredSignals = null);

/// <param name="EvidenceCount">The spans and log records of the window that match the filters.</param>
/// <param name="ErrorLogsWithoutException">Those log records at ERROR or above that carry no exception.</param>
internal sealed record ErrorsRecentQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyList<ErrorLogCandidate> Logs,
    IReadOnlyList<ErrorSpanCandidate> Spans,
    long EvidenceCount,
    long ErrorLogsWithoutException);

internal sealed record TracesSlowestQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyList<SlowTraceCandidate> Traces,
    int MatchedCount,
    long EvidenceCount);

/// <summary>The hits <see cref="LogsSearchQuery" /> asked for: <paramref name="Logs" /> start at hit <paramref name="Offset" /> of <paramref name="Matched" />.</summary>
internal sealed record LogsSearchQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyList<LogSearchCandidate> Logs,
    int Offset,
    int Matched,
    long EvidenceCount);

internal sealed record ChangesRecentQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyList<ResourceObservationRow> Resources,
    long TotalResources);

internal sealed record SessionLogCandidate(
    string LogId,
    string SessionId,
    ulong EffectiveTimeUnixNano,
    string? ServiceName,
    string? EventName,
    string? Body,
    string? TraceId,
    string? SpanId,
    string? AttributesJson,
    string? ResourceJson);

internal sealed record SessionSpanCandidate(
    string SpanId,
    string TraceId,
    string SessionId,
    ulong StartTimeUnixNano,
    ulong EndTimeUnixNano,
    ulong DurationNs,
    byte StatusCode,
    string? StatusMessage,
    string Name,
    string? ServiceName,
    string? GenAiOperationName,
    string? GenAiRequestModel,
    string? GenAiResponseModel,
    long? GenAiInputTokens,
    long? GenAiOutputTokens,
    long? GenAiCacheReadInputTokens,
    long? GenAiCacheWriteInputTokens,
    string? AttributesJson,
    string? ResourceJson);

internal sealed record TracesGetQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyList<SpanStorageRow> Spans);

internal sealed record SessionsSearchQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyList<SessionLogCandidate> Logs,
    IReadOnlyList<SessionSpanCandidate> Spans,
    IReadOnlySet<string> ClaudeCodeSessionIds,
    IReadOnlySet<string> GenAiSessionIds,
    long EvidenceCount);

internal sealed record SessionsGetQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyList<SessionLogCandidate> SessionLogs,
    IReadOnlyList<SessionSpanCandidate> SessionSpans);

internal sealed class SentNames : Dictionary<(string Kind, string Name, string Signal), (long Records, ulong LastSeenUnixNano)>
{
    internal void Add(string kind, string name, string signal, long records, ulong lastSeenUnixNano)
    {
        var before = this.GetValueOrDefault((kind, name, signal));
        this[(kind, name, signal)] = (before.Records + records, Math.Max(before.LastSeenUnixNano, lastSeenUnixNano));
    }
}

internal sealed record NamesSentQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyDictionary<string, SentNames> NamesByService,
    long EvidenceCount);

internal sealed record ObservedSdkCandidate(
    string? TelemetrySdkName,
    string? TelemetrySdkVersion,
    string? TelemetrySdkLanguage,
    string? ServiceVersion);

/// <summary>Adds one sighting of an SDK tuple, keeping the latest time it was seen.</summary>
internal static class ObservedSdks
{
    internal static void Observe(this Dictionary<ObservedSdkCandidate, ulong> sdks, ObservedSdkCandidate sdk, ulong seen)
    {
        if (!sdks.TryGetValue(sdk, out var latest) || seen > latest)
            sdks[sdk] = seen;
    }
}

internal sealed record ObservedScopeCandidate(
    string Signal,
    string? ScopeName,
    string? ScopeVersion,
    string? ScopeSchemaUrl,
    long RecordCount,
    long? InstrumentCount,
    ulong LastSeenUnixNano,
    IReadOnlyList<string>? SampleNames);

internal sealed record InstrumentationStatusQueryResult(
    SnapshotHandle Snapshot,
    string Service,
    string? Signal,
    string? ScopePrefix,
    IReadOnlyList<ObservedScopeCandidate> Scopes,
    IReadOnlyList<ObservedSdkCandidate> ResourceSdks,
    bool ResourceSdksTruncated,
    long EvidenceCount,
    IReadOnlyList<SignalActivity>? FilteredSignals = null,
    BuildReportCandidate? BuildReport = null);

/// <summary>
///     What the service's latest resource before the snapshot says about its build: <c>telemetry.distro.*</c> and the
///     build report <c>Nami.Instrumentation</c> puts on it (<c>nami.build.*</c>).
///     <see cref="Count" /> is null when the resource carries no report, and <see cref="ProjectCount" /> when the report
///     does not say which projects it covers.
/// </summary>
internal sealed record BuildReportCandidate(
    ulong ObservedUnixNano,
    string? DistroName,
    string? DistroVersion,
    long? Count,
    IReadOnlyList<string> Entries,
    long? ProjectCount,
    IReadOnlyList<string> Projects);

internal sealed record UnknownServiceResult(string Service, IReadOnlyList<string> KnownServices);

internal sealed record InvalidSinceResult(string Message);

/// <summary>C# 15 union for analytical query outcomes: what one tool's statements read, or a refusal.</summary>
internal readonly union AnalyticalResult(
    SourcesStatusQueryResult,
    ErrorsRecentQueryResult,
    TracesSlowestQueryResult,
    LogsSearchQueryResult,
    ChangesRecentQueryResult,
    TracesGetQueryResult,
    SessionsSearchQueryResult,
    SessionsGetQueryResult,
    NamesSentQueryResult,
    InstrumentationStatusQueryResult,
    UnknownServiceResult,
    InvalidSinceResult);
