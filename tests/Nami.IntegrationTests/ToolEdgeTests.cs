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
    [DataRow("-1q", ArgumentsDisplayName = "Unsupported relative unit")]
    [DataRow("tomorrow", ArgumentsDisplayName = "Invalid timestamp")]
    [DataRow("2030-01-01T00:00:00Z", ArgumentsDisplayName = "Future timestamp")]
    [DataRow("2026-02-30T00:00:00Z", ArgumentsDisplayName = "Invalid calendar date")]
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
    [DataRow("sources_status", "{}", ArgumentsDisplayName = "sources_status")]
    [DataRow("errors_recent", "{}", ArgumentsDisplayName = "errors_recent")]
    [DataRow("traces_slowest", "{}", ArgumentsDisplayName = "traces_slowest")]
    [DataRow("logs_search", "{\"query\":\"declined\"}", ArgumentsDisplayName = "logs_search")]
    [DataRow("changes_recent", "{}", ArgumentsDisplayName = "changes_recent")]
    [DataRow("conventions_check", "{}", ArgumentsDisplayName = "conventions_check")]
    [DataRow("instrumentation_status", "{}", ArgumentsDisplayName = "instrumentation_status")]
    [DataRow("interfaces_status", "{}", ArgumentsDisplayName = "interfaces_status")]
    [DataRow("traces_get", "{\"trace_id\":\"00000000000000000000000000000001\"}", ArgumentsDisplayName = "traces_get")]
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
    [DataRow("sources_status", "{\"max_bytes\":1024.0}", ArgumentsDisplayName = "Decimal byte budget")]
    [DataRow("traces_slowest", "{\"limit\":1e1}", ArgumentsDisplayName = "Exponent row limit")]
    public async Task ToolArguments_IntegralJsonNumbers_Accepted(string tool, string input)
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var result = await RunAsync(store, await store.ReadSnapshotAsync("default", ct: context.CancellationToken), tool, input);
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        Assert.IsTrue(result.Content.TryGetProperty("freshness", out _));
    }

    [TestMethod]
    [DataRow(false, ArgumentsDisplayName = "Oversized unknown field value")]
    [DataRow(true, ArgumentsDisplayName = "Oversized unknown property name")]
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
    [DataRow("logs_search", "{\"min_severity\":\"error\"}", "min_severity", ArgumentsDisplayName = "Severity in another case")]
    [DataRow("logs_search", "{\"query\":\"\"}", "query", ArgumentsDisplayName = "Empty query")]
    [DataRow("logs_search", "{\"query\":17}", "query", ArgumentsDisplayName = "Wrong query type")]
    [DataRow("traces_get", "{\"trace_id\":\"bad\"}", "trace_id", ArgumentsDisplayName = "Malformed trace identity")]
    [DataRow("traces_slowest", "{\"limit\":0}", "limit", ArgumentsDisplayName = "Limit below minimum")]
    [DataRow("traces_slowest", "{\"limit\":101}", "limit", ArgumentsDisplayName = "Limit above maximum")]
    [DataRow("sources_status", "{\"fields\":{}}", "fields", ArgumentsDisplayName = "Wrong fields type")]
    [DataRow("sources_status", "{\"session_id\":\"\"}", "session_id", ArgumentsDisplayName = "Empty session_id")]
    [DataRow("sources_status", "{\"session_id\":\"...\"}", "session_id", ArgumentsDisplayName = "Dots-only session_id")]
    [DataRow("sources_status", "{\"session_id\":\"bad space\"}", "session_id", ArgumentsDisplayName = "Non-URL-safe session_id")]
    [DataRow("sources_status", "{\"attributes\":[{\"key\":\"\",\"value\":\"v\"}]}", "attributes[0].key", ArgumentsDisplayName = "Empty attribute filter key")]
    [DataRow("sources_status", "{\"attributes\":[{\"key\":\"session.id\"}]}", "attributes[0].value", ArgumentsDisplayName = "Missing attribute filter value")]
    [DataRow("sources_status", "{\"attributes\":[{\"key\":\"a\",\"value\":\"b\",\"extra\":1}]}", "attributes[0].extra", ArgumentsDisplayName = "Unknown property in attribute filter")]
    [DataRow("instrumentation_status", "{}", "service", ArgumentsDisplayName = "Missing required service")]
    [DataRow("instrumentation_status", "{\"service\":\"checkout\",\"signal\":\"profiles\"}", "signal", ArgumentsDisplayName = "Invalid signal enum")]
    [DataRow("instrumentation_status", "{\"service\":\"checkout\",\"scope_prefix\":\"\"}", "scope_prefix", ArgumentsDisplayName = "Empty scope_prefix")]
    [DataRow("interfaces_status", "{\"names\":[]}", "names", ArgumentsDisplayName = "No name to look for")]
    [DataRow("interfaces_status", "{\"names\":[\"Bearer abcdefghijklmnopqrstuvwxyz012345\"]}", "names", ArgumentsDisplayName = "A credential to look for")]
    [DataRow("interfaces_status", "{\"split_by\":[\"a\\\"b\"]}", "split_by[0]", ArgumentsDisplayName = "A key no path can name")]
    [DataRow("interfaces_status", "{\"split_by\":[\"db.password\"]}", "split_by", ArgumentsDisplayName = "A key of a credential")]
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

    /// <summary>
    ///     When a live priority snapshot overtakes queued OTLP writes in the store's writer queue, it must not advance
    ///     signal watermarks to snapshot time and claim complete: true while earlier batches are still uncommitted.
    /// </summary>
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Freshness_LiveSnapshotAheadOfQueuedWrites_ReportsLaggingSignals()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<CancellationToken, ValueTask> hook = static _ => ValueTask.CompletedTask;
        await using var store = new DuckDbStore(":memory:", timeProvider: clock, beforeWrite: ct => hook(ct));
        var t0 = TestData.Nanos(TestData.s_now.AddSeconds(-2));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(t0), context.CancellationToken);
        await StorageTestData.SeedLogs(store, OtlpData.Logs(t0), clock, context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(5));
        var t1 = TestData.Nanos(clock.GetUtcNow());
        hook = _ =>
        {
            hook = _ =>
            {
                hook = static _ => ValueTask.CompletedTask;
                clock.Advance(TimeSpan.FromSeconds(10));
                return ValueTask.CompletedTask;
            };
            entered.TrySetResult();
            return new ValueTask(gate.Task);
        };
        var blockingWrite = store.InsertLogsAsync(
        [
            new LogStorageRow
            {
                ProjectId = "default", LogId = "blocking-1", TimeUnixNano = t1, ObservedTimeUnixNano = t1,
                ReceivedTimeUnixNano = t1, SeverityNumber = 9, Body = "\"in-flight\"", ServiceName = "checkout",
                ResourceJson = """{"service.name":"checkout"}"""
            }
        ], context.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);

        var queuedWrite = store.InsertLogsAsync(
        [
            new LogStorageRow
            {
                ProjectId = "default", LogId = "queued-2", TimeUnixNano = t1, ObservedTimeUnixNano = t1,
                ReceivedTimeUnixNano = t1, SeverityNumber = 17, Body = "\"queued error\"", ServiceName = "checkout",
                AttributesJson = """{"exception.type":"TimeoutException"}""",
                ResourceJson = """{"service.name":"checkout"}"""
            }
        ], context.CancellationToken);

        using var input = JsonDocument.Parse("{}");
        var tools = new NamiToolService(store);
        var snapshotRead = tools.InvokeAsync("errors_recent", input.RootElement, "default", context.CancellationToken);
        gate.TrySetResult();

        var answer = await snapshotRead;
        await blockingWrite;
        await queuedWrite;

        Assert.IsFalse(answer.IsError, answer.Content.GetRawText());
        var freshness = answer.Content.GetProperty("freshness");
        Assert.IsFalse(freshness.GetProperty("complete").GetBoolean(), freshness.GetRawText());
        Assert.AreSequenceEqual(["traces", "logs"],
            freshness.GetProperty("lagging_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());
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
    ///     A root span is exported when it ends, so a trace that still runs has only descendants: its name and duration
    ///     are those of what has arrived. A span without a parent anywhere in the trace ends the doubt, also when an
    ///     orphan started before it and names the trace.
    /// </summary>
    [TestMethod]
    public async Task Traces_WhoseRootSpanHasNotArrived_SaySo()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(TestData.s_now.AddSeconds(-10));
        static string Id(int number, int width) => number.ToString("x" + width, CultureInfo.InvariantCulture);
        Task Seed(int trace, int span, int? parent, string operation, ulong start)
        {
            var payload = JsonNode.Parse(OtlpData.Traces(start, offset: span - 1, operation: operation))!;
            var node = payload["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!;
            node["traceId"] = Id(trace, 32);
            if (parent is { } id) node["parentSpanId"] = Id(id, 16);
            return StorageTestData.SeedTraces(store, payload.ToJsonString(), context.CancellationToken);
        }

        await Seed(1, 1, null, "complete", time);
        await Seed(1, 2, 1, "child of complete", time + 1_000);
        await Seed(2, 3, 999, "in flight", time);
        await Seed(2, 4, 3, "grandchild in flight", time + 1_000);
        await Seed(3, 5, 998, "orphan before the root", time);
        await Seed(3, 6, null, "late root", time + 1_000);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        foreach (var arguments in new[]
                 {
                     "{}", """{"attributes":[{"key":"http.request.method","value":"GET"}]}"""
                 })
        {
            var slowest = await RunAsync(store, snapshot, "traces_slowest", arguments);
            Assert.IsFalse(slowest.IsError, slowest.Content.GetRawText());
            var rows = slowest.Content.GetProperty("traces").EnumerateArray()
                .OrderBy(static row => row.GetProperty("trace_id").GetString(), StringComparer.Ordinal)
                .Select(static row => row.GetProperty("operation").GetString() + "|" +
                                      (row.TryGetProperty("root_missing", out var missing) ? missing.GetRawText() : "omitted"));
            Assert.AreSequenceEqual(["complete|omitted", "in flight|true", "orphan before the root|omitted"],
                rows.ToArray(), arguments);
        }

        foreach (var (trace, expected) in new[] { (1, "omitted"), (2, "true"), (3, "omitted") })
        {
            var answer = await RunAsync(store, snapshot, "traces_get", $$"""{"trace_id":"{{Id(trace, 32)}}"}""");
            Assert.IsFalse(answer.IsError, answer.Content.GetRawText());
            Assert.AreEqual(expected,
                answer.Content.GetProperty("trace").TryGetProperty("root_missing", out var missing) ? missing.GetRawText() : "omitted",
                $"trace {trace}");
        }
    }

    [TestMethod]
    public async Task Cursor_ChangingMaxBytesBetweenPages_SucceedsAndCoversAllRows()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(TestData.s_now.AddSeconds(-1));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(time, 40), context.CancellationToken);
        for (var i = 0; i < 40; i++)
        {
            await StorageTestData.SeedLogs(store, OtlpData.Logs(time + (ulong)i * 1_000, body: $"order-{i:D2}"),
                clock, context.CancellationToken);
        }

        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        // 1. traces_slowest: start at max_bytes=1024, widen to 4096, then omit max_bytes (default 32768).
        var traceFirst = await RunAsync(store, snapshot, "traces_slowest",
            """{"limit":100,"max_bytes":1024}""");
        Assert.IsFalse(traceFirst.IsError, traceFirst.Content.GetRawText());
        var seenTraces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in traceFirst.Content.GetProperty("traces").EnumerateArray())
            Assert.IsTrue(seenTraces.Add(row.GetProperty("trace_id").GetString()!));
        var tracePage1Count = seenTraces.Count;
        Assert.IsGreaterThan(0, tracePage1Count);
        Assert.IsLessThan(40, tracePage1Count);

        var traceSecond = await RunAsync(store, snapshot, "traces_slowest",
            new JsonObject
            {
                ["limit"] = 100,
                ["max_bytes"] = 4096,
                ["cursor"] = traceFirst.Content.GetProperty("next_cursor").GetString()
            }.ToJsonString());
        Assert.IsFalse(traceSecond.IsError, traceSecond.Content.GetRawText());
        var tracePage2Count = traceSecond.Content.GetProperty("traces").GetArrayLength();
        Assert.IsGreaterThan(tracePage1Count, tracePage2Count);
        foreach (var row in traceSecond.Content.GetProperty("traces").EnumerateArray())
            Assert.IsTrue(seenTraces.Add(row.GetProperty("trace_id").GetString()!));

        var traceRest = await RunAsync(store, snapshot, "traces_slowest",
            new JsonObject
            {
                ["limit"] = 100,
                ["cursor"] = traceSecond.Content.GetProperty("next_cursor").GetString()
            }.ToJsonString());
        Assert.IsFalse(traceRest.IsError, traceRest.Content.GetRawText());
        foreach (var row in traceRest.Content.GetProperty("traces").EnumerateArray())
            Assert.IsTrue(seenTraces.Add(row.GetProperty("trace_id").GetString()!));
        Assert.IsFalse(traceRest.Content.TryGetProperty("next_cursor", out _));
        Assert.HasCount(40, seenTraces);

        // 2. logs_search: start at max_bytes=1024, then omit max_bytes (default 32768) for the rest.
        var logsFirst = await RunAsync(store, snapshot, "logs_search",
            """{"query":"order-","max_bytes":1024}""");
        Assert.IsFalse(logsFirst.IsError, logsFirst.Content.GetRawText());
        var seenLogs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in logsFirst.Content.GetProperty("records").EnumerateArray())
            Assert.IsTrue(seenLogs.Add(row.GetProperty("body").GetString()!));
        Assert.IsLessThan(40, seenLogs.Count);

        var logsRest = await RunAsync(store, snapshot, "logs_search",
            new JsonObject
            {
                ["query"] = "order-",
                ["cursor"] = logsFirst.Content.GetProperty("next_cursor").GetString()
            }.ToJsonString());
        Assert.IsFalse(logsRest.IsError, logsRest.Content.GetRawText());
        foreach (var row in logsRest.Content.GetProperty("records").EnumerateArray())
            Assert.IsTrue(seenLogs.Add(row.GetProperty("body").GetString()!));
        Assert.IsFalse(logsRest.Content.TryGetProperty("next_cursor", out _));
        Assert.HasCount(40, seenLogs);
    }

    [TestMethod]
    public async Task Cursor_MismatchReasons_NameSnapshotToolQueryOrOffset()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), 30),
            context.CancellationToken);
        var snap1 = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var snap2 = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        var first = await RunAsync(store, snap1, "traces_slowest", """{"limit":100,"max_bytes":1024}""");
        Assert.IsFalse(first.IsError, first.Content.GetRawText());
        var cursor = first.Content.GetProperty("next_cursor").GetString()!;

        // 1. Snapshot mismatch
        var wrongSnap = await RunAsync(store, snap2, "traces_slowest",
            new JsonObject { ["limit"] = 100, ["snapshot_id"] = snap2.Id, ["cursor"] = cursor }.ToJsonString());
        Assert.IsTrue(wrongSnap.IsError);
        Assert.AreEqual("cursor", wrongSnap.Content.GetProperty("field").GetString());
        var snapMsg = wrongSnap.Content.GetProperty("message").GetString()!;
        Assert.Contains("snapshot", snapMsg);
        Assert.DoesNotContain("snapshot, tool, or query", snapMsg);

        // 2. Tool mismatch
        var wrongTool = await RunAsync(store, snap1, "errors_recent",
            new JsonObject { ["cursor"] = cursor }.ToJsonString());
        Assert.IsTrue(wrongTool.IsError);
        Assert.AreEqual("cursor", wrongTool.Content.GetProperty("field").GetString());
        var toolMsg = wrongTool.Content.GetProperty("message").GetString()!;
        Assert.Contains("tool", toolMsg);
        Assert.DoesNotContain("snapshot, tool, or query", toolMsg);

        // 3. Query arguments mismatch (limit, service, since, fields all stay in QueryHash)
        foreach (var mutated in new[]
                 {
                     new JsonObject { ["limit"] = 99, ["cursor"] = cursor },
                     new JsonObject { ["limit"] = 100, ["service"] = "checkout", ["cursor"] = cursor },
                     new JsonObject { ["limit"] = 100, ["since"] = "-30m", ["cursor"] = cursor },
                     new JsonObject { ["limit"] = 100, ["fields"] = new JsonArray("trace_id"), ["cursor"] = cursor }
                 })
        {
            var wrongQuery = await RunAsync(store, snap1, "traces_slowest", mutated.ToJsonString());
            Assert.IsTrue(wrongQuery.IsError, mutated.ToJsonString());
            Assert.AreEqual("cursor", wrongQuery.Content.GetProperty("field").GetString());
            var queryMsg = wrongQuery.Content.GetProperty("message").GetString()!;
            Assert.Contains("query arguments", queryMsg);
            Assert.DoesNotContain("snapshot, tool, or query", queryMsg);
        }

        // 4. Offset mismatch (out of range and non-numeric)
        var padded = cursor.Replace('-', '+').Replace('_', '/');
        var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded.PadRight((padded.Length + 3) / 4 * 4, '=')))
            .Split('|');
        foreach (var badOffset in new[] { "99999", "bad" })
        {
            parts[2] = badOffset;
            var tampered = Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join('|', parts)))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var wrongOffset = await RunAsync(store, snap1, "traces_slowest",
                new JsonObject { ["limit"] = 100, ["cursor"] = tampered }.ToJsonString());
            Assert.IsTrue(wrongOffset.IsError, badOffset);
            Assert.AreEqual("cursor", wrongOffset.Content.GetProperty("field").GetString());
            var offsetMsg = wrongOffset.Content.GetProperty("message").GetString()!;
            Assert.Contains("offset", offsetMsg);
            Assert.DoesNotContain("snapshot, tool, or query", offsetMsg);
        }
    }

    [TestMethod]
    public async Task Since_Iso8601DurationsAndSilentForRoundTrip_FiltersWindowAndRefusesInvalid()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        // Trace 1 at -90m, Trace 2 at -10m.
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddMinutes(-90)), offset: 0),
            context.CancellationToken);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddMinutes(-10)), offset: 1),
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        foreach (var (iso, equivalent, expectedCount) in new[]
                 {
                     ("PT15M", "-15m", 1),
                     ("-PT15M", "-15m", 1),
                     ("PT1H", "-1h", 1),
                     ("PT1H30M", "-90m", 2),
                     ("P1D", "-1d", 2),
                     ("P1DT2H30M", "-1590m", 2)
                 })
        {
            var isoResult = await RunAsync(store, snapshot, "traces_slowest",
                new JsonObject { ["since"] = iso }.ToJsonString());
            Assert.IsFalse(isoResult.IsError, iso + ": " + isoResult.Content.GetRawText());
            Assert.AreEqual(expectedCount, isoResult.Content.GetProperty("traces").GetArrayLength(), iso);
            var shortResult = await RunAsync(store, snapshot, "traces_slowest",
                new JsonObject { ["since"] = equivalent }.ToJsonString());
            Assert.AreEqual(shortResult.Content.GetRawText(), isoResult.Content.GetRawText(), iso);
        }

        // Round-trip silent_for from sources_status directly into since.
        var sources = await RunAsync(store, snapshot, "sources_status", "{}");
        Assert.IsFalse(sources.IsError);
        var silentFor = sources.Content.GetProperty("services")[0].GetProperty("signals").EnumerateArray()
            .First(static s => s.GetProperty("kind").GetString() == "silent")
            .GetProperty("silent_for").GetString()!;
        var roundTripped = await RunAsync(store, snapshot, "traces_slowest",
            new JsonObject { ["since"] = silentFor }.ToJsonString());
        Assert.IsFalse(roundTripped.IsError, silentFor + ": " + roundTripped.Content.GetRawText());
        Assert.AreEqual(1, roundTripped.Content.GetProperty("traces").GetArrayLength());

        // Invalid ISO-8601 durations and fallback error message.
        foreach (var bad in new[] { "P1Y", "P1M", "PT0S", "P", "PT" })
        {
            var refused = await RunAsync(store, snapshot, "sources_status",
                new JsonObject { ["since"] = bad }.ToJsonString());
            Assert.IsTrue(refused.IsError, bad);
            Assert.AreEqual("invalid_argument", refused.Content.GetProperty("code").GetString(), bad);
            Assert.AreEqual("since", refused.Content.GetProperty("field").GetString(), bad);
        }

        foreach (var fallback in new[] { "tomorrow", "2030-01-01T00:00:00Z" })
        {
            var refused = await RunAsync(store, snapshot, "sources_status",
                new JsonObject { ["since"] = fallback }.ToJsonString());
            Assert.IsTrue(refused.IsError, fallback);
            var message = refused.Content.GetProperty("message").GetString()!;
            Assert.Contains("-15m", message, fallback);
            Assert.Contains("PT15M", message, fallback);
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
