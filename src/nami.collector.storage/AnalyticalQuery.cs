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

    internal const string InvalidChangeMessage =
        "changed_at has to lie after since and not ahead of now: what ran between the two is compared with what ran after it. Pass an earlier since.";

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

/// <param name="ChangedAt">The moment of a change to compare what ran before and after it, told as the start of a window is; null without one.</param>
internal sealed record ErrorsRecentQuery(WindowSpec Window, WindowSpec? ChangedAt = null);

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

/// <summary>The interfaces of the observed programs, over everything nami keeps.</summary>
/// <param name="Names">The texts the question asks for, or null for every interface.</param>
/// <param name="SplitBy">Attribute keys whose values tell interfaces further apart; none holds a quote or a backslash.</param>
/// <param name="ChangedAt">As in <see cref="ErrorsRecentQuery" />.</param>
internal sealed record InterfacesStatusQuery(WindowSpec Window, IReadOnlyList<string>? Names, IReadOnlyList<string> SplitBy,
    WindowSpec? ChangedAt = null);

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
    InstrumentationStatusQuery,
    InterfacesStatusQuery);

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
/// <param name="SpanStartUnixNano">Start of the span the record was written in; null outside of one and while it has not arrived.</param>
/// <param name="SpanStatusCode">The status of that span.</param>
/// <param name="Call">Which call that span is (<see cref="CallNames" />).</param>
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
    ulong? SpanStartUnixNano,
    ulong? SpanEndUnixNano,
    byte? SpanStatusCode,
    string? Call,
    bool VerifiedInSql = true,
    string? SessionId = null,
    string? ResourceJson = null);

/// <param name="Call">Which call the span is (<see cref="CallNames" />).</param>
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
    string? Call,
    bool VerifiedInSql = true,
    string? SessionId = null,
    string? ResourceJson = null);

/// <param name="Repeated">The call the trace made over and over; null when there is none.</param>
internal sealed record SlowTraceCandidate(
    string TraceId,
    string Operation,
    ulong ElapsedNs,
    ulong StartTimeUnixNano,
    string Status,
    bool RootMissing,
    long RootCount = 0,
    RepeatedCallCandidate? Repeated = null);

/// <summary>Calls of one trace that differ in no more than the values in what they asked for (<see cref="RepeatedCallsSql" />).</summary>
/// <param name="CoveredNs">How long at least one of them was running.</param>
/// <param name="Failed">How many of them have the status error.</param>
internal sealed record RepeatedCallCandidate(string Service, string Operation, string? Server, string? Target, long Count, ulong CoveredNs, long Failed);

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
/// <param name="PersonalNumbers">Where numbers of people stood; null when the question has filters.</param>
internal sealed record SourcesStatusQueryResult(
    SnapshotHandle Snapshot,
    string[] Services,
    long EvidenceCount,
    IReadOnlyDictionary<(string Service, string Signal), long> ErrorRecords,
    IReadOnlyList<SignalActivity>? FilteredSignals = null,
    IReadOnlyList<PersonalNumbersAt>? PersonalNumbers = null);

/// <summary>How many records of a service and signal had numbers of people of one kind in one place.</summary>
internal sealed record PersonalNumbersAt(string Service, string Signal, string Place, string Kind, long Records);

/// <param name="EvidenceCount">The spans and log records of the window that match the filters.</param>
/// <param name="ErrorLogsWithoutException">Those log records at ERROR or above that carry no exception.</param>
/// <param name="Change">What ran before and after <see cref="ErrorsRecentQuery.ChangedAt" />; null without it.</param>
internal sealed record ErrorsRecentQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyList<ErrorLogCandidate> Logs,
    IReadOnlyList<ErrorSpanCandidate> Spans,
    long EvidenceCount,
    long ErrorLogsWithoutException,
    ChangeInWindow? Change = null);

/// <summary>A change within a window, and the spans of each call (<see cref="CallNames" />) that has an error, counted on both sides of it.</summary>
internal sealed record ChangeInWindow(ulong ChangedAtUnixNano, IReadOnlyDictionary<(string Service, string Name, string? Call), SpansAroundChange> Spans);

/// <summary>A call an error was recorded in, as the statement reads it.</summary>
/// <param name="Longest">How long the longest of those that began before the change took, in nanoseconds.</param>
internal sealed record CallWithErrors(string Service, string Name, string? Call, ulong Longest);

/// <summary>Spans of one call in one program that ran during a window, by whether they started before a change.</summary>
/// <param name="NotFailedBefore">Those without the status error that started before it.</param>
/// <param name="LastNotFailedBefore">Start of the latest of them.</param>
/// <param name="After">Those that started at the change or later.</param>
/// <param name="TooRecent">Of those that did not fail since, the ones that began more recently than the longest failure before took.</param>
internal readonly record struct SpansAroundChange(long NotFailedBefore, ulong? LastNotFailedBefore, long After, long NotFailedAfter, long TooRecent)
{
    public static SpansAroundChange operator +(SpansAroundChange one, SpansAroundChange other) => new(one.NotFailedBefore + other.NotFailedBefore,
        one.LastNotFailedBefore is null || other.LastNotFailedBefore > one.LastNotFailedBefore ? other.LastNotFailedBefore : one.LastNotFailedBefore,
        one.After + other.After, one.NotFailedAfter + other.NotFailedAfter, one.TooRecent + other.TooRecent);
}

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

/// <summary>
///     What one program recorded of one interface, counted. A time is the start of an operation unless its name says otherwise, and
///     what counts as recent begins at <paramref name="RecentFrom" />: the start of the window, or further back where the present failure
///     began or where only the last operation is left.
/// </summary>
/// <param name="Protocol">The place in <see cref="InterfaceNames.Protocols" />, from 1; 0 for none of them.</param>
/// <param name="Names">What names the interface: the values of the protocol's names, or the span's name and <see cref="InterfaceNames.OtherEnd" />.</param>
/// <param name="Split">The values of <see cref="InterfacesStatusQuery.SplitBy" />, each in its stored form.</param>
/// <param name="WindowSuccesses">How many operations of the window did not fail.</param>
/// <param name="RecentDurations">Of the recent ones that did not fail: the quartiles and the longest, in nanoseconds; null without any.</param>
/// <param name="LongestPauses">The longest times between the starts of two operations, at most three, the longest first.</param>
/// <param name="WeekBefore">How many operations started in the stretch from the latest one to the question, seven days earlier.</param>
/// <param name="WeekBeforeHours">In how many hours of the clock those started.</param>
/// <param name="VariesBy">Of own work, the attribute keys with several values that each come again.</param>
/// <param name="Change">The operations on both sides of <see cref="InterfacesStatusQuery.ChangedAt" />; null without it.</param>
internal sealed record InterfaceCandidate(
    string Service,
    byte Kind,
    int Protocol,
    IReadOnlyList<string?> Names,
    IReadOnlyList<string?> Split,
    string Operation,
    ulong RecentFrom,
    ulong First,
    ulong Latest,
    ulong LatestEnd,
    long Recent,
    long RecentFailed,
    long Operations,
    long Failed,
    long WindowSuccesses,
    ulong? LastSuccess,
    ulong? LastFailure,
    ulong? FailingSince,
    long FailuresInARow,
    IReadOnlyList<ulong>? RecentDurations,
    IReadOnlyList<ulong>? DurationsBefore,
    IReadOnlyList<ulong> LongestPauses,
    long WeekBefore,
    long WeekBeforeHours,
    InterfaceFailure? LatestFailure,
    IReadOnlyList<InterfaceOtherEnd> OtherEnds,
    string LatestTraceId,
    IReadOnlyList<string> VariesBy,
    InterfaceAroundChange? Change = null);

/// <summary>The operations of an interface on both sides of a change, by their start.</summary>
/// <param name="Before">Those from the start of the window to the change.</param>
/// <param name="FailuresInARow">How many had failed right before the change with no success in between, also before the window.</param>
/// <param name="FailingSince">Start of the first of these.</param>
/// <param name="TooRecent">As in <see cref="SpansAroundChange" />.</param>
internal sealed record InterfaceAroundChange(long Before, long FailedBefore, long FailuresInARow, ulong? FailingSince, long After, long FailedAfter, long TooRecent);

/// <summary>The latest failed operation of an interface: what its span says of the error, and what the log records in it say.</summary>
/// <param name="SpanFailed">Whether the span has status error; otherwise only a log record tells of the failure.</param>
/// <param name="AttributesJson">The error type and status codes of the span.</param>
/// <param name="ExceptionJson">The class and message of the last exception event of the span.</param>
/// <param name="LogJson">The class and message of the exception in the latest log record at ERROR or above; null without such a record.</param>
/// <param name="LogBody">The text of that record.</param>
internal sealed record InterfaceFailure(
    string TraceId,
    bool SpanFailed,
    string? StatusMessage,
    string AttributesJson,
    string ExceptionJson,
    string? LogJson,
    string? LogBody);

/// <summary>What one program at the other end recorded of the recent operations of an interface.</summary>
internal sealed record InterfaceOtherEnd(string Service, long Operations, long Failed, long FailedHere, ulong? MedianNano);

/// <param name="KeptSinceUnixNano">Start of the oldest span nami keeps of the service, or of all; null when it keeps none.</param>
/// <param name="KeysOfNames">
///     For each text of <see cref="InterfacesStatusQuery.Names" /> that any span holds, the keys whose values hold it, the most
///     frequent first; <see cref="InterfacesSql.SpanName" /> stands for the name of the span.
/// </param>
internal sealed record InterfacesStatusQueryResult(
    SnapshotHandle Snapshot,
    IReadOnlyList<InterfaceCandidate> Interfaces,
    InterfacesStatusQuery Query,
    ulong? KeptSinceUnixNano,
    IReadOnlyDictionary<string, IReadOnlyList<string>> KeysOfNames,
    ulong? ChangedAtUnixNano = null);

internal sealed record UnknownServiceResult(string Service, IReadOnlyList<string> KnownServices);

/// <param name="Field">The argument that names a moment no answer can begin with: since or changed_at.</param>
internal sealed record InvalidSinceResult(string Message, string Field = "since");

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
    InterfacesStatusQueryResult,
    UnknownServiceResult,
    InvalidSinceResult);
