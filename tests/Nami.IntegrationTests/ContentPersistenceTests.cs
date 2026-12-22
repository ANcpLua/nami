using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     Content is stored as sent (observer's decision, 16 Nov 2026, which reverses finish-line item 5): what a
///     sender captures is decided at the source, not by nami. Each case ingests a span and a log record that carry
///     one content key next to an ordinary key, and reads both back from the store.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class ContentPersistenceTests(TestContext context)
{
    private const string OrdinaryKey = "http.request.method";

    [TestMethod]
    [DataRow("gen_ai.input.messages", ArgumentsDisplayName = "Prompt: gen_ai.input.messages")]
    [DataRow("gen_ai.output.messages", ArgumentsDisplayName = "Response: gen_ai.output.messages")]
    [DataRow("gen_ai.system_instructions", ArgumentsDisplayName = "System prompt: gen_ai.system_instructions")]
    [DataRow("gen_ai.tool.call.arguments", ArgumentsDisplayName = "Tool input: gen_ai.tool.call.arguments")]
    [DataRow("gen_ai.tool.call.result", ArgumentsDisplayName = "Tool output: gen_ai.tool.call.result")]
    [DataRow("gen_ai.tool.definitions", ArgumentsDisplayName = "Tool definitions: gen_ai.tool.definitions")]
    [DataRow("gen_ai.retrieval.documents", ArgumentsDisplayName = "Retrieved documents: gen_ai.retrieval.documents")]
    [DataRow("gen_ai.retrieval.query.text", ArgumentsDisplayName = "Retrieval query: gen_ai.retrieval.query.text")]
    [DataRow("gen_ai.memory.query.text", ArgumentsDisplayName = "Memory query: gen_ai.memory.query.text")]
    [DataRow("gen_ai.memory.records", ArgumentsDisplayName = "Memory records: gen_ai.memory.records")]
    [DataRow("gen_ai.prompt.variables", ArgumentsDisplayName = "Prompt variables: gen_ai.prompt.variables")]
    [DataRow("http.request.body.content", ArgumentsDisplayName = "Request body: http.request.body.content")]
    [DataRow("http.response.body.content", ArgumentsDisplayName = "Response body: http.response.body.content")]
    public async Task Ingest_ContentKey_IsStoredAsSent(string key)
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(TestData.s_now.AddSeconds(-1));
        var content = "CONTENT-OF-" + key;
        var attributes = new JsonArray(OtlpData.Attribute(OrdinaryKey, "POST"), OtlpData.Attribute(key, content));

        await StorageTestData.SeedTraces(store, OtlpData.Traces(time, attributes: attributes), context.CancellationToken);
        await StorageTestData.SeedLogs(store, Logs(time, attributes), clock, context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        var span = Assert.ContainsSingle(snapshot.Spans).AttributesJson!;
        var log = Assert.ContainsSingle(snapshot.Logs).AttributesJson!;
        Assert.Contains("\"" + OrdinaryKey + "\":\"POST\"", span, "the ordinary key is stored");
        Assert.Contains("\"" + OrdinaryKey + "\":\"POST\"", log, "the ordinary key is stored");
        Assert.Contains("\"" + key + "\":\"" + content + "\"", span, "the content key is stored with its value");
        Assert.Contains("\"" + key + "\":\"" + content + "\"", log, "the content key is stored with its value");
    }

    private static string Logs(ulong time, JsonArray attributes) => new JsonObject
    {
        ["resourceLogs"] = new JsonArray(new JsonObject
        {
            ["resource"] = new JsonObject
            {
                ["attributes"] = new JsonArray(OtlpData.Attribute("nami.project.id", "default"),
                    OtlpData.Attribute("service.name", "checkout"))
            },
            ["scopeLogs"] = new JsonArray(new JsonObject
            {
                ["scope"] = new JsonObject { ["name"] = "nami-tests" },
                ["logRecords"] = new JsonArray(new JsonObject
                {
                    ["timeUnixNano"] = time.ToString(CultureInfo.InvariantCulture), ["severityNumber"] = 9,
                    ["body"] = new JsonObject { ["stringValue"] = "turn completed" },
                    ["attributes"] = attributes.DeepClone()
                })
            })
        })
    }.ToJsonString();
}
