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
    IReadOnlyList<AttributeFilter>? Attributes = null)
{
    public DateTimeOffset ResolveStart(DateTimeOffset capturedAt)
    {
        if (RelativeOffset is { } offset)
        {
            var relative = capturedAt - offset;
            return relative < DateTimeOffset.UnixEpoch ? DateTimeOffset.UnixEpoch : relative;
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
///     A text search that reads one page: the hits from <paramref name="Offset" /> (the cursor's position among all hits)
///     on, at most <paramref name="Capacity" /> of them, and the number of all hits.
/// </summary>
internal sealed record LogsSearchQuery(WindowSpec Window, string Query, int Offset, int Capacity);

internal sealed record ChangesRecentQuery(WindowSpec Window);

internal sealed record TracesGetQuery(WindowSpec Window, string TraceId);

/// <summary>C# 15 union describing one of the six analytical read-tool queries executed on DuckDB.</summary>
internal readonly union AnalyticalQuery(
    SourcesStatusQuery,
    ErrorsRecentQuery,
    TracesSlowestQuery,
    LogsSearchQuery,
    ChangesRecentQuery,
    TracesGetQuery);

internal sealed record SignalActivity(
    string ServiceName,
    string Signal,
    ulong LastSeenUnixNano);

internal sealed record ErrorLogCandidate(
    string? TraceId,
    string? SpanId,
    ulong? TimeUnixNano,
    ulong? ObservedTimeUnixNano,
    ulong? ReceivedTimeUnixNano,
    string? EventName,
    string? AttributesJson,
    string? SpanName,
    bool VerifiedInSql = true,
    string? SessionId = null,
    string? ResourceJson = null);

internal sealed record ErrorSpanCandidate(
    string TraceId,
    string SpanId,
    string Name,
    ulong StartTimeUnixNano,
    byte StatusCode,
    string? AttributesJson,
    string? EventsJson,
    bool VerifiedInSql = true,
    string? SessionId = null,
    string? ResourceJson = null);

internal sealed record SlowTraceCandidate(
    string TraceId,
    string Operation,
    ulong ElapsedNs,
    ulong StartTimeUnixNano,
    string Status);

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
    string? ServiceName);

internal sealed record SourcesStatusQueryResult(
    SnapshotHandle Snapshot,
    string[] Services,
    long EvidenceCount,
    IReadOnlyList<SignalActivity>? FilteredSignals = null);

internal sealed record ErrorsRecentQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyList<ErrorLogCandidate> Logs,
    IReadOnlyList<ErrorSpanCandidate> Spans,
    long EvidenceCount);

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

internal sealed record TracesGetQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyList<SpanStorageRow> Spans);

internal sealed record FrozenSnapshotResult(TelemetrySnapshot Snapshot);

internal sealed record UnknownServiceResult(string Service, IReadOnlyList<string> KnownServices);

internal sealed record InvalidSinceResult(string Message);

/// <summary>C# 15 union for analytical query outcomes (SQL pushdown, frozen CoW fallback, or refusal).</summary>
internal readonly union AnalyticalResult(
    SourcesStatusQueryResult,
    ErrorsRecentQueryResult,
    TracesSlowestQueryResult,
    LogsSearchQueryResult,
    ChangesRecentQueryResult,
    TracesGetQueryResult,
    FrozenSnapshotResult,
    UnknownServiceResult,
    InvalidSinceResult);
