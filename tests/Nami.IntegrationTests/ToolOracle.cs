using StorageSnapshot = Nami.Collector.Storage.TelemetrySnapshot;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Common;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

/// <summary>
///     Every tool computed in memory over every stored row of a snapshot
///     (<see cref="DuckDbStore.ReadSnapshotAsync" />): the oracle the product's answers are compared with, byte for
///     byte. The product answers a call with statements that read what the answer needs (NamiToolService,
///     DuckDbStore.Analytics.cs, DuckDbStore.Sessions.cs); the oracle chooses the records with loops over all rows.
///     Both hand what they chose to the same builders of an answer (ReadTools.cs, SessionsTools.cs, ToolPaginator),
///     so a difference between the two is a difference in what a statement read.
/// </summary>
internal static class ToolOracle
{
    /// <summary>
    ///     The product's answer to a call on <paramref name="snapshot" />, after the oracle gave the same one. The
    ///     product reads the snapshot a call names; a call that names none, by <c>snapshot_id</c> or by a cursor,
    ///     is given this one.
    /// </summary>
    internal static async Task<ToolRunResult> AnswerAsync(INamiStore store, string name, StorageSnapshot snapshot,
        string json, CancellationToken ct)
    {
        using var input = JsonDocument.Parse(json);
        var expected = Run(name, snapshot, input.RootElement);
        var call = json;
        if (input.RootElement.ValueKind is JsonValueKind.Object &&
            !input.RootElement.TryGetProperty("snapshot_id", out _) && !input.RootElement.TryGetProperty("cursor", out _))
        {
            var named = JsonNode.Parse(json)!.AsObject();
            named["snapshot_id"] = snapshot.Id;
            call = named.ToJsonString();
        }

        using var sent = JsonDocument.Parse(call);
        var actual = await new NamiToolService(store).InvokeAsync(name, sent.RootElement, snapshot.ProjectId, ct);
        Assert.AreEqual(expected.Content.GetRawText(), actual.Content.GetRawText(),
            $"{name} {json}: the product's answer is not the oracle's (expected)");
        Assert.AreEqual(expected.IsError, actual.IsError, $"{name} {json}");
        return actual;
    }

    /// <summary>The oracle's answer to a call on <paramref name="snapshot" />.</summary>
    internal static ToolRunResult Run(string name, StorageSnapshot snapshot, JsonElement input)
    {
        try
        {
            // The immutable snapshot carries the clock; a replay must ignore elapsed wall time.
            if (!ToolDispatcher.TryValidateCall(name, input, out var outputSchema, out var refusal))
                return refusal;
            var end = snapshot.CapturedAt;
            var start = ParseSince(ToolDispatcher.Text(input, "since") ?? ToolReadInput.SinceDefault, end);
            var service = ToolDispatcher.Text(input, "service");
            var sessionIdFilter = ToolDispatcher.ReadSessionIdFilter(input, includeSessionId: name != "sessions_get");
            var attributes = ToolDispatcher.ReadAttributeFilters(input);
            if (service is not null && UnknownService(snapshot, service, serviceRequired: name == "instrumentation_status") is { } unknown)
                return unknown;
            ulong? changedAt = null;
            if (ToolDispatcher.ReadChangedAt(input) is { } change)
            {
                changedAt = TestData.Nanos(change.ResolveStart(end));
                if (change.IsAbsoluteAfter(end) || changedAt <= TestData.Nanos(start)) throw new ToolInputException("changed_at", WindowSpec.InvalidChangeMessage);
            }

            var window = ToolDispatcher.BuildWindow(snapshot.Signals, start, end, service, attributes, sessionIdFilter);
            if (!ToolDispatcher.TryReadProjectionAndBudget(input, out var fields, out var maxBytes, out refusal))
                return refusal;

            int? matched = null;
            var result = name switch
            {
                "sources_status" => SourcesStatus(snapshot, window),
                "errors_recent" => ErrorsRecent(snapshot, window, changedAt),
                "traces_slowest" => TracesSlowest(snapshot, window, ToolDispatcher.Text(input, "operation"),
                    input.TryGetProperty("limit", out var limit)
                        ? ContractJson.ReadInteger(limit)
                        : TracesSlowestInput.LimitDefault, out matched),
                "logs_search" => LogsSearch(snapshot, window, ToolDispatcher.Text(input, "query"),
                    LogsSearchTool.MinSeverityNumber(input) ?? 0, LogsSearchTool.WantsStackTraces(fields),
                    LogsSearchTool.WantsAttributes(fields)),
                "sessions_search" => SessionsSearch(snapshot, window, ToolDispatcher.Text(input, "agent_name")),
                "sessions_get" => SessionsGet(snapshot, window, ToolDispatcher.RequiredText(input, "session_id")),
                "changes_recent" => ChangesRecentTool.ComputeChanges(snapshot.Resources, snapshot.Resources.Count, window),
                "traces_get" => TracesGet(snapshot, window, ToolDispatcher.RequiredText(input, "trace_id")),
                "conventions_check" => ConventionsCheck(snapshot, window, ConventionsCheckTool.RequestedNames(input)),
                "instrumentation_status" => InstrumentationStatus(snapshot, window,
                    ToolDispatcher.RequiredText(input, "service"),
                    ToolDispatcher.Text(input, "signal"),
                    ToolDispatcher.Text(input, "scope_prefix")),
                "interfaces_status" => InterfaceOracle.Answer(snapshot, window, ToolDispatcher.ReadTexts(input, "names"),
                    ToolDispatcher.ReadTexts(input, "split_by") ?? [], changedAt),
                _ => throw new InvalidOperationException($"Tool '{name}' is in Tools but has no case in ToolOracle.Run.")
            };
            return ToolPaginator.Page(name, outputSchema, snapshot.Id, snapshot.Signals, input, result, fields,
                maxBytes, window, matched);
        }
        catch (Exception error) when (ToolDispatcher.TryMapException(error) is { } mapped)
        {
            return mapped;
        }
    }

    private static DateTimeOffset ParseSince(string value, DateTimeOffset now)
    {
        var spec = ToolDispatcher.ParseWindowSpec(value, null);
        if (spec.IsAbsoluteAfter(now))
            throw new ToolInputException("since", WindowSpec.InvalidSinceMessage);
        return spec.ResolveStart(now);
    }

    private static ToolRunResult? UnknownService(StorageSnapshot snapshot, string service, bool serviceRequired = false)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in snapshot.Signals.Select(static string? (s) => s.ServiceName)
                     .Concat(snapshot.Resources.Select(static string? (r) => r.ServiceName))
                     .Concat(snapshot.Spans.Select(static string? (s) => s.ServiceName))
                     .Concat(snapshot.Logs.Select(static string? (l) => l.ServiceName)))
        {
            if (name == service) return null;
            if (name is not null) names.Add(name);
        }

        return ToolDispatcher.UnknownServiceError(service, [.. names], serviceRequired);
    }

    private static ulong? EffectiveTime(LogStorageRow log) => log.TimeUnixNano is > 0 ? log.TimeUnixNano :
        log.ObservedTimeUnixNano is > 0 ? log.ObservedTimeUnixNano : null;

    private static ToolRows ConventionsCheck(StorageSnapshot snapshot, ToolWindow window, string[]? requested)
    {
        var sent = new Dictionary<string, SentNames>(StringComparer.Ordinal);
        long examined = 0;
        foreach (var span in snapshot.Spans)
            Record("traces", span.ServiceName, span.StartTimeUnixNano, span.AttributesJson, span.ResourceJson, span.SessionId, null,
            [
                span.ScopeAttributesJson,
                .. (SpanChildStorage.DeserializeEvents(span.EventsJson) ?? []).Select(static value => value.AttributesJson)
            ]);
        foreach (var log in snapshot.Logs)
            Record("logs", log.ServiceName,
                ToolValues.EffectiveLogTime(log.TimeUnixNano, log.ObservedTimeUnixNano, log.ReceivedTimeUnixNano),
                log.AttributesJson, log.ResourceJson, log.SessionId, null, [log.ScopeAttributesJson]);
        foreach (var series in snapshot.Metrics)
            Record(null, series.ServiceName, series.LastSeenUnixNano, series.AttributesJson, series.ResourceJson, null,
                series.MetricName, [series.ScopeAttributesJson]);
        return ConventionsCheckTool.RunFromQuery(new NamesSentQueryResult(
            new SnapshotHandle(snapshot.Id, snapshot.ProjectId, snapshot.CapturedAt, snapshot.Signals, 0), sent, examined),
            window, requested);

        void Record(string? signal, string? service, ulong time, string? attributes, string? resource, string? session,
            string? metric, string?[] further)
        {
            // A metric series is active up to its last point, not to the signal's watermark.
            var inWindow = signal is null
                ? time >= TestData.Nanos(window.Start) && time < TestData.Nanos(window.End)
                : window.Contains(time, signal);
            if (!inWindow || !window.Matches(service ?? "unknown")) return;
            examined++;
            if (!window.MatchesAttributes(attributes, resource, session)) return;
            foreach (var name in ((string?[])[attributes, resource, .. further])
                     .SelectMany(static json => StoredAttributeJson.Attributes(json)).Select(static pair => pair.Key)
                     .Distinct(StringComparer.Ordinal))
                Count(service ?? "unknown", ("attribute", name, signal ?? "metrics"), time);
            if (metric is not null) Count(service ?? "unknown", ("metric", metric, "metrics"), time);
        }

        void Count(string service, (string, string, string) use, ulong time)
        {
            if (!sent.TryGetValue(service, out var names)) sent[service] = names = [];
            var before = names.GetValueOrDefault(use);
            names[use] = (before.Records + 1, Math.Max(before.LastSeenUnixNano, time));
        }
    }

    private static ToolRows SourcesStatus(StorageSnapshot snapshot, ToolWindow window)
    {
        if (!window.HasRecordFilters)
        {
            var services = snapshot.Signals.Select(static s => s.ServiceName)
                .Concat(snapshot.Resources.Select(static r => r.ServiceName)).Distinct(StringComparer.Ordinal)
                .Where(window.Matches).Order(StringComparer.Ordinal).ToArray();
            if (services.Length == 0 && window.Service is not null) services = [window.Service];
            return SourcesStatusTool.BuildRows(services, snapshot.Signals, ErrorRecords(snapshot, window), window, snapshot.Signals.Count, PersonalNumbersIn(snapshot, window));
        }

        var matchedServices = new SortedSet<string>(StringComparer.Ordinal);
        var signalMax = new Dictionary<(string Service, string Signal), ulong>();

        void RecordSignal(string svc, string signal, ulong lastSeen)
        {
            matchedServices.Add(svc);
            SourcesStatusTool.RecordMaxLastSeen(signalMax, svc, signal, lastSeen);
        }

        var endNano = SignalEnd(window, null);
        var tracesEnd = SignalEnd(window, "traces");
        var logsEnd = SignalEnd(window, "logs");

        for (var i = 0; i < snapshot.Spans.Count; i++)
        {
            var span = snapshot.Spans[i];
            var svc = span.ServiceName ?? "unknown";
            var lastSeen = Math.Max(span.StartTimeUnixNano, span.EndTimeUnixNano);
            if (lastSeen <= tracesEnd && window.Matches(svc) &&
                window.MatchesAttributes(span.AttributesJson, span.ResourceJson, span.SessionId))
                RecordSignal(svc, "traces", lastSeen);
        }

        for (var i = 0; i < snapshot.Logs.Count; i++)
        {
            var log = snapshot.Logs[i];
            var svc = log.ServiceName ?? "unknown";
            var lastSeen = log.ReceivedTimeUnixNano is > 0
                ? log.ReceivedTimeUnixNano.Value
                : EffectiveTime(log) ?? 0;
            if (lastSeen <= logsEnd && window.Matches(svc) &&
                window.MatchesAttributes(log.AttributesJson, log.ResourceJson, log.SessionId))
            {
                RecordSignal(svc, "logs", lastSeen);
            }
        }

        for (var i = 0; i < snapshot.Metrics.Count; i++)
        {
            var series = snapshot.Metrics[i];
            var svc = series.ServiceName ?? "unknown";
            if (series.LastSeenUnixNano <= endNano && window.Matches(svc) &&
                window.MatchesAttributes(series.AttributesJson, series.ResourceJson))
                RecordSignal(svc, "metrics", series.LastSeenUnixNano);
        }

        for (var i = 0; i < snapshot.Resources.Count; i++)
        {
            var resource = snapshot.Resources[i];
            if (window.Matches(resource.ServiceName) && window.MatchesResource(resource.AttributesJson))
                matchedServices.Add(resource.ServiceName);
        }

        if (matchedServices.Count == 0 && window.Service is not null)
            matchedServices.Add(window.Service);

        var evidenceCount = (long)snapshot.Spans.Count + snapshot.Logs.Count + snapshot.Metrics.Count +
                            snapshot.Resources.Count;
        return SourcesStatusTool.BuildRowsFromLastSeen([.. matchedServices],
            (svc, signal) => signalMax.TryGetValue((svc, signal), out var lastSeen) ? lastSeen : 0UL,
            ErrorRecords(snapshot, window), window, evidenceCount);
    }

    /// <summary>How bad a log record is: by its number, or, where the sender gave none, by the name its text holds.</summary>
    internal static byte Severity(LogStorageRow log) => log.SeverityNumber > 0 ? log.SeverityNumber : (byte)(log.SeverityText?.ToUpperInvariant() switch
    {
        "TRACE" or "FINEST" => 1,
        "DEBUG" or "VERBOSE" or "FINER" or "FINE" or "CONFIG" => 5,
        "INFO" or "INFORMATION" or "INFORMATIONAL" or "NOTICE" => 9,
        "WARN" or "WARNING" => 13,
        "ERROR" or "ERR" or "SEVERE" or "DPANIC" or "PANIC" or "ALERT" => 17,
        "FATAL" or "CRITICAL" or "CRIT" or "EMERGENCY" or "EMERG" => 21,
        _ => 0
    });

    /// <summary>How many records of the window tell of an error, by service and signal; nothing for a pair without a record in it.</summary>
    private static Dictionary<(string Service, string Signal), long> ErrorRecords(StorageSnapshot snapshot, ToolWindow window)
    {
        return LogsOf(snapshot, window).Select(static log => (Of: (log.ServiceName ?? "unknown", "logs"), IsError: Severity(log) >= 17 ||
                Severity(log) is 0 or > 8 && RecordedErrors.CarriesException(log.EventName, log.AttributesJson)))
            .Concat(SpansOf(snapshot, window).Select(span => (Of: (span.ServiceName ?? "unknown", "traces"), IsError: span.StatusCode == 2 ||
                (SpanChildStorage.DeserializeEvents(span.EventsJson) ?? []).Any(e => e.Name == "exception" &&
                    window.Contains(e.TimeUnixNano == 0 ? span.StartTimeUnixNano : e.TimeUnixNano, "traces")))))
            .GroupBy(static record => record.Of).ToDictionary(static records => records.Key, static records => records.LongCount(static record => record.IsError));
    }

    /// <summary>Every text of every record, searched for the three replacements.</summary>
    private static PersonalNumbersAt[] PersonalNumbersIn(StorageSnapshot snapshot, ToolWindow window)
    {
        string[] kinds = ["at_social_security_number", "iban", "payment_card"];
        var texts = LogsOf(snapshot, window).SelectMany(static log => new (string Place, string? Text)[] { ("log body", log.Body), ("log event name", log.EventName) }
                .Concat(Members(log.AttributesJson)).Concat(Members(log.ResourceJson)).Select(text => (Of: (log.ServiceName ?? "unknown", "logs", log.LogId), text.Place, text.Text)))
            .Concat(SpansOf(snapshot, window).SelectMany(static span => new (string Place, string? Text)[] { ("span name", span.Name), ("span status message", span.StatusMessage) }
                .Concat(Members(span.AttributesJson)).Concat(Members(span.ResourceJson))
                .Concat((SpanChildStorage.DeserializeEvents(span.EventsJson) ?? []).SelectMany(static one => Members(one.AttributesJson).Prepend((Place: "span event name", Text: (string?)one.Name))))
                .Select(text => (Of: (span.ServiceName ?? "unknown", "traces", span.TraceId + span.SpanId), text.Place, text.Text))));
        return
        [
            .. texts.SelectMany(text => kinds.Where(kind => text.Text?.Contains($"[REDACTED:{kind}]", StringComparison.Ordinal) == true).Select(kind => (text.Of, text.Place, Kind: kind)))
                .Distinct().GroupBy(static one => (one.Of.Item1, one.Of.Item2, one.Place, one.Kind))
                .Select(static same => new PersonalNumbersAt(same.Key.Item1, same.Key.Item2, same.Key.Place, same.Key.Kind, same.Count()))
        ];

        static IEnumerable<(string Place, string? Text)> Members(string? json)
        {
            if (json is null) return [];
            using var document = JsonDocument.Parse(json);
            return [.. document.RootElement.EnumerateObject().Select(static member => (member.Name, (string?)member.Value.GetRawText()))];
        }
    }

    private static IEnumerable<LogStorageRow> LogsOf(StorageSnapshot snapshot, ToolWindow window) => snapshot.Logs.Where(log =>
        window.Matches(log.ServiceName) && window.Contains(EffectiveTime(log) ?? log.ReceivedTimeUnixNano ?? 0, "logs") &&
        window.MatchesAttributes(log.AttributesJson, log.ResourceJson, log.SessionId));

    /// <summary>The spans that run during the window; one that ended before it has no error in it.</summary>
    private static IEnumerable<SpanStorageRow> SpansOf(StorageSnapshot snapshot, ToolWindow window)
    {
        var start = TestData.Nanos(window.Start);
        var end = Math.Min(TestData.Nanos(window.End), window.Watermarks!.GetValueOrDefault("traces", ulong.MaxValue));
        return snapshot.Spans.Where(span => window.Matches(span.ServiceName) && span.StartTimeUnixNano < end &&
            span.EndTimeUnixNano >= start && window.MatchesAttributes(span.AttributesJson, span.ResourceJson, span.SessionId));
    }

    private static ToolRows ErrorsRecent(StorageSnapshot snapshot, ToolWindow window, ulong? changedAt)
    {
        var errors = new RecordedErrors(window);
        var spans = snapshot.Spans.ToDictionary(static s => (s.TraceId, s.SpanId));
        var (logsOfTheWindow, spansOfTheWindow) = (LogsOf(snapshot, window).ToArray(), SpansOf(snapshot, window).ToArray());
        foreach (var log in logsOfTheWindow)
        {
            var span = log.TraceId is not null && log.SpanId is not null ? spans.GetValueOrDefault((log.TraceId, log.SpanId)) : null;
            errors.AddLog(log.ServiceName, log.TraceId, log.SpanId, span?.Name, log.ScopeName, Severity(log),
                EffectiveTime(log) ?? log.ReceivedTimeUnixNano ?? 0, log.EventName, log.AttributesJson, span?.StartTimeUnixNano, span?.StatusCode, span is null ? null : CallOracle.Of(span));
        }

        foreach (var span in spansOfTheWindow)
            errors.AddSpan(span.ServiceName, span.TraceId, span.SpanId, span.Name, span.StartTimeUnixNano, span.EndTimeUnixNano,
                span.StatusCode, span.EventsJson, span.AttributesJson, CallOracle.Of(span));

        return errors.Rows(logsOfTheWindow.Length + spansOfTheWindow.Length, logsOfTheWindow.Count(static log =>
            Severity(log) >= 17 && !RecordedErrors.CarriesException(log.EventName, log.AttributesJson)),
            changedAt is { } change ? new ChangeInWindow(change, spansOfTheWindow.GroupBy(static span => (span.ServiceName ?? "unknown", span.Name, CallOracle.Of(span)))
                .ToDictionary(static same => same.Key, same => Around([.. same], change))) : null);

        SpansAroundChange Around(SpanStorageRow[] ofCall, ulong change)
        {
            var (before, after) = (ofCall.Where(span => span.StartTimeUnixNano < change).ToArray(), ofCall.Where(span => span.StartTimeUnixNano >= change).ToArray());
            var well = before.Where(static span => span.StatusCode != 2).ToArray();
            // What failed, caught its exception or logged one, and how long the longest of it took.
            var longest = before.Where(span => span.StatusCode == 2 || SpanChildStorage.DeserializeEvents(span.EventsJson)?.Any(static e => e.Name == "exception") == true ||
                    logsOfTheWindow.Any(log => log.TraceId == span.TraceId && log.SpanId == span.SpanId && Severity(log) is 0 or > 8 && RecordedErrors.CarriesException(log.EventName, log.AttributesJson)))
                .Select(static span => span.EndTimeUnixNano - span.StartTimeUnixNano).DefaultIfEmpty().Max();
            var end = Math.Min(TestData.Nanos(window.End), window.Watermarks!.GetValueOrDefault("traces", ulong.MaxValue));
            return new SpansAroundChange(well.Length, well.Length == 0 ? null : well.Max(static span => span.StartTimeUnixNano), after.Length,
                after.Count(static span => span.StatusCode != 2), after.Count(span => span.StatusCode != 2 && span.StartTimeUnixNano + longest >= end));
        }
    }

    private static ToolRows TracesSlowest(StorageSnapshot snapshot, ToolWindow window, string? operation, int limit,
        out int? matched)
    {
        var tracesEnd = SignalEnd(window, "traces");
        var ranked = snapshot.Spans.Where(s => s.StartTimeUnixNano < tracesEnd).GroupBy(static s => s.TraceId).Select(g =>
            {
                var spans = g.OrderBy(static s => s.StartTimeUnixNano)
                    .ThenBy(static s => s.SpanId, StringComparer.Ordinal).ToArray();
                var root = ToolValues.FindRootSpan(spans);
                return (Spans: spans, Root: root, Start: spans.Min(static s => s.StartTimeUnixNano),
                    End: spans.Max(static s => s.EndTimeUnixNano));
            }).Where(t =>
                window.Contains(t.Start, "traces") &&
                t.Spans.Any(s =>
                    window.Matches(s.ServiceName) &&
                    window.MatchesAttributes(s.AttributesJson, s.ResourceJson, s.SessionId)) &&
                (operation is null || t.Root.Name == operation))
            .OrderByDescending(static t => ToolValues.Elapsed(t.Start, t.End))
            .ThenBy(static t => t.Root.TraceId, StringComparer.Ordinal).ToArray();
        // Counted before the limit: the answer says how many traces matched, not how many were asked for.
        matched = ranked.Length;
        var traces = ranked.Take(limit)
            .Select(static t => ToolValues.Json(new SlowTrace
            {
                TraceId = t.Root.TraceId,
                Operation = t.Root.Name,
                DurationMs = ToolValues.Elapsed(t.Start, t.End) / 1_000_000d,
                StartedAt = ToolDispatcher.Timestamp(t.Start),
                Status = t.Spans.Any(static s => s.StatusCode == 2) ? "error" :
                    t.Spans.Any(static s => s.StatusCode == 1) ? "ok" : "unset",
                RootMissing = ToolValues.RootMissing(t.Spans, t.Root) ? true : null,
                RootCount = ToolValues.RootCount(t.Spans) is > 1 and var rootCount ? rootCount : null,
                RepeatedCall = RepeatedCallOracle.Of(t.Spans)
            })).ToArray();
        return new ToolRows("traces", traces, snapshot.Spans.Count, ["traces"],
            ContractFields.For<ProjectedSlowTrace>());
    }

    private static ToolRows LogsSearch(StorageSnapshot snapshot, ToolWindow window, string? query, byte minSeverity,
        bool withStackTraces, bool withAttributes)
    {
        string[] exception = ["exception.type", "exception.message", "exception.stacktrace"];
        var logs = snapshot.Logs.Where(l =>
                window.Matches(l.ServiceName) && Severity(l) >= minSeverity &&
                window.Contains(EffectiveTime(l) ?? l.ReceivedTimeUnixNano ?? 0, "logs") &&
                window.MatchesAttributes(l.AttributesJson, l.ResourceJson, l.SessionId))
            .Select(static l => (Row: l, Body: ToolValues.Body(l.Body),
                ExceptionJson: RecordedErrors.CarriesException(l.EventName, l.AttributesJson) ? l.AttributesJson ?? "{}" : null))
            .Where(l => query is null || l.Body.Contains(query, StringComparison.Ordinal) || exception.Any(key =>
                    ToolValues.Text(StoredAttributeJson.Attribute(l.Row.AttributesJson, key)) is { Length: > 0 } text &&
                    text.Contains(query, StringComparison.Ordinal)) ||
                // An exception that was sent without a class is found by the name its group has.
                l.ExceptionJson is not null && RecordedErrors.Attribute(l.ExceptionJson, exception[0]) is null &&
                RecordedErrors.NameOfException(l.ExceptionJson).Contains(query, StringComparison.Ordinal))
            .OrderByDescending(static l => EffectiveTime(l.Row) ?? l.Row.ReceivedTimeUnixNano ?? 0)
            .ThenBy(static l => l.Row.LogId, StringComparer.Ordinal)
            .Select(l => LogsSearchTool.BuildLogHit(EffectiveTime(l.Row) ?? l.Row.ReceivedTimeUnixNano ?? 0,
                l.Row.SeverityText, l.Row.SeverityNumber, l.Body, l.ExceptionJson,
                withStackTraces ? ToolValues.Text(StoredAttributeJson.Attribute(l.Row.AttributesJson, exception[2])) : null,
                l.Row.ServiceName, l.Row.TraceId, l.Row.SpanId,
                withAttributes ? l.Row.AttributesJson : null))
            .ToArray();
        return new ToolRows("records", logs, snapshot.Logs.Count, ["logs"],
            ContractFields.For<ProjectedLogHit>());
    }

    private static ToolRows TracesGet(StorageSnapshot snapshot, ToolWindow window, string traceId)
    {
        // The trace id is the filter. A trace is read whole, whenever its spans started: cut to the window, an id
        // from an older answer was not found, and a trace across the window's start lost its first spans unsaid.
        // The window's end still holds, so the answer reads nothing past the snapshot and its watermark.
        var whole = window with { Start = DateTimeOffset.UnixEpoch };
        var spans = snapshot.Spans.Where(s => s.TraceId == traceId && whole.Contains(s.StartTimeUnixNano, "traces"))
            .OrderBy(static s => s.StartTimeUnixNano).ThenBy(static s => s.SpanId, StringComparer.Ordinal).ToArray();
        return TracesGetTool.BuildTrace(spans, window, traceId);
    }

    private static SessionLogCandidate ToSessionCandidate(LogStorageRow row) =>
        new(
            row.LogId,
            row.SessionId ?? "",
            EffectiveTime(row) ?? row.ReceivedTimeUnixNano ?? 0,
            row.ServiceName,
            row.EventName,
            row.Body,
            row.TraceId,
            row.SpanId,
            row.AttributesJson,
            row.ResourceJson);

    private static SessionSpanCandidate? ToSessionSpanCandidate(SpanStorageRow span)
    {
        if (string.IsNullOrEmpty(span.GenAiOperationName) &&
            !span.GenAiInputTokens.HasValue &&
            !span.GenAiOutputTokens.HasValue &&
            !span.GenAiCacheReadInputTokens.HasValue &&
            !span.GenAiCacheWriteInputTokens.HasValue)
        {
            return null;
        }

        var resolvedSessionId = !string.IsNullOrEmpty(span.SessionId)
            ? span.SessionId
            : StoredAttributeJson.Attribute(span.AttributesJson, "gen_ai.conversation.id") is
                AttributeValue.StringValue { Value: { Length: > 0 } conversationId }
                ? conversationId
                : null;
        if (resolvedSessionId is null)
            return null;

        return new SessionSpanCandidate(
            span.SpanId,
            span.TraceId,
            resolvedSessionId,
            span.StartTimeUnixNano,
            span.EndTimeUnixNano,
            span.DurationNs,
            span.StatusCode,
            span.StatusMessage,
            span.Name,
            span.ServiceName,
            span.GenAiOperationName,
            span.GenAiRequestModel,
            span.GenAiResponseModel,
            span.GenAiInputTokens,
            span.GenAiOutputTokens,
            span.GenAiCacheReadInputTokens,
            span.GenAiCacheWriteInputTokens,
            span.AttributesJson,
            span.ResourceJson);
    }

    private static ToolRows SessionsSearch(StorageSnapshot snapshot, ToolWindow window, string? agentName)
    {
        var logs = new List<SessionLogCandidate>();
        var claudeCodeSessionIds = new HashSet<string>(StringComparer.Ordinal);
        // Resolve whole-session source flags against the unfiltered snapshot watermarks, matching RunSessionsSearchSql.
        var whole = ToolDispatcher.BuildWindow(snapshot.Signals, DateTimeOffset.UnixEpoch, window.End,
            service: null, attributes: null);
        foreach (var row in snapshot.Logs)
        {
            if (string.IsNullOrEmpty(row.SessionId)) continue;
            var candidate = ToSessionCandidate(row);
            logs.Add(candidate);
            if (whole.Contains(candidate.EffectiveTimeUnixNano, "logs") &&
                ClaudeCodeSessionAnalyzer.IsClaudeCodeEvent(candidate))
            {
                claudeCodeSessionIds.Add(candidate.SessionId);
            }
        }

        var spans = snapshot.Spans
            .Select(ToSessionSpanCandidate)
            .OfType<SessionSpanCandidate>()
            .ToList();
        var genAiSessionIds = spans
            .Where(span => whole.Contains(span.StartTimeUnixNano, "traces"))
            .Select(static span => span.SessionId)
            .ToHashSet(StringComparer.Ordinal);
        return SessionsSearchTool.BuildRows(logs, spans, claudeCodeSessionIds, genAiSessionIds,
            (long)snapshot.Logs.Count + snapshot.Spans.Count, window, agentName);
    }

    private static ToolRows SessionsGet(StorageSnapshot snapshot, ToolWindow window, string sessionId)
    {
        var sessionLogs = new List<SessionLogCandidate>();
        foreach (var log in snapshot.Logs)
        {
            if (!string.IsNullOrEmpty(log.SessionId) && string.Equals(log.SessionId, sessionId, StringComparison.Ordinal))
                sessionLogs.Add(ToSessionCandidate(log));
        }

        var sessionSpans = new List<SessionSpanCandidate>();
        foreach (var span in snapshot.Spans)
        {
            if (ToSessionSpanCandidate(span) is { } candidate &&
                string.Equals(candidate.SessionId, sessionId, StringComparison.Ordinal))
            {
                sessionSpans.Add(candidate);
            }
        }

        return SessionsGetTool.BuildResult(sessionId, sessionLogs, sessionSpans, window);
    }

    private static ToolRows InstrumentationStatus(
        StorageSnapshot snapshot, ToolWindow window, string service, string? signal, string? scopePrefix)
    {
        var includeTraces = signal is null or "traces";
        var includeMetrics = signal is null or "metrics";
        var includeLogs = signal is null or "logs";
        var hasFilters = window.HasRecordFilters;
        var startNano = TestData.Nanos(window.Start);
        var endNano = TestData.Nanos(window.End);

        var scopes = new List<ObservedScopeCandidate>();
        var sdks = new Dictionary<ObservedSdkCandidate, ulong>();
        long examined = 0;

        bool MatchesScopePrefix(string? scopeName) =>
            scopePrefix is null || (scopeName is not null && scopeName.StartsWith(scopePrefix, StringComparison.Ordinal));

        void BuildSignalScopes(string sig,
            Dictionary<(string? Name, string? Version, string? SchemaUrl), (long Count, ulong LastSeen, Dictionary<string, long> Names, HashSet<string>? Instruments)> groups,
            bool includeInstruments)
        {
            foreach (var (key, acc) in groups)
            {
                string[]? top = acc.Names.Count == 0
                    ? null
                    :
                    [
                        .. acc.Names
                            .OrderByDescending(static kv => kv.Value)
                            .ThenBy(static kv => kv.Key, StringComparer.Ordinal)
                            .Take(3)
                            .Select(static kv => kv.Key)
                    ];
                scopes.Add(new ObservedScopeCandidate(sig, key.Name, key.Version, key.SchemaUrl, acc.Count,
                    includeInstruments ? acc.Instruments?.Count ?? 0L : null, acc.LastSeen, top));
            }
        }

        void AddScopeRecord(
            Dictionary<(string? Name, string? Version, string? SchemaUrl), (long Count, ulong LastSeen, Dictionary<string, long> Names, HashSet<string>? Instruments)> groups,
            string? scopeName, string? scopeVersion, string? scopeSchemaUrl, ulong time, string? sampleName, string? instrumentId)
        {
            var key = (scopeName, scopeVersion, scopeSchemaUrl);
            if (!groups.TryGetValue(key, out var acc))
                acc = (0L, 0UL, new Dictionary<string, long>(StringComparer.Ordinal), instrumentId is null ? null : new HashSet<string>(StringComparer.Ordinal));
            acc.Count++;
            if (time > acc.LastSeen) acc.LastSeen = time;
            if (!string.IsNullOrEmpty(sampleName))
                acc.Names[sampleName] = acc.Names.GetValueOrDefault(sampleName) + 1;
            if (instrumentId is not null)
            {
                acc.Instruments ??= new HashSet<string>(StringComparer.Ordinal);
                acc.Instruments.Add(instrumentId);
            }

            groups[key] = acc;
        }

        if (includeTraces)
        {
            var groups = new Dictionary<(string?, string?, string?), (long, ulong, Dictionary<string, long>, HashSet<string>?)>();
            foreach (var span in snapshot.Spans)
            {
                if ((span.ServiceName ?? "unknown") != service || !window.Contains(span.StartTimeUnixNano, "traces"))
                    continue;
                examined++;
                if (!window.MatchesAttributes(span.AttributesJson, span.ResourceJson, span.SessionId))
                    continue;
                if (DuckDbStore.TryExtractSdkFromResourceJson(span.ResourceJson) is { } sdk)
                    sdks.Observe(sdk, span.StartTimeUnixNano);
                if (!MatchesScopePrefix(span.ScopeName))
                    continue;
                AddScopeRecord(groups, span.ScopeName, span.ScopeVersion, span.ScopeSchemaUrl,
                    span.StartTimeUnixNano, span.Name, instrumentId: null);
            }

            BuildSignalScopes("traces", groups, includeInstruments: false);
        }

        if (includeMetrics)
        {
            var groups = new Dictionary<(string?, string?, string?), (long, ulong, Dictionary<string, long>, HashSet<string>?)>();
            foreach (var series in snapshot.Metrics)
            {
                if ((series.ServiceName ?? "unknown") != service ||
                    series.LastSeenUnixNano < startNano || series.LastSeenUnixNano >= endNano)
                    continue;
                examined++;
                if (!window.MatchesAttributes(series.AttributesJson, series.ResourceJson))
                    continue;
                if (DuckDbStore.TryExtractSdkFromResourceJson(series.ResourceJson) is { } sdk)
                    sdks.Observe(sdk, series.LastSeenUnixNano);
                if (!MatchesScopePrefix(series.ScopeName))
                    continue;
                AddScopeRecord(groups, series.ScopeName, series.ScopeVersion, series.ScopeSchemaUrl,
                    series.LastSeenUnixNano, series.MetricName, series.InstrumentId);
            }

            BuildSignalScopes("metrics", groups, includeInstruments: true);
        }

        if (includeLogs)
        {
            var groups = new Dictionary<(string?, string?, string?), (long, ulong, Dictionary<string, long>, HashSet<string>?)>();
            foreach (var log in snapshot.Logs)
            {
                var time = ToolValues.EffectiveLogTime(log.TimeUnixNano, log.ObservedTimeUnixNano, log.ReceivedTimeUnixNano);
                if ((log.ServiceName ?? "unknown") != service || !window.Contains(time, "logs"))
                    continue;
                examined++;
                if (!window.MatchesAttributes(log.AttributesJson, log.ResourceJson, log.SessionId))
                    continue;
                if (DuckDbStore.TryExtractSdkFromResourceJson(log.ResourceJson) is { } sdk)
                    sdks.Observe(sdk, time);
                if (!MatchesScopePrefix(log.ScopeName))
                    continue;
                AddScopeRecord(groups, log.ScopeName, log.ScopeVersion, log.ScopeSchemaUrl,
                    time, ToolValues.EventName(log.EventName, log.AttributesJson), instrumentId: null);
            }

            BuildSignalScopes("logs", groups, includeInstruments: false);
        }

        // The latest resource before the snapshot: the build report whatever the window and filters, and the SDK
        // fallback only unfiltered on an empty window.
        var latest = snapshot.Resources
            .Where(r => r.ServiceName == service && r.ObservedUnixNano < endNano)
            .OrderByDescending(static r => r.ObservedUnixNano)
            .ThenByDescending(static r => r.SequenceNumber)
            .FirstOrDefault();
        var buildReport = latest is null ? null : DuckDbStore.ReadBuildReport(latest.AttributesJson, latest.ObservedUnixNano);
        if (signal is null && !hasFilters && examined == 0 && latest is not null &&
            DuckDbStore.TryExtractSdkFromResourceJson(latest.AttributesJson) is { } latestSdk)
            sdks.Observe(latestSdk, 0);

        List<SignalActivity>? filteredSignals = null;
        if (hasFilters)
        {
            var metricsEnd = SignalEnd(window, null);
            var tracesEnd = SignalEnd(window, "traces");
            var logsEnd = SignalEnd(window, "logs");
            var signalMax = new Dictionary<(string Service, string Signal), ulong>();
            if (includeTraces)
            {
                foreach (var span in snapshot.Spans)
                {
                    var svc = span.ServiceName ?? "unknown";
                    var lastSeen = Math.Max(span.StartTimeUnixNano, span.EndTimeUnixNano);
                    if (lastSeen <= tracesEnd && svc == service &&
                        window.MatchesAttributes(span.AttributesJson, span.ResourceJson, span.SessionId))
                        SourcesStatusTool.RecordMaxLastSeen(signalMax, svc, "traces", lastSeen);
                }
            }

            if (includeLogs)
            {
                foreach (var log in snapshot.Logs)
                {
                    var svc = log.ServiceName ?? "unknown";
                    var lastSeen = log.ReceivedTimeUnixNano is > 0 ? log.ReceivedTimeUnixNano.Value : EffectiveTime(log) ?? 0;
                    if (lastSeen <= logsEnd && svc == service &&
                        window.MatchesAttributes(log.AttributesJson, log.ResourceJson, log.SessionId))
                    {
                        SourcesStatusTool.RecordMaxLastSeen(signalMax, svc, "logs", lastSeen);
                    }
                }
            }

            if (includeMetrics)
            {
                foreach (var series in snapshot.Metrics)
                {
                    var svc = series.ServiceName ?? "unknown";
                    if (series.LastSeenUnixNano <= metricsEnd && svc == service &&
                        window.MatchesAttributes(series.AttributesJson, series.ResourceJson))
                        SourcesStatusTool.RecordMaxLastSeen(signalMax, svc, "metrics", series.LastSeenUnixNano);
                }
            }

            filteredSignals = [.. signalMax.Select(static kv => new SignalActivity(kv.Key.Service, kv.Key.Signal, kv.Value))];
        }

        var (orderedSdks, sdksTruncated) = DuckDbStore.OrderAndCapSdks(sdks);
        var handle = new SnapshotHandle(snapshot.Id, snapshot.ProjectId, snapshot.CapturedAt, snapshot.Signals, 0);
        return InstrumentationStatusTool.RunFromQuery(
            new InstrumentationStatusQueryResult(handle, service, signal, scopePrefix, scopes, orderedSdks,
                sdksTruncated, examined, filteredSignals, buildReport), window);
    }

    private static ulong SignalEnd(ToolWindow window, string? signal)
    {
        var end = TestData.Nanos(window.End);
        return signal is not null && window.Watermarks is { } watermarks && watermarks.TryGetValue(signal, out var watermark)
            ? Math.Min(end, watermark)
            : end;
    }
}
