using StorageSnapshot = Nami.Collector.Storage.TelemetrySnapshot;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;
using Microsoft.Extensions.Time.Testing;
using Nami.Api.Contracts;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
[DependsOn(typeof(IngestStoreTests), nameof(IngestStoreTests.Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
public sealed class ToolEdgeTests(TestContext context)
{
    private static readonly int[] s_descendingIds = [3, 2, 1];

    /// <summary>The product's answer on the snapshot, after the oracle gave the same one (ToolOracle.cs).</summary>
    private Task<ToolRunResult> RunAsync(DuckDbStore store, StorageSnapshot snapshot, string name, string json) =>
        ToolOracle.AnswerAsync(store, name, snapshot, json, context.CancellationToken);

    [TestMethod]
    [DataRow("-1q", DisplayName = "Unsupported relative unit")]
    [DataRow("tomorrow", DisplayName = "Invalid timestamp")]
    [DataRow("2030-01-01T00:00:00Z", DisplayName = "Future timestamp")]
    [DataRow("2026-02-30T00:00:00Z", DisplayName = "Invalid calendar date")]
    public async Task Since_FutureMalformedAndOverflow_Refused(string since)
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await RunAsync(store, snapshot, "sources_status", new JsonObject { ["since"] = since }.ToJsonString());
        Assert.IsTrue(result.IsError);
        Assert.AreEqual("invalid_argument", result.Content.GetProperty("code").GetString());
        Assert.AreEqual("since", result.Content.GetProperty("field").GetString());
    }

    [TestMethod]
    [DataRow("sources_status", "{}", DisplayName = "sources_status")]
    [DataRow("errors_recent", "{}", DisplayName = "errors_recent")]
    [DataRow("traces_slowest", "{}", DisplayName = "traces_slowest")]
    [DataRow("logs_search", "{\"query\":\"declined\"}", DisplayName = "logs_search")]
    [DataRow("changes_recent", "{}", DisplayName = "changes_recent")]
    [DataRow("conventions_check", "{}", DisplayName = "conventions_check")]
    [DataRow("instrumentation_status", "{}", DisplayName = "instrumentation_status")]
    [DataRow("traces_get", "{\"trace_id\":\"00000000000000000000000000000001\"}", DisplayName = "traces_get")]
    public async Task Service_ThatSentNothing_RefusedWithTheServicesThatExist(string tool, string arguments)
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var start = TestData.Nanos(TestData.s_now.AddSeconds(-1));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(start, service: "payments", offset: 10),
            context.CancellationToken);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(start), context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var input = JsonNode.Parse(arguments)!.AsObject();

        // The service that sent the telemetry is answered as before.
        input["service"] = "checkout";
        Assert.IsFalse((await RunAsync(store, snapshot, tool, input.ToJsonString())).IsError);

        // A name nothing was sent under is not a service that went silent, and not an empty page.
        input["service"] = "checkout-api";
        var result = await RunAsync(store, snapshot, tool, input.ToJsonString());
        Assert.IsTrue(result.IsError, result.Content.GetRawText());
        Assert.AreEqual("not_found", result.Content.GetProperty("code").GetString());
        Assert.AreEqual("service", result.Content.GetProperty("field").GetString());
        Assert.Contains("checkout-api", result.Content.GetProperty("message").GetString()!);
        Assert.AreSequenceEqual(["checkout", "payments"],
            result.Content.GetProperty("allowed").EnumerateArray().Select(static name => name.GetString()).ToArray());
    }

    [TestMethod]
    public async Task Service_ThatSentNothing_AmongManyServices_PointsAtSourcesStatus()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var start = TestData.Nanos(TestData.s_now.AddSeconds(-1));
        for (var index = 0; index < 21; index++)
        {
            await StorageTestData.SeedTraces(store,
                OtlpData.Traces(start, offset: index,
                    service: "service-" + index.ToString(CultureInfo.InvariantCulture)), context.CancellationToken);
        }

        var result = await RunAsync(store, await store.ReadSnapshotAsync("default", ct: context.CancellationToken), "errors_recent",
            "{\"service\":\"service-x\"}");
        Assert.IsTrue(result.IsError, result.Content.GetRawText());
        Assert.AreEqual("not_found", result.Content.GetProperty("code").GetString());
        Assert.AreEqual("service", result.Content.GetProperty("field").GetString());
        Assert.IsFalse(result.Content.TryGetProperty("allowed", out _), "A long list of services is not named.");
        Assert.Contains("sources_status", result.Content.GetProperty("hint").GetString()!);
    }

    [TestMethod]
    public async Task Service_BeforeAnythingWasSent_RefusedWithoutNames()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var result = await RunAsync(store, await store.ReadSnapshotAsync("default", ct: context.CancellationToken), "sources_status",
            "{\"service\":\"checkout\"}");
        Assert.IsTrue(result.IsError, result.Content.GetRawText());
        Assert.AreEqual("not_found", result.Content.GetProperty("code").GetString());
        Assert.AreEqual("service", result.Content.GetProperty("field").GetString());
        Assert.IsFalse(result.Content.TryGetProperty("allowed", out _));
    }

    [TestMethod]
    [DataRow("sources_status", "{\"max_bytes\":1024.0}", DisplayName = "Decimal byte budget")]
    [DataRow("traces_slowest", "{\"limit\":1e1}", DisplayName = "Exponent row limit")]
    public async Task ToolArguments_IntegralJsonNumbers_Accepted(string tool, string input)
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var result = await RunAsync(store, await store.ReadSnapshotAsync("default", ct: context.CancellationToken), tool, input);
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        Assert.IsTrue(result.Content.TryGetProperty("freshness", out _));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Oversized unknown field value")]
    [DataRow(true, DisplayName = "Oversized unknown property name")]
    public async Task Refusal_LargeUnknownName_RespectsByteBudget(bool property)
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var huge = new string('x', 100000);
        var input = new JsonObject { ["max_bytes"] = 1024 };
        if (property) input[huge] = 1;
        else input["fields"] = new JsonArray(huge);
        var result = await RunAsync(store, await store.ReadSnapshotAsync("default", ct: context.CancellationToken), "sources_status",
            input.ToJsonString());
        Assert.IsTrue(result.IsError);
        Assert.AreEqual("invalid_argument", result.Content.GetProperty("code").GetString());
        Assert.IsLessThanOrEqualTo(1024, Encoding.UTF8.GetByteCount(result.Content.GetRawText()));
        Assert.IsTrue(result.Content.TryGetProperty("field", out _));
    }

    [TestMethod]
    public async Task Cursor_ExpiredSnapshot_NamesMissingResource()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store =
            new DuckDbStore(":memory:", timeProvider: clock, snapshotLifetime: TimeSpan.FromMinutes(1));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), 30),
            context.CancellationToken);
        var service = new NamiToolService(store);
        using var initial = JsonDocument.Parse("{\"limit\":100,\"max_bytes\":1024}");
        var first = await service.InvokeAsync("traces_slowest", initial.RootElement, "default",
            context.CancellationToken);
        Assert.IsFalse(first.IsError);
        var id = first.Content.GetProperty("snapshot_id").GetString();
        var cursor = first.Content.GetProperty("next_cursor").GetString();
        clock.Advance(TimeSpan.FromMinutes(1));
        using var input =
            JsonDocument.Parse(new JsonObject { ["limit"] = 100, ["max_bytes"] = 1024, ["cursor"] = cursor }
                .ToJsonString());
        var failed =
            await service.InvokeAsync("traces_slowest", input.RootElement, "default", context.CancellationToken);
        Assert.IsTrue(failed.IsError);
        Assert.AreEqual("not_found", failed.Content.GetProperty("code").GetString());
        Assert.AreEqual("snapshot", failed.Content.GetProperty("resource_type").GetString());
        Assert.AreEqual(id, failed.Content.GetProperty("resource_id").GetString());
    }

    /// <summary>
    ///     A snapshot lives 30 minutes from its capture, whether or not a cursor into it is still in use. Until then
    ///     every page comes from it; from then on a later page is a not_found refusal that names the snapshot (S8),
    ///     never a crash and never rows of a newer snapshot, and the same call without cursor and snapshot_id starts
    ///     again on a fresh one.
    /// </summary>
    [TestMethod]
    public async Task Cursor_DefaultSnapshotLifetimeEnds_LaterPageRefusedAndFreshCallStartsAgain()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), 30),
            context.CancellationToken);
        var service = new NamiToolService(store);
        async Task<ToolRunResult> Call(JsonObject arguments)
        {
            using var input = JsonDocument.Parse(arguments.ToJsonString());
            return await service.InvokeAsync("traces_slowest", input.RootElement, "default",
                context.CancellationToken);
        }

        JsonObject FirstPage() => new() { ["limit"] = 100, ["max_bytes"] = 1024 };
        var first = await Call(FirstPage());
        Assert.IsFalse(first.IsError, first.Content.GetRawText());
        var id = first.Content.GetProperty("snapshot_id").GetString();
        var cursor = first.Content.GetProperty("next_cursor").GetString();
        JsonObject NextPage() => new() { ["limit"] = 100, ["max_bytes"] = 1024, ["cursor"] = cursor };

        // The last instant of the lifetime: the next page is served, from the same snapshot.
        clock.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromTicks(1));
        var second = await Call(NextPage());
        Assert.IsFalse(second.IsError, second.Content.GetRawText());
        Assert.AreEqual(id, second.Content.GetProperty("snapshot_id").GetString());
        Assert.AreNotEqual(0, second.Content.GetProperty("traces").GetArrayLength());

        // 30 minutes after the capture: the same page, and the snapshot named without a cursor, are refused.
        clock.Advance(TimeSpan.FromTicks(1));
        foreach (var arguments in new[]
                     { NextPage(), new JsonObject { ["limit"] = 100, ["max_bytes"] = 1024, ["snapshot_id"] = id } })
        {
            var refused = await Call(arguments);
            Assert.IsTrue(refused.IsError, refused.Content.GetRawText());
            Assert.IsNull(ContractJson.Validate("Common.ToolError", refused.Content));
            Assert.AreEqual("not_found", refused.Content.GetProperty("code").GetString());
            Assert.AreEqual("Snapshot is unknown, expired, or belongs to another project.",
                refused.Content.GetProperty("message").GetString());
            Assert.IsFalse(refused.Content.GetProperty("retryable").GetBoolean());
            Assert.AreEqual("snapshot_id", refused.Content.GetProperty("field").GetString());
            Assert.AreEqual("snapshot", refused.Content.GetProperty("resource_type").GetString());
            Assert.AreEqual(id, refused.Content.GetProperty("resource_id").GetString());
        }

        // The way on: the first call again. It reads a new snapshot and pages from there.
        var fresh = await Call(FirstPage());
        Assert.IsFalse(fresh.IsError, fresh.Content.GetRawText());
        var freshId = fresh.Content.GetProperty("snapshot_id").GetString();
        Assert.AreNotEqual(id, freshId);
        Assert.AreEqual(first.Content.GetProperty("traces").GetRawText(),
            fresh.Content.GetProperty("traces").GetRawText());
        var freshNext = await Call(new JsonObject
        {
            ["limit"] = 100, ["max_bytes"] = 1024, ["cursor"] = fresh.Content.GetProperty("next_cursor").GetString()
        });
        Assert.IsFalse(freshNext.IsError, freshNext.Content.GetRawText());
        Assert.AreEqual(freshId, freshNext.Content.GetProperty("snapshot_id").GetString());
        // The fresh read did not bring the ended snapshot back.
        Assert.IsTrue((await Call(NextPage())).IsError);
    }

    [TestMethod]
    [DataRow("logs_search", "{}", "query", DisplayName = "Missing query")]
    [DataRow("logs_search", "{\"query\":\"\"}", "query", DisplayName = "Empty query")]
    [DataRow("logs_search", "{\"query\":17}", "query", DisplayName = "Wrong query type")]
    [DataRow("traces_get", "{\"trace_id\":\"bad\"}", "trace_id", DisplayName = "Malformed trace identity")]
    [DataRow("traces_slowest", "{\"limit\":0}", "limit", DisplayName = "Limit below minimum")]
    [DataRow("traces_slowest", "{\"limit\":101}", "limit", DisplayName = "Limit above maximum")]
    [DataRow("sources_status", "{\"fields\":{}}", "fields", DisplayName = "Wrong fields type")]
    [DataRow("sources_status", "{\"session_id\":\"\"}", "session_id", DisplayName = "Empty session_id")]
    [DataRow("sources_status", "{\"session_id\":\"...\"}", "session_id", DisplayName = "Dots-only session_id")]
    [DataRow("sources_status", "{\"session_id\":\"bad space\"}", "session_id", DisplayName = "Non-URL-safe session_id")]
    [DataRow("sources_status", "{\"attributes\":[{\"key\":\"\",\"value\":\"v\"}]}", "attributes[0].key", DisplayName = "Empty attribute filter key")]
    [DataRow("sources_status", "{\"attributes\":[{\"key\":\"session.id\"}]}", "attributes[0].value", DisplayName = "Missing attribute filter value")]
    [DataRow("sources_status", "{\"attributes\":[{\"key\":\"a\",\"value\":\"b\",\"extra\":1}]}", "attributes[0].extra", DisplayName = "Unknown property in attribute filter")]
    [DataRow("instrumentation_status", "{}", "service", DisplayName = "Missing required service")]
    [DataRow("instrumentation_status", "{\"service\":\"checkout\",\"signal\":\"profiles\"}", "signal", DisplayName = "Invalid signal enum")]
    [DataRow("instrumentation_status", "{\"service\":\"checkout\",\"scope_prefix\":\"\"}", "scope_prefix", DisplayName = "Empty scope_prefix")]
    public async Task InvalidInputs_IdentifyRepairableField(string tool, string input, string field)
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var result = await RunAsync(store, await store.ReadSnapshotAsync("default", ct: context.CancellationToken), tool, input);
        Assert.IsTrue(result.IsError);
        Assert.AreEqual("invalid_argument", result.Content.GetProperty("code").GetString());
        Assert.AreEqual(field, result.Content.GetProperty("field").GetString());
    }

    [TestMethod]
    public async Task Window_BeyondWatermark_NeverComplete()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await RunAsync(store, snapshot, "errors_recent", "{}");
        Assert.IsFalse(result.IsError);
        Assert.AreEqual(0, result.Content.GetProperty("groups").GetArrayLength());
        Assert.IsFalse(result.Content.GetProperty("freshness").GetProperty("complete").GetBoolean());
    }

    [TestMethod]
    public async Task Freshness_ObservedSignalLaggingBehindWindowEnd_ReportsLaggingSignalsAndPreservesWatermark()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        var path = Path.Combine(context.TestTempDirectory ?? throw new InvalidOperationException("No test directory"),
            "lagging-watermark.duckdb");
        string snapshotId;
        var laggedAt = TestData.s_now;
        var laggedNano = TestData.Nanos(laggedAt);
        await using (var initial = new DuckDbStore(path, timeProvider: clock))
        {
            await StorageTestData.SeedTraces(initial, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-5))),
                context.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(10));
            var created = await initial.ReadSnapshotAsync("default", ct: context.CancellationToken);
            snapshotId = created.Id;
        }

        using (var connection = new DuckDBConnection(
                   new DuckDBConnectionStringBuilder { DataSource = path }.ConnectionString))
        {
            connection.Open();
            string existingJson;
            using (var read = connection.CreateCommand())
            {
                read.CommandText = "SELECT watermarks_json FROM read_snapshots WHERE snapshot_id = $1";
                read.Parameters.Add(new DuckDBParameter { Value = snapshotId });
                existingJson = (string)read.ExecuteScalar()!;
            }

            var watermarks = JsonNode.Parse(existingJson)!.AsArray();
            Assert.IsNotEmpty(watermarks);
            foreach (var entry in watermarks)
            {
                var obj = entry!.AsObject();
                Assert.IsTrue(obj.ContainsKey("watermarkUnixNano"), existingJson);
                obj["watermarkUnixNano"] = laggedNano;
            }
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE read_snapshots SET watermarks_json = $1 WHERE snapshot_id = $2";
            update.Parameters.Add(new DuckDBParameter { Value = watermarks.ToJsonString() });
            update.Parameters.Add(new DuckDBParameter { Value = snapshotId });
            Assert.AreEqual(1, update.ExecuteNonQuery());
        }

        await using var store = new DuckDbStore(path, timeProvider: clock);
        var snapshot = await store.ReadSnapshotAsync("default", snapshotId, context.CancellationToken);
        var expectedWatermark = ContractJson.FormatTimestamp(laggedAt);

        var tracesOnly = await RunAsync(store, snapshot, "traces_slowest", "{}");
        Assert.IsFalse(tracesOnly.IsError, tracesOnly.Content.GetRawText());
        var tracesFreshness = tracesOnly.Content.GetProperty("freshness");
        Assert.AreEqual(expectedWatermark, tracesFreshness.GetProperty("watermark").GetString());
        Assert.IsFalse(tracesFreshness.GetProperty("complete").GetBoolean());
        Assert.IsFalse(tracesFreshness.TryGetProperty("unobserved_signals", out _));
        Assert.AreSequenceEqual(["traces"],
            tracesFreshness.GetProperty("lagging_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());

        var mixed = await RunAsync(store, snapshot, "errors_recent", "{}");
        Assert.IsFalse(mixed.IsError, mixed.Content.GetRawText());
        var mixedFreshness = mixed.Content.GetProperty("freshness");
        Assert.AreEqual(expectedWatermark, mixedFreshness.GetProperty("watermark").GetString());
        Assert.IsFalse(mixedFreshness.GetProperty("complete").GetBoolean());
        Assert.AreSequenceEqual(["logs"],
            mixedFreshness.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());
        Assert.AreSequenceEqual(["traces"],
            mixedFreshness.GetProperty("lagging_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());
    }

    [TestMethod]
    public async Task Freshness_ServiceFilter_UsesOnlyFilteredServiceSignals()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(TestData.s_now.AddSeconds(-2));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(time, service: "alpha", offset: 0),
            context.CancellationToken);
        await StorageTestData.SeedLogs(store, OtlpData.Logs(time, service: "alpha"), clock, context.CancellationToken);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(time, service: "beta", offset: 10),
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var expectedWatermark = ContractJson.FormatTimestamp(snapshot.CapturedAt);

        var beta = await RunAsync(store, snapshot, "errors_recent", "{\"service\":\"beta\"}");
        Assert.IsFalse(beta.IsError, beta.Content.GetRawText());
        var betaFreshness = beta.Content.GetProperty("freshness");
        Assert.AreEqual(expectedWatermark, betaFreshness.GetProperty("watermark").GetString());
        Assert.IsFalse(betaFreshness.GetProperty("complete").GetBoolean());
        Assert.AreSequenceEqual(["logs"],
            betaFreshness.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());

        var alpha = await RunAsync(store, snapshot, "errors_recent", "{\"service\":\"alpha\"}");
        Assert.IsFalse(alpha.IsError, alpha.Content.GetRawText());
        var alphaFreshness = alpha.Content.GetProperty("freshness");
        Assert.IsTrue(alphaFreshness.GetProperty("complete").GetBoolean());
        Assert.IsFalse(alphaFreshness.TryGetProperty("unobserved_signals", out _));
        Assert.IsFalse(alphaFreshness.TryGetProperty("lagging_signals", out _));
    }

    [TestMethod]
    public async Task Fields_TraceProjection_OmitsUnrequestedData()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1))),
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await RunAsync(store, snapshot, "traces_get",
            new JsonObject
            {
                ["trace_id"] = 1.ToString("x32", CultureInfo.InvariantCulture),
                ["fields"] = new JsonArray("trace_id", "span_count")
            }.ToJsonString());
        Assert.IsFalse(result.IsError);
        var trace = result.Content.GetProperty("trace");
        Assert.AreEqual(1, trace.GetProperty("span_count").GetInt32());
        Assert.IsFalse(trace.TryGetProperty("spans", out _));
        Assert.HasCount(2, trace.EnumerateObject().ToArray());
    }

    [TestMethod]
    public async Task TracesGet_TraceOlderThanSince_IsReadByItsId()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddHours(-2))),
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var id = 1.ToString("x32", CultureInfo.InvariantCulture);

        // The default window starts an hour back and the trace started two hours back.
        var result = await RunAsync(store, snapshot, "traces_get", new JsonObject { ["trace_id"] = id }.ToJsonString());
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        Assert.AreEqual(1, result.Content.GetProperty("trace").GetProperty("span_count").GetInt32());

        var narrow = await RunAsync(store, snapshot, "traces_get", new JsonObject { ["trace_id"] = id, ["since"] = "-5m" }.ToJsonString());
        Assert.IsFalse(narrow.IsError, narrow.Content.GetRawText());

        // An id nothing was stored under is still refused.
        var missing = await RunAsync(store, snapshot, "traces_get",
            new JsonObject { ["trace_id"] = 2.ToString("x32", CultureInfo.InvariantCulture) }.ToJsonString());
        Assert.IsTrue(missing.IsError);
        Assert.AreEqual("not_found", missing.Content.GetProperty("code").GetString());
        Assert.AreEqual("trace_id", missing.Content.GetProperty("field").GetString());
    }

    [TestMethod]
    public async Task TracesGet_TraceAcrossTheWindowStart_ReturnsEverySpan()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var early = TestData.Nanos(TestData.s_now.AddMinutes(-61));
        var late = TestData.Nanos(TestData.s_now.AddMinutes(-59));
        var export = JsonNode.Parse(OtlpData.Traces(early, 2))!;
        var sent = export["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray();
        sent[1]!["traceId"] = sent[0]!["traceId"]!.GetValue<string>();
        sent[1]!["parentSpanId"] = sent[0]!["spanId"]!.GetValue<string>();
        sent[1]!["startTimeUnixNano"] = late.ToString(CultureInfo.InvariantCulture);
        sent[1]!["endTimeUnixNano"] = (late + 1000000).ToString(CultureInfo.InvariantCulture);
        await StorageTestData.SeedTraces(store, export.ToJsonString(), context.CancellationToken);

        var result = await RunAsync(store, await store.ReadSnapshotAsync("default", ct: context.CancellationToken), "traces_get",
            new JsonObject { ["trace_id"] = 1.ToString("x32", CultureInfo.InvariantCulture) }.ToJsonString());
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        var trace = result.Content.GetProperty("trace");
        Assert.AreEqual(2, trace.GetProperty("span_count").GetInt32());
        Assert.AreEqual(2, trace.GetProperty("spans").GetArrayLength());
        Assert.AreEqual(1.ToString("x16", CultureInfo.InvariantCulture),
            trace.GetProperty("root_span").GetProperty("span_id").GetString());
        // From the first span's start to the second span's end: two minutes and a millisecond.
        Assert.AreEqual("120001000000", trace.GetProperty("duration_ns").GetRawText().Trim('"'));
    }

    [TestMethod]
    public async Task Cursor_PagesCoverAllRowsWithoutDuplicates()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), 40),
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var input = new JsonObject { ["limit"] = 100, ["max_bytes"] = 1024 };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pages = 0;
        while (true)
        {
            var result = await RunAsync(store, snapshot, "traces_slowest", input.ToJsonString());
            Assert.IsFalse(result.IsError);
            Assert.IsLessThanOrEqualTo(1024, Encoding.UTF8.GetByteCount(result.Content.GetRawText()));
            foreach (var row in result.Content.GetProperty("traces").EnumerateArray())
                Assert.IsTrue(seen.Add(row.GetProperty("trace_id").GetString()!));
            pages++;
            if (!result.Content.TryGetProperty("next_cursor", out var cursor)) break;
            input["cursor"] = cursor.GetString();
        }

        Assert.IsGreaterThan(1, pages);
        Assert.HasCount(40, seen);
    }

    [TestMethod]
    public async Task Cursor_ChangedQueryAndMalformedValue_Refused()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), 30),
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var first = await RunAsync(store, snapshot, "traces_slowest", "{\"limit\":100,\"max_bytes\":1024}");
        var cursor = first.Content.GetProperty("next_cursor").GetString();
        foreach (var bad in new[]
                 {
                     new JsonObject { ["limit"] = 99, ["max_bytes"] = 1024, ["cursor"] = cursor },
                     new JsonObject { ["cursor"] = "not base64" }
                 })
        {
            var result = await RunAsync(store, snapshot, "traces_slowest", bad.ToJsonString());
            Assert.IsTrue(result.IsError);
            Assert.AreEqual("cursor", result.Content.GetProperty("field").GetString());
        }
    }

    /// <summary>
    ///     A stored span can end before it starts: until a repeated span id replaced the whole row, the store kept
    ///     the first start and took the later end. The tools report such a trace with no duration instead of the
    ///     584 years an unsigned subtraction makes of it, and rank it last.
    /// </summary>
    [TestMethod]
    public async Task Duration_SpanEndingBeforeItsStart_IsZeroAndRanksLast()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        var path = Path.Combine(context.TestTempDirectory ?? throw new InvalidOperationException("No test directory"),
            "reversed-span.duckdb");
        var reversed = 2.ToString("x32", CultureInfo.InvariantCulture);
        SpanStorageRow valid;
        await using (var earlier = new DuckDbStore(path, timeProvider: clock))
        {
            await StorageTestData.SeedTraces(earlier,
                OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-10)), 2), context.CancellationToken);
            valid = (await earlier.ReadSnapshotAsync("default", ct: context.CancellationToken)).Spans
                .Single(span => span.TraceId != reversed);
        }

        // The store refuses such a span today, so the row is written the way only an earlier build's database
        // holds it: under the store.
        using (var connection = new DuckDBConnection(
                   new DuckDBConnectionStringBuilder { DataSource = path }.ConnectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                "UPDATE spans SET end_time_unix_nano = start_time_unix_nano - 19000000000 WHERE trace_id = $1";
            command.Parameters.Add(new DuckDBParameter { Value = reversed });
            Assert.AreEqual(1, command.ExecuteNonQuery());
        }

        await using var store = new DuckDbStore(path, timeProvider: clock);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var legacy = snapshot.Spans.Single(span => span.TraceId == reversed);
        Assert.IsLessThan(legacy.StartTimeUnixNano, legacy.EndTimeUnixNano);

        var trace = await RunAsync(store, snapshot, "traces_get", new JsonObject { ["trace_id"] = reversed }.ToJsonString());
        Assert.IsFalse(trace.IsError, trace.Content.GetRawText());
        Assert.AreEqual("0", trace.Content.GetProperty("trace").GetProperty("duration_ns").GetString());

        var slowest = await RunAsync(store, snapshot, "traces_slowest", "{}");
        Assert.IsFalse(slowest.IsError, slowest.Content.GetRawText());
        var ranking = slowest.Content.GetProperty("traces").EnumerateArray().Select(static row =>
            (Trace: row.GetProperty("trace_id").GetString(), Ms: row.GetProperty("duration_ms").GetDouble())).ToArray();
        Assert.AreSequenceEqual([(valid.TraceId, 1d), (reversed, 0d)], ranking);
    }

    [TestMethod]
    public async Task TracesSlowest_OrdersByDurationWithStableIds()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), 3),
            context.CancellationToken);
        var result = await RunAsync(store, await store.ReadSnapshotAsync("default", ct: context.CancellationToken), "traces_slowest",
            "{}");
        Assert.AreSequenceEqual(
            [.. s_descendingIds.Select(static n => n.ToString("x32", CultureInfo.InvariantCulture))],
            [.. result.Content.GetProperty("traces").EnumerateArray()
                .Select(static t => t.GetProperty("trace_id").GetString())]);
    }

    [TestMethod]
    public async Task TracesSlowest_OperationAndLimit_FilterBeforeRanking()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var start = TestData.Nanos(TestData.s_now.AddSeconds(-2));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(start, 3), context.CancellationToken);
        var other = JsonNode.Parse(OtlpData.Traces(start, offset: 99, operation: "POST /other"))!;
        other["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!["endTimeUnixNano"] =
            (start + 1000000000).ToString(CultureInfo.InvariantCulture);
        await StorageTestData.SeedTraces(store, other.ToJsonString(), context.CancellationToken);
        var result = await RunAsync(store, await store.ReadSnapshotAsync("default", ct: context.CancellationToken), "traces_slowest",
            "{\"operation\":\"GET /orders\",\"limit\":2}");
        Assert.IsFalse(result.IsError);
        var rows = result.Content.GetProperty("traces").EnumerateArray().ToArray();
        Assert.HasCount(2, rows);
        Assert.AreEqual(3.ToString("x32", CultureInfo.InvariantCulture), rows[0].GetProperty("trace_id").GetString());
        Assert.AreEqual(2.ToString("x32", CultureInfo.InvariantCulture), rows[1].GetProperty("trace_id").GetString());
    }

    [TestMethod]
    public async Task TracesSlowest_LimitBelowTheMatches_CountsThemAllAndSaysTruncated()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), 5),
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        var cut = await RunAsync(store, snapshot, "traces_slowest", "{\"limit\":2}");
        Assert.IsFalse(cut.IsError, cut.Content.GetRawText());
        Assert.AreEqual(2, cut.Content.GetProperty("traces").GetArrayLength());
        var freshness = cut.Content.GetProperty("freshness");
        Assert.AreEqual(5, freshness.GetProperty("matched").GetInt32());
        Assert.AreEqual(2, freshness.GetProperty("returned").GetInt32());
        Assert.IsTrue(freshness.GetProperty("truncated").GetBoolean());
        Assert.IsFalse(cut.Content.TryGetProperty("next_cursor", out _), "No page reaches past the limit.");

        // A limit that leaves nothing out is not a truncation.
        var whole = (await RunAsync(store, snapshot, "traces_slowest", "{\"limit\":5}")).Content.GetProperty("freshness");
        Assert.AreEqual(5, whole.GetProperty("matched").GetInt32());
        Assert.AreEqual(5, whole.GetProperty("returned").GetInt32());
        Assert.IsFalse(whole.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task TracesSlowest_PagesUpToALimitBelowTheMatches_StayTruncatedToTheLastPage()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), 12),
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var input = new JsonObject { ["limit"] = 8, ["max_bytes"] = 1024 };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pages = 0;
        while (true)
        {
            var result = await RunAsync(store, snapshot, "traces_slowest", input.ToJsonString());
            Assert.IsFalse(result.IsError, result.Content.GetRawText());
            foreach (var row in result.Content.GetProperty("traces").EnumerateArray())
                Assert.IsTrue(seen.Add(row.GetProperty("trace_id").GetString()!));
            var freshness = result.Content.GetProperty("freshness");
            Assert.AreEqual(12, freshness.GetProperty("matched").GetInt32());
            Assert.IsTrue(freshness.GetProperty("truncated").GetBoolean());
            pages++;
            if (!result.Content.TryGetProperty("next_cursor", out var cursor)) break;
            input["cursor"] = cursor.GetString();
        }

        Assert.IsGreaterThan(1, pages);
        Assert.HasCount(8, seen);
    }

    [TestMethod]
    public async Task ChangesRecent_RepeatedResourceDoesNotCreateChange()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        await AddVersion(store, "1.0.0", 0);
        clock.Advance(TimeSpan.FromSeconds(2));
        await AddVersion(store, "2.0.0", 1);
        await AddVersion(store, "2.0.0", 2);
        clock.Advance(TimeSpan.FromSeconds(1));
        var result = await RunAsync(store, await store.ReadSnapshotAsync("default", ct: context.CancellationToken), "changes_recent",
            "{\"since\":\"2026-10-24T12:00:01Z\"}");
        var change = Assert.ContainsSingle(result.Content.GetProperty("changes").EnumerateArray().ToArray());
        Assert.AreEqual("1.0.0", change.GetProperty("from").GetString());
        Assert.AreEqual("2.0.0", change.GetProperty("to").GetString());
        return;

        async Task AddVersion(DuckDbStore target, string version, int id)
        {
            var input = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), offset: id))!;
            input["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray()
                .Add((JsonNode)OtlpData.Attribute("service.version", version));
            await StorageTestData.SeedTraces(target, input.ToJsonString(), context.CancellationToken);
            _ = await target.ReadSnapshotAsync("default", ct: context.CancellationToken);
        }
    }
}
