using System.Diagnostics;
using DuckDB.NET.Data;
using Google.Protobuf;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Trace.V1;

namespace Nami.IntegrationTests;

/// <summary>
///     A batch of more than one row goes through DuckDB's appender into a temporary table and from there into the
///     table in one statement (ledger N48). These tests hold what a batch promises whatever its size.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class StorageBatchWriteTests(TestContext context)
{
    /// <summary>
    ///     nami sets no memory limit of its own. A default of 512 MiB refused a metrics request of 2,000 data
    ///     points, inside the ingest bounds, with "Out of Memory Error (511.7/512.0 MiB)" (evaluator-18). A store
    ///     that was given no limit has the one DuckDB gives any database; an operator's limit replaces it.
    /// </summary>
    [TestMethod]
    [DataRow(null, ArgumentsDisplayName = "No limit configured: DuckDB's own default")]
    [DataRow("256MB", ArgumentsDisplayName = "A configured limit is the limit")]
    public async Task Open_MemoryLimit_IsTheConfiguredOneOrDuckDbsOwn(string? configured)
    {
        var path = DatabasePath("limit.duckdb");
        await using var store = new DuckDbStore(path, memoryLimit: configured);

        // A connection to the same file shares the store's native instance, and its settings.
        var inEffect = Scalar(path, "SELECT current_setting('memory_limit')");
        var duckDbsOwn = Scalar(DatabasePath("plain.duckdb"), "SELECT current_setting('memory_limit')");
        Assert.AreEqual(configured is null ? duckDbsOwn : "244.1 MiB", inEffect);
    }

    /// <summary>A logs request at the record bound is one batch too: every row is stored, numbered in its order.</summary>
    [TestMethod]
    public async Task InsertLogs_BatchAtTheRecordBound_StoresEveryRowInOrder()
    {
        var path = DatabasePath("logs.duckdb");
        var scope = new OpenTelemetry.Proto.Logs.V1.ScopeLogs();
        for (var i = 0; i < IngestLimits.DefaultMaxRequestRecords; i++)
        {
            scope.LogRecords.Add(new OpenTelemetry.Proto.Logs.V1.LogRecord
            {
                TimeUnixNano = 1_000_000_000UL + (ulong)i,
                Body = new OpenTelemetry.Proto.Common.V1.AnyValue { StringValue = "record " + (uint)i }
            });
        }

        var request = new OpenTelemetry.Proto.Collector.Logs.V1.ExportLogsServiceRequest
        {
            ResourceLogs = { new OpenTelemetry.Proto.Logs.V1.ResourceLogs { ScopeLogs = { scope } } }
        };
        var rows = IngestionStorageMapper.ToLogStorageRows(OtlpConverter.ConvertLogs(request, Nami.Tests.Infrastructure.TestData.AnyReceivedTime));
        await using (var store = new DuckDbStore(path))
            await store.InsertLogsAsync(rows, context.CancellationToken);

        Assert.AreEqual((long)rows.Count, Scalar(path, "SELECT count(*) FROM logs"));
        // The sequence a row gets follows its place in the batch.
        Assert.AreEqual(0L, Scalar(path,
            "SELECT count(*) FROM (SELECT time_unix_nano, lag(time_unix_nano) OVER (ORDER BY ingest_sequence) AS " +
            "previous FROM logs) WHERE previous IS NOT NULL AND time_unix_nano <> previous + 1"));
    }

    /// <summary>
    ///     A batch that holds one span twice applies both, in order, as two batches would: the later one is what
    ///     is stored. Before, the earlier one won when the two fell into the same statement of 100 rows and the
    ///     later one when they did not.
    /// </summary>
    [TestMethod]
    [DataRow(1, ArgumentsDisplayName = "The repeat is the next row")]
    [DataRow(150, ArgumentsDisplayName = "The repeat is 150 rows later")]
    public async Task Enqueue_BatchRepeatingASpan_StoresTheLaterOccurrence(int distance)
    {
        var path = DatabasePath("repeat.duckdb");
        var rows = Rows(distance + 20);
        rows.Insert(distance, rows[0] with { Name = "later" });
        await using (var store = new DuckDbStore(path))
            await store.EnqueueAsync(new SpanBatch(rows), context.CancellationToken);

        Assert.AreEqual((long)(distance + 20), Scalar(path, "SELECT count(*) FROM spans"));
        Assert.AreEqual("later", Scalar(path, $"SELECT name FROM spans WHERE span_id = '{rows[0].SpanId}'"));
    }

    /// <summary>
    ///     A batch that holds spans several times stores what the same rows store one batch each: the last
    ///     occurrence in every column, and for the service name the last occurrence that names one. An occurrence
    ///     that leaves any other column empty empties it. The number of the write that stored a row
    ///     (<c>ingest_seq</c>, VersionedTable.cs) is left out: one batch is one write and a batch a row is a write a
    ///     row, so the two stores differ there by design.
    /// </summary>
    [TestMethod]
    public async Task Enqueue_BatchRepeatingSpans_StoresWhatOneBatchARowStores()
    {
        var batched = DatabasePath("repeats-batched.duckdb");
        var single = DatabasePath("repeats-single.duckdb");
        var distinct = Rows(4);
        List<SpanStorageRow> rows =
        [
            distinct[0] with { Name = "first", ServiceName = "service a", SessionId = "session", StatusMessage = "one" },
            distinct[1],
            distinct[0] with { Name = "second", ServiceName = null, SessionId = null },
            distinct[2] with { ServiceName = null },
            distinct[0] with { Name = "third", ServiceName = "service b", SessionId = "session" },
            distinct[2] with { Name = "other later", ServiceName = "service c" },
            distinct[0] with { Name = "last", ServiceName = null, SessionId = null, GenAiInputTokens = 7 },
            distinct[2] with { Name = "other last", ServiceName = null, AttributesJson = null },
            distinct[3]
        ];
        await using (var store = new DuckDbStore(batched))
            await store.EnqueueAsync(new SpanBatch(rows), context.CancellationToken);
        await using (var store = new DuckDbStore(single))
        {
            foreach (var row in rows)
                await store.EnqueueAsync(new SpanBatch([row]), context.CancellationToken);
        }

        Assert.AreEqual(4L, Scalar(batched, "SELECT count(*) FROM spans"));
        Assert.AreSequenceEqual(StoreDump.Read(single, "spans.ingest_seq")["spans"],
            StoreDump.Read(batched, "spans.ingest_seq")["spans"]);
        Assert.AreEqual("last|service b|<null>|7|<null>", Scalar(batched,
            "SELECT concat_ws('|', name, service_name, coalesce(session_id, '<null>'), gen_ai_input_tokens, " +
            $"coalesce(status_message, '<null>')) FROM spans WHERE span_id = '{distinct[0].SpanId}'"));
        Assert.AreEqual("other last|service c|<null>", Scalar(batched,
            "SELECT concat_ws('|', name, service_name, coalesce(attributes_json::VARCHAR, '<null>')) FROM spans " +
            $"WHERE span_id = '{distinct[2].SpanId}'"));
    }

    /// <summary>
    ///     A request at the record bound that repeats one span is stored in the time an exporter waits. Every
    ///     occurrence was one statement over the whole batch: 80 s for 3,000 occurrences, during which no other
    ///     write and no tool call was served, against a quarter of a second for 3,000 different spans.
    /// </summary>
    [TestMethod]
    public async Task Enqueue_BatchAtTheRecordBoundRepeatingOneSpan_IsStoredInAnExportersTime()
    {
        var path = DatabasePath("repeat-bound.duckdb");
        var span = Rows(1)[0];
        var rows = Enumerable.Range(0, IngestLimits.DefaultMaxRequestRecords).Select(occurrence => span with
        {
            Name = "occurrence " + (uint)occurrence, ServiceName = occurrence is 10 ? "service" : null
        }).ToList();
        TimeSpan elapsed;
        await using (var store = new DuckDbStore(path))
        {
            var started = Stopwatch.GetTimestamp();
            await store.EnqueueAsync(new SpanBatch(rows), context.CancellationToken);
            elapsed = Stopwatch.GetElapsedTime(started);
        }

        Assert.AreEqual(1L, Scalar(path, "SELECT count(*) FROM spans"));
        Assert.AreEqual($"occurrence {(uint)(rows.Count - 1)}|service",
            Scalar(path, "SELECT concat_ws('|', name, service_name) FROM spans"));
        Assert.IsLessThan(TimeSpan.FromSeconds(10), elapsed);
    }

    /// <summary>A request at the record bound is one batch: every row is stored, each as it was mapped.</summary>
    [TestMethod]
    public async Task Enqueue_BatchAtTheRecordBound_StoresEveryRow()
    {
        var path = DatabasePath("bound.duckdb");
        var rows = Rows(IngestLimits.DefaultMaxRequestRecords);
        await using (var store = new DuckDbStore(path))
            await store.EnqueueAsync(new SpanBatch(rows), context.CancellationToken);

        Assert.AreEqual((long)rows.Count, Scalar(path, "SELECT count(*) FROM spans"));
        Assert.AreEqual((long)rows.Count, Scalar(path,
            "SELECT count(*) FROM spans WHERE name = 'span ' || (end_time_unix_nano - 2000000000)::VARCHAR " +
            "AND duration_ns = 1000000000 AND attributes_json IS NOT NULL"));
    }

    /// <summary>
    ///     A metrics request at the record bound is stored in the time an exporter waits, under a memory limit a
    ///     small machine sets. The projection of its points took one statement a point: 26 to 31 s for 3,000 points,
    ///     longer than an OTLP exporter's timeout of 10 s, and more memory than a limit of 512 MiB allows (ledger
    ///     N108). It is now a fixed number of statements a request.
    /// </summary>
    [TestMethod]
    [DataRow(1, ArgumentsDisplayName = "One series of 3,000 points")]
    [DataRow(30, ArgumentsDisplayName = "30 series of 100 points")]
    [DataRow(IngestLimits.DefaultMaxRequestRecords, ArgumentsDisplayName = "3,000 series of one point")]
    public async Task InsertMetrics_RequestAtTheRecordBound_IsStoredUnderASmallLimitInAnExportersTime(int series)
    {
        var path = DatabasePath("metrics-bound.duckdb");
        var points = IngestLimits.DefaultMaxRequestRecords / series;
        var rows = MetricStorageMapper.ToStorageRows(OtlpConverter.ConvertMetrics(MetricsRequest(
            Enumerable.Range(0, series).Select(metric => Gauge("bound." + (uint)metric,
                Enumerable.Range(0, points).Select(point => Point(point, metric * 10_000L + point, point))))), Nami.Tests.Infrastructure.TestData.AnyReceivedTime));
        Assert.HasCount(IngestLimits.DefaultMaxRequestRecords, rows.Observations);
        TimeSpan elapsed;
        await using (var store = new DuckDbStore(path, memoryLimit: "256MB"))
        {
            var started = Stopwatch.GetTimestamp();
            await store.InsertMetricsAsync(rows.Series, rows.Observations, context.CancellationToken);
            elapsed = Stopwatch.GetElapsedTime(started);
        }

        Assert.AreEqual((long)series, Scalar(path, "SELECT count(*) FROM metric_series"));
        Assert.AreEqual((long)rows.Observations.Count, Scalar(path, "SELECT count(*) FROM metric_observations"));
        // Every point is projected with its own value, and every exemplar with its trace.
        Assert.AreEqual((long)rows.Observations.Count, Scalar(path,
            "SELECT count(DISTINCT value) FROM metric_points WHERE has_conflict = 0"));
        Assert.AreEqual((long)rows.Observations.Count, Scalar(path, "SELECT count(*) FROM metric_exemplars"));
        Assert.IsLessThan(TimeSpan.FromSeconds(10), elapsed);
    }

    /// <summary>
    ///     A batch of points stores what the same points store one request each, whatever the batch holds: points
    ///     that repeat a timestamp with the same or another measurement, exemplars, points of a stored series, and
    ///     the whole batch once more. A batch names its points in a temporary table and one point is bound as
    ///     parameters; the statements are the same. The number of the write that stored a series
    ///     (<c>ingest_seq</c>, VersionedTable.cs) is left out: a request is one write, so a point a request takes
    ///     more numbers than a batch, by design.
    /// </summary>
    [TestMethod]
    public async Task InsertMetrics_Batch_StoresWhatItsPointsStoreOneByOne()
    {
        OpenTelemetry.Proto.Metrics.V1.Metric[] first =
        [
            Gauge("plain", Enumerable.Range(0, 40).Select(point => Point(point, point, point % 3 is 0 ? point : null))),
            // One timestamp, three measurements: the first one is kept and the point is marked.
            Gauge("conflict", [Point(1, 5), Point(1, 6), Point(1, 7), Point(2, 1)]),
            // One measurement observed twice, each time with another exemplar; and an exemplar without a trace.
            Gauge("observed", [Point(1, 9, 1), Point(1, 9, 2), Point(2, 4, 3), Point(2, 8, 4), Point(3, 1, 5, false)]),
            Histogram("histogram", 6)
        ];
        OpenTelemetry.Proto.Metrics.V1.Metric[] second =
        [
            // Other measurements at stored timestamps, stored measurements with new exemplars, and new points.
            Gauge("plain", Enumerable.Range(30, 20).Select(point => Point(point, point % 2 is 0 ? point : -point, 100 + point))),
            Gauge("conflict", [Point(2, 2), Point(3, 3)]),
            Gauge("observed", [Point(1, 9, 6)]),
            Histogram("histogram", 8)
        ];
        var batched = DatabasePath("metrics-batched.duckdb");
        var single = DatabasePath("metrics-single.duckdb");
        await using (var store = new DuckDbStore(batched))
        {
            foreach (var request in new[] { first, second, first })
                await Insert(store, MetricsRequest(request));
        }

        await using (var store = new DuckDbStore(single))
        {
            foreach (var request in new[] { first, second, first })
            {
                foreach (var metric in request)
                {
                    foreach (var point in metric.Gauge?.DataPoints.ToArray() ?? [])
                        await Insert(store, MetricsRequest([Gauge(metric.Name, [point])]));
                    if (metric.Histogram is not { } histogram) continue;
                    foreach (var point in histogram.DataPoints.ToArray())
                    {
                        await Insert(store, MetricsRequest([new OpenTelemetry.Proto.Metrics.V1.Metric
                        {
                            Name = metric.Name,
                            Histogram = new OpenTelemetry.Proto.Metrics.V1.Histogram
                            {
                                AggregationTemporality = histogram.AggregationTemporality, DataPoints = { point }
                            }
                        }]));
                    }
                }
            }
        }

        string[] tables = ["metric_series", "metric_observations", "metric_points", "metric_exemplars"];
        var expected = StoreDump.Read(single, "metric_series.ingest_seq");
        var actual = StoreDump.Read(batched, "metric_series.ingest_seq");
        foreach (var table in tables)
        {
            Assert.IsNotEmpty(expected[table], table);
            Assert.AreSequenceEqual(expected[table], actual[table], table);
        }

        // The first of the three measurements is the one the point keeps.
        Assert.AreEqual(5d, Scalar(batched,
            "SELECT p.value FROM metric_points p JOIN metric_series s USING (project_id, series_id) " +
            "WHERE s.metric_name = 'conflict' AND p.time_unix_nano = 1000000001 AND p.has_conflict = 1"));

        async Task Insert(DuckDbStore store, OpenTelemetry.Proto.Collector.Metrics.V1.ExportMetricsServiceRequest request)
        {
            var rows = MetricStorageMapper.ToStorageRows(OtlpConverter.ConvertMetrics(request, Nami.Tests.Infrastructure.TestData.AnyReceivedTime));
            await store.InsertMetricsAsync(rows.Series, rows.Observations, context.CancellationToken);
        }
    }

    /// <summary>
    ///     A JSON column refuses text that is not JSON, in a batch as in a single row. The batch is refused whole,
    ///     and the store writes the next one.
    /// </summary>
    [TestMethod]
    [DataRow(1, ArgumentsDisplayName = "One row")]
    [DataRow(3, ArgumentsDisplayName = "A batch")]
    public async Task Enqueue_RowWhoseJsonColumnIsNotJson_IsRefusedWholeAndTheStoreGoesOn(int count)
    {
        var path = DatabasePath("json.duckdb");
        var rows = Rows(count);
        rows[^1] = rows[^1] with { AttributesJson = "not json" };
        await using (var store = new DuckDbStore(path))
        {
            var refused = await Assert.ThrowsExactlyAsync<DuckDBException>(async () =>
                await store.EnqueueAsync(new SpanBatch(rows), context.CancellationToken));
            Assert.Contains("Malformed JSON", refused.Message);
            await store.EnqueueAsync(new SpanBatch(Rows(2)), context.CancellationToken);
        }

        Assert.AreEqual(2L, Scalar(path, "SELECT count(*) FROM spans"));
    }

    /// <summary>
    ///     The stored duration is the end minus the start, for every writer: the tools compute it from the bounds,
    ///     so a row that carries another number is refused before it is queued, and its batch with it.
    /// </summary>
    [TestMethod]
    [DataRow(1L, ArgumentsDisplayName = "One nanosecond more")]
    [DataRow(-1L, ArgumentsDisplayName = "One nanosecond less")]
    [DataRow(-1_000_000_000L, ArgumentsDisplayName = "Zero")]
    public async Task Enqueue_DurationThatIsNotEndMinusStart_IsRefusedWhole(long difference)
    {
        var path = DatabasePath("duration.duckdb");
        var rows = Rows(3);
        rows[1] = rows[1] with { DurationNs = (ulong)((long)rows[1].DurationNs + difference) };
        await using (var store = new DuckDbStore(path))
        {
            var refused = await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await store.EnqueueAsync(new SpanBatch(rows), context.CancellationToken));
            Assert.AreEqual("Span duration must equal its end time minus its start time.", refused.Message);
        }

        Assert.AreEqual(0L, Scalar(path, "SELECT count(*) FROM spans"));
    }

    /// <summary>
    ///     Verifies DuckDB 2.0.1 query plans against a populated store: plain inserts avoid MERGE_INTO / HASH_JOIN
    ///     full-table scans, trace-indexed history copy uses an index scan on spans, and key-targeted history unkeep
    ///     touches only the history table.
    /// </summary>
    [TestMethod]
    public async Task PlainInsertAndVersionedHistoryPlans_AvoidFullMainTableScans()
    {
        var path = DatabasePath("explain-plans.duckdb");
        var spanRows = Rows(500);
        for (var i = 0; i < spanRows.Count; i++)
            spanRows[i] = spanRows[i] with
            {
                TraceId = i.ToString("x32", System.Globalization.CultureInfo.InvariantCulture)
            };
        var logRows = Enumerable.Range(0, 500).Select(static i => new LogStorageRow
        {
            ProjectId = ProjectScope.DefaultProjectId,
            LogId = "log_" + i.ToString("x8", System.Globalization.CultureInfo.InvariantCulture),
            SeverityNumber = 9,
            Body = "\"entry\"",
            ServiceName = "svc",
            ResourceJson = """{"service.name":"svc"}"""
        }).ToArray();
        await using (var store = new DuckDbStore(path))
        {
            await store.EnqueueAsync(new SpanBatch(spanRows), context.CancellationToken);
            await store.InsertLogsAsync(logRows, context.CancellationToken);
            // Open a snapshot and overwrite one log so log_history is non-empty when EXPLAIN runs.
            await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);
            await store.InsertLogsAsync([logRows[1] with { Body = "\"updated\"" }], context.CancellationToken);
            await store.CheckpointAsync(context.CancellationToken);
        }

        using var con = new DuckDBConnection(new DuckDBConnectionStringBuilder { DataSource = path }.ConnectionString);
        con.Open();

        // Populate stage tables with one row so DuckDB plans real operators rather than folding Empty Result.
        using (var setup = con.CreateCommand())
        {
            setup.CommandText = SpanStorageRow.CreateStageSql + "; " + LogStorageRow.CreateStageSql;
            setup.ExecuteNonQuery();
        }

        SpanStorageRow.AppendStageBatchArrow(con, [spanRows[0]], context.CancellationToken);
        LogStorageRow.AppendStageBatchArrow(con, [logRows[0]], context.CancellationToken);

        // 1. Plain staged inserts for spans and logs must NOT compile to Merge Into / Hash Join on main table.
        var spanPlainPlan = Explain(con, "EXPLAIN " + SpanStorageRow.MergePlainStageSql);
        Assert.DoesNotContain("Merge Into", spanPlainPlan, "Plain span insert must not use MERGE INTO: " + spanPlainPlan);
        Assert.DoesNotContain("Hash Join", spanPlainPlan, "Plain span insert must not hash-join spans: " + spanPlainPlan);

        var logPlainPlan = Explain(con, "EXPLAIN " + LogStorageRow.MergePlainStageSql);
        Assert.DoesNotContain("Merge Into", logPlainPlan, "Plain log insert must not use MERGE INTO: " + logPlainPlan);
        Assert.DoesNotContain("Hash Join", logPlainPlan, "Plain log insert must not hash-join logs: " + logPlainPlan);

        // 2. UnkeepKeySql touches only the history table (never scans the main table).
        ulong historySeq;
        using (var seqCmd = con.CreateCommand())
        {
            seqCmd.CommandText = "SELECT max(ended_seq) FROM log_history";
            historySeq = Convert.ToUInt64(seqCmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        Assert.IsGreaterThan(0UL, historySeq, "Expected log_history to contain the overwritten log row.");
        var unkeepPlan = Explain(con, "EXPLAIN " + VersionedTable.Logs.UnkeepKeySql, historySeq, "default", "log_00000001");
        Assert.DoesNotContain("main.logs", unkeepPlan, "UnkeepKeySql must never scan main logs table: " + unkeepPlan);
        Assert.DoesNotContain("Hash Join", unkeepPlan, "UnkeepKeySql must not hash-join main logs: " + unkeepPlan);
        Assert.Contains("log_history", unkeepPlan, "UnkeepKeySql must target log_history: " + unkeepPlan);

        // 3. KeepStagedByTraceIdSql on spans filters by trace_id (enabling idx_spans_trace_id index scans at scale).
        Assert.IsNotNull(VersionedTable.Spans.KeepStagedByTraceIdSql);
        var keepByTracePlan = Explain(con, "EXPLAIN " + VersionedTable.Spans.KeepStagedByTraceIdSql, 5UL, 3UL, spanRows[0].TraceId);
        Assert.Contains("trace_id", keepByTracePlan, "KeepStagedByTraceIdSql must filter on trace_id: " + keepByTracePlan);
    }

    /// <summary>
    ///     <see cref="DuckDbStore" /> narrows live-snapshot log conflict checks by <c>trace_id</c>. That optimization
    ///     depends on <c>trace_id</c> being part of the <c>log_id</c> hash in <see cref="IngestionStorageMapper" />,
    ///     so two logs differing only in <c>trace_id</c> can never collide on <c>log_id</c>.
    /// </summary>
    [TestMethod]
    public void LogIdentity_DistinctTraceIdsProduceDistinctLogIds()
    {
        var now = DateTimeOffset.Parse("2026-12-20T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var timeNano = Nami.Tests.Infrastructure.TestData.Nanos(now);
        var requestA = OpenTelemetry.Proto.Collector.Logs.V1.ExportLogsServiceRequest.Parser.ParseJson(
            Nami.Tests.Infrastructure.TestData.ProtobufJson(
                Nami.Tests.Infrastructure.OtlpData.Logs(timeNano,
                    trace: "0123456789abcdef0123456789abcdef", span: "0123456789abcdef")));
        var requestB = OpenTelemetry.Proto.Collector.Logs.V1.ExportLogsServiceRequest.Parser.ParseJson(
            Nami.Tests.Infrastructure.TestData.ProtobufJson(
                Nami.Tests.Infrastructure.OtlpData.Logs(timeNano,
                    trace: "fedcba9876543210fedcba9876543210", span: "0123456789abcdef")));

        var batchA = OtlpConverter.ConvertLogs(requestA, timeNano, IngestLimits.Default);
        var batchB = OtlpConverter.ConvertLogs(requestB, timeNano, IngestLimits.Default);
        var rowsA = IngestionStorageMapper.ToLogStorageRows(batchA, ProjectScope.DefaultProjectId, IngestLimits.Default.MaxRequestStoredBytes);
        var rowsB = IngestionStorageMapper.ToLogStorageRows(batchB, ProjectScope.DefaultProjectId, IngestLimits.Default.MaxRequestStoredBytes);

        Assert.HasCount(1, rowsA);
        Assert.HasCount(1, rowsB);
        Assert.AreNotEqual(rowsA[0].LogId, rowsB[0].LogId,
            "Two logs differing only in trace_id must hash to distinct log_ids.");
    }

    /// <summary>
    ///     The single-writer resource observation cache skips repeated reads while preserving exact change sequence
    ///     numbers across unchanged batches, rolled-back RecordIngestion writes, retention invalidation, and hosted
    ///     project deletion. Each guard is exercised so removing it fails this test.
    /// </summary>
    [TestMethod]
    public async Task ResourceObservationCache_PreservesSequenceAcrossBatchesRollbacksRetentionAndProjectDelete()
    {
        var path = DatabasePath("resource-cache.duckdb");
        var now = DateTimeOffset.Parse("2026-12-20T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(now);
        await using (var store = new DuckDbStore(path, timeProvider: clock))
        {
            var t0 = Nami.Tests.Infrastructure.TestData.Nanos(now);
            // Batch 1 & 2: identical resource -> single observation (sequence 1) and 1 cached service entry.
            await store.InsertLogsAsync([MakeLog("l1", t0, "1.0")], context.CancellationToken);
            await store.InsertLogsAsync([MakeLog("l2", t0 + 1, "1.0")], context.CancellationToken);
            Assert.AreEqual(1L, Scalar(path, "SELECT count(*) FROM resource_observations"));
            Assert.AreEqual(1, store.LatestResourceCacheCount);

            // Batch 3: throw mid-RecordIngestion AFTER element 0 ("2.0") is processed in RecordIngestion so the
            // transaction rolls back. If RecordIngestion mutated _latestResources before commit, Batch 4 below
            // would think "2.0" is already latest and skip inserting sequence 2.
            var failingBatch = new FailMidRecordIngestionList([
                MakeLog("l3", t0 + 2, "2.0"),
                MakeLog("l4-boom", t0 + 3, "2.0")
            ]);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                store.InsertLogsAsync(failingBatch, context.CancellationToken));
            Assert.AreEqual(1L, Scalar(path, "SELECT count(*) FROM resource_observations"));

            // Batch 4: valid write with "2.0" must still see cached "1.0" and record sequence 2.
            clock.Advance(TimeSpan.FromMinutes(1));
            await store.InsertLogsAsync([MakeLog("l4", Nami.Tests.Infrastructure.TestData.Nanos(clock.GetUtcNow()), "2.0")],
                context.CancellationToken);
            Assert.AreEqual(2L, Scalar(path, "SELECT count(*) FROM resource_observations"));
            Assert.AreEqual(2L, Scalar(path, "SELECT max(sequence_number) FROM resource_observations"));
            Assert.AreEqual(1, store.LatestResourceCacheCount);

            // Retention sweep deletes sequence 1 and MUST invalidate _latestResources (checked directly via cache count).
            clock.Advance(TimeSpan.FromDays(10));
            var cutoff = Nami.Tests.Infrastructure.TestData.Nanos(now.AddHours(1));
            await store.DeleteExpiredMetadataAsync(cutoff, context.CancellationToken);
            Assert.AreEqual(1L, Scalar(path, "SELECT count(*) FROM resource_observations"));
            Assert.AreEqual(0, store.LatestResourceCacheCount,
                "DeleteExpiredMetadataAsync must clear _latestResources.");

            await store.InsertLogsAsync([MakeLog("l5", Nami.Tests.Infrastructure.TestData.Nanos(clock.GetUtcNow()), "3.0")],
                context.CancellationToken);
            Assert.AreEqual(2L, Scalar(path, "SELECT count(*) FROM resource_observations"));
            Assert.AreEqual(3L, Scalar(path, "SELECT max(sequence_number) FROM resource_observations"));
            Assert.AreEqual(1, store.LatestResourceCacheCount);
        }

        // Hosted project deletion evicts only the deleted project's cached resource entries (keeping sibling projects
        // cached and bounded so deleted projects cannot leak entries in _latestResources).
        var hostedPath = DatabasePath("resource-cache-hosted.duckdb");
        await using var hosted = new DuckDbStore(hostedPath, timeProvider: clock, hosted: new HostedOptions());
        var (project, refusal) = await hosted.CreateProjectAsync(
            new string('a', 64), new string('b', 64), ct: context.CancellationToken);
        var (sibling, siblingRefusal) = await hosted.CreateProjectAsync(
            new string('c', 64), new string('d', 64), ct: context.CancellationToken);
        Assert.IsNull(refusal);
        Assert.IsNull(siblingRefusal);
        Assert.IsNotNull(project);
        Assert.IsNotNull(sibling);
        await hosted.InsertLogsAsync([MakeLog("hl1", Nami.Tests.Infrastructure.TestData.Nanos(clock.GetUtcNow()), "1.0", project.Id)],
            context.CancellationToken);
        await hosted.InsertLogsAsync([MakeLog("hl2", Nami.Tests.Infrastructure.TestData.Nanos(clock.GetUtcNow()), "1.0", sibling.Id)],
            context.CancellationToken);
        Assert.AreEqual(2L, Scalar(hostedPath, "SELECT count(*) FROM resource_observations"));
        Assert.AreEqual(2, hosted.LatestResourceCacheCount);

        await hosted.DeleteProjectAsync(project, context.CancellationToken);
        Assert.AreEqual(1L, Scalar(hostedPath, "SELECT count(*) FROM resource_observations"));
        Assert.AreEqual(1, hosted.LatestResourceCacheCount,
            "DeleteProjectAsync must evict the deleted project's cached resource entries while keeping siblings.");

        // Sibling project remains cached and does not emit a duplicate observation for the unchanged resource.
        await hosted.InsertLogsAsync([MakeLog("hl3", Nami.Tests.Infrastructure.TestData.Nanos(clock.GetUtcNow()), "1.0", sibling.Id)],
            context.CancellationToken);
        Assert.AreEqual(1L, Scalar(hostedPath, "SELECT count(*) FROM resource_observations"));

        static LogStorageRow MakeLog(string id, ulong time, string version, string projectId = ProjectScope.DefaultProjectId) => new()
        {
            ProjectId = projectId,
            LogId = id,
            TimeUnixNano = time,
            ObservedTimeUnixNano = time,
            SeverityNumber = 9,
            Body = "\"ok\"",
            ServiceName = "shop",
            ResourceJson = $$"""{"service.name":"shop","service.version":"{{version}}"}"""
        };
    }

    [TestMethod]
    public async Task ResourceObservationCache_IsolatesDistinctServicesWithIdenticalResourceInSameProject()
    {
        var path = DatabasePath("resource-cache-services.duckdb");
        var now = DateTimeOffset.Parse("2026-12-20T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(now);
        var t0 = Nami.Tests.Infrastructure.TestData.Nanos(now);
        const string sharedResource = """{"deployment.environment.name":"prod","service.version":"1.0"}""";

        await using var store = new DuckDbStore(path, timeProvider: clock);
        await store.InsertLogsAsync([
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                LogId = "svc-a-1",
                TimeUnixNano = t0,
                ObservedTimeUnixNano = t0,
                SeverityNumber = 9,
                Body = "\"a\"",
                ServiceName = "svc-a",
                ResourceJson = sharedResource
            }
        ], context.CancellationToken);
        await store.InsertLogsAsync([
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                LogId = "svc-b-1",
                TimeUnixNano = t0 + 1,
                ObservedTimeUnixNano = t0 + 1,
                SeverityNumber = 9,
                Body = "\"b\"",
                ServiceName = "svc-b",
                ResourceJson = sharedResource
            }
        ], context.CancellationToken);

        Assert.AreEqual(2, store.LatestResourceCacheCount);
        Assert.AreEqual(2L, Scalar(path, "SELECT count(*) FROM resource_observations"));
        Assert.AreEqual(1L, Scalar(path, "SELECT sequence_number FROM resource_observations WHERE service_name = 'svc-a'"));
        Assert.AreEqual(1L, Scalar(path, "SELECT sequence_number FROM resource_observations WHERE service_name = 'svc-b'"));
    }

    [TestMethod]
    public async Task KeepStagedRows_MoreThan64DistinctTraces_PreservesAllOldRowsForLiveSnapshot()
    {
        const int traceCount = 70;
        var path = DatabasePath("keep-staged-over-64-traces.duckdb");
        await using var store = new DuckDbStore(path);

        var initial = DistinctTraceSpans(traceCount, "before");
        await store.EnqueueAsync(new SpanBatch(initial), context.CancellationToken);

        var live = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);
        Assert.HasCount(traceCount, live.Spans);

        var updated = DistinctTraceSpans(traceCount, "after");
        await store.EnqueueAsync(new SpanBatch(updated), context.CancellationToken);

        var restored = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, live.Id, context.CancellationToken);
        Assert.HasCount(traceCount, restored.Spans);
        for (var i = 0; i < traceCount; i++)
        {
            var expectedTraceId = TraceIdFor(i);
            var span = restored.Spans.Single(s => s.TraceId == expectedTraceId);
            Assert.AreEqual($"before-{i}", span.Name, $"Live snapshot lost historical row for trace index {i}.");
        }

        var latest = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);
        Assert.HasCount(traceCount, latest.Spans);
        for (var i = 0; i < traceCount; i++)
        {
            var expectedTraceId = TraceIdFor(i);
            var span = latest.Spans.Single(s => s.TraceId == expectedTraceId);
            Assert.AreEqual($"after-{i}", span.Name);
        }

        static string TraceIdFor(int index) =>
            string.Create(32, index, static (dst, value) =>
            {
                dst.Fill('0');
                value.TryFormat(dst[24..], out _, "x8", System.Globalization.CultureInfo.InvariantCulture);
            });

        static List<SpanStorageRow> DistinctTraceSpans(int count, string prefix)
        {
            var rows = new List<SpanStorageRow>(count);
            for (var i = 0; i < count; i++)
            {
                rows.Add(new SpanStorageRow
                {
                    ProjectId = ProjectScope.DefaultProjectId,
                    TraceId = TraceIdFor(i),
                    SpanId = "0000000000000001",
                    Name = $"{prefix}-{i}",
                    Kind = 1,
                    StartTimeUnixNano = 1_000_000_000UL + (ulong)i,
                    EndTimeUnixNano = 2_000_000_000UL + (ulong)i,
                    DurationNs = 1_000_000_000UL,
                    StatusCode = 0,
                    ServiceName = "shop",
                    ResourceJson = """{"service.name":"shop"}"""
                });
            }

            return rows;
        }
    }

    private sealed class FailMidRecordIngestionList(IReadOnlyList<LogStorageRow> inner) : IReadOnlyList<LogStorageRow>
    {
        private int _enumerations;
        public int Count => inner.Count;
        public LogStorageRow this[int index] => inner[index];

        public IEnumerator<LogStorageRow> GetEnumerator()
        {
            var pass = Interlocked.Increment(ref _enumerations);
            for (var i = 0; i < inner.Count; i++)
            {
                // Enumeration 1 is InsertLogsAsync's Any(...) check; enumeration 2 is RecordIngestion's Select(...).
                if (pass == 2 && i == 1)
                    throw new InvalidOperationException("Simulated failure mid-RecordIngestion to trigger rollback.");
                yield return inner[i];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static string Explain(DuckDBConnection connection, string explainSql, params object[] parameters)
    {
        using var command = connection.CreateCommand();
        // CA2100: explainSql is EXPLAIN + a generated or VersionedTable static SQL constant in tests.
        command.CommandText = explainSql;
        foreach (var value in parameters)
            command.Parameters.Add(new DuckDBParameter { Value = value });
        using var reader = command.ExecuteReader();
        var lines = new List<string>();
        while (reader.Read())
        {
            for (var i = 0; i < reader.FieldCount; i++)
                if (!reader.IsDBNull(i)) lines.Add(reader.GetString(i));
        }

        return string.Join("\n", lines);
    }

    /// <summary><paramref name="count" /> spans of one trace; span i is named "span i" and lasts one second.</summary>
    private static List<SpanStorageRow> Rows(int count)
    {
        var scope = new ScopeSpans();
        for (var i = 0; i < count; i++)
        {
            var id = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(id, i + 1);
            scope.Spans.Add(new Span
            {
                TraceId = ByteString.CopyFrom(Enumerable.Repeat((byte)0xAB, 16).ToArray()),
                SpanId = ByteString.CopyFrom(id),
                Name = "span " + (uint)i,
                StartTimeUnixNano = 1_000_000_000UL + (ulong)i,
                EndTimeUnixNano = 2_000_000_000UL + (ulong)i,
                Attributes =
                {
                    new OpenTelemetry.Proto.Common.V1.KeyValue
                    {
                        Key = "ordinal", Value = new OpenTelemetry.Proto.Common.V1.AnyValue { IntValue = i }
                    }
                }
            });
        }

        var request = new ExportTraceServiceRequest { ResourceSpans = { new ResourceSpans { ScopeSpans = { scope } } } };
        return IngestionStorageMapper.ToSpanStorageRows(OtlpConverter.ConvertTraceRequest(request, Nami.Tests.Infrastructure.TestData.AnyReceivedTime));
    }

    private static OpenTelemetry.Proto.Collector.Metrics.V1.ExportMetricsServiceRequest MetricsRequest(
        IEnumerable<OpenTelemetry.Proto.Metrics.V1.Metric> metrics) => new()
    {
        ResourceMetrics =
        {
            new OpenTelemetry.Proto.Metrics.V1.ResourceMetrics
            {
                ScopeMetrics = { new OpenTelemetry.Proto.Metrics.V1.ScopeMetrics { Metrics = { metrics } } }
            }
        }
    };

    private static OpenTelemetry.Proto.Metrics.V1.Metric Gauge(string name,
        IEnumerable<OpenTelemetry.Proto.Metrics.V1.NumberDataPoint> points) => new()
    {
        Name = name, Gauge = new OpenTelemetry.Proto.Metrics.V1.Gauge { DataPoints = { points } }
    };

    /// <summary>A point at <paramref name="time" />; <paramref name="exemplar" /> numbers the trace of its exemplar.</summary>
    private static OpenTelemetry.Proto.Metrics.V1.NumberDataPoint Point(int time, long value, int? exemplar = null,
        bool traced = true)
    {
        var point = new OpenTelemetry.Proto.Metrics.V1.NumberDataPoint
        {
            TimeUnixNano = 1_000_000_000UL + (ulong)time, AsInt = value
        };
        if (exemplar is not { } number) return point;
        var trace = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(trace, number + 1);
        point.Exemplars.Add(new OpenTelemetry.Proto.Metrics.V1.Exemplar
        {
            TimeUnixNano = point.TimeUnixNano, AsInt = value,
            TraceId = traced ? ByteString.CopyFrom(trace) : ByteString.Empty,
            SpanId = traced ? ByteString.CopyFrom(trace, 0, 8) : ByteString.Empty
        });
        return point;
    }

    private static OpenTelemetry.Proto.Metrics.V1.Metric Histogram(string name, ulong count)
    {
        var histogram = new OpenTelemetry.Proto.Metrics.V1.Histogram
        {
            AggregationTemporality = OpenTelemetry.Proto.Metrics.V1.AggregationTemporality.Delta
        };
        for (var time = 0; time < 5; time++)
        {
            histogram.DataPoints.Add(new OpenTelemetry.Proto.Metrics.V1.HistogramDataPoint
            {
                TimeUnixNano = 1_000_000_000UL + (ulong)time, StartTimeUnixNano = 1_000_000_000UL, Count = count,
                Sum = 12.5, ExplicitBounds = { 1, 5 }, BucketCounts = { 1, 2, count - 3 }
            });
        }

        return new OpenTelemetry.Proto.Metrics.V1.Metric { Name = name, Histogram = histogram };
    }

    private static object? Scalar(string path, string sql)
    {
        // The builder quotes a path that holds a separator of the connection string, such as ';' or '='.
        using var connection = new DuckDBConnection(
            new DuckDBConnectionStringBuilder { DataSource = path }.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private string DatabasePath(string name) =>
        Path.Combine(context.TestTempDirectory ?? throw new InvalidOperationException("No test directory"), name);
}
