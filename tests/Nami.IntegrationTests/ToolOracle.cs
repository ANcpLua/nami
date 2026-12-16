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
            var attributes = ToolDispatcher.ReadAttributeFilters(input, includeSessionId: name != "sessions_get");
            if (service is not null && UnknownService(snapshot, service) is { } unknown) return unknown;
            var window = ToolDispatcher.BuildWindow(snapshot.Signals, start, end, service, attributes);
            if (!ToolDispatcher.TryReadProjectionAndBudget(input, out var fields, out var maxBytes, out refusal))
                return refusal;

            int? matched = null;
            var result = name switch
            {
                "sources_status" => SourcesStatus(snapshot, window),
                "errors_recent" => ErrorsRecent(snapshot, window),
                "traces_slowest" => TracesSlowest(snapshot, window, ToolDispatcher.Text(input, "operation"),
                    input.TryGetProperty("limit", out var limit)
                        ? ContractJson.ReadInteger(limit)
                        : TracesSlowestInput.LimitDefault, out matched),
                "logs_search" => LogsSearch(snapshot, window, ToolDispatcher.RequiredText(input, "query")),
                "sessions_search" => SessionsSearch(snapshot, window, ToolDispatcher.Text(input, "agent_name")),
                "sessions_get" => SessionsGet(snapshot, window, ToolDispatcher.RequiredText(input, "session_id")),
                "changes_recent" => ChangesRecentTool.ComputeChanges(snapshot.Resources, snapshot.Resources.Count, window),
                "traces_get" => TracesGet(snapshot, window, ToolDispatcher.RequiredText(input, "trace_id")),
                "conventions_check" => ConventionsCheck(snapshot, window, ConventionsCheckTool.RequestedNames(input)),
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
            throw new ToolInputException("since", "Expected a past RFC 3339 timestamp or relative time such as -15m.");
        return spec.ResolveStart(now);
    }

    private static ToolRunResult? UnknownService(StorageSnapshot snapshot, string service)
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

        return ToolDispatcher.UnknownServiceError(service, [.. names]);
    }

    private static ulong? EffectiveTime(LogStorageRow log) => log.TimeUnixNano is > 0 ? log.TimeUnixNano :
        log.ObservedTimeUnixNano is > 0 ? log.ObservedTimeUnixNano : null;

    private static ToolRows ConventionsCheck(StorageSnapshot snapshot, ToolWindow window, string[]? requested)
    {
        var sent = new Dictionary<(string Kind, string Name, string Service, string Signal), (long Count, ulong LastSeen)>();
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
                series.MetricName, []);
        return ConventionsCheckTool.RunFromQuery(new NamesSentQueryResult(
            new SnapshotHandle(snapshot.Id, snapshot.ProjectId, snapshot.CapturedAt, snapshot.Signals, 0),
            [
                .. sent.Select(static use => new SentName(use.Key.Kind, use.Key.Name, use.Key.Service, use.Key.Signal,
                    use.Value.Count, use.Value.LastSeen))
            ], examined), window, requested);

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
                Count(("attribute", name, service ?? "unknown", signal ?? "metrics"), time);
            if (metric is not null) Count(("metric", metric, service ?? "unknown", "metrics"), time);
        }

        void Count((string, string, string, string) use, ulong time)
        {
            var before = sent.GetValueOrDefault(use);
            sent[use] = (before.Count + 1, Math.Max(before.LastSeen, time));
        }
    }

    private static ToolRows SourcesStatus(StorageSnapshot snapshot, ToolWindow window)
    {
        if (window.Attributes is not { Count: > 0 })
        {
            var services = snapshot.Signals.Select(static s => s.ServiceName)
                .Concat(snapshot.Resources.Select(static r => r.ServiceName)).Distinct(StringComparer.Ordinal)
                .Where(window.Matches).Order(StringComparer.Ordinal).ToArray();
            if (services.Length == 0) services = [window.Service ?? "unknown"];
            return SourcesStatusTool.BuildRows(services, snapshot.Signals, window, snapshot.Signals.Count);
        }

        var matchedServices = new SortedSet<string>(StringComparer.Ordinal);
        var signalMax = new Dictionary<(string Service, string Signal), ulong>();

        void RecordSignal(string svc, string signal, ulong lastSeen)
        {
            matchedServices.Add(svc);
            SourcesStatusTool.RecordMaxLastSeen(signalMax, svc, signal, lastSeen);
        }

        for (var i = 0; i < snapshot.Spans.Count; i++)
        {
            var span = snapshot.Spans[i];
            var svc = span.ServiceName ?? "unknown";
            if (window.Matches(svc) && window.MatchesAttributes(span.AttributesJson, span.ResourceJson, span.SessionId))
                RecordSignal(svc, "traces", Math.Max(span.StartTimeUnixNano, span.EndTimeUnixNano));
        }

        for (var i = 0; i < snapshot.Logs.Count; i++)
        {
            var log = snapshot.Logs[i];
            var svc = log.ServiceName ?? "unknown";
            if (window.Matches(svc) && window.MatchesAttributes(log.AttributesJson, log.ResourceJson, log.SessionId))
            {
                var lastSeen = log.ReceivedTimeUnixNano is > 0
                    ? log.ReceivedTimeUnixNano.Value
                    : EffectiveTime(log) ?? 0;
                RecordSignal(svc, "logs", lastSeen);
            }
        }

        for (var i = 0; i < snapshot.Metrics.Count; i++)
        {
            var series = snapshot.Metrics[i];
            var svc = series.ServiceName ?? "unknown";
            if (window.Matches(svc) && window.MatchesAttributes(series.AttributesJson, series.ResourceJson))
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
            window, evidenceCount);
    }

    private static ToolRows ErrorsRecent(StorageSnapshot snapshot, ToolWindow window)
    {
        var errors = new List<ErrorsRecentTool.Occurrence>();
        var spans = snapshot.Spans.ToDictionary(static s => (s.TraceId, s.SpanId));
        var correlatedLogs = new HashSet<(string?, string?)>();
        foreach (var log in snapshot.Logs)
        {
            var time = EffectiveTime(log) ?? log.ReceivedTimeUnixNano ?? 0;
            if (!window.Matches(log.ServiceName) || !window.Contains(time, "logs") ||
                ToolValues.EventName(log.EventName, log.AttributesJson) != "exception" ||
                !window.MatchesAttributes(log.AttributesJson, log.ResourceJson, log.SessionId)) continue;
            var operation =
                log.TraceId is not null && log.SpanId is not null &&
                spans.TryGetValue((log.TraceId, log.SpanId), out var span)
                    ? span.Name
                    : "log";
            ErrorsRecentTool.RecordLogException(errors, correlatedLogs, log.AttributesJson, operation, time,
                log.TraceId, log.SpanId);
        }

        foreach (var span in snapshot.Spans)
        {
            if (!window.Matches(span.ServiceName) ||
                !window.MatchesAttributes(span.AttributesJson, span.ResourceJson, span.SessionId)) continue;
            ErrorsRecentTool.AppendSpanErrors(errors, correlatedLogs, window, span.TraceId, span.SpanId, span.Name,
                span.StartTimeUnixNano, span.StatusCode, span.EventsJson, span.AttributesJson);
        }

        return ErrorsRecentTool.GroupErrors(errors, snapshot.Spans.Count + snapshot.Logs.Count);
    }

    private static ToolRows TracesSlowest(StorageSnapshot snapshot, ToolWindow window, string? operation, int limit,
        out int? matched)
    {
        var ranked = snapshot.Spans.GroupBy(static s => s.TraceId).Select(g =>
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
                    t.Spans.Any(static s => s.StatusCode == 1) ? "ok" : "unset"
            })).ToArray();
        return new ToolRows("traces", traces, snapshot.Spans.Count, ["traces"],
            ContractFields.For<ProjectedSlowTrace>());
    }

    private static ToolRows LogsSearch(StorageSnapshot snapshot, ToolWindow window, string query)
    {
        var logs = snapshot.Logs.Where(l =>
                window.Matches(l.ServiceName) &&
                window.Contains(EffectiveTime(l) ?? l.ReceivedTimeUnixNano ?? 0, "logs") &&
                window.MatchesAttributes(l.AttributesJson, l.ResourceJson, l.SessionId))
            .Select(static l => (Row: l, Body: ToolValues.Body(l.Body)))
            .Where(l => l.Body.Contains(query, StringComparison.Ordinal))
            .OrderByDescending(static l => EffectiveTime(l.Row))
            .ThenBy(static l => l.Row.LogId, StringComparer.Ordinal)
            .Select(static l => LogsSearchTool.BuildLogHit(EffectiveTime(l.Row) ?? l.Row.ReceivedTimeUnixNano ?? 0,
                l.Row.SeverityText, l.Row.SeverityNumber, l.Body, l.Row.ServiceName, l.Row.TraceId, l.Row.SpanId))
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

    private static ToolRows SessionsSearch(StorageSnapshot snapshot, ToolWindow window, string? agentName)
    {
        var candidates = snapshot.Logs
            .Where(static l => l.SessionId is not null)
            .Select(ToSessionCandidate);
        return SessionsSearchTool.BuildRows(candidates, snapshot.Logs.Count, window, agentName);
    }

    private static ToolRows SessionsGet(StorageSnapshot snapshot, ToolWindow window, string sessionId)
    {
        var sessionLogs = new List<SessionLogCandidate>();
        var externalLogs = new List<SessionLogCandidate>();
        foreach (var log in snapshot.Logs)
        {
            if (log.SessionId is null) continue;
            if (string.Equals(log.SessionId, sessionId, StringComparison.Ordinal))
                sessionLogs.Add(ToSessionCandidate(log));
            else
                externalLogs.Add(ToSessionCandidate(log));
        }

        return SessionsGetTool.BuildResult(sessionId, sessionLogs, externalLogs, window);
    }
}
