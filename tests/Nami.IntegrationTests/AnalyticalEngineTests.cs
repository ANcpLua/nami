using System.Globalization;
using System.Text.Json;
using DuckDB.NET.Data;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

/// <summary>
///     Verifies DuckDB 2.0 analytical engine invariants:
///     1. Live MVCC SQL pushdown matches the frozen <see cref="TelemetrySnapshot" /> path byte-for-byte for all 6 tools.
///     2. Copy-on-Write snapshots stay payload-free while live and freeze atomically before writes or retention deletes.
///     3. Apache Arrow bulk staging (&gt;= 64 rows) preserves every column, nullability, and conflict-merge rule.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class AnalyticalEngineTests(TestContext context)
{
    private static readonly DateTimeOffset s_now =
        DateTimeOffset.Parse("2026-12-14T00:00:00Z", CultureInfo.InvariantCulture);

    [TestMethod]
    public async Task LiveSqlPushdown_MatchesFrozenSnapshotByteForByte_AcrossAllSixTools()
    {
        var path = Path.Combine(
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            "sql-vs-frozen.duckdb");
        var clock = new FakeTimeProvider(s_now);
        var baseNs = TestData.Nanos(s_now.AddMinutes(-10));
        var traceNormal = 1.ToString("x32", CultureInfo.InvariantCulture);
        var traceCyclic = 2.ToString("x32", CultureInfo.InvariantCulture);
        var traceOrphan = 3.ToString("x32", CultureInfo.InvariantCulture);

        await using var store = new DuckDbStore(path, timeProvider: clock);

        // Seed diverse spans: normal root+child, cyclic parent pointers, orphan parent pointer, span exception event,
        // error status without exception, deprecated attributes, multiple services.
        var spans = new List<SpanStorageRow>
        {
            new()
            {
                ProjectId = "default",
                TraceId = traceNormal,
                SpanId = 1.ToString("x16", CultureInfo.InvariantCulture),
                ParentSpanId = null,
                Name = "POST /checkout",
                Kind = 2,
                StartTimeUnixNano = baseNs,
                EndTimeUnixNano = baseNs + 50_000_000,
                DurationNs = 50_000_000,
                StatusCode = 1,
                ServiceName = "checkout",
                AttributesJson = """{"http.request.method":"POST"}""",
                ResourceJson = """{"service.name":"checkout","service.version":"1.0.0","deployment.environment":"staging"}"""
            },
            new()
            {
                ProjectId = "default",
                TraceId = traceNormal,
                SpanId = 2.ToString("x16", CultureInfo.InvariantCulture),
                ParentSpanId = 1.ToString("x16", CultureInfo.InvariantCulture),
                Name = "charge_card",
                Kind = 3,
                StartTimeUnixNano = baseNs + 5_000_000,
                EndTimeUnixNano = baseNs + 45_000_000,
                DurationNs = 40_000_000,
                StatusCode = 2,
                StatusMessage = "card declined",
                ServiceName = "payments",
                AttributesJson = """{"error.type":"DeclinedError"}""",
                ResourceJson = """{"service.name":"payments","service.version":"2.1.0","deployment.environment.name":"prod"}""",
                EventsJson = JsonSerializer.Serialize(new List<SpanEventJson>
                {
                    new()
                    {
                        Name = "exception",
                        TimeUnixNano = baseNs + 10_000_000,
                        AttributesJson = """{"exception.type":"PaymentDeclinedException"}"""
                    }
                }, StorageJsonSerializerContext.Default.SpanEventJsonList)
            },
            new()
            {
                ProjectId = "default",
                TraceId = traceCyclic,
                SpanId = 10.ToString("x16", CultureInfo.InvariantCulture),
                ParentSpanId = 11.ToString("x16", CultureInfo.InvariantCulture),
                Name = "cycle_a",
                Kind = 1,
                StartTimeUnixNano = baseNs + 1_000_000,
                EndTimeUnixNano = baseNs + 120_000_000,
                DurationNs = 119_000_000,
                StatusCode = 2,
                ServiceName = "checkout",
                AttributesJson = """{"error.type":"CycleError"}""",
                ResourceJson = """{"service.name":"checkout","service.version":"1.1.0","deployment.environment.name":"prod"}"""
            },
            new()
            {
                ProjectId = "default",
                TraceId = traceCyclic,
                SpanId = 11.ToString("x16", CultureInfo.InvariantCulture),
                ParentSpanId = 10.ToString("x16", CultureInfo.InvariantCulture),
                Name = "cycle_b",
                Kind = 1,
                StartTimeUnixNano = baseNs + 2_000_000,
                EndTimeUnixNano = baseNs + 100_000_000,
                DurationNs = 98_000_000,
                StatusCode = 0,
                ServiceName = "checkout",
                ResourceJson = """{"service.name":"checkout","service.version":"1.1.0","deployment.environment.name":"prod"}"""
            },
            new()
            {
                ProjectId = "default",
                TraceId = traceOrphan,
                SpanId = 20.ToString("x16", CultureInfo.InvariantCulture),
                ParentSpanId = 999.ToString("x16", CultureInfo.InvariantCulture),
                Name = "orphan_root",
                Kind = 2,
                StartTimeUnixNano = baseNs + 3_000_000,
                EndTimeUnixNano = baseNs + 13_000_000,
                DurationNs = 10_000_000,
                StatusCode = 0,
                ServiceName = "inventory",
                ResourceJson = """{"service.name":"inventory","service.version":"3.0.0"}"""
            }
        };
        await store.EnqueueAsync(new SpanBatch(spans), context.CancellationToken);

        // Seed diverse logs: plain string body, non-string integer body, exception via event_name,
        // exception via deprecated event.name attribute.
        var logs = new List<LogStorageRow>
        {
            new()
            {
                ProjectId = "default",
                LogId = "log-1",
                TraceId = traceNormal,
                SpanId = 1.ToString("x16", CultureInfo.InvariantCulture),
                EventName = "exception",
                TimeUnixNano = baseNs + 6_000_000,
                ObservedTimeUnixNano = baseNs + 6_000_000,
                SeverityNumber = 17,
                SeverityText = "ERROR",
                Body = "\"Checkout failed: needle-match\"",
                ServiceName = "checkout",
                AttributesJson = """{"exception.type":"CheckoutException"}""",
                ResourceJson = """{"service.name":"checkout","service.version":"1.1.0","deployment.environment.name":"prod"}"""
            },
            new()
            {
                ProjectId = "default",
                LogId = "log-2",
                TraceId = null,
                SpanId = null,
                EventName = null,
                TimeUnixNano = baseNs + 7_000_000,
                ObservedTimeUnixNano = baseNs + 7_000_000,
                SeverityNumber = 17,
                SeverityText = "ERROR",
                Body = """{"type":"int","value":"4242"}""",
                ServiceName = "payments",
                AttributesJson = """{"event.name":"exception","error.type":"LegacyException"}""",
                ResourceJson = """{"service.name":"payments","service.version":"2.1.0"}"""
            }
        };
        await store.InsertLogsAsync(logs, context.CancellationToken);

        var tools = new NamiToolService(store);
        var cases = new (string Tool, string Args)[]
        {
            ("sources_status", "{}"),
            ("sources_status", """{"service":"checkout"}"""),
            ("errors_recent", "{}"),
            ("errors_recent", """{"service":"payments"}"""),
            ("traces_slowest", """{"limit":10}"""),
            ("traces_slowest", """{"service":"checkout","operation":"POST /checkout"}"""),
            ("logs_search", """{"query":"needle-match"}"""),
            ("logs_search", """{"query":"4242"}"""),
            ("changes_recent", "{}"),
            ("changes_recent", """{"service":"checkout"}"""),
            ("traces_get", $$$"""{"trace_id":"{{{traceNormal}}}"}"""),
            ("traces_get", $$$"""{"trace_id":"{{{traceNormal}}}","service":"payments"}"""),
            ("traces_get", $$$"""{"trace_id":"{{{traceCyclic}}}"}"""),
            ("traces_get", $$$"""{"trace_id":"{{{traceOrphan}}}"}""")
        };

        // Run every case on live SQL path, then materialize the exact same snapshot via ReadSnapshotAsync and run
        // ToolDispatcher.Run directly: every byte of JSON output must match!
        foreach (var (tool, args) in cases)
        {
            using var doc = JsonDocument.Parse(args);
            var live = await tools.InvokeAsync(tool, doc.RootElement, "default", context.CancellationToken);
            Assert.IsFalse(live.IsError, $"{tool} {args} live failed: {live.Content.GetRawText()}");
            var snapshotId = live.Content.GetProperty("snapshot_id").GetString();

            var snapshot = await store.ReadSnapshotAsync("default", snapshotId, context.CancellationToken);
            var frozen = ToolDispatcher.Run(tool, snapshot, doc.RootElement);
            Assert.IsFalse(frozen.IsError, $"{tool} {args} frozen failed: {frozen.Content.GetRawText()}");
            Assert.AreEqual(frozen.Content.GetRawText(), live.Content.GetRawText(),
                $"Mismatch between frozen snapshot and live DuckDB 2.0 SQL for {tool} {args}");
        }
    }

    [TestMethod]
    public async Task CopyOnWriteSnapshots_StayNullWhileLive_AndFreezeAtomicallyBeforeMutation()
    {
        var path = Path.Combine(
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            "cow-snapshots.duckdb");
        var clock = new FakeTimeProvider(s_now);
        var baseNs = TestData.Nanos(s_now.AddMinutes(-5));

        await using var store = new DuckDbStore(path, timeProvider: clock);
        var trace1 = 100.ToString("x32", CultureInfo.InvariantCulture);
        await store.EnqueueAsync(new SpanBatch([
            new SpanStorageRow
            {
                ProjectId = "default",
                TraceId = trace1,
                SpanId = 1.ToString("x16", CultureInfo.InvariantCulture),
                Name = "initial_op",
                Kind = 2,
                StartTimeUnixNano = baseNs,
                EndTimeUnixNano = baseNs + 10_000_000,
                DurationNs = 10_000_000,
                StatusCode = 1,
                ServiceName = "svc-a",
                ResourceJson = """{"service.name":"svc-a","service.version":"1.0.0"}"""
            }
        ]), context.CancellationToken);

        var tools = new NamiToolService(store);
        using var slowestArgs = JsonDocument.Parse("{}");
        var before = await tools.InvokeAsync("traces_slowest", slowestArgs.RootElement, "default",
            context.CancellationToken);
        Assert.IsFalse(before.IsError);
        var snapshotId = before.Content.GetProperty("snapshot_id").GetString()!;
        Assert.AreEqual(1, before.Content.GetProperty("traces").GetArrayLength());

        // While unmutated, payload in read_snapshots must stay NULL (zero-copy live snapshot).
        await using (var probe = new DuckDBConnection($"DataSource={path}"))
        {
            probe.Open();
            await using var cmd = probe.CreateCommand();
            cmd.CommandText = "SELECT payload IS NULL FROM read_snapshots WHERE snapshot_id = $1";
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshotId });
            Assert.IsTrue((bool)cmd.ExecuteScalar()!, "Live snapshot should have payload IS NULL before mutation.");
        }

        // Mutate the project by ingesting a second trace AND advancing the clock.
        clock.Advance(TimeSpan.FromSeconds(30));
        var trace2 = 200.ToString("x32", CultureInfo.InvariantCulture);
        await store.EnqueueAsync(new SpanBatch([
            new SpanStorageRow
            {
                ProjectId = "default",
                TraceId = trace2,
                SpanId = 2.ToString("x16", CultureInfo.InvariantCulture),
                Name = "later_op",
                Kind = 2,
                StartTimeUnixNano = baseNs + 20_000_000,
                EndTimeUnixNano = baseNs + 90_000_000,
                DurationNs = 70_000_000,
                StatusCode = 2,
                ServiceName = "svc-a",
                ResourceJson = """{"service.name":"svc-a","service.version":"2.0.0"}"""
            }
        ]), context.CancellationToken);

        // Mutation must have triggered Copy-on-Write freeze of the active snapshot.
        await using (var probe = new DuckDBConnection($"DataSource={path}"))
        {
            probe.Open();
            await using var cmd = probe.CreateCommand();
            cmd.CommandText = "SELECT payload IS NOT NULL FROM read_snapshots WHERE snapshot_id = $1";
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshotId });
            Assert.IsTrue((bool)cmd.ExecuteScalar()!, "Mutation must freeze active live snapshot payload via CoW.");
        }

        // Replaying the original snapshot_id must return the exact pre-mutation answer byte-for-byte.
        using var replayArgs = JsonDocument.Parse($$$"""{"snapshot_id":"{{{snapshotId}}}"}""");
        var replayed = await tools.InvokeAsync("traces_slowest", replayArgs.RootElement, "default",
            context.CancellationToken);
        Assert.IsFalse(replayed.IsError);
        Assert.AreEqual(before.Content.GetRawText(), replayed.Content.GetRawText(),
            "Frozen CoW snapshot replay must remain byte-identical after later mutations.");

        // Meanwhile a fresh call sees both traces.
        var after = await tools.InvokeAsync("traces_slowest", slowestArgs.RootElement, "default",
            context.CancellationToken);
        Assert.IsFalse(after.IsError);
        Assert.AreEqual(2, after.Content.GetProperty("traces").GetArrayLength());
    }

    [TestMethod]
    public async Task ArrowBulkStaging_PreservesNullableColumnsAndConflictMerges()
    {
        var path = Path.Combine(
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            "arrow-bulk.duckdb");
        var clock = new FakeTimeProvider(s_now);
        var baseNs = TestData.Nanos(s_now.AddMinutes(-2));

        await using var store = new DuckDbStore(path, timeProvider: clock);

        // 128 spans (>= ArrowBatchThreshold 64), mixing nulls, populated GenAI columns, and duplicate keys.
        var spans = new List<SpanStorageRow>(128);
        for (var i = 0; i < 128; i++)
        {
            var isEven = (i & 1) == 0;
            spans.Add(new SpanStorageRow
            {
                ProjectId = "default",
                TraceId = (i / 4 + 1).ToString("x32", CultureInfo.InvariantCulture),
                SpanId = (i + 1).ToString("x16", CultureInfo.InvariantCulture),
                ParentSpanId = isEven ? null : i.ToString("x16", CultureInfo.InvariantCulture),
                SessionId = isEven ? $"sess-{i % 5}" : null,
                Name = $"op-{i}",
                Kind = (byte)(i % 5),
                StartTimeUnixNano = baseNs + (ulong)i * 1_000_000,
                EndTimeUnixNano = baseNs + (ulong)i * 1_000_000 + 5_000_000,
                DurationNs = 5_000_000,
                StatusCode = (byte)(i % 3),
                ServiceName = isEven ? "arrow-svc" : null,
                GenAiProviderName = isEven ? "anthropic" : null,
                GenAiInputTokens = isEven ? 100L + i : null,
                GenAiOutputTokens = isEven ? 50L + i : null,
                Flags = isEven ? (uint)1 : null,
                AttributesJson = isEven ? """{"k":"v"}""" : null,
                ResourceJson = """{"service.name":"arrow-svc"}"""
            });
        }

        await store.EnqueueAsync(new SpanBatch(spans), context.CancellationToken);

        // 128 logs (>= ArrowBatchThreshold 64), including duplicate log_id to test occurrence merge with Arrow.
        var logs = new List<LogStorageRow>(128);
        for (var i = 0; i < 128; i++)
        {
            var logKey = i == 127 ? "log-000" : $"log-{i:D3}";
            logs.Add(new LogStorageRow
            {
                ProjectId = "default",
                LogId = logKey,
                TraceId = (i / 4 + 1).ToString("x32", CultureInfo.InvariantCulture),
                SpanId = (i + 1).ToString("x16", CultureInfo.InvariantCulture),
                TimeUnixNano = baseNs + (ulong)i * 500_000,
                ObservedTimeUnixNano = baseNs + (ulong)(i == 127 ? 100 : i * 500_000),
                SeverityNumber = 9,
                SeverityText = i == 127 ? "WARN" : "INFO",
                Body = $"\"arrow-log-{i}\"",
                ServiceName = "arrow-svc",
                ResourceJson = """{"service.name":"arrow-svc"}"""
            });
        }

        await store.InsertLogsAsync(logs, context.CancellationToken);

        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.HasCount(128, snapshot.Spans);
        Assert.HasCount(127, snapshot.Logs);
        var mergedLog = snapshot.Logs.Single(static l => l.LogId == "log-000");
        Assert.AreEqual("WARN", mergedLog.SeverityText);
        Assert.AreEqual(baseNs, mergedLog.ObservedTimeUnixNano); // min(baseNs, baseNs + 100) == baseNs
        var evenSpan = snapshot.Spans.Single(static s => s.Name == "op-4");
        Assert.AreEqual(104L, evenSpan.GenAiInputTokens);
        Assert.AreEqual("anthropic", evenSpan.GenAiProviderName);
        var oddSpan = snapshot.Spans.Single(static s => s.Name == "op-5");
        Assert.IsNull(oddSpan.GenAiInputTokens);
        Assert.IsNull(oddSpan.ServiceName);
    }

    [TestMethod]
    public async Task CopyOnWriteSnapshot_RolledBackWrite_PreservesUnfrozenFlagAndFreezesOnNextCommit()
    {
        var path = Path.Combine(
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            "cow-rollback.duckdb");
        var clock = new FakeTimeProvider(s_now);
        var baseNs = TestData.Nanos(s_now.AddMinutes(-5));

        await using var store = new DuckDbStore(path, timeProvider: clock);
        var trace1 = 301.ToString("x32", CultureInfo.InvariantCulture);
        await store.EnqueueAsync(new SpanBatch([
            new SpanStorageRow
            {
                ProjectId = "default",
                TraceId = trace1,
                SpanId = 1.ToString("x16", CultureInfo.InvariantCulture),
                Name = "before_rollback",
                Kind = 2,
                StartTimeUnixNano = baseNs,
                EndTimeUnixNano = baseNs + 10_000_000,
                DurationNs = 10_000_000,
                StatusCode = 1,
                ServiceName = "svc-a",
                ResourceJson = """{"service.name":"svc-a"}"""
            }
        ]), context.CancellationToken);

        var tools = new NamiToolService(store);
        using var slowestArgs = JsonDocument.Parse("{}");
        var before = await tools.InvokeAsync("traces_slowest", slowestArgs.RootElement, "default",
            context.CancellationToken);
        Assert.IsFalse(before.IsError);
        var snapshotId = before.Content.GetProperty("snapshot_id").GetString()!;

        // Trigger a write whose transaction rolls back AFTER FreezeLiveSnapshotsIfNeeded runs
        // (LogId is NOT NULL, so staging/merge throws before CommitAsync).
        await Assert.ThrowsAsync<DuckDBException>(() => store.InsertLogsAsync([
            new LogStorageRow
            {
                ProjectId = "default",
                LogId = null!,
                TimeUnixNano = baseNs + 1_000_000,
                ObservedTimeUnixNano = baseNs + 1_000_000,
                SeverityNumber = 9,
                ServiceName = "svc-a"
            }
        ], context.CancellationToken));

        // The rolled-back transaction must have left payload NULL in read_snapshots.
        await using (var probe = new DuckDBConnection($"DataSource={path}"))
        {
            probe.Open();
            await using var cmd = probe.CreateCommand();
            cmd.CommandText = "SELECT payload IS NULL FROM read_snapshots WHERE snapshot_id = $1";
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshotId });
            Assert.IsTrue((bool)cmd.ExecuteScalar()!, "Rolled-back write must not leave a frozen payload behind.");
        }

        // A subsequent valid mutation must STILL see _hasUnfrozenSnapshots == 1 and freeze the live snapshot.
        clock.Advance(TimeSpan.FromSeconds(10));
        var trace2 = 302.ToString("x32", CultureInfo.InvariantCulture);
        await store.EnqueueAsync(new SpanBatch([
            new SpanStorageRow
            {
                ProjectId = "default",
                TraceId = trace2,
                SpanId = 2.ToString("x16", CultureInfo.InvariantCulture),
                Name = "after_rollback",
                Kind = 2,
                StartTimeUnixNano = baseNs + 20_000_000,
                EndTimeUnixNano = baseNs + 80_000_000,
                DurationNs = 60_000_000,
                StatusCode = 1,
                ServiceName = "svc-a",
                ResourceJson = """{"service.name":"svc-a"}"""
            }
        ]), context.CancellationToken);

        using var replayArgs = JsonDocument.Parse($$$"""{"snapshot_id":"{{{snapshotId}}}"}""");
        var replayed = await tools.InvokeAsync("traces_slowest", replayArgs.RootElement, "default",
            context.CancellationToken);
        Assert.IsFalse(replayed.IsError);
        Assert.AreEqual(before.Content.GetRawText(), replayed.Content.GetRawText(),
            "Snapshot must still be frozen and immutable after an earlier rolled-back write.");
    }

    [TestMethod]
    public async Task ToolDispatcher_Page_TightMaxBytesAcrossCursorBoundary_PaginatesWithoutEnvelopeError()
    {
        var path = Path.Combine(
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            "cursor-margin.duckdb");
        var clock = new FakeTimeProvider(s_now);
        var baseNs = TestData.Nanos(s_now.AddMinutes(-5));

        await using var store = new DuckDbStore(path, timeProvider: clock);
        var spans = new List<SpanStorageRow>(6);
        for (var i = 1; i <= 6; i++)
        {
            spans.Add(new SpanStorageRow
            {
                ProjectId = "default",
                TraceId = i.ToString("x32", CultureInfo.InvariantCulture),
                SpanId = i.ToString("x16", CultureInfo.InvariantCulture),
                Name = $"operation-name-{i:D2}-padding-for-realistic-envelope",
                Kind = 2,
                StartTimeUnixNano = baseNs + (ulong)i * 1_000_000,
                EndTimeUnixNano = baseNs + (ulong)i * 1_000_000 + (ulong)(10_000_000 * i),
                DurationNs = (ulong)(10_000_000 * i),
                StatusCode = 1,
                ServiceName = "checkout",
                ResourceJson = """{"service.name":"checkout"}"""
            });
        }

        await store.EnqueueAsync(new SpanBatch(spans), context.CancellationToken);
        var tools = new NamiToolService(store);

        // Sweep tight max_bytes budgets across every byte offset from the minimum valid budget (1024)
        // through 2 items so any cursor-margin underestimate (previously 160 vs 164-174 bytes) fails loudly.
        for (var maxBytes = 1024; maxBytes <= 1280; maxBytes++)
        {
            using var args = JsonDocument.Parse($$$"""{"max_bytes":{{{maxBytes}}}}""");
            var page = await tools.InvokeAsync("traces_slowest", args.RootElement, "default",
                context.CancellationToken);
            Assert.IsFalse(page.IsError,
                $"max_bytes={maxBytes} should return a valid truncated page, got: {page.Content.GetRawText()}");
            Assert.IsLessThanOrEqualTo(maxBytes, System.Text.Encoding.UTF8.GetByteCount(page.Content.GetRawText()));
            Assert.IsGreaterThan(0, page.Content.GetProperty("traces").GetArrayLength());
        }
    }
}
