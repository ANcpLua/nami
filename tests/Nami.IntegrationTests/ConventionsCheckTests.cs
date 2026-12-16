using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;
using Nami.SemanticConventions;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     conventions_check: nami never passes an old state of the conventions off as today's. The expectations about
///     single names quote OpenTelemetry's own files at the pinned commits (registry/source-pins.json).
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class ConventionsCheckTests(TestContext context)
{
    private async Task<JsonElement> CheckAsync(DuckDbStore store, string arguments = "{}")
    {
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var answer = await ToolOracle.AnswerAsync(store, "conventions_check", snapshot, arguments, context.CancellationToken);
        Assert.IsFalse(answer.IsError, answer.Content.GetRawText());
        return answer.Content;
    }

    private static JsonElement[] Names(JsonElement answer) => [.. answer.GetProperty("names").EnumerateArray()];

    private static string? Text(JsonElement row, string member) =>
        row.TryGetProperty(member, out var value) ? value.GetString() : null;

    /// <summary>Names agents know from their training, each gone from the registry in another way.</summary>
    [TestMethod]
    [DataRow("http.method", "attribute", "deprecated", "http.request.method", "1.21.0", DisplayName = "Deprecated in the registry")]
    [DataRow("gen_ai.system", "attribute", "deprecated", "gen_ai.provider.name", "1.37.0", DisplayName = "Moved to another registry")]
    [DataRow("gen_ai.usage.prompt_tokens", "attribute", "deprecated", "gen_ai.usage.input_tokens", "1.27.0", DisplayName = "Moved and renamed")]
    [DataRow("http.server.duration", "metric", "removed", "http.server.request.duration", "1.22.0", DisplayName = "Only in the rename history")]
    [DataRow("messaging.protocol", "attribute", "removed", "network.protocol.name", "1.17.0", DisplayName = "Renamed four times")]
    [DataRow("gen_ai.usage.cache_creation.input_tokens", "attribute", "removed", "gen_ai.usage.cache_write.input_tokens", null, DisplayName = "Only in the GenAI changelog")]
    [DataRow("openai.response.service_tier", "attribute", "removed", "gen_ai.response.service_tier", null, DisplayName = "One of a pair in a changelog sentence")]
    [DataRow("gen_ai.openai.request.service_tier", "attribute", "removed", "gen_ai.request.service_tier", null, DisplayName = "Behind a successor that is gone too")]
    [DataRow("gen_ai.client.token.usage", "metric", "removed", null, null, DisplayName = "Replaced by two names")]
    [DataRow("gen_ai.choice", "event", "deprecated", null, null, DisplayName = "Replaced by an attribute or an event")]
    [DataRow("enduser.id", "attribute", "deprecated", null, null, DisplayName = "An old rename that was taken back")]
    [DataRow("gen_ai.prompt.variable.city", "attribute", "removed", null, "2026-12-15", DisplayName = "Key of a removed template")]
    [DataRow("rpc.grpc.request.metadata.tenant", "attribute", "deprecated", "rpc.request.header.tenant", "1.45.0", DisplayName = "Key of a renamed template")]
    [DataRow("gen_ai.tool.name", "attribute", "current", null, null, DisplayName = "Valid")]
    [DataRow("acme.order.id", null, "unknown", null, null, DisplayName = "Custom")]
    public async Task Name_AnAgentAsksFor_IsJudgedByThePinnedConventions(string name, string? kind, string status,
        string? replacedBy, string? changedIn)
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));

        var row = Assert.ContainsSingle(Names(await CheckAsync(store, new JsonObject { ["names"] = new JsonArray(name) }.ToJsonString())));

        Assert.AreEqual((name, kind, status, replacedBy, changedIn),
            (Text(row, "name"), Text(row, "kind"), Text(row, "status"), Text(row, "replaced_by"), Text(row, "changed_in")));
        if (status is "deprecated" or "removed") Assert.IsNotNull(Text(row, "note"), "what the conventions say about the change");
    }

    /// <summary>The token metric has two successors; the answer quotes the sentence that names both instead of choosing one.</summary>
    [TestMethod]
    public async Task NameWithTwoSuccessors_QuotesTheChangelog()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var row = Assert.ContainsSingle(Names(await CheckAsync(store, """{"names":["gen_ai.client.token.usage"]}""")));
        Assert.Contains("gen_ai.client.inference.operation.input_tokens", Text(row, "note")!);
        Assert.Contains("gen_ai.client.inference.operation.output_tokens", Text(row, "note")!);
    }

    /// <summary>Without names the answer is the work list: what the services still send, where, and how often.</summary>
    [TestMethod]
    public async Task WithoutNames_ListsTheOutdatedNamesTheServicesSent()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(TestData.s_now.AddSeconds(-5));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(time, count: 3, attributes: new JsonArray(
            OtlpData.Attribute("http.method", "GET"), OtlpData.Attribute("http.request.method", "GET"),
            OtlpData.Attribute("acme.order.id", "7"))), context.CancellationToken);
        var withEvent = JsonNode.Parse(OtlpData.Traces(time, offset: 5, service: "payments", exceptionEvent: true))!;
        withEvent["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!["events"]![0]!["attributes"]!.AsArray()
            .Add((JsonNode)OtlpData.Attribute("exception.escaped", "false"));
        await StorageTestData.SeedTraces(store, withEvent.ToJsonString(), context.CancellationToken);
        var metrics = OtlpData.Metrics(time);
        var metricName = JsonNode.Parse(metrics)!["resourceMetrics"]![0]!["scopeMetrics"]![0]!["metrics"]![0]!["name"]!.GetValue<string>();
        await StorageTestData.SeedMetrics(store, metrics.Replace($"\"{metricName}\"", "\"http.server.duration\"", StringComparison.Ordinal),
            context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));

        var answer = await CheckAsync(store);

        Assert.AreEqual(
            "http.method: checkout traces 3 | exception.escaped: payments traces 1 | http.server.duration: checkout metrics 1",
            string.Join(" | ", Names(answer).Select(static row => Text(row, "name") + ": " + string.Join(", ", row.GetProperty("sent_by").EnumerateArray()
                .Select(static use => $"{Text(use, "service")} {Text(use, "signal")} {use.GetProperty("count")}")))));
        Assert.HasCount(1, Names(await CheckAsync(store, """{"service":"payments"}""")));
    }

    /// <summary>
    ///     The doubt grows by itself: nothing but the date changes between the rows, as for a nami nobody has updated.
    /// </summary>
    [TestMethod]
    [DataRow(0, "current", DisplayName = "On the day of the pin")]
    [DataRow(14, "current", DisplayName = "The last trusted day")]
    [DataRow(15, "check_upstream", DisplayName = "One day later")]
    [DataRow(365, "check_upstream", DisplayName = "A year later")]
    public async Task Specification_WithNoKnownSuccessor_IsDoubtedOnceItIsOld(int days, string status)
    {
        var genai = Conventions.Sources.Single(static source => source.Name == "genai");
        Assert.IsNull(genai.NewerRelease, "this test is about age alone");
        var day = new DateTimeOffset(genai.AsOf.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero).AddDays(days);
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(day));

        var state = (await CheckAsync(store)).GetProperty("specifications").EnumerateArray()
            .Single(static specification => Text(specification, "specification") == "genai");

        Assert.AreEqual((status, days), (Text(state, "status"), state.GetProperty("age_days").GetInt32()));
        Assert.AreEqual($"https://github.com/open-telemetry/semantic-conventions-genai/compare/{genai.Commit}...main",
            Text(state, "changes_url"));
    }

    /// <summary>A release after the pinned state makes it superseded at once; the pinned release itself, published a
    /// day after its commit, and an older release do not.</summary>
    [TestMethod]
    [DataRow("v1.46.0", "2026-12-14", ConventionTrust.Superseded, DisplayName = "A newer release")]
    [DataRow("v1.45.0", "2026-11-02", ConventionTrust.Current, DisplayName = "The pinned release")]
    [DataRow("v0.1.0", "2026-10-01", ConventionTrust.Current, DisplayName = "A release before the pinned commit")]
    public void Source_IsSupersededByANewerReleaseOnly(string latest, string released, ConventionTrust expected)
    {
        var source = new ConventionSource("core", "open-telemetry/semantic-conventions", "1.45.0", "fb30ca17", new DateOnly(2026, 11, 1),
            latest, DateOnly.Parse(released, System.Globalization.CultureInfo.InvariantCulture), 45);
        Assert.AreEqual(expected, source.TrustOn(new DateOnly(2026, 12, 16)));
    }

    /// <summary>No answer sends an agent from one outdated name to another.</summary>
    [TestMethod]
    public void EverySuccessor_IsValidToday()
    {
        var names = Conventions.All.ToDictionary(static name => (name.Kind, name.Name));
        var outdated = Conventions.All.Where(static name => !name.IsCurrent).ToArray();
        Assert.IsNotEmpty(outdated);
        foreach (var name in outdated)
        {
            Assert.IsNotNull(name.Note, $"{name.Name} says nothing about its change");
            if (name.ReplacedBy is { } successor) Assert.IsTrue(names[(name.Kind, successor)].IsCurrent, $"{name.Name} -> {successor}");
        }

        foreach (var definition in AttributeCatalog.All) Assert.IsNotNull(Conventions.Attribute(definition.Key), definition.Key);
    }

    /// <summary>traces_get used to call such a key deprecated, or even unknown, and leave the agent alone with that.</summary>
    [TestMethod]
    public async Task TracesGet_OutdatedAttribute_NamesItsSuccessor()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-5)), attributes: new JsonArray(
            OtlpData.Attribute("gen_ai.system", "anthropic"), OtlpData.Attribute("browser.user_agent", "x"),
            OtlpData.Attribute("http.request.method", "GET"))), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        var answer = await ToolOracle.AnswerAsync(store, "traces_get", snapshot,
            """{"trace_id":"00000000000000000000000000000001"}""", context.CancellationToken);

        Assert.AreEqual(
            "browser.user_agent removed user_agent.original | gen_ai.system deprecated gen_ai.provider.name | http.request.method stable | service.name stable",
            string.Join(" | ", answer.Content.GetProperty("trace").GetProperty("root_span").GetProperty("attributes").EnumerateArray()
                .Select(static attribute => $"{Text(attribute, "key")} {Text(attribute, "stability")} {Text(attribute, "replaced_by")}".TrimEnd())));
    }
}
