using System.Security.Cryptography;
using System.Text;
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
    [DataRow("http.method", "attribute", "deprecated", "http.request.method", "1.21.0", ArgumentsDisplayName = "Deprecated in the registry")]
    [DataRow("gen_ai.system", "attribute", "deprecated", "gen_ai.provider.name", "1.37.0", ArgumentsDisplayName = "Moved to another registry")]
    [DataRow("gen_ai.usage.prompt_tokens", "attribute", "deprecated", "gen_ai.usage.input_tokens", "1.27.0", ArgumentsDisplayName = "Moved and renamed")]
    [DataRow("http.server.duration", "metric", "removed", "http.server.request.duration", "1.22.0", ArgumentsDisplayName = "Only in the rename history")]
    [DataRow("messaging.protocol", "attribute", "removed", "network.protocol.name", "1.17.0", ArgumentsDisplayName = "Renamed four times")]
    [DataRow("gen_ai.usage.cache_creation.input_tokens", "attribute", "removed", "gen_ai.usage.cache_write.input_tokens", null, ArgumentsDisplayName = "Only in the GenAI changelog")]
    [DataRow("openai.response.service_tier", "attribute", "removed", "gen_ai.response.service_tier", null, ArgumentsDisplayName = "One of a pair in a changelog sentence")]
    [DataRow("gen_ai.openai.request.service_tier", "attribute", "removed", "gen_ai.request.service_tier", null, ArgumentsDisplayName = "Behind a successor that is gone too")]
    [DataRow("gen_ai.client.token.usage", "metric", "removed", null, null, ArgumentsDisplayName = "Replaced by two names")]
    [DataRow("gen_ai.choice", "event", "deprecated", null, null, ArgumentsDisplayName = "Replaced by an attribute or an event")]
    [DataRow("enduser.id", "attribute", "deprecated", null, null, ArgumentsDisplayName = "An old rename that was taken back")]
    [DataRow("gen_ai.prompt.variable.city", "attribute", "removed", null, "2026-12-15", ArgumentsDisplayName = "Key of a removed template")]
    [DataRow("rpc.grpc.request.metadata.tenant", "attribute", "deprecated", "rpc.request.header.tenant", "1.45.0", ArgumentsDisplayName = "Key of a renamed template")]
    [DataRow("gen_ai.tool.name", "attribute", "current", null, null, ArgumentsDisplayName = "Valid")]
    [DataRow("acme.order.id", null, "unknown", null, null, ArgumentsDisplayName = "Custom")]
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

    [TestMethod]
    public async Task ANameSentEquallyOften_ListsItsSendersByServiceThenSignal()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(TestData.s_now.AddSeconds(-5));
        await StorageTestData.SeedTraces(store, WithAnOutdatedKey(OtlpData.Traces(time, service: "shop")), context.CancellationToken);
        await StorageTestData.SeedMetrics(store, WithAnOutdatedKey(OtlpData.Metrics(time, service: "shop")), context.CancellationToken);
        await StorageTestData.SeedLogs(store, WithAnOutdatedKey(OtlpData.Logs(time, service: "checkout")), clock, context.CancellationToken);
        await StorageTestData.SeedMetrics(store, WithAnOutdatedKey(OtlpData.Metrics(time, service: "checkout")), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.AreEqual("checkout logs, checkout metrics, shop metrics, shop traces",
            string.Join(", ", Assert.ContainsSingle(Names(await CheckAsync(store))).GetProperty("sent_by").EnumerateArray()
                .Select(static use => $"{Text(use, "service")} {Text(use, "signal")}")));

        static string WithAnOutdatedKey(string export) => export.Replace("""{"key":"service.name",""",
            """{"key":"deployment.environment","value":{"stringValue":"prod"}},{"key":"service.name",""", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task AServiceNamedLikeTheHashOfALongOne_KeepsItsNamesApart()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(TestData.s_now.AddSeconds(-5));
        var longName = new string('s', 100);
        var itsHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(longName)));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(time, service: longName,
            attributes: new JsonArray(OtlpData.Attribute("http.method", "GET"))), context.CancellationToken);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(time, offset: 1, service: itsHash,
            attributes: new JsonArray(OtlpData.Attribute("gen_ai.system", "anthropic"))), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.AreEqual($"gen_ai.system {itsHash}, http.method {longName}", string.Join(", ", Names(await CheckAsync(store))
            .Select(static row => $"{Text(row, "name")} {Text(Assert.ContainsSingle(row.GetProperty("sent_by").EnumerateArray().ToArray()), "service")}")));
    }

    /// <summary>An empty work list means something only with the number of names that were looked at.</summary>
    [TestMethod]
    public async Task CheckedCount_IsTheNumberOfDistinctNamesLookedAt()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        Assert.AreEqual(0, (await CheckAsync(store)).GetProperty("checked_count").GetInt32());

        var time = TestData.Nanos(TestData.s_now.AddSeconds(-5));
        var attributes = new JsonArray(OtlpData.Attribute("http.request.method", "GET"));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(time, count: 3, attributes: attributes), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var clean = await CheckAsync(store);
        Assert.IsEmpty(Names(clean));
        var resourceAndSpanNames = clean.GetProperty("checked_count").GetInt32();
        Assert.IsGreaterThan(0, resourceAndSpanNames);

        // One new attribute from a second service and one metric name; what both services share counts once.
        attributes.Add((JsonNode)OtlpData.Attribute("http.method", "GET"));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(time, offset: 5, attributes: attributes), context.CancellationToken);
        await StorageTestData.SeedMetrics(store, OtlpData.Metrics(time), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var mixed = await CheckAsync(store);
        Assert.HasCount(1, Names(mixed));
        Assert.AreEqual(resourceAndSpanNames + 2, mixed.GetProperty("checked_count").GetInt32());

        Assert.AreEqual(2, (await CheckAsync(store, """{"names":["http.method","acme.order.id","http.method"]}"""))
            .GetProperty("checked_count").GetInt32());
    }

    /// <summary>
    ///     The doubt grows by itself: nothing but the date changes between the rows, as for a nami nobody has updated.
    ///     The source is built here, so the next GenAI release, which registry/upstream.json will learn of, changes nothing.
    /// </summary>
    [TestMethod]
    [DataRow(0, ConventionTrust.Current, ArgumentsDisplayName = "On the day of the pin")]
    [DataRow(14, ConventionTrust.Current, ArgumentsDisplayName = "The last trusted day")]
    [DataRow(15, ConventionTrust.CheckUpstream, ArgumentsDisplayName = "One day after the last trusted day")]
    [DataRow(365, ConventionTrust.CheckUpstream, ArgumentsDisplayName = "A year later")]
    public void Source_WithNoNewerRelease_IsDoubtedOnceItIsOld(int days, ConventionTrust expected)
    {
        var pinned = new DateOnly(2026, 12, 15);
        var source = new ConventionSource("genai", "open-telemetry/semantic-conventions-genai", "0.2.0-unreleased",
            "c88deb2806025eff4778cf9e5ab09994072f0c47", pinned, "v0.1.0", new DateOnly(2026, 11, 21), 14);
        Assert.IsNull(source.NewerRelease, "this test is about age alone");

        Assert.AreEqual((days, expected), (source.AgeOn(pinned.AddDays(days)), source.TrustOn(pinned.AddDays(days))));
        Assert.AreEqual("https://github.com/open-telemetry/semantic-conventions-genai/compare/c88deb280602...main", source.ChangesUrl);
    }

    /// <summary>The answer states what its sources say on the day of the snapshot, whatever upstream.json holds.</summary>
    [TestMethod]
    [DataRow(0, ArgumentsDisplayName = "On the day of the pin")]
    [DataRow(15, ArgumentsDisplayName = "One day after the GenAI trust")]
    [DataRow(365, ArgumentsDisplayName = "A year later")]
    public async Task Specifications_StateWhatTheirSourceSaysOnTheDay(int days)
    {
        foreach (var source in Conventions.Sources)
        {
            var day = new DateTimeOffset(source.AsOf.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero).AddDays(days);
            await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(day));

            var state = (await CheckAsync(store)).GetProperty("specifications").EnumerateArray()
                .Single(specification => Text(specification, "specification") == source.Name);

            var expected = source.TrustOn(DateOnly.FromDateTime(day.UtcDateTime)) switch
            {
                ConventionTrust.Superseded => "superseded",
                ConventionTrust.CheckUpstream => "check_upstream",
                _ => "current"
            };
            Assert.AreEqual((expected, days, source.ChangesUrl),
                (Text(state, "status"), state.GetProperty("age_days").GetInt32(), Text(state, "changes_url")), source.Name);
        }
    }

    /// <summary>The smallest answer keeps the age of the conventions on every page, and no asked name gets lost.</summary>
    [TestMethod]
    public async Task SmallestPages_CarryTheAgeOnEveryPage_AndEveryName()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        string[] asked = ["acme.order.id", "gen_ai.system", "gen_ai.tool.name", "gen_ai.usage.prompt_tokens", "http.method",
            "http.server.duration", "messaging.protocol", "openai.response.service_tier"];
        var input = new JsonObject
        {
            ["names"] = new JsonArray([.. asked.Select(static name => (JsonNode)name)]),
            ["fields"] = new JsonArray("name", "status", "replaced_by"),
            ["max_bytes"] = 1024
        };
        // A cursor belongs to the snapshot of the first page, so every page is asked of that one.
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var seen = new List<string>();
        for (var page = 1; ; page++)
        {
            if (page > asked.Length * 4) Assert.Fail("the pages do not end");
            var result = await ToolOracle.AnswerAsync(store, "conventions_check", snapshot, input.ToJsonString(), context.CancellationToken);
            Assert.IsFalse(result.IsError, result.Content.GetRawText());
            var answer = result.Content;
            Assert.AreEqual(2, answer.GetProperty("specifications").GetArrayLength(), $"page {page} states the age");
            var rows = Names(answer);
            Assert.IsNotEmpty(rows, $"page {page} holds a name");
            seen.AddRange(rows.Select(static row => Text(row, "name")!));
            if (!answer.TryGetProperty("next_cursor", out var cursor) || cursor.ValueKind != JsonValueKind.String) break;
            input["cursor"] = cursor.GetString();
        }

        Assert.AreSequenceEqual(asked, seen.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>A release after the pinned state makes it superseded at once; the pinned release itself, published a
    /// day after its commit, and an older release do not.</summary>
    [TestMethod]
    [DataRow("v1.46.0", "2026-12-14", ConventionTrust.Superseded, ArgumentsDisplayName = "A newer release")]
    [DataRow("v1.45.0", "2026-11-02", ConventionTrust.Current, ArgumentsDisplayName = "The pinned release")]
    [DataRow("v0.1.0", "2026-10-01", ConventionTrust.Current, ArgumentsDisplayName = "A release before the pinned commit")]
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

    /// <summary>
    ///     traces_get names each key that is not stable once, with its successor where there is one, and lists no stable
    ///     one: neither http.request.method on the span nor service.name on the resource.
    /// </summary>
    [TestMethod]
    public async Task TracesGet_KeysThatAreNotStable_AreNamedOnceWithTheirSuccessor()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-5)), attributes: new JsonArray(
            OtlpData.Attribute("gen_ai.system", "anthropic"), OtlpData.Attribute("browser.user_agent", "x"),
            OtlpData.Attribute("acme.custom", "x"), OtlpData.Attribute("gen_ai.agent.name", "x"), OtlpData.Attribute("http.request.method", "GET"))), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        var answer = await ToolOracle.AnswerAsync(store, "traces_get", snapshot,
            """{"trace_id":"00000000000000000000000000000001"}""", context.CancellationToken);

        Assert.AreEqual(
            """{"deprecated":[{"key":"gen_ai.system","replaced_by":"gen_ai.provider.name"}],"removed":[{"key":"browser.user_agent","replaced_by":"user_agent.original"}],"unknown":["acme.custom"],"development":["nami.project.id","gen_ai.agent.name"]}""",
            answer.Content.GetProperty("trace").GetProperty("convention_status").GetRawText());
    }

    [TestMethod]
    public async Task ConventionsCheck_MetricScopeAttributes_ReportedInUnfilteredAndAmbiguousFilteredQueries()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var pointTime = TestData.Nanos(TestData.s_now.AddSeconds(-5));
        await store.InsertMetricsAsync([
            new MetricSeriesRow
            {
                ProjectId = "default",
                SeriesId = "metric-scope-series",
                MetricName = "checkout.latency",
                MetricKind = 1,
                Temporality = 2,
                IsMonotonic = 0,
                ServiceName = "checkout",
                ResourceJson = """{"service.name":"checkout"}""",
                AttributesJson = """{"tags":["a","b"]}""",
                ScopeName = "Checkout.Metrics",
                ScopeAttributesJson = """{"gen_ai.system":"anthropic","acme.scope_custom":"v1"}""",
                FirstSeenUnixNano = pointTime,
                LastSeenUnixNano = pointTime,
                InstrumentId = "inst-scope"
            }
        ], [
            new MetricObservationRow
            {
                ProjectId = "default",
                SeriesId = "metric-scope-series",
                ObservationId = "obs-scope-1",
                MeasurementId = "meas-scope-1",
                TimeUnixNano = pointTime,
                DataJson = """{"kind":"gauge","data":{"value":{"kind":"double","value":1}}}""",
                ExemplarsJson = "[]"
            }
        ], context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        foreach (var input in new[]
                 {
                     """{"service":"checkout","names":["gen_ai.system","acme.scope_custom"]}""",
                     """{"service":"checkout","names":["gen_ai.system","acme.scope_custom"],"attributes":[{"key":"tags","value":"[\"a\",\"b\"]"}]}"""
                 })
        {
            var answer = await ToolOracle.AnswerAsync(store, "conventions_check", snapshot, input,
                context.CancellationToken);
            var byName = answer.Content.GetProperty("names").EnumerateArray()
                .ToDictionary(static n => n.GetProperty("name").GetString()!);
            Assert.AreEqual("deprecated", byName["gen_ai.system"].GetProperty("status").GetString(), input);
            Assert.AreEqual("unknown", byName["acme.scope_custom"].GetProperty("status").GetString(), input);
        }
    }
}
