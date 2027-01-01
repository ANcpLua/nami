using StorageSnapshot = Nami.Collector.Storage.TelemetrySnapshot;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Common;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
[DependsOn(typeof(IngestStoreTests), nameof(IngestStoreTests.Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
public sealed class ToolContractTests(TestContext context)
{
    private static readonly string[] s_signals = ["traces", "metrics", "logs"];

    /// <summary>The product's answer on the snapshot, after the oracle gave the same one (ToolOracle.cs).</summary>
    private Task<ToolRunResult> RunAsync(DuckDbStore store, string name, StorageSnapshot snapshot, string json = "{}") =>
        ToolOracle.AnswerAsync(store, name, snapshot, json, context.CancellationToken);

    private async Task<StorageSnapshot> SeedAll(DuckDbStore store, FakeTimeProvider clock)
    {
        var time = TestData.Nanos(TestData.s_now.AddSeconds(-5));
        var tracePayload = JsonNode.Parse(OtlpData.Traces(time, error: true, exceptionEvent: true))!;
        tracePayload["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray()
            .Add((JsonNode)OtlpData.Attribute("service.version", "1.0.0"));
        await StorageTestData.SeedTraces(store, tracePayload.ToJsonString(), context.CancellationToken);
        await StorageTestData.SeedLogs(store,
            OtlpData.Logs(time, exception: true, trace: 1.ToString("x32", CultureInfo.InvariantCulture),
                span: 1.ToString("x16", CultureInfo.InvariantCulture)), clock, context.CancellationToken);
        await StorageTestData.SeedMetrics(store, OtlpData.Metrics(time), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        return await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
    }

    /// <summary>
    ///     Where nothing has arrived there is no service to name, and the answer says so of every signal. Until 2026-12-23 it
    ///     listed a service called unknown, which Claude repeated and gave advice about.
    /// </summary>
    [TestMethod]
    public async Task SourcesStatus_NothingArrived_NamesNoServiceAndEverySignalAsUnobserved()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var result = await RunAsync(store, "sources_status", await store.ReadSnapshotAsync("default", ct: context.CancellationToken));
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        Assert.AreEqual(0, result.Content.GetProperty("services").GetArrayLength());
        var freshness = result.Content.GetProperty("freshness");
        Assert.AreSequenceEqual(s_signals,
            freshness.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());
        Assert.AreEqual(JsonValueKind.Null, freshness.GetProperty("watermark").ValueKind);
        Assert.IsFalse(freshness.GetProperty("complete").GetBoolean());
    }

    /// <summary>
    ///     The contract's duration has no fraction: 2.5 s after the last trace arrived, with a window of 1.5 s, the
    ///     silence is PT2S for the signal that was seen and PT1S, the whole seconds of the window, for the others.
    /// </summary>
    [TestMethod]
    public async Task SourcesStatus_SilentForAFractionOfASecond_ReportsWholeSeconds()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now)),
            context.CancellationToken);
        clock.Advance(TimeSpan.FromMilliseconds(2500));
        var result = await RunAsync(store, "sources_status", await store.ReadSnapshotAsync("default", ct: context.CancellationToken),
            "{\"since\":\"-1.5s\"}");
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        var silentFor = result.Content.GetProperty("services")[0].GetProperty("signals").EnumerateArray()
            .ToDictionary(static signal => signal.GetProperty("signal").GetString()!, static signal =>
                signal.GetProperty("kind").GetString() + " " + signal.GetProperty("silent_for").GetString());
        Assert.AreEqual("silent PT2S", silentFor["traces"]);
        Assert.AreEqual("silent PT1S", silentFor["metrics"]);
        Assert.AreEqual("silent PT1S", silentFor["logs"]);
    }

    [TestMethod]
    public async Task SourcesStatus_OneSignalSeen_OthersSilent()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedLogs(store, OtlpData.Logs(TestData.Nanos(TestData.s_now.AddSeconds(-2))), clock,
            context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var result = await RunAsync(store, "sources_status", await store.ReadSnapshotAsync("default", ct: context.CancellationToken));
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        var service = Assert.ContainsSingle(result.Content.GetProperty("services").EnumerateArray().ToArray());
        Assert.AreEqual("checkout", service.GetProperty("service").GetString());
        var signals = service.GetProperty("signals").EnumerateArray().ToArray();
        Assert.AreSequenceEqual(s_signals, signals.Select(static s => s.GetProperty("signal").GetString()).ToArray());
        var logs = signals.Single(static s => s.GetProperty("signal").GetString() == "logs");
        Assert.AreEqual("active", logs.GetProperty("kind").GetString());
        Assert.AreEqual(TestData.s_now,
            DateTimeOffset.Parse(logs.GetProperty("last_seen").GetString()!, CultureInfo.InvariantCulture));
        Assert.IsFalse(logs.TryGetProperty("silent_for", out _), logs.GetRawText());
        // Each other signal is named: an entry that is missing would read as nothing to report, not as silence.
        foreach (var signal in signals.Where(static s => s.GetProperty("signal").GetString() != "logs"))
            AssertSilentForTheWindow(signal);
    }

    /// <summary>If the host clock steps backward after an export, a recently seen signal stays active instead of flipping to silent with null last_seen.</summary>
    [TestMethod]
    public async Task SourcesStatus_BackwardClockStep_KeepsSignalActive()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-2))),
            context.CancellationToken);
        clock.AdjustTime(TestData.s_now.AddMinutes(-10));

        var result = await RunAsync(store, "sources_status", await store.ReadSnapshotAsync("default", ct: context.CancellationToken));
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        var traces = result.Content.GetProperty("services")[0].GetProperty("signals").EnumerateArray()
            .Single(static s => s.GetProperty("signal").GetString() == "traces");

        Assert.AreEqual("active", traces.GetProperty("kind").GetString(), traces.GetRawText());
        Assert.AreEqual(TestData.s_now,
            DateTimeOffset.Parse(traces.GetProperty("last_seen").GetString()!, CultureInfo.InvariantCulture));
    }

    /// <summary>A signal that was never received: silent, without a last receipt, for the whole default window.</summary>
    private static void AssertSilentForTheWindow(JsonElement signal)
    {
        Assert.AreEqual("silent", signal.GetProperty("kind").GetString(), signal.GetRawText());
        Assert.IsFalse(signal.TryGetProperty("last_seen", out _), signal.GetRawText());
        Assert.AreEqual("PT1H", signal.GetProperty("silent_for").GetString(), signal.GetRawText());
    }

    [TestMethod]
    [DataRow("sources_status")]
    [DataRow("errors_recent")]
    [DataRow("traces_get")]
    [DataRow("traces_slowest")]
    [DataRow("logs_search")]
    [DataRow("changes_recent")]
    [DataRow("conventions_check")]
    [DataRow("instrumentation_status")]
    [DataRow("interfaces_status")]
    public async Task AnyTool_SameSnapshot_ByteIdentical(string name)
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var snapshot = await SeedAll(store, clock);
        var args = name switch
        {
            "traces_get" => "{\"trace_id\":\"" + 1.ToString("x32", CultureInfo.InvariantCulture) + "\"}",
            "logs_search" => "{\"query\":\"accepted\"}",
            "instrumentation_status" => "{\"service\":\"checkout\"}",
            _ => "{}"
        };
        var first = await RunAsync(store, name, snapshot, args);
        var second = await RunAsync(store, name, snapshot, args);
        Assert.IsFalse(first.IsError);
        Assert.AreEqual(first.Content.GetRawText(), second.Content.GetRawText());
    }

    [TestMethod]
    [DataRow("sources_status")]
    [DataRow("errors_recent")]
    [DataRow("traces_get")]
    [DataRow("traces_slowest")]
    [DataRow("logs_search")]
    [DataRow("changes_recent")]
    [DataRow("conventions_check")]
    [DataRow("instrumentation_status")]
    [DataRow("interfaces_status")]
    public async Task AnyTool_AfterRestart_SameAnswer(string name)
    {
        var path = Path.Combine(
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            "restart.duckdb");
        var clock = new FakeTimeProvider(TestData.s_now);
        string id;
        string before;
        var args = name switch
        {
            "traces_get" => "{\"trace_id\":\"" + 1.ToString("x32", CultureInfo.InvariantCulture) + "\"}",
            "logs_search" => "{\"query\":\"accepted\"}",
            "instrumentation_status" => "{\"service\":\"checkout\"}",
            _ => "{}"
        };
        await using (var store = new DuckDbStore(path, timeProvider: clock))
        {
            var snapshot = await SeedAll(store, clock);
            id = snapshot.Id;
            before = (await RunAsync(store, name, snapshot, args)).Content.GetRawText();
        }

        clock.Advance(TimeSpan.FromMinutes(5));
        await using (var store = new DuckDbStore(path, timeProvider: clock))
        {
            var saved = await store.ReadSnapshotAsync("default", id, context.CancellationToken);
            Assert.AreEqual(before, (await RunAsync(store, name, saved, args)).Content.GetRawText());
        }
    }

    [TestMethod]
    [DataRow("sources_status", "service", "services")]
    [DataRow("errors_recent", "error_type", "groups")]
    [DataRow("traces_slowest", "trace_id", "traces")]
    [DataRow("logs_search", "body", "records")]
    [DataRow("changes_recent", "to", "changes")]
    public async Task Fields_EachTool_ProjectsDeclaredMembers(string name, string field, string member)
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var snapshot = await SeedAll(store, clock);
        var args = new JsonObject { ["fields"] = new JsonArray(field) };
        if (name == "logs_search") args["query"] = "accepted";
        var result = await RunAsync(store, name, snapshot, args.ToJsonString());
        Assert.IsFalse(result.IsError);
        Assert.IsGreaterThan(0, result.Content.GetProperty(member).GetArrayLength());
        foreach (var item in result.Content.GetProperty(member).EnumerateArray())
            Assert.AreEqual(field, Assert.ContainsSingle(item.EnumerateObject().Select(static p => p.Name).ToArray()));
    }

    /// <summary>
    ///     The mod <c>nami-wave</c> (docs/specs/wave.md) asks this question, with these fields, and reads these four members. Without one of them it
    ///     would fall silent or miss errors, and its own tests would not notice, because a stand-in for nami answers there.
    /// </summary>
    [TestMethod]
    public async Task ErrorsRecent_ServiceSinceAMoment_HasWhatTheWaveReads()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var result = await RunAsync(store, "errors_recent", await SeedAll(store, clock),
            new JsonObject { ["service"] = "checkout", ["since"] = TestData.s_now.AddHours(-12).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), ["fields"] = new JsonArray("count", "first_seen", "last_seen") }.ToJsonString());
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        Assert.IsGreaterThan(0, result.Content.GetProperty("groups").GetArrayLength());
        foreach (var group in result.Content.GetProperty("groups").EnumerateArray())
        {
            Assert.AreSequenceEqual((string[])["count", "first_seen", "last_seen"], group.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal));
            Assert.IsGreaterThan(0, group.GetProperty("count").GetInt32());
            Assert.IsTrue(group.GetProperty("first_seen").TryGetDateTimeOffset(out var first), group.GetRawText());
            Assert.IsTrue(group.GetProperty("last_seen").TryGetDateTimeOffset(out var last), group.GetRawText());
            Assert.IsGreaterThanOrEqualTo(first, last);
        }

        Assert.AreEqual(JsonValueKind.Number, result.Content.GetProperty("error_logs_without_exception").ValueKind);
        var freshness = result.Content.GetProperty("freshness");
        Assert.AreEqual(JsonValueKind.True, freshness.GetProperty("complete").ValueKind);
        Assert.AreEqual(JsonValueKind.False, freshness.GetProperty("truncated").ValueKind);
    }

    /// <summary>The mod nami-wave knows a mistyped service by this refusal, and says so once (docs/specs/wave.md).</summary>
    [TestMethod]
    public async Task ErrorsRecent_ServiceThatNeverSent_IsRefusedAsTheWaveReadsIt()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var result = await RunAsync(store, "errors_recent", await SeedAll(store, clock), """{"service":"chekout"}""");
        Assert.IsTrue(result.IsError, result.Content.GetRawText());
        Assert.AreEqual("not_found", result.Content.GetProperty("code").GetString());
        Assert.AreEqual("service", result.Content.GetProperty("field").GetString());
    }

    [TestMethod]
    public async Task Fields_Unknown_RefusedNamingAllowed()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await RunAsync(store, "sources_status", snapshot, "{\"fields\":[\"does_not_exist\"]}");
        Assert.IsTrue(result.IsError);
        Assert.AreEqual("fields", result.Content.GetProperty("field").GetString());
        Assert.Contains("service",
            result.Content.GetProperty("allowed").EnumerateArray().Select(static x => x.GetString()).ToArray());
    }

    [TestMethod]
    [DataRow("profiles")]
    [DataRow("baggage")]
    public async Task ProfilesOrBaggage_ReturnsDataUnavailable(string field)
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var result = await RunAsync(store, "sources_status", await store.ReadSnapshotAsync("default", ct: context.CancellationToken),
            new JsonObject { ["fields"] = new JsonArray(field) }.ToJsonString());
        Assert.IsTrue(result.IsError);
        Assert.AreEqual("data_unavailable", result.Content.GetProperty("code").GetString());
    }

    [TestMethod]
    [DataRow("quote")]
    [DataRow("backslash")]
    [DataRow("unicode")]
    [DataRow("regex")]
    public async Task LogsSearch_QuotesBackslashesNonAscii_MatchLiterally(string scenario)
    {
        // As a regular expression, ".*1+1" needs "11" in the text, so it does not match itself; ".*" alone would.
        var query = scenario switch { "quote" => "\"", "backslash" => "\\", "unicode" => "ü", _ => ".*1+1" };
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedLogs(store,
            OtlpData.Logs(TestData.Nanos(TestData.s_now.AddSeconds(-2)), "prefix " + query + " suffix"), clock,
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await RunAsync(store, "logs_search", snapshot, new JsonObject { ["query"] = query }.ToJsonString());
        Assert.IsFalse(result.IsError);
        Assert.AreEqual("prefix " + query + " suffix",
            result.Content.GetProperty("records")[0].GetProperty("body").GetString());
        var wrong = await RunAsync(store, "logs_search", snapshot, "{\"query\":\"PREFIX\"}");
        Assert.AreEqual(0, wrong.Content.GetProperty("records").GetArrayLength());
    }

    [TestMethod]
    public async Task Exception_LogEventAndSpanEvent_GroupTogether()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        // One exception on the span and in the log written inside it is one error; the second span's own is another.
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-5)), offset: 1,
            error: true, exceptionEvent: true), context.CancellationToken);
        var snapshot = await SeedAll(store, clock);
        var result = await RunAsync(store, "errors_recent", snapshot);
        var group = Assert.ContainsSingle(result.Content.GetProperty("groups").EnumerateArray().ToArray());
        Assert.AreEqual("OrderFailure", group.GetProperty("error_type").GetString());
        Assert.AreEqual(2, group.GetProperty("count").GetInt32());
        Assert.IsFalse(result.Content.GetRawText().Contains("stacktrace", StringComparison.Ordinal));
        Assert.IsFalse(result.Content.GetRawText().Contains("SensitiveStackTrace", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Window_WithinWatermark_EmptyIsComplete()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedLogs(store, OtlpData.Logs(TestData.Nanos(TestData.s_now.AddSeconds(-2)), "one"), clock,
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await RunAsync(store, "logs_search", snapshot, "{\"query\":\"absent\"}");
        Assert.AreEqual(0, result.Content.GetProperty("records").GetArrayLength());
        Assert.IsTrue(result.Content.GetProperty("freshness").GetProperty("complete").GetBoolean());
        var missing = await RunAsync(store, "errors_recent", snapshot);
        Assert.IsFalse(missing.Content.GetProperty("freshness").GetProperty("complete").GetBoolean());
    }

    [TestMethod]
    public async Task Freshness_TracesOnlyStore_MultiSignalToolsPreserveRealWatermarkAndListUnobservedSignals()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-2))),
            context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var expectedWatermark = ContractJson.FormatTimestamp(snapshot.CapturedAt);

        foreach (var (tool, expectedUnobserved) in new (string Tool, string[] Unobserved)[]
                 {
                     ("sources_status", ["metrics", "logs"]),
                     ("errors_recent", ["logs"]),
                     ("changes_recent", ["metrics", "logs"]),
                     ("conventions_check", ["metrics", "logs"])
                 })
        {
            var result = await RunAsync(store, tool, snapshot);
            Assert.IsFalse(result.IsError, tool + ": " + result.Content.GetRawText());
            var freshness = result.Content.GetProperty("freshness");
            Assert.AreEqual(expectedWatermark, freshness.GetProperty("watermark").GetString(), tool);
            Assert.IsFalse(freshness.GetProperty("complete").GetBoolean(), tool);
            Assert.AreSequenceEqual(expectedUnobserved,
                freshness.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray(),
                tool);
            Assert.IsFalse(freshness.TryGetProperty("lagging_signals", out _), tool);
        }

        var tracesOnly = await RunAsync(store, "traces_slowest", snapshot);
        Assert.IsFalse(tracesOnly.IsError, tracesOnly.Content.GetRawText());
        var tracesFreshness = tracesOnly.Content.GetProperty("freshness");
        Assert.AreEqual(expectedWatermark, tracesFreshness.GetProperty("watermark").GetString());
        Assert.IsTrue(tracesFreshness.GetProperty("complete").GetBoolean());
        Assert.IsFalse(tracesFreshness.TryGetProperty("unobserved_signals", out _));
        Assert.IsFalse(tracesFreshness.TryGetProperty("lagging_signals", out _));
    }

    [TestMethod]
    public async Task Freshness_TracesAndMetricsOnlyStore_ListsLogsUnobservedAndPreservesWatermark()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(TestData.s_now.AddSeconds(-2));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(time), context.CancellationToken);
        await StorageTestData.SeedMetrics(store, OtlpData.Metrics(time), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var expectedWatermark = ContractJson.FormatTimestamp(snapshot.CapturedAt);

        foreach (var tool in new[] { "sources_status", "errors_recent", "changes_recent", "conventions_check" })
        {
            var result = await RunAsync(store, tool, snapshot);
            Assert.IsFalse(result.IsError, tool + ": " + result.Content.GetRawText());
            var freshness = result.Content.GetProperty("freshness");
            Assert.AreEqual(expectedWatermark, freshness.GetProperty("watermark").GetString(), tool);
            Assert.IsFalse(freshness.GetProperty("complete").GetBoolean(), tool);
            Assert.AreSequenceEqual(["logs"],
                freshness.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray(),
                tool);
            Assert.IsFalse(freshness.TryGetProperty("lagging_signals", out _), tool);
        }
    }

    [TestMethod]
    public async Task Freshness_LogsSearchOnTracesOnlyStore_ReportsNullWatermarkAndLogsUnobserved()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-2))),
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        var result = await RunAsync(store, "logs_search", snapshot, "{\"query\":\"order\"}");
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        var freshness = result.Content.GetProperty("freshness");
        Assert.AreEqual(JsonValueKind.Null, freshness.GetProperty("watermark").ValueKind);
        Assert.IsFalse(freshness.GetProperty("complete").GetBoolean());
        Assert.AreSequenceEqual(["logs"],
            freshness.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());
        Assert.IsFalse(freshness.TryGetProperty("lagging_signals", out _));
    }

    [TestMethod]
    public async Task Since_Boundaries_HalfOpenAgainstWatermark()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var start = TestData.s_now.AddMinutes(-15);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(start), offset: 0), context.CancellationToken);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(start) - 1, offset: 1),
            context.CancellationToken);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now), offset: 2),
            context.CancellationToken);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now) + 1, offset: 3),
            context.CancellationToken);
        var result = await RunAsync(store, "traces_slowest", await store.ReadSnapshotAsync("default", ct: context.CancellationToken),
            "{\"since\":\"-15m\"}");
        var item = Assert.ContainsSingle(result.Content.GetProperty("traces").EnumerateArray().ToArray());
        Assert.AreEqual(1.ToString("x32", CultureInfo.InvariantCulture), item.GetProperty("trace_id").GetString());
    }

    [TestMethod]
    [DataRow(ToolReadInput.MaxBytesMinimum - 1, ArgumentsDisplayName = "Below minimum budget")]
    [DataRow(ToolReadInput.MaxBytesMaximum + 1, ArgumentsDisplayName = "Above maximum budget")]
    public async Task ToolError_EachRefusalClass_HasOneShape(int budget)
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var result = await RunAsync(store, "sources_status", await store.ReadSnapshotAsync("default", ct: context.CancellationToken),
            new JsonObject { ["max_bytes"] = budget }.ToJsonString());
        Assert.IsTrue(result.IsError);
        Assert.AreEqual("invalid_argument", result.Content.GetProperty("code").GetString());
        Assert.AreEqual("max_bytes", result.Content.GetProperty("field").GetString());
        Assert.IsNull(ContractJson.Validate("Common.ToolError", result.Content));
    }
}
