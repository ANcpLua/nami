using System.Collections;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Xml;
using Nami.Api.Contracts;
using Nami.Api.Contracts.OTel.Enums;
using Nami.Api.Contracts.OTel.Traces;
using Nami.Api.Contracts.Common;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;
using Nami.SemanticConventions;
using Resource = Nami.Api.Contracts.OTel.Resource.Resource;

namespace Nami.Tools;

internal static class SourcesStatusTool
{
    public static ToolRows RunFromQuery(SourcesStatusQueryResult query, ToolWindow window)
    {
        if (query.FilteredSignals is not { } filtered)
            return BuildRows(query.Services, query.Snapshot.Signals, query.ErrorRecords, window, query.EvidenceCount, query.PersonalNumbers);

        var signalMax = new Dictionary<(string Service, string Signal), ulong>(filtered.Count);
        for (var i = 0; i < filtered.Count; i++)
        {
            var item = filtered[i];
            RecordMaxLastSeen(signalMax, item.ServiceName, item.Signal, item.LastSeenUnixNano);
        }

        return BuildRowsFromLastSeen(query.Services,
            (svc, signal) => signalMax.TryGetValue((svc, signal), out var lastSeen) ? lastSeen : 0UL,
            query.ErrorRecords, window, query.EvidenceCount);
    }

    internal static void RecordMaxLastSeen(Dictionary<(string Service, string Signal), ulong> signalMax,
        string service, string signal, ulong lastSeen)
    {
        var key = (service, signal);
        if (!signalMax.TryGetValue(key, out var current) || lastSeen > current)
            signalMax[key] = lastSeen;
    }

    internal static ToolRows BuildRows(string[] services, IReadOnlyList<SignalWatermarkRow> allSignals,
        IReadOnlyDictionary<(string Service, string Signal), long> errorRecords, ToolWindow window, long evidenceCount,
        IReadOnlyList<PersonalNumbersAt>? personalNumbers) =>
        BuildRowsFromLastSeen(services,
            (service, signal) => allSignals.Where(s => s.ServiceName == service && s.Signal == signal)
                .Select(static s => s.LastSeenUnixNano).DefaultIfEmpty(0UL).Max(),
            errorRecords, window, evidenceCount, personalNumbers);

    /// <summary>The places an answer names of one service: more of them say no more than that the program does it everywhere.</summary>
    private const int MaxPersonalPlaces = 20;

    internal static ToolRows BuildRowsFromLastSeen(string[] services, Func<string, string, ulong> lastSeenFor,
        IReadOnlyDictionary<(string Service, string Signal), long> errorRecords, ToolWindow window, long evidenceCount,
        IReadOnlyList<PersonalNumbersAt>? personalNumbers = null)
    {
        return new ToolRows("services", new RowsOnDemand(services.Length, index => ToolValues.Json(StatusOf(services[index]))),
            evidenceCount, ["traces", "metrics", "logs"], ContractFields.For<ProjectedSourceStatus>());

        SourceStatus StatusOf(string service)
        {
            var signals = new List<SignalStatus>(3);
            foreach (var signal in new[] { "traces", "metrics", "logs" })
                signals.Add(BuildSignalStatus(signal, lastSeenFor(service, signal), window,
                    errorRecords.TryGetValue((service, signal), out var errors) ? errors : null));

            PersonalNumbersFound[] places = [.. (personalNumbers ?? []).Where(at => at.Service == service).OrderByDescending(static at => at.Records)
                .ThenBy(static at => at.Signal, StringComparer.Ordinal).ThenBy(static at => at.Place, StringComparer.Ordinal).ThenBy(static at => at.Kind, StringComparer.Ordinal)
                .Take(MaxPersonalPlaces).Select(static at => new PersonalNumbersFound { Kind = at.Kind, Signal = at.Signal, Place = at.Place, Records = at.Records })];
            return new SourceStatus { Service = service, Signals = signals, PersonalNumbers = places.Length == 0 ? null : places };
        }
    }

    internal static SignalStatus BuildSignalStatus(string signal, ulong lastSeen, ToolWindow window, long? errorRecords = null)
    {
        var startNano = NamiTimeConversions.ToUnixNanoUnsigned(window.Start);
        var endNano = NamiTimeConversions.ToUnixNanoUnsigned(window.End);
        var active = lastSeen != 0 && lastSeen >= startNano && lastSeen <= endNano;
        if (active)
            return new ActiveSignalStatus { Signal = signal, LastSeen = ToolDispatcher.Timestamp(lastSeen), ErrorRecords = errorRecords };

        var last = lastSeen == 0 || lastSeen > endNano ? window.Start : NamiTimeConversions.NanosToDateTimeOffset(lastSeen);
        return new SilentSignalStatus
        {
            Signal = signal,
            LastSeen = lastSeen == 0 || lastSeen > endNano ? null : ToolDispatcher.Timestamp(lastSeen),
            SilentFor = WholeSeconds(window.End > last ? window.End - last : TimeSpan.Zero)
        };
    }

    /// <summary>
    ///     The contract's IsoDuration has no fraction, so the silence is reported in the whole seconds that have
    ///     passed: 2.5 s is PT2S, less than a second is PT0S.
    /// </summary>
    private static string WholeSeconds(TimeSpan silence)
    {
        return XmlConvert.ToString(new TimeSpan(silence.Ticks - silence.Ticks % TimeSpan.TicksPerSecond));
    }
}

internal static class ErrorsRecentTool
{
    public static ToolRows RunFromQuery(ErrorsRecentQueryResult query, ToolWindow window)
    {
        var errors = new RecordedErrors(window);
        foreach (var log in query.Logs)
        {
            if (log.VerifiedInSql || window.MatchesAttributes(log.AttributesJson, log.ResourceJson, log.SessionId))
                errors.AddLog(log.ServiceName, log.TraceId, log.SpanId, log.SpanName, log.Logger, log.SeverityNumber,
                    ToolValues.EffectiveLogTime(log.TimeUnixNano, log.ObservedTimeUnixNano, log.ReceivedTimeUnixNano),
                    log.EventName, log.AttributesJson, log.SpanStartUnixNano, log.SpanStatusCode, log.Call);
        }

        foreach (var span in query.Spans)
        {
            if (span.VerifiedInSql || window.MatchesAttributes(span.AttributesJson, span.ResourceJson, span.SessionId))
                errors.AddSpan(span.ServiceName, span.TraceId, span.SpanId, span.Name, span.StartTimeUnixNano,
                    span.EndTimeUnixNano, span.StatusCode, span.EventsJson, span.AttributesJson, span.Call);
        }

        return errors.Rows(query.EvidenceCount, query.ErrorLogsWithoutException, query.Change);
    }
}

internal static class TracesSlowestTool
{
    public static ToolRows RunFromQuery(TracesSlowestQueryResult query, out int? matched)
    {
        matched = query.MatchedCount;
        var traces = query.Traces.Select(static t => ToolValues.Json(new SlowTrace
        {
            TraceId = t.TraceId,
            Operation = t.Operation,
            DurationMs = t.ElapsedNs / 1_000_000d,
            StartedAt = ToolDispatcher.Timestamp(t.StartTimeUnixNano),
            Status = t.Status,
            RootMissing = t.RootMissing ? true : null,
            RootCount = t.RootCount > 1 ? t.RootCount : null,
            RepeatedCall = t.Repeated is { } call
                ? new RepeatedCall
                {
                    Service = call.Service, Operation = call.Operation, Server = call.Server, Target = call.Target, Count = call.Count,
                    Failed = call.Failed == 0 ? null : call.Failed, CoveredMs = call.CoveredNs / 1_000_000d
                }
                : null
        })).ToArray();
        return new ToolRows("traces", traces, query.EvidenceCount, ["traces"],
            ContractFields.For<ProjectedSlowTrace>());
    }
}

internal static class LogsSearchTool
{
    public static ToolRows RunFromQuery(LogsSearchQueryResult result) =>
        new("records", new RowsOnDemand(result.Matched, index => Hit(result.Logs[index - result.Offset])),
            result.EvidenceCount, ["logs"], ContractFields.For<ProjectedLogHit>());

    /// <summary>A stack trace is long, so a hit has one only when the call asks for the member by name.</summary>
    internal static bool WantsStackTraces(string[] fields) => fields.Contains("exception_stacktrace", StringComparer.Ordinal);

    /// <summary>Log attributes can be large, so a hit carries them only when the call asks for the member by name.</summary>
    internal static bool WantsAttributes(string[] fields) => fields.Contains("attributes", StringComparer.Ordinal);

    /// <summary>Default projections emit service; explicit projections skip reading it from storage when excluded.</summary>
    internal static bool WantsService(string[] fields) =>
        fields.Length == 0 || fields.Contains("service", StringComparer.Ordinal);

    // Guaranteed UTF-8 minimum bytes for each always-emitted LogHit member (including quotes and colon):
    // "timestamp":"1970-01-01T00:00:00Z" (34), "severity":"x" (14, non-empty via NullIfEmpty fallback),
    // "body":"" (9), "service":"" (12).
    private const int MinTimestampFieldBytes = 34;
    private const int MinSeverityFieldBytes = 14;
    private const int MinBodyFieldBytes = 9;
    private const int MinServiceFieldBytes = 12;

    /// <summary>
    ///     Strict lower bound on UTF-8 bytes per hit in the <c>records</c> JSON array (object + array comma), derived
    ///     solely from members that <see cref="BuildLogHit" /> always emits non-null. Default <paramref name="fields" />
    ///     emits all four required members (75 bytes/row); explicit projections sum deduplicated always-emitted fields
    ///     and fall back to 3 bytes/row (<c>{},</c>) when only optional fields are requested.
    /// </summary>
    internal static int MinBytesPerRow(string[] fields)
    {
        if (fields.Length == 0)
            return 2 + MinTimestampFieldBytes + MinSeverityFieldBytes + MinBodyFieldBytes + MinServiceFieldBytes + 4;

        var count = 0;
        var fieldBytes = 0;
        if (fields.Contains("timestamp", StringComparer.Ordinal))
        {
            count++;
            fieldBytes += MinTimestampFieldBytes;
        }

        if (fields.Contains("severity", StringComparer.Ordinal))
        {
            count++;
            fieldBytes += MinSeverityFieldBytes;
        }

        if (fields.Contains("body", StringComparer.Ordinal))
        {
            count++;
            fieldBytes += MinBodyFieldBytes;
        }

        if (fields.Contains("service", StringComparer.Ordinal))
        {
            count++;
            fieldBytes += MinServiceFieldBytes;
        }

        // "{}" (2) + fields + (count - 1) field commas + 1 array comma = 2 + fieldBytes + count (or 3 when count == 0).
        return count == 0 ? 3 : 2 + fieldBytes + count;
    }

    /// <summary>
    ///     Maximum log hits to materialize for one page of <paramref name="maxBytes" />. Since the envelope exceeds 1 byte,
    ///     at most <c>maxBytes / MinBytesPerRow(fields)</c> hits fit on a page, plus 1 overflow probe row (+2 margin).
    /// </summary>
    internal static int PageCapacity(string[] fields, int maxBytes) => maxBytes / MinBytesPerRow(fields) + 2;

    internal static byte? MinSeverityNumber(JsonElement input) =>
        ToolDispatcher.Text(input, "min_severity") is { } name ? ToolValues.SeverityNumber(name) : null;

    /// <param name="exceptionJson">The attributes the exception of the record is told by; null when it carries none.</param>
    /// <param name="attributesJson">The stored log attributes JSON when requested by <see cref="WantsAttributes" />; null otherwise.</param>
    internal static JsonObject BuildLogHit(ulong timestamp, string? severityText, byte severityNumber, string body,
        string? exceptionJson, string? exceptionStackTrace, string? serviceName, string? traceId, string? spanId,
        string? attributesJson = null) =>
        ToolValues.Json(new LogHit
        {
            Timestamp = ToolDispatcher.Timestamp(timestamp),
            Severity = NullIfEmpty(severityText) ?? ToolValues.Severity(severityNumber),
            Body = body,
            ExceptionType = exceptionJson is null ? null : RecordedErrors.NameOfException(exceptionJson),
            ExceptionMessage = RecordedErrors.Attribute(exceptionJson, "exception.message"),
            ExceptionStacktrace = NullIfEmpty(exceptionStackTrace),
            Attributes = ToolValues.AttributeMap(attributesJson),
            Service = serviceName ?? "unknown",
            TraceId = traceId,
            SpanId = spanId
        });

    private static JsonObject Hit(LogSearchCandidate l) =>
        BuildLogHit(
            ToolValues.EffectiveLogTime(l.TimeUnixNano, l.ObservedTimeUnixNano, l.ReceivedTimeUnixNano),
            l.SeverityText,
            l.SeverityNumber,
            ToolValues.Body(l.Body),
            l.ExceptionJson,
            ToolValues.StoredText(l.ExceptionStackTraceJson),
            l.ServiceName,
            l.TraceId,
            l.SpanId,
            l.AttributesJson);

    private static string? NullIfEmpty(string? text) => text is "" ? null : text;
}

internal static class ChangesRecentTool
{
    private const ulong CoexistWindowNs = 15UL * 60 * 1_000_000_000;

    public static ToolRows RunFromQuery(ChangesRecentQueryResult query, ToolWindow window) =>
        ComputeChanges(query.Resources, query.TotalResources, window);

    // Storage writes a resource row only when the service's resource changes, so a row's values hold until the
    // service's next row: that row's time is when they were last seen. Values seen at most CoexistWindowNs apart
    // belong to instances that run side by side, as in a rolling upgrade, and alternate without a change. A value
    // unseen for longer than CoexistWindowNs is gone; when it is the value the changes last reported, the value
    // seen last took over when its latest stretch began, and that is reported as a change too.
    internal static ToolRows ComputeChanges(IReadOnlyList<ResourceObservationRow> resources, long totalResources,
        ToolWindow window)
    {
        var byServiceThenKey = new List<Change>();
        var windowEnd = NamiTimeConversions.ToUnixNanoUnsigned(window.End);
        foreach (var service in resources.Where(r =>
                         window.Matches(r.ServiceName) && window.MatchesResource(r.AttributesJson))
                     .GroupBy(static r => r.ServiceName).OrderBy(static g => g.Key, StringComparer.Ordinal))
        {
            var changes = new List<Change>();
            var states = new Dictionary<string, KeyState>(StringComparer.Ordinal);
            foreach (var resource in service.OrderBy(static r => r.ObservedUnixNano)
                         .ThenBy(static r => r.SequenceNumber))
            {
                var t = resource.ObservedUnixNano;
                if (t >= windowEnd) continue;
                foreach (var state in states.Values)
                    state.Advance(t, window, changes);

                var attributes = StoredAttributeJson.Attributes(resource.AttributesJson)
                    .ToDictionary(static a => a.Key, static a => a.Value, StringComparer.Ordinal);
                var present = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (name, kind) in Keys(attributes.Keys))
                {
                    // Keys are stored as sent, so a sender's deprecated key (deployment.environment) is read where
                    // its successor is asked for. source_key names the key the value was stored under.
                    var key = ToolValues.StoredKey(attributes, name);
                    var value = key is null ? null : ToolValues.Text(attributes[key]);
                    if (key is null || value is null) continue;

                    if (!states.TryGetValue(name, out var state))
                    {
                        state = new KeyState(service.Key, kind);
                        states[name] = state;
                    }

                    present.Add(name);
                    state.Observe(value, key, t, window, changes);
                }

                foreach (var (name, state) in states)
                {
                    if (!present.Contains(name)) state.Current = null;
                }
            }

            // The last values hold until the end of the window, so a value gone by then is settled there.
            foreach (var state in states.Values)
                state.Advance(windowEnd, window, changes);
            byServiceThenKey.AddRange(changes.OrderBy(static c => c.SourceKey, StringComparer.Ordinal));
        }

        var rows = byServiceThenKey.OrderByDescending(static c => c.ObservedAt, StringComparer.Ordinal).ToArray();
        return new ToolRows("changes", RowsOnDemand.Of(rows), totalResources, ["traces", "metrics", "logs"],
            ContractFields.For<ProjectedChange>());
    }

    private sealed class KeyState(string service, string kind)
    {
        // Each value seen within the coexistence window: when it was last seen, when its latest stretch as the
        // current value began, and the key it was stored under then.
        private readonly Dictionary<string, Sighting> _active = new(StringComparer.Ordinal);

        // The value the reported changes end with: the `from` of the next change.
        private string? _settled;

        // The value of the service's latest row, or null when that row does not carry the key.
        public string? Current { get; set; }

        // Moves the state to `now`: the current value is still seen, values unseen for longer than the window are
        // gone, and when the settled value is gone, the value seen last took over when its latest stretch began.
        public void Advance(ulong now, ToolWindow window, List<Change> changes)
        {
            if (Current is not null) _active[Current] = _active[Current] with { LastSeen = now };

            List<string>? expired = null;
            foreach (var (value, sighting) in _active)
            {
                if (now > sighting.LastSeen && now - sighting.LastSeen > CoexistWindowNs) (expired ??= []).Add(value);
            }

            if (expired is null) return;

            foreach (var value in expired)
                _active.Remove(value);

            if (_settled is null || _active.ContainsKey(_settled) || _active.Count == 0) return;

            var (winner, taken) = _active.OrderByDescending(static a => a.Value.LastSeen)
                .ThenBy(static a => a.Key, StringComparer.Ordinal).First();
            Add(taken.Since, winner, taken.Key, window, changes);
        }

        public void Observe(string value, string key, ulong t, ToolWindow window, List<Change> changes)
        {
            if (!_active.TryGetValue(value, out var sighting))
            {
                if (value != _settled) Add(t, value, key, window, changes);
                sighting = new Sighting(t, t, key);
            }
            else if (value != Current)
            {
                sighting = new Sighting(t, t, key);
            }

            _active[value] = sighting with { LastSeen = t };
            Current = value;
        }

        private void Add(ulong t, string value, string key, ToolWindow window, List<Change> changes)
        {
            if (window.Contains(t))
            {
                changes.Add(new Change
                {
                    ObservedAt = ToolDispatcher.Timestamp(t),
                    Service = service,
                    Kind = kind,
                    To = value,
                    SourceKey = key,
                    From = _settled
                });
            }

            _settled = value;
        }

        private readonly record struct Sighting(ulong LastSeen, ulong Since, string Key);
    }

    private static IEnumerable<(string Key, string Kind)> Keys(IEnumerable<string> keys)
    {
        yield return ("vcs.ref.head.revision", "revision");
        yield return ("service.version", "version");
        yield return ("deployment.environment.name", "environment");
        foreach (var key in keys.Where(static k => k.StartsWith("cicd.", StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal))
            yield return (key, "pipeline");
    }
}

internal static class TracesGetTool
{
    public static ToolRows RunFromQuery(TracesGetQueryResult query, ToolWindow window, string traceId) =>
        BuildTrace(query.Spans, window, traceId);

    internal static ToolRows BuildTrace(IReadOnlyList<SpanStorageRow> spans, ToolWindow window, string traceId)
    {
        if (spans.Count == 0)
            throw new ToolNotFoundException("trace_id", traceId);
        if (!spans.Any(s =>
                window.Matches(s.ServiceName) &&
                window.MatchesAttributes(s.AttributesJson, s.ResourceJson, s.SessionId)))
            throw new ToolNotFoundException("trace_id", traceId, window);
        var root = ToolValues.FindRootSpan(spans);
        var start = spans.Min(static s => s.StartTimeUnixNano);
        var end = spans.Max(static s => s.EndTimeUnixNano);
        var result = ToolValues.Json(new ProjectedTrace
        {
            TraceId = traceId,
            RootSpan = new RootSpan { SpanId = root.SpanId, Name = root.Name, Service = root.ServiceName ?? "unknown" },
            SpanCount = spans.Count,
            DurationNs = ToolValues.Elapsed(start, end),
            StartTime = ToolDispatcher.Timestamp(start),
            EndTime = ToolDispatcher.Timestamp(end),
            Services = [.. spans.Select(static span => span.ServiceName ?? "unknown").Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)],
            HasError = spans.Any(static span => span.StatusCode == 2),
            RootMissing = ToolValues.RootMissing(spans, root) ? true : null,
            RootCount = ToolValues.RootCount(spans) is > 1 and var rootCount ? rootCount : null
        });
        var (tables, rows) = TraceTables.Of(spans);
        result[TraceTables.Spans] = rows;
        return new ToolRows("trace", [result], spans.Count, ["traces"],
            ContractFields.For<ProjectedTrace>(), Single: true, PagedLists: [TraceTables.Spans], Tables: tables);
    }
}

internal sealed class RowsOnDemand(int count, Func<int, JsonObject> make) : IReadOnlyList<JsonObject>
{
    private readonly Dictionary<int, JsonObject> _made = [];

    internal static RowsOnDemand Of<T>(T[] rows) => new(rows.Length, index => ToolValues.Json(rows[index]));

    public int Count => count;

    public JsonObject this[int index] => _made.TryGetValue(index, out var row) ? row : _made[index] = make(index);

    public IEnumerator<JsonObject> GetEnumerator() => Enumerable.Range(0, count).Select(index => this[index]).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal static class ToolValues
{
    /// <summary>
    ///     The time from a stored start to a stored end, and zero when the end precedes the start: the bounds are
    ///     unsigned, and a database written before a repeated span id replaced the whole row can hold such a span.
    /// </summary>
    internal static ulong Elapsed(ulong startUnixNano, ulong endUnixNano) =>
        endUnixNano > startUnixNano ? endUnixNano - startUnixNano : 0;

    internal static ulong EffectiveLogTime(ulong? timeUnixNano, ulong? observedTimeUnixNano,
        ulong? receivedTimeUnixNano) =>
        (timeUnixNano is > 0 ? timeUnixNano : observedTimeUnixNano is > 0 ? observedTimeUnixNano : null)
        ?? receivedTimeUnixNano ?? 0;

    internal static SpanStorageRow FindRootSpan(IReadOnlyList<SpanStorageRow> spans)
    {
        var ids = spans.Select(static s => s.SpanId).ToHashSet(StringComparer.Ordinal);
        return spans.FirstOrDefault(s => s.ParentSpanId is null || !ids.Contains(s.ParentSpanId)) ?? spans[0];
    }

    /// <summary>
    ///     A root span is exported when it ends: until then, or when it was lost, every stored span has a parent and the
    ///     span <see cref="FindRootSpan" /> chose has one that is not stored.
    /// </summary>
    internal static bool RootMissing(IReadOnlyList<SpanStorageRow> spans, SpanStorageRow root) =>
        root.ParentSpanId is { } parent && spans.All(span => span.ParentSpanId is not null && span.SpanId != parent);

    /// <summary>Count of parentless spans sharing a trace_id; more than one means multiple roots share one trace.</summary>
    internal static long RootCount(IReadOnlyList<SpanStorageRow> spans) =>
        spans.Count(static span => span.ParentSpanId is null);

    internal static JsonObject Json<T>(T value)
    {
        return JsonSerializer.SerializeToNode(value, ContractTypes.TypeInfo<T>())!.AsObject();
    }

    /// <summary>
    ///     The text of the attribute stored under <paramref name="key" />, or, when the record has none, under a
    ///     deprecated key whose successor is <paramref name="key" />. Derived at read time: telemetry is stored as it was
    ///     sent, and the registry's successor table says which deprecated keys mean the same as a key.
    /// </summary>
    internal static string? Attribute(string? json, string key)
    {
        if (Text(StoredAttributeJson.Attribute(json, key)) is { } value) return value;
        if (json is null) return null;
        return Conventions.OlderKeysOf(key).Where(name => json.Contains(name, StringComparison.Ordinal))
            .Select(name => Text(StoredAttributeJson.Attribute(json, name))).FirstOrDefault(static text => text is not null);
    }

    /// <summary>The key a record stores <paramref name="key" /> under: the key itself or a deprecated key that means it.</summary>
    internal static string? StoredKey(Dictionary<string, AttributeValue?> attributes, string key)
    {
        return attributes.ContainsKey(key) ? key : Conventions.OlderKeysOf(key).FirstOrDefault(attributes.ContainsKey);
    }

    /// <summary>
    ///     The event name of a log record, derived at read time: the record's event-name field, or, for a sender that
    ///     names its events in the deprecated <c>event.name</c> attribute only, that attribute as it was sent.
    /// </summary>
    internal static string? EventName(string? eventName, string? attributesJson) =>
        StoredAttributeJson.EffectiveLogEventName(eventName, attributesJson);

    internal static string Body(string? json) => StoredText(json) ?? "";

    /// <summary>The text of one value in its stored form; null when there is none.</summary>
    internal static string? StoredText(string? json) => Text(StoredAttributeJson.Value(json));

    /// <summary>
    ///     A value in a string field of an answer: a string, boolean or number as its plain text (a double as the
    ///     contract's canonical number), bytes, arrays and maps as the contract's canonical JSON.
    /// </summary>
    internal static string? Text(AttributeValue? value) => StoredAttributeJson.Text(value);

    internal static string Severity(byte severity)
    {
        return severity switch
        {
            >= 21 => "FATAL",
            >= 17 => "ERROR",
            >= 13 => "WARN",
            >= 9 => "INFO",
            >= 5 => "DEBUG",
            >= 1 => "TRACE",
            _ => "UNSPECIFIED"
        };
    }

    /// <summary>The lowest OTLP severity number that <see cref="Severity" /> calls by this name.</summary>
    internal static byte SeverityNumber(string name) => name switch
    {
        "TRACE" => 1,
        "DEBUG" => 5,
        "INFO" => 9,
        "WARN" => 13,
        "ERROR" => 17,
        "FATAL" => 21,
        _ => throw new UnreachableException()
    };

    // null for none: an answer leaves an empty map out.
    internal static OrderedDictionary<string, AttributeValue?>? AttributeMap(string? json, string? serviceName = null)
    {
        var map = new OrderedDictionary<string, AttributeValue?>(StringComparer.Ordinal);
        foreach (var (key, value) in StoredAttributeJson.Attributes(json))
        {
            // Ingest copies the resource's service.name into the attributes of its spans; the resource says it already.
            if (serviceName is not null && key == CollectorSemanticAttributeCatalog.ServiceName && Text(value) == serviceName)
                continue;
            map[key] = value;
        }

        return map.Count == 0 ? null : map;
    }

    private static long? Dropped(uint? count) => count is > 0 ? count : null;

    internal static Resource ResourceModel(SpanStorageRow span, string id) =>
        ModelMappings.ToModel(span, new ResourceApiValues
        {
            ResourceId = id,
            ServiceName = span.ServiceName ?? "unknown",
            Attributes = AttributeMap(span.ResourceJson),
            AttributesOnEverySpan = null,
            Omitted = null,
            DroppedAttributesCount = Dropped(span.ResourceDroppedAttributesCount),
            EntityRefs = span.ResourceEntityRefsJson is { } json
                ? JsonSerializer.Deserialize(json, StorageJsonSerializerContext.Default.StoredResourceEntityRefList)
                    ?.Select(static value => ModelMappings.ToModel(value)).ToArray()
                : null
        });

    /// <summary>The scope a span names; null when the sender said nothing about it.</summary>
    internal static InstrumentationScope? ScopeModel(SpanStorageRow span, string id)
    {
        var scope = ModelMappings.ToModel(span, new ScopeApiValues
        {
            ScopeId = id,
            ScopeAttributes = AttributeMap(span.ScopeAttributesJson),
            Omitted = null,
            DroppedAttributesCount = Dropped(span.ScopeDroppedAttributesCount)
        });
        return scope is { ScopeName: null, ScopeVersion: null, SchemaUrl: null, ScopeAttributes: null, DroppedAttributesCount: null }
            ? null
            : scope;
    }

    internal static Span SpanModel(SpanStorageRow span, string resourceId, string? scopeId, ulong? selfTimeNs = null) =>
        ModelMappings.ToModel(span, new SpanApiValues
        {
            ResourceId = resourceId,
            ScopeId = scopeId,
            Kind = (SpanKind)span.Kind,
            SelfTimeNs = selfTimeNs,
            Attributes = AttributeMap(span.AttributesJson, span.ServiceName),
            DroppedAttributesCount = Dropped(span.DroppedAttributesCount),
            DroppedEventsCount = Dropped(span.DroppedEventsCount),
            DroppedLinksCount = Dropped(span.DroppedLinksCount),
            Status = new SpanStatus { Code = (SpanStatusCode)span.StatusCode, Message = span.StatusMessage },
            Events = SpanChildStorage.DeserializeEvents(span.EventsJson)?.Select(static value =>
                ModelMappings.ToModel(value, new EventApiValues
                {
                    Attributes = AttributeMap(value.AttributesJson),
                    DroppedAttributesCount = Dropped(value.DroppedAttributesCount)
                })).ToArray(),
            Links = SpanChildStorage.DeserializeLinks(span.LinksJson)?.Select(static value =>
                ModelMappings.ToModel(value, new LinkApiValues
                {
                    Attributes = AttributeMap(value.AttributesJson),
                    DroppedAttributesCount = Dropped(value.DroppedAttributesCount)
                })).ToArray(),
            Omitted = null
        });
}
