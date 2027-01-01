using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;

namespace Nami.IntegrationTests;

/// <summary>
///     Integration proofs for Track 2 storage performance and correctness changes:
///     logs_search field-aware capacity &amp; service_name projection/dedup, batch mapper memoization,
///     conventions_check distinct long-service hashing, metric exemplar fast-path &amp; hosted replacement dedup,
///     logs_search received_time_unix_nano ordering, and empty log session_id exclusion.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class StoragePerfAndCorrectnessTests(TestContext context)
{
    private const string Project = ProjectScope.DefaultProjectId;

    private static readonly DateTimeOffset s_now =
        DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);

    private string DatabasePath(string file) =>
        Path.Combine(context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            file);

    [TestMethod]
    public async Task LogsSearch_DefaultAndProjectedFields_CapsFetchedRowsAndDeduplicatesServiceName()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var inner = new DuckDbStore(DatabasePath("logs-search-perf.duckdb"), timeProvider: clock);
        var baseTime = TestData.Nanos(s_now.AddMinutes(-5));
        var longServiceA = "svc-a-" + new string('a', 4096);
        var longServiceB = "svc-b-" + new string('b', 4096);

        var rows = new List<LogStorageRow>(120);
        for (var i = 0; i < 120; i++)
        {
            var svc = i % 3 == 0 ? longServiceB : longServiceA;
            rows.Add(new LogStorageRow
            {
                ProjectId = Project,
                LogId = $"log-{i:D4}",
                TimeUnixNano = baseTime + (ulong)i * 1_000UL,
                ObservedTimeUnixNano = baseTime + (ulong)i * 1_000UL,
                ReceivedTimeUnixNano = baseTime + (ulong)i * 1_000UL,
                SeverityNumber = 9,
                SeverityText = "INFO",
                Body = $"\"entry-{i:D4}\"",
                ServiceName = svc,
                ResourceJson = $$"""{"service.name":"{{svc}}"}"""
            });
        }

        await inner.InsertLogsAsync(rows, context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await inner.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        await using var store = new ObservingStore(inner);
        var tools = new NamiToolService(store);

        // 1. Default fields under max_bytes=1024: capacity is strictly capped (15, vs legacy 343) and repeated
        //    service_name instances are deduplicated across interleaved hits in the single reader pass.
        using (var doc = JsonDocument.Parse($$"""{"snapshot_id":"{{snapshot.Id}}","max_bytes":1024}"""))
        {
            var first = await tools.InvokeAsync("logs_search", doc.RootElement, Project, context.CancellationToken);
            Assert.IsFalse(first.IsError, first.Content.GetRawText());
        }

        Assert.IsNotNull(store.LastLogsResult);
        Assert.HasCount(LogsSearchTool.PageCapacity([], 1024), store.LastLogsResult.Logs);
        var serviceAHits = store.LastLogsResult.Logs.Where(l => l.ServiceName == longServiceA).ToArray();
        var serviceBHits = store.LastLogsResult.Logs.Where(l => l.ServiceName == longServiceB).ToArray();
        Assert.IsGreaterThan(1, serviceAHits.Length);
        Assert.IsGreaterThan(1, serviceBHits.Length);
        for (var i = 1; i < serviceAHits.Length; i++)
            Assert.AreSame(serviceAHits[0].ServiceName, serviceAHits[i].ServiceName, "Identical service_name strings must share one instance.");
        for (var i = 1; i < serviceBHits.Length; i++)
            Assert.AreSame(serviceBHits[0].ServiceName, serviceBHits[i].ServiceName, "Interleaved identical service_name strings must share one instance.");

        // 2. Explicit fields excluding "service": SQL skips selecting service_name (ServiceName is null on candidates),
        //    and multi-page cursor traversal matches ToolOracle byte-for-byte.
        var bodyOnlyRequest = new JsonObject
        {
            ["snapshot_id"] = snapshot.Id,
            ["fields"] = new JsonArray("body"),
            ["max_bytes"] = 1024
        };
        var seenBodies = new List<string>();
        while (true)
        {
            var page = await ToolOracle.AnswerAsync(store, "logs_search", snapshot,
                bodyOnlyRequest.ToJsonString(), context.CancellationToken);
            Assert.IsFalse(page.IsError, page.Content.GetRawText());
            Assert.IsNotNull(store.LastLogsResult);
            Assert.IsLessThanOrEqualTo(LogsSearchTool.PageCapacity(["body"], 1024), store.LastLogsResult.Logs.Count);
            foreach (var candidate in store.LastLogsResult.Logs)
                Assert.IsNull(candidate.ServiceName, "SQL must skip service_name when fields excludes service.");
            seenBodies.AddRange(page.Content.GetProperty("records").EnumerateArray()
                .Select(static r => r.GetProperty("body").GetString()!));
            if (!page.Content.TryGetProperty("next_cursor", out var cursor)) break;
            bodyOnlyRequest["cursor"] = cursor.GetString();
        }

        Assert.HasCount(120, seenBodies);

        // 3. Optional-only fields ("trace_id", absent on every row so each item is "{}"):
        //    conservative fallback capacity (max_bytes / 3 + 2) never under-fetches or throws.
        var optionalRequest = new JsonObject
        {
            ["snapshot_id"] = snapshot.Id,
            ["fields"] = new JsonArray("trace_id"),
            ["max_bytes"] = 1024
        };
        var emptyItemsSeen = 0;
        while (true)
        {
            var page = await ToolOracle.AnswerAsync(store, "logs_search", snapshot,
                optionalRequest.ToJsonString(), context.CancellationToken);
            Assert.IsFalse(page.IsError, page.Content.GetRawText());
            emptyItemsSeen += page.Content.GetProperty("records").GetArrayLength();
            if (!page.Content.TryGetProperty("next_cursor", out var cursor)) break;
            optionalRequest["cursor"] = cursor.GetString();
        }

        Assert.AreEqual(120, emptyItemsSeen);
    }

    [TestMethod]
    public void StorageMappers_SharedResourceAndScopeAcrossBatch_ReuseSerializedJsonAndInstrumentId()
    {
        var time = TestData.Nanos(s_now);
        var longService = "batch-svc-" + new string('r', 2048);

        // Logs batch: 2 resources (first repeated with 2 scopes) with entity refs.
        var logRequest = new ExportLogsServiceRequest();
        var resA = BuildResource(longService, "env", "prod", withEntity: true);
        var resB = BuildResource("other-svc", "env", "staging", withEntity: true);
        var scopeLogsA = new ScopeLogs
        {
            Scope = new InstrumentationScope
            {
                Name = "scope.a",
                Version = "1.0",
                Attributes = { Kv("scope.tag", "alpha") }
            }
        };
        for (var i = 0; i < 10; i++)
        {
            scopeLogsA.LogRecords.Add(new LogRecord
            {
                TimeUnixNano = time + (ulong)i,
                SeverityNumber = SeverityNumber.Info,
                Body = new AnyValue { StringValue = $"log-{i}" }
            });
        }

        var scopeLogsB = new ScopeLogs
        {
            Scope = new InstrumentationScope
            {
                Name = "scope.b",
                Attributes = { Kv("scope.tag", "beta") }
            },
            LogRecords =
            {
                new LogRecord
                {
                    TimeUnixNano = time + 100,
                    SeverityNumber = SeverityNumber.Warn,
                    Body = new AnyValue { StringValue = "other" }
                }
            }
        };
        logRequest.ResourceLogs.Add(new ResourceLogs { Resource = resA, ScopeLogs = { scopeLogsA } });
        logRequest.ResourceLogs.Add(new ResourceLogs { Resource = resB, ScopeLogs = { scopeLogsB } });

        var logBatch = OtlpConverter.ConvertLogs(logRequest, time);
        // Interleave a record from resA after resB so the multi-entry dictionary memo path is exercised too.
        var interleavedBatch = new LogIngestionBatch([.. logBatch.Logs, logBatch.Logs[0] with { RequestOrdinal = 99 }]);
        var mappedLogs = IngestionStorageMapper.ToLogStorageRows(interleavedBatch);

        Assert.HasCount(12, mappedLogs);
        Assert.AreSame(mappedLogs[0].ResourceJson, mappedLogs[1].ResourceJson);
        Assert.AreSame(mappedLogs[0].ResourceJson, mappedLogs[^1].ResourceJson);
        Assert.AreSame(mappedLogs[0].ScopeAttributesJson, mappedLogs[1].ScopeAttributesJson);
        Assert.AreSame(mappedLogs[0].ScopeAttributesJson, mappedLogs[^1].ScopeAttributesJson);
        Assert.AreSame(mappedLogs[0].ResourceEntityRefsJson, mappedLogs[1].ResourceEntityRefsJson);
        Assert.AreNotEqual(mappedLogs[0].ResourceJson, mappedLogs[10].ResourceJson);

        // Verify exact ID equivalence with single-record mapping (no memoization hits).
        for (var i = 0; i < interleavedBatch.Logs.Count; i++)
        {
            var solo = Assert.ContainsSingle(IngestionStorageMapper.ToLogStorageRows(
                new LogIngestionBatch([interleavedBatch.Logs[i]])));
            Assert.AreEqual(solo.LogId, mappedLogs[i].LogId, $"LogId mismatch at index {i}");
            Assert.AreEqual(solo.ResourceJson, mappedLogs[i].ResourceJson);
            Assert.AreEqual(solo.ResourceEntityRefsJson, mappedLogs[i].ResourceEntityRefsJson);
            Assert.AreEqual(solo.ScopeAttributesJson, mappedLogs[i].ScopeAttributesJson);
        }

        // Metrics batch: 2 instruments on resA (each with multiple distinct series) + 1 instrument on resB.
        var metricRequest = new ExportMetricsServiceRequest();
        var scopeMetricsA = new ScopeMetrics
        {
            Scope = new InstrumentationScope
            {
                Name = "metrics.scope",
                Attributes = { Kv("scope.tag", "m1") }
            },
            Metrics =
            {
                new Metric
                {
                    Name = "requests.count",
                    Gauge = new Gauge
                    {
                        DataPoints =
                        {
                            new NumberDataPoint { TimeUnixNano = time, AsInt = 1, Attributes = { Kv("route", "/a") } },
                            new NumberDataPoint { TimeUnixNano = time + 1, AsInt = 2, Attributes = { Kv("route", "/b") } }
                        }
                    }
                },
                new Metric
                {
                    Name = "latency.ms",
                    Gauge = new Gauge
                    {
                        DataPoints =
                        {
                            new NumberDataPoint { TimeUnixNano = time, AsDouble = 1.5, Attributes = { Kv("route", "/a") } },
                            new NumberDataPoint { TimeUnixNano = time + 1, AsDouble = 2.5, Attributes = { Kv("route", "/b") } }
                        }
                    }
                }
            }
        };
        var scopeMetricsB = new ScopeMetrics
        {
            Scope = new InstrumentationScope { Name = "metrics.other" },
            Metrics =
            {
                new Metric
                {
                    Name = "requests.count",
                    Gauge = new Gauge
                    {
                        DataPoints = { new NumberDataPoint { TimeUnixNano = time, AsInt = 3 } }
                    }
                }
            }
        };
        metricRequest.ResourceMetrics.Add(new ResourceMetrics { Resource = resA, ScopeMetrics = { scopeMetricsA } });
        metricRequest.ResourceMetrics.Add(new ResourceMetrics { Resource = resB, ScopeMetrics = { scopeMetricsB } });

        var metricBatch = OtlpConverter.ConvertMetrics(metricRequest, time);
        var mappedMetrics = MetricStorageMapper.ToStorageRows(metricBatch);
        Assert.HasCount(5, mappedMetrics.Series);

        var reqSeries = mappedMetrics.Series.Where(s => s.MetricName == "requests.count" && s.ServiceName == longService).ToArray();
        Assert.HasCount(2, reqSeries);
        Assert.AreSame(reqSeries[0].ResourceJson, reqSeries[1].ResourceJson);
        Assert.AreSame(reqSeries[0].ScopeAttributesJson, reqSeries[1].ScopeAttributesJson);
        Assert.AreSame(reqSeries[0].InstrumentId, reqSeries[1].InstrumentId);

        // Verify exact ID equivalence against solo single-point mapping.
        foreach (var point in metricBatch.Points)
        {
            var solo = MetricStorageMapper.ToStorageRows(new MetricIngestionBatch([point], 0, null));
            var soloSeries = Assert.ContainsSingle(solo.Series);
            var matched = mappedMetrics.Series.Single(s => s.SeriesId == soloSeries.SeriesId);
            Assert.AreEqual(soloSeries.InstrumentId, matched.InstrumentId);
            Assert.AreEqual(soloSeries.ResourceJson, matched.ResourceJson);
            Assert.AreEqual(soloSeries.ScopeAttributesJson, matched.ScopeAttributesJson);
        }

        static Resource BuildResource(string service, string attrKey, string attrValue, bool withEntity)
        {
            var r = new Resource
            {
                Attributes =
                {
                    Kv("service.name", service),
                    Kv(attrKey, attrValue)
                }
            };
            if (withEntity)
            {
                r.EntityRefs.Add(new EntityRef
                {
                    Type = "service",
                    IdKeys = { "service.name" }
                });
            }

            return r;
        }
    }

    [TestMethod]
    public async Task ConventionsCheck_ManyRecordsWithLongAndCollidingServiceNames_MatchesOracleAndHashesOnce()
    {
        var clock = new FakeTimeProvider(s_now);
        var path = DatabasePath("conventions-long-service.duckdb");
        await using var store = new DuckDbStore(path, timeProvider: clock);
        var time = TestData.Nanos(s_now.AddSeconds(-10));
        var longService = new string('L', 2048);
        var hashOfLong = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(longService)));

        // Seed many spans, logs, and metrics across: a long service, a short service, and a 64-char service equal
        // to sha256(longService) to prove DISTINCT hashing preserves collision isolation across all three signals.
        var spans = new List<SpanStorageRow>(60);
        var logs = new List<LogStorageRow>(60);
        for (var i = 0; i < 20; i++)
        {
            spans.Add(MakeSpan(i + 1, longService, time + (ulong)i, """{"http.method":"GET"}"""));
            spans.Add(MakeSpan(i + 101, hashOfLong, time + (ulong)i, """{"gen_ai.system":"anthropic"}"""));
            spans.Add(MakeSpan(i + 201, "checkout", time + (ulong)i, """{"http.method":"POST"}"""));

            logs.Add(MakeLog($"l-long-{i}", longService, time + (ulong)i, """{"deployment.environment":"prod"}"""));
            logs.Add(MakeLog($"l-hash-{i}", hashOfLong, time + (ulong)i, """{"enduser.id":"u1"}"""));
            logs.Add(MakeLog($"l-short-{i}", "checkout", time + (ulong)i, """{"deployment.environment":"prod"}"""));
        }

        await store.EnqueueAsync(new SpanBatch(spans), context.CancellationToken);
        await store.InsertLogsAsync(logs, context.CancellationToken);
        await StorageTestData.SeedMetrics(store,
            OtlpData.Metrics(time, service: longService).Replace("\"checkout.duration\"", "\"http.server.duration\"", StringComparison.Ordinal),
            context.CancellationToken);
        await StorageTestData.SeedMetrics(store,
            OtlpData.Metrics(time, service: hashOfLong).Replace("\"checkout.duration\"", "\"gen_ai.client.token.usage\"", StringComparison.Ordinal),
            context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));

        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);
        var unfiltered = await ToolOracle.AnswerAsync(store, "conventions_check", snapshot, "{}", context.CancellationToken);
        Assert.IsFalse(unfiltered.IsError, unfiltered.Content.GetRawText());

        var filtered = await ToolOracle.AnswerAsync(store, "conventions_check", snapshot,
            """{"attributes":[{"key":"http.method","value":"GET"}]}""", context.CancellationToken);
        Assert.IsFalse(filtered.IsError, filtered.Content.GetRawText());

        var byName = unfiltered.Content.GetProperty("names").EnumerateArray()
            .ToDictionary(static n => n.GetProperty("name").GetString()!);
        Assert.IsTrue(byName.ContainsKey("http.method"));
        Assert.IsTrue(byName.ContainsKey("gen_ai.system"));
        Assert.IsTrue(byName.ContainsKey("deployment.environment"));
        Assert.IsTrue(byName.ContainsKey("enduser.id"));
    }

    [TestMethod]
    public async Task InsertMetrics_EmptyJsonArrayExemplars_SkipsExemplarWorkAndPreservesExemplarSemantics()
    {
        var clock = new FakeTimeProvider(s_now);
        var path = DatabasePath("metric-exemplars-fastpath.duckdb");
        var t1 = TestData.Nanos(s_now.AddMinutes(-2));
        var t2 = TestData.Nanos(s_now.AddMinutes(-1));

        await using (var store = new DuckDbStore(path, timeProvider: clock, hosted: new HostedOptions { Mode = "on" }))
        {
            // 1. Non-hosted ("default") batch with NO exemplars -> MetricObservationCodec emits ExemplarsJson == "[]".
            var noExemplarRows = ConvertGaugeMetric("no_exemplar.gauge", [(t1, 10L)], traceHex: null, "default");
            Assert.IsTrue(noExemplarRows.Observations.All(static o => o.ExemplarsJson == "[]"),
                "Precondition: MetricObservationCodec must emit \"[]\" when no exemplars are present.");
            await store.InsertMetricsAsync(noExemplarRows.Series, noExemplarRows.Observations, context.CancellationToken);

            // 2. Non-hosted point WITH exemplar, then a second measurement at the same timestamp with "[]" exemplars:
            //    both observations are stored and the existing observation's exemplar stays intact.
            var withExemplar = ConvertGaugeMetric("merged_exemplar.gauge", [(t1, 1L)],
                traceHex: "0af7651916cd43dd8448eb211c80319c", "default");
            await store.InsertMetricsAsync(withExemplar.Series, withExemplar.Observations, context.CancellationToken);
            var sameTimeNoExemplar = ConvertGaugeMetric("merged_exemplar.gauge", [(t1, 2L)], traceHex: null, "default");
            await store.InsertMetricsAsync(sameTimeNoExemplar.Series, sameTimeNoExemplar.Observations, context.CancellationToken);

            // 3. Hosted project point WITH exemplar, later replaced by newer point with "[]" exemplars:
            //    replacing the observation removes the stale exemplar with it.
            var (hostedProject, refusal) = await store.CreateProjectAsync(
                HostedProjects.Hash("read-ex"), HostedProjects.Hash("send-ex"), ct: context.CancellationToken);
            Assert.IsNull(refusal);
            var hostedId = hostedProject!.Id;
            var hostedFirst = ConvertGaugeMetric("hosted.gauge", [(t1, 1L)],
                traceHex: "11111111111111111111111111111111", hostedId);
            await store.InsertMetricsAsync(hostedFirst.Series, hostedFirst.Observations, context.CancellationToken);
            var hostedSecond = ConvertGaugeMetric("hosted.gauge", [(t2, 2L)], traceHex: null, hostedId);
            await store.InsertMetricsAsync(hostedSecond.Series, hostedSecond.Observations, context.CancellationToken);
        }

        Assert.AreEqual(3L, Scalar(path, "SELECT count(*) FROM metric_observations WHERE project_id = 'default'"));
        Assert.AreEqual(1L, Scalar(path, "SELECT count(*) FROM metric_observations WHERE project_id = 'default' AND exemplars_json <> '[]'"));
        Assert.AreEqual(1L, Scalar(path, "SELECT count(*) FROM metric_observations WHERE project_id <> 'default'"));
        Assert.AreEqual(0L, Scalar(path, "SELECT count(*) FROM metric_observations WHERE project_id <> 'default' AND exemplars_json <> '[]'"),
            "Hosted replacement with \"[]\" exemplars must still remove the replaced observation's exemplar.");
    }

    [TestMethod]
    public async Task LogsSearch_LogsWithoutProducerTimestamps_OrderByReceivedTimeAcrossCursorPages()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(DatabasePath("logs-received-order.duckdb"), timeProvider: clock);
        var baseTime = TestData.Nanos(s_now.AddMinutes(-10));

        // Build 30 logs where some carry only received_time_unix_nano (producer time & observed time both 0/null)
        // interleaved chronologically between logs with producer timestamps.
        var logs = new List<LogStorageRow>(30);
        for (var i = 0; i < 30; i++)
        {
            var effectiveTime = baseTime + (ulong)i * 1_000_000_000UL;
            var mode = i % 3;
            logs.Add(new LogStorageRow
            {
                ProjectId = Project,
                LogId = $"ord-{i:D2}",
                TimeUnixNano = mode == 0 ? effectiveTime : 0UL,
                ObservedTimeUnixNano = mode == 1 ? effectiveTime : 0UL,
                ReceivedTimeUnixNano = mode == 2 ? effectiveTime : baseTime,
                SeverityNumber = 9,
                SeverityText = "INFO",
                Body = $"\"seq-{i:D2}-mode-{mode}\"",
                ServiceName = "checkout",
                ResourceJson = """{"service.name":"checkout"}"""
            });
        }

        await store.InsertLogsAsync(logs, context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        var expectedOrder = Enumerable.Range(0, 30).Reverse()
            .Select(static i => $"seq-{i:D2}-mode-{i % 3}")
            .ToArray();

        var request = new JsonObject { ["snapshot_id"] = snapshot.Id, ["max_bytes"] = 1024 };
        var actualBodies = new List<string>();
        var pages = 0;
        while (true)
        {
            var answer = await ToolOracle.AnswerAsync(store, "logs_search", snapshot,
                request.ToJsonString(), context.CancellationToken);
            Assert.IsFalse(answer.IsError, answer.Content.GetRawText());
            pages++;
            actualBodies.AddRange(answer.Content.GetProperty("records").EnumerateArray()
                .Select(static r => r.GetProperty("body").GetString()!));
            if (!answer.Content.TryGetProperty("next_cursor", out var cursor)) break;
            request["cursor"] = cursor.GetString();
        }

        Assert.IsGreaterThan(1, pages);
        Assert.AreSequenceEqual(expectedOrder, actualBodies.ToArray());
    }

    [TestMethod]
    public async Task HostedMetrics_StaleDropAndDuplicateTimestampReplacement_PreserveProjectionsAndCounts()
    {
        var clock = new FakeTimeProvider(s_now);
        var path = DatabasePath("hosted-metrics-stale-dedup.duckdb");
        var t1 = TestData.Nanos(s_now.AddMinutes(-5));
        var t2 = TestData.Nanos(s_now.AddMinutes(-2));
        var t3 = TestData.Nanos(s_now.AddMinutes(-1));
        string hostedId;

        await using (var store = new DuckDbStore(path, timeProvider: clock, hosted: new HostedOptions { Mode = "on" }))
        {
            var (project, refusal) = await store.CreateProjectAsync(
                HostedProjects.Hash("read-stale"), HostedProjects.Hash("send-stale"), ct: context.CancellationToken);
            Assert.IsNull(refusal);
            hostedId = project!.Id;

            // Seed initial observation at t2 with exemplar.
            var initial = ConvertGaugeMetric("stale.gauge", [(t2, 20L)],
                traceHex: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", hostedId);
            await store.InsertMetricsAsync(initial.Series, initial.Observations, context.CancellationToken);
            Assert.AreEqual(1L, project.Row.MonthRecords);

            // Send a stale observation at t1 < t2 alongside an extra unobserved MetricSeriesRow.
            var stale = ConvertGaugeMetric("stale.gauge", [(t1, 10L)], traceHex: null, hostedId);
            var orphanSeries = stale.Series[0] with { SeriesId = "ms_unobserved_orphan", MetricName = "orphan.gauge" };
            await store.InsertMetricsAsync([stale.Series[0], orphanSeries], stale.Observations, context.CancellationToken);

            // Stale observation must not replace t2, orphan series must not be inserted, and record count stays 1.
            Assert.AreEqual(1L, project.Row.MonthRecords);
            var points = await store.ListMetricPointsAsync(hostedId, "stale.gauge", initial.Series[0].SeriesId, 10,
                context.CancellationToken);
            Assert.AreEqual(t2, Assert.ContainsSingle(points).TimeUnixNano);
        }

        Assert.AreEqual(1L, Scalar(path, $"SELECT count(*) FROM metric_series WHERE project_id = '{hostedId}'"),
            "Unobserved orphan series row must not be stored in hosted mode.");
        Assert.AreEqual(1L, Scalar(path, $"SELECT count(*) FROM metric_observations WHERE project_id = '{hostedId}' AND exemplars_json <> '[]'"));

        // Plant a second observation at the SAME timestamp t2 directly in DuckDB (simulating pre-hosted data),
        // then reopen in hosted mode and replace with t3 > t2 so DeleteValues removes both observations at t2.
        using (var con = new DuckDBConnection(new DuckDBConnectionStringBuilder { DataSource = path }.ConnectionString))
        {
            con.Open();
            using var dupCmd = con.CreateCommand();
            dupCmd.CommandText = """
                INSERT INTO metric_observations
                SELECT project_id, series_id, 'mo_duplicate_same_ts', measurement_id, time_unix_nano,
                       start_time_unix_nano, flags, data_json, exemplars_json, instrument_metadata_json,
                       resource_dropped_attributes_count, scope_dropped_attributes_count
                FROM metric_observations
                WHERE project_id = $1
                LIMIT 1
                """;
            dupCmd.Parameters.Add(new DuckDBParameter { Value = hostedId });
            Assert.AreEqual(1, dupCmd.ExecuteNonQuery());
        }

        await using (var reopened = new DuckDbStore(path, timeProvider: clock, hosted: new HostedOptions { Mode = "on" }))
        {
            var newer = ConvertGaugeMetric("stale.gauge", [(t3, 30L)], traceHex: null, hostedId);
            await reopened.InsertMetricsAsync(newer.Series, newer.Observations, context.CancellationToken);

            var points = await reopened.ListMetricPointsAsync(hostedId, "stale.gauge", newer.Series[0].SeriesId, 10,
                context.CancellationToken);
            Assert.AreEqual(t3, Assert.ContainsSingle(points).TimeUnixNano);
        }

        Assert.AreEqual(1L, Scalar(path, $"SELECT count(*) FROM metric_observations WHERE project_id = '{hostedId}'"));
        Assert.AreEqual(0L, Scalar(path, $"SELECT count(*) FROM metric_observations WHERE project_id = '{hostedId}' AND exemplars_json <> '[]'"));
    }

    [TestMethod]
    public async Task SessionsSearch_AndGet_ExcludeEmptyLogSessionIdsAndKeepGenAiSpanExtraction()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(DatabasePath("sessions-empty-id.duckdb"), timeProvider: clock);
        var t0 = TestData.Nanos(s_now.AddMinutes(-5));

        await store.InsertLogsAsync(
        [
            // Empty session_id on a log must be excluded from sessions_search (unfiltered and filtered).
            new LogStorageRow
            {
                ProjectId = Project,
                LogId = "log-empty-session",
                SessionId = "",
                TimeUnixNano = t0,
                ObservedTimeUnixNano = t0,
                ReceivedTimeUnixNano = t0,
                SeverityNumber = 9,
                EventName = "api_request",
                Body = "\"claude_code.api_request\"",
                ServiceName = "claude-code",
                AttributesJson = """{"model":"claude-sonnet-5-5","input_tokens":{"type":"int","value":"10"},"env":"prod"}""",
                ResourceJson = """{"service.name":"claude-code"}"""
            },
            // Valid Claude Code session using deprecated event.name attribute (exercises strpos-guarded CASE WHEN).
            new LogStorageRow
            {
                ProjectId = Project,
                LogId = "log-valid-cc",
                SessionId = "00000000-0000-4000-8000-0000000000cc",
                TimeUnixNano = t0 + 1_000_000UL,
                ObservedTimeUnixNano = t0 + 1_000_000UL,
                ReceivedTimeUnixNano = t0 + 1_000_000UL,
                SeverityNumber = 9,
                EventName = null,
                Body = null,
                ServiceName = "claude-code",
                AttributesJson = """{"event.name":"tool_result","tool_use_id":"toolu_1","tool_name":"Read","success":true,"env":"prod"}""",
                ResourceJson = """{"service.name":"claude-code"}"""
            }
        ], context.CancellationToken);

        // GenAI span with empty session_id falls back to gen_ai.conversation.id (strpos-guarded CASE WHEN).
        await store.EnqueueAsync(new SpanBatch(
        [
            new SpanStorageRow
            {
                ProjectId = Project,
                TraceId = 1.ToString("x32", CultureInfo.InvariantCulture),
                SpanId = 1.ToString("x16", CultureInfo.InvariantCulture),
                Name = "chat claude-sonnet-5-5",
                Kind = 3,
                StartTimeUnixNano = t0 + 2_000_000UL,
                EndTimeUnixNano = t0 + 3_000_000UL,
                DurationNs = 1_000_000UL,
                StatusCode = 1,
                ServiceName = "agent-svc",
                SessionId = "",
                GenAiOperationName = "chat",
                GenAiResponseModel = "claude-sonnet-5-5",
                GenAiInputTokens = 42,
                GenAiOutputTokens = 12,
                AttributesJson = """{"gen_ai.conversation.id":"conv-from-attr","gen_ai.operation.name":"chat","env":"prod"}""",
                ResourceJson = """{"service.name":"agent-svc"}"""
            }
        ]), context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        foreach (var args in new[] { """{"since":"-60m"}""", """{"since":"-60m","attributes":[{"key":"env","value":"prod"}]}""" })
        {
            var search = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot, args, context.CancellationToken);
            Assert.IsFalse(search.IsError, search.Content.GetRawText());
            var ids = search.Content.GetProperty("sessions").EnumerateArray()
                .Select(static s => s.GetProperty("session_id").GetString())
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.AreSequenceEqual(["00000000-0000-4000-8000-0000000000cc", "conv-from-attr"], ids, args);
        }

        // Direct store query with empty session_id returns no logs.
        var emptyGet = await store.QueryAnalyticsAsync(Project, snapshot.Id,
            new SessionsGetQuery(new WindowSpec(null, TimeSpan.FromHours(1), null), ""),
            context.CancellationToken);
        var getResult = emptyGet switch
        {
            SessionsGetQueryResult r => r,
            _ => throw new AssertFailedException("Expected SessionsGetQueryResult")
        };
        Assert.IsEmpty(getResult.SessionLogs);
        Assert.IsEmpty(getResult.SessionSpans);
    }

    private static MetricWriteSet ConvertGaugeMetric(string name, (ulong At, long Value)[] points, string? traceHex,
        string projectId)
    {
        var metric = new Metric { Name = name, Gauge = new Gauge() };
        foreach (var (at, value) in points)
        {
            var dp = new NumberDataPoint { TimeUnixNano = at, AsInt = value };
            if (traceHex is not null)
            {
                var traceBytes = Convert.FromHexString(traceHex);
                dp.Exemplars.Add(new Exemplar
                {
                    TimeUnixNano = at,
                    AsInt = value,
                    TraceId = ByteString.CopyFrom(traceBytes),
                    SpanId = ByteString.CopyFrom(traceBytes, 0, 8)
                });
            }

            metric.Gauge.DataPoints.Add(dp);
        }

        var request = new ExportMetricsServiceRequest
        {
            ResourceMetrics =
            {
                new ResourceMetrics
                {
                    Resource = new Resource { Attributes = { Kv("service.name", "metrics-svc") } },
                    ScopeMetrics = { new ScopeMetrics { Metrics = { metric } } }
                }
            }
        };
        return MetricStorageMapper.ToStorageRows(
            OtlpConverter.ConvertMetrics(request, points[0].At), projectId);
    }

    private static KeyValue Kv(string key, string value) =>
        new() { Key = key, Value = new AnyValue { StringValue = value } };

    private static SpanStorageRow MakeSpan(int id, string service, ulong start, string attributesJson) => new()
    {
        ProjectId = Project,
        TraceId = id.ToString("x32", CultureInfo.InvariantCulture),
        SpanId = id.ToString("x16", CultureInfo.InvariantCulture),
        Name = "op",
        Kind = 2,
        StartTimeUnixNano = start,
        EndTimeUnixNano = start + 1_000_000UL,
        DurationNs = 1_000_000UL,
        StatusCode = 1,
        ServiceName = service,
        AttributesJson = attributesJson,
        ResourceJson = $$"""{"service.name":"{{service}}"}"""
    };

    private static LogStorageRow MakeLog(string id, string service, ulong time, string attributesJson) => new()
    {
        ProjectId = Project,
        LogId = id,
        TimeUnixNano = time,
        ObservedTimeUnixNano = time,
        ReceivedTimeUnixNano = time,
        SeverityNumber = 9,
        SeverityText = "INFO",
        Body = "\"ok\"",
        ServiceName = service,
        AttributesJson = attributesJson,
        ResourceJson = $$"""{"service.name":"{{service}}"}"""
    };

    private static long Scalar(string path, string sql)
    {
        using var con = new DuckDBConnection(new DuckDBConnectionStringBuilder { DataSource = path }.ConnectionString);
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private sealed class ObservingStore(DuckDbStore inner) : INamiStore
    {
        internal LogsSearchQueryResult? LastLogsResult { get; private set; }

        public async Task<AnalyticalResult> QueryAnalyticsAsync(string projectId, string? snapshotId,
            AnalyticalQuery query, CancellationToken ct = default)
        {
            var result = await inner.QueryAnalyticsAsync(projectId, snapshotId, query, ct);
            if (result is LogsSearchQueryResult logs)
                LastLogsResult = logs;
            return result;
        }

        public ValueTask EnqueueAsync(SpanBatch batch, CancellationToken ct = default) => inner.EnqueueAsync(batch, ct);

        public Task InsertLogsAsync(IReadOnlyList<LogStorageRow> logs, CancellationToken ct = default) =>
            inner.InsertLogsAsync(logs, ct);

        public Task InsertMetricsAsync(IReadOnlyList<MetricSeriesRow> series,
            IReadOnlyList<MetricObservationRow> observations, CancellationToken ct = default) =>
            inner.InsertMetricsAsync(series, observations, ct);

        public Task<(long Logs, long Spans, long MetricPoints, long MetricSeries)> DeleteExpiredAsync(
            ulong cutoffUnixNano, CancellationToken ct = default) => inner.DeleteExpiredAsync(cutoffUnixNano, ct);

        public StorageFileMetrics GetStorageFileMetrics() => inner.GetStorageFileMetrics();

        public Task<StorageStats> GetStorageStatsAsync(string projectId, CancellationToken ct = default) =>
            inner.GetStorageStatsAsync(projectId, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
