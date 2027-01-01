using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>What programs sent up to <paramref name="now" />, a span at a time.</summary>
internal sealed class Sent(DateTimeOffset now)
{
    private readonly List<(string Service, JsonObject Record)> _spans = [];
    private readonly List<(string Service, JsonObject Record)> _logs = [];

    /// <returns>The trace and span id, for a child or a log record.</returns>
    internal string Span(string service, int kind, string name, DateTimeOffset at, double took = 10, bool failed = false, string? error = null,
        string? parent = null, params (string Key, object Value)[] attributes)
    {
        var number = _spans.Count + 1;
        var trace = parent?[..32] ?? number.ToString("x32", CultureInfo.InvariantCulture);
        var span = new JsonObject
        {
            ["traceId"] = trace, ["spanId"] = number.ToString("x16", CultureInfo.InvariantCulture), ["name"] = name, ["kind"] = kind,
            ["startTimeUnixNano"] = Nanos(at), ["endTimeUnixNano"] = Nanos(at.AddMilliseconds(took)), ["status"] = new JsonObject { ["code"] = failed ? 2 : 0 },
            ["attributes"] = Attributes(error is null ? attributes : [.. attributes, ("error.type", error)])
        };
        if (parent is not null) span["parentSpanId"] = parent[32..];
        _spans.Add((service, span));
        return trace + number.ToString("x16", CultureInfo.InvariantCulture);
    }

    internal void Log(string service, string? span, DateTimeOffset at, int severity, string severityText, string body, params (string Key, object Value)[] attributes)
    {
        var record = new JsonObject
        {
            ["timeUnixNano"] = Nanos(at), ["severityNumber"] = severity, ["severityText"] = severityText,
            ["body"] = new JsonObject { ["stringValue"] = body }, ["attributes"] = Attributes(attributes)
        };
        if (span is not null) (record["traceId"], record["spanId"]) = (span[..32], span[32..]);
        _logs.Add((service, record));
    }

    internal async Task<DuckDbStore> StoreAsync(CancellationToken token)
    {
        var clock = new FakeTimeProvider(now);
        var store = new DuckDbStore(":memory:", timeProvider: clock);
        if (_spans.Count > 0) await StorageTestData.SeedTraces(store, Request("resourceSpans", "scopeSpans", "spans", _spans), token);
        if (_logs.Count > 0) await StorageTestData.SeedLogs(store, Request("resourceLogs", "scopeLogs", "logRecords", _logs), clock, token);
        return store;
    }

    private static string Request(string resources, string scopes, string records, List<(string Service, JsonObject Record)> sent) => new JsonObject
    {
        [resources] = new JsonArray([.. sent.GroupBy(static one => one.Service).Select(program => (JsonNode)new JsonObject
        {
            ["resource"] = new JsonObject { ["attributes"] = Attributes([("service.name", program.Key), ("site", "north")]) },
            [scopes] = new JsonArray(new JsonObject { [records] = new JsonArray([.. program.Select(static one => one.Record.DeepClone())]) })
        })])
    }.ToJsonString();

    private static JsonArray Attributes((string Key, object Value)[] attributes) => new([.. attributes.Select(static pair =>
        (JsonNode)new JsonObject { ["key"] = pair.Key, ["value"] = Value(pair.Value) })]);

    private static JsonObject Value(object value) => value switch
    {
        double share => new JsonObject { ["doubleValue"] = share },
        int number => new JsonObject { ["intValue"] = number.ToString(CultureInfo.InvariantCulture) },
        string[] list => new JsonObject { ["arrayValue"] = new JsonObject { ["values"] = new JsonArray([.. list.Select(static text => (JsonNode)Value(text))]) } },
        _ => new JsonObject { ["stringValue"] = (string)value }
    };

    private static string Nanos(DateTimeOffset at) => TestData.Nanos(at).ToString(CultureInfo.InvariantCulture);
}
