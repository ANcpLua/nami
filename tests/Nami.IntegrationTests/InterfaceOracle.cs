using StorageSnapshot = Nami.Collector.Storage.TelemetrySnapshot;
using System.Text.Json;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

/// <summary>
///     <c>interfaces_status</c> counted a second time, in loops over every stored row, for <see cref="ToolOracle" />. The names of the
///     interfaces are written out here as the conventions have them and not taken from <see cref="InterfaceNames" />, so that a mistake in
///     that table or in the statement built from it is a difference between the two answers.
/// </summary>
internal static class InterfaceOracle
{
    private const ulong Hour = 3_600_000_000_000;
    private const ulong Week = 7 * 24 * Hour;

    internal static ToolRows Answer(StorageSnapshot snapshot, ToolWindow window, IReadOnlyList<string>? names, IReadOnlyList<string> splitBy,
        ulong? changedAt)
    {
        var start = TestData.Nanos(window.Start);
        var now = TestData.Nanos(window.End);
        var end = Math.Min(now, window.Watermarks!.GetValueOrDefault("traces", ulong.MaxValue));
        var logged = snapshot.Logs.Where(static log => log.TraceId is not null && log.SpanId is not null && ToolOracle.Severity(log) >= 17)
            .GroupBy(static log => (log.ServiceName ?? "unknown", log.TraceId!, log.SpanId!)).ToDictionary(static logs => logs.Key, static logs => logs
                .OrderBy(static log => ToolValues.EffectiveLogTime(log.TimeUnixNano, log.ObservedTimeUnixNano, log.ReceivedTimeUnixNano))
                .ThenBy(static log => log.LogId, StringComparer.Ordinal).Last());
        var spans = snapshot.Spans.Where(span => span.StartTimeUnixNano < end).ToArray();
        var asked = spans.Where(span => window.Matches(span.ServiceName ?? "unknown") &&
                                        window.MatchesAttributes(span.AttributesJson, span.ResourceJson, span.SessionId)).ToArray();
        var children = spans.Where(static span => span.ParentSpanId is not null).ToLookup(static span => span.TraceId + span.ParentSpanId);
        var byId = spans.ToDictionary(static span => span.TraceId + span.SpanId);

        var interfaces = asked.Where(static span => span.Kind is >= 2 and <= 5 || (span.Kind < 2 && span.ParentSpanId is null))
            .Select(span => (Span: span, Name: NameOf(span), Split: splitBy.Select(key => Raw(span.AttributesJson, key) ?? Raw(span.ResourceJson, key)).ToArray()))
            .GroupBy(static one => string.Join('\u001f', [one.Span.ServiceName ?? "unknown", $"{one.Span.Kind} {one.Name.Protocol}", .. one.Name.Names.Select(Marked), "|", .. one.Split.Select(Marked)]))
            .Select(group => Count([.. group.Select(static one => one.Span)], group.First().Name, group.First().Split)).ToArray();

        var kept = snapshot.Spans.Where(span => window.Matches(span.ServiceName ?? "unknown")).Select(static span => (ulong?)span.StartTimeUnixNano).Min();
        return InterfacesStatusTool.RunFromQuery(new InterfacesStatusQueryResult(
            new SnapshotHandle(snapshot.Id, snapshot.ProjectId, snapshot.CapturedAt, snapshot.Signals, 0), interfaces,
            new InterfacesStatusQuery(default, names, splitBy), kept, KeysOf(asked, names ?? []), changedAt), window);

        bool Failed(SpanStorageRow span) => span.StatusCode == 2 || logged.ContainsKey((span.ServiceName ?? "unknown", span.TraceId, span.SpanId));

        InterfaceCandidate Count(SpanStorageRow[] operations, (int Protocol, string?[] Names) name, string?[] split)
        {
            operations = [.. operations.OrderBy(static span => span.StartTimeUnixNano).ThenBy(static span => span.TraceId, StringComparer.Ordinal)
                .ThenBy(static span => span.SpanId, StringComparer.Ordinal)];
            var latest = operations[^1];
            var lastSuccess = operations.LastOrDefault(span => !Failed(span))?.StartTimeUnixNano;
            var run = operations.Where(span => Failed(span) && span.StartTimeUnixNano > (lastSuccess ?? 0)).ToArray();
            var from = Math.Min(start, run.Length > 0 ? Math.Min(run[0].StartTimeUnixNano, latest.StartTimeUnixNano) : latest.StartTimeUnixNano);
            var recent = operations.Where(span => span.StartTimeUnixNano >= from).ToArray();
            var pauses = operations.Zip(operations.Skip(1), static (one, next) => next.StartTimeUnixNano - one.StartTimeUnixNano)
                .OrderDescending().Take(3).ToArray();
            var latestEnd = operations.Max(static span => span.EndTimeUnixNano);
            var weekBefore = operations.Where(span => span.StartTimeUnixNano + Week > latestEnd && span.StartTimeUnixNano + Week < now).ToArray();
            return new InterfaceCandidate(latest.ServiceName ?? "unknown", latest.Kind, name.Protocol, name.Names, split, latest.Name, from,
                operations[0].StartTimeUnixNano, latest.StartTimeUnixNano, latestEnd,
                recent.Length, recent.Count(Failed), operations.Length, operations.Count(Failed),
                operations.Count(span => span.StartTimeUnixNano >= start && !Failed(span)), lastSuccess,
                operations.LastOrDefault(Failed)?.StartTimeUnixNano, run.Length > 0 ? run[0].StartTimeUnixNano : null, run.Length,
                Durations(recent), Durations(operations[..^recent.Length]), pauses, weekBefore.Length,
                weekBefore.Select(span => (span.StartTimeUnixNano + Week - latestEnd) / Hour).Distinct().Count(),
                operations.LastOrDefault(Failed) is { } failure ? FailureOf(failure) : null, EndsOf(operations, from),
                latest.TraceId, latest.Kind < 2 ? KeysThatVary(operations) : [], changedAt is { } change ? Around(operations, change) : null);
        }

        InterfaceAroundChange Around(SpanStorageRow[] operations, ulong change)
        {
            var (before, after) = (operations.Where(span => span.StartTimeUnixNano < change).ToArray(), operations.Where(span => span.StartTimeUnixNano >= change).ToArray());
            var inARow = before.Reverse().TakeWhile(Failed).Reverse().ToArray();
            var inWindow = before.Where(span => span.StartTimeUnixNano >= start).ToArray();
            var longest = inWindow.Where(Failed).Concat(inARow).Select(static span => span.DurationNs).DefaultIfEmpty().Max();
            return new InterfaceAroundChange(inWindow.Length, inWindow.Count(Failed), inARow.Length, inARow.Length == 0 ? null : inARow[0].StartTimeUnixNano,
                after.Length, after.Count(Failed), after.Count(span => !Failed(span) && span.StartTimeUnixNano + longest >= end));
        }

        ulong[]? Durations(SpanStorageRow[] operations)
        {
            var took = operations.Where(span => !Failed(span)).Select(static span => span.DurationNs).Order().ToArray();
            // The first value that this share of all of them does not exceed.
            return took.Length == 0 ? null : [At(1, 4), At(1, 2), At(3, 4), took[^1]];
            ulong At(int part, int of) => took[((took.Length * part) + of - 1) / of - 1];
        }

        InterfaceFailure FailureOf(SpanStorageRow span)
        {
            var exception = SpanChildStorage.DeserializeEvents(span.EventsJson)?.LastOrDefault(static one => one.Name == "exception")?.AttributesJson;
            var log = logged.GetValueOrDefault((span.ServiceName ?? "unknown", span.TraceId, span.SpanId));
            var text = ToolValues.Body(log?.Body);
            return new InterfaceFailure(span.TraceId, span.StatusCode == 2, span.StatusMessage, span.AttributesJson ?? "{}", exception ?? "{}",
                log is null ? null : log.AttributesJson ?? "{}", log is null ? null : text[..Math.Min(text.Length, 1024)]);
        }

        InterfaceOtherEnd[] EndsOf(SpanStorageRow[] operations, ulong from)
        {
            var met = new List<(string Service, bool Recent, bool FailedHere, bool Failed, ulong Took)>();
            foreach (var span in operations)
            {
                var recent = span.StartTimeUnixNano >= from;
                if (span.Kind is 3 or 4)
                {
                    foreach (var answered in children[span.TraceId + span.SpanId].Where(other => other.Kind == (span.Kind == 3 ? 2 : 5)).GroupBy(static other => other.ServiceName ?? "unknown"))
                        met.Add((answered.Key, recent, Failed(span), answered.Any(Failed), answered.Max(static other => other.DurationNs)));
                }
                else if (span.Kind is 2 or 5 && span.ParentSpanId is not null && byId.GetValueOrDefault(span.TraceId + span.ParentSpanId) is { } caller &&
                         caller.Kind == (span.Kind == 2 ? 3 : 4))
                {
                    met.Add((caller.ServiceName ?? "unknown", recent, Failed(span), Failed(caller), caller.DurationNs));
                }
            }

            return
            [
                .. met.GroupBy(static one => one.Service).OrderByDescending(static ends => ends.Count(static one => one.Recent)).ThenByDescending(static ends => ends.Count())
                    .ThenBy(static ends => ends.Key, StringComparer.Ordinal).Take(5).Select(static ends =>
                    {
                        var recent = ends.Where(static one => one.Recent).ToArray();
                        return new InterfaceOtherEnd(ends.Key, recent.Length, recent.Count(static one => one.Failed), recent.Count(static one => one.FailedHere),
                            recent.Length == 0 ? null : recent.Select(static one => one.Took).Order().ElementAt(((recent.Length + 1) / 2) - 1));
                    }).OrderByDescending(static end => end.Operations).ThenBy(static end => end.Service, StringComparer.Ordinal)
            ];
        }
    }

    /// <summary>The protocol of a span, by its place in <see cref="InterfaceNames.Protocols" />, and what names its interface.</summary>
    private static (int Protocol, string?[] Names) NameOf(SpanStorageRow span)
    {
        var (server, client, producer, consumer) = (span.Kind == 2, span.Kind == 3, span.Kind == 4, span.Kind == 5);
        var address = Sent("server.address", "net.peer.name");
        var port = Sent("server.port", "net.peer.port");
        if (client && Sent("db.system.name", "db.system") is { } database)
            return (1, [database, Sent("db.namespace", "db.elasticsearch.cluster.name", "db.name"), address, port]);
        if ((client || producer || consumer) && Sent("messaging.system.name", "messaging.system") is { } broker)
        {
            var template = Sent("messaging.destination.template");
            return (consumer ? 3 : 2,
            [
                broker, Sent("messaging.operation.name"), template, template is null ? Sent("messaging.destination.name") : null,
                Sent("messaging.consumer.group.name", "messaging.eventhubs.consumer.group", "messaging.kafka.consumer.group"),
                Sent("messaging.destination.subscription.name", "messaging.servicebus.destination.subscription_name")
            ]);
        }

        if ((client || server) && Sent("rpc.system.name", "rpc.system") is { } remote)
        {
            var method = Sent("rpc.method");
            if (method?.Contains('/') == false && Sent("rpc.service") is { } service) method = service + "/" + method;
            return client ? (4, [remote, method, address, port]) : (5, [remote, method]);
        }

        if ((client || server) && Sent("http.request.method", "http.method") is { } verb)
            return client ? (6, [verb, Sent("url.template"), address, port]) : (7, [verb, Sent("http.route")]);
        return client || producer ? (0, [span.Name, Sent("server.service.name", "service.peer.name", "peer.service"), address, port]) : (0, [span.Name]);

        string? Sent(params string[] keys) => keys.Select(key => Text(span.AttributesJson, key)).FirstOrDefault(static text => text is not null);
    }

    private static Dictionary<string, IReadOnlyList<string>> KeysOf(SpanStorageRow[] spans, IReadOnlyList<string> names)
    {
        var keys = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var held = spans.Select(span => (Span: span, Keys: Texts(span).Where(pair => pair.Text.ToLowerInvariant().Contains(name.ToLowerInvariant(), StringComparison.Ordinal))
                    .Select(static pair => pair.Key).ToArray())).Where(static one => one.Keys.Length > 0)
                .OrderByDescending(static one => one.Span.StartTimeUnixNano).ThenBy(static one => one.Span.TraceId, StringComparer.Ordinal)
                .ThenBy(static one => one.Span.SpanId, StringComparer.Ordinal).Take(1000).SelectMany(static one => one.Keys)
                .GroupBy(static key => key).OrderByDescending(static same => same.Count()).ThenBy(static same => same.Key, StringComparer.Ordinal)
                .Take(5).Select(static same => same.Key).ToArray();
            if (held.Length > 0) keys[name] = held;
        }

        return keys;

        static IEnumerable<(string Key, string Text)> Texts(SpanStorageRow span)
        {
            yield return ("span.name", span.Name);
            foreach (var json in new[] { span.AttributesJson, span.ResourceJson })
            {
                if (json is null) continue;
                using var document = JsonDocument.Parse(json);
                foreach (var pair in document.RootElement.EnumerateObject())
                    if (TextOf(pair.Value, throughValue: false) is { } text) yield return (pair.Name, text);
            }
        }
    }

    private static string[] KeysThatVary(SpanStorageRow[] operations) =>
    [
        .. operations.Where(static span => span.AttributesJson is not null).SelectMany(static span => JsonDocument.Parse(span.AttributesJson!).RootElement.EnumerateObject())
            .GroupBy(static pair => pair.Name).Select(static pairs => (Key: pairs.Key, Carried: pairs.Count(), Different: pairs.Select(static pair => pair.Value.GetRawText()).Distinct().Count()))
            .Where(static one => one.Different >= 2 && one.Carried >= 2 * one.Different).OrderByDescending(static one => one.Carried)
            .ThenByDescending(static one => one.Different).ThenBy(static one => one.Key, StringComparer.Ordinal).Take(5).Select(static one => one.Key)
    ];

    private static string Marked(string? text) => text is null ? "-" : "+" + text;

    private static string? Raw(string? json, string key)
    {
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(key, out var value) ? value.GetRawText() : null;
    }

    private static string? Text(string? json, string key)
    {
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(key, out var value) ? TextOf(value, throughValue: true) : null;
    }

    // The store keeps a number as an object that has its text in value.
    private static string? TextOf(JsonElement value, bool throughValue) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Object when throughValue && value.TryGetProperty("value", out var number) => TextOf(number, throughValue: false),
        _ => value.GetRawText()
    };
}
