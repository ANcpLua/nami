using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

/// <summary>
///     A read's window bounds what the store evaluates, not only what the answer shows: traces_slowest and
///     errors_recent work on the spans that can fall in the window instead of the whole retention, and logs_search
///     hands the answer the hits of one page instead of every hit of the window. The answers stay as they were.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class WindowPushdownTests(TestContext context)
{
    private const string Project = "default";

    /// <summary>
    ///     The snapshot's number a statement takes as its last parameter (VersionedTable): here above every write,
    ///     so the statement reads the rows as they are stored.
    /// </summary>
    private const ulong EveryWrite = ulong.MaxValue;
    private const int EarlierSpans = 2_000;

    private static readonly DateTimeOffset s_now =
        DateTimeOffset.Parse("2026-12-14T12:00:00Z", CultureInfo.InvariantCulture);

    private static readonly WindowSpec s_lastHour = new(null, TimeSpan.FromHours(1), null);

    [TestMethod]
    public async Task ErrorsRecent_ReadsNoSpanThatEndedBeforeTheWindow_AndStillCountsAnExceptionOfALongSpan()
    {
        await using var store = new DuckDbStore(DatabasePath("errors-window.duckdb"), timeProvider: new FakeTimeProvider(s_now));
        var twoDaysAgo = TestData.Nanos(s_now.AddDays(-2));
        var twoHoursAgo = TestData.Nanos(s_now.AddHours(-2));
        var tenMinutesAgo = TestData.Nanos(s_now.AddMinutes(-10));
        await store.EnqueueAsync(new SpanBatch(
        [
            ExceptionSpan(1, twoDaysAgo, twoDaysAgo + 1_000_000, twoDaysAgo + 500_000),
            ExceptionSpan(2, tenMinutesAgo, tenMinutesAgo + 1_000_000, tenMinutesAgo + 500_000),
            // Started before the window, threw inside it: its exception belongs to the window.
            ExceptionSpan(3, twoHoursAgo, TestData.Nanos(s_now.AddMinutes(-5)), TestData.Nanos(s_now.AddMinutes(-20)))
        ]), context.CancellationToken);

        var result = await store.QueryAnalyticsAsync(Project, null, new ErrorsRecentQuery(s_lastHour), context.CancellationToken);
        var errors = result switch
        {
            ErrorsRecentQueryResult value => value,
            _ => throw new AssertFailedException("errors_recent answered with " + result)
        };

        Assert.AreSequenceEqual(new[] { TraceId(2), TraceId(3) },
            errors.Spans.Select(static s => s.TraceId).Order(StringComparer.Ordinal).ToArray(),
            "the span of two days ago is outside the window and must not be read");

        var answer = await Invoke(new NamiToolService(store), "errors_recent", "{}");
        var group = Assert.ContainsSingle(answer.GetProperty("groups").EnumerateArray());
        Assert.AreEqual(2, group.GetProperty("count").GetInt64());
    }

    [TestMethod]
    public async Task TracesSlowest_GroupsOnlyTheSpansOfTracesThatTouchTheWindow_AndKeepsATraceThatStartedEarlierOut()
    {
        var path = DatabasePath("slowest-window.duckdb");
        await using var store = new DuckDbStore(path, timeProvider: new FakeTimeProvider(s_now));
        var twoDaysAgo = TestData.Nanos(s_now.AddDays(-2));
        var twoHoursAgo = TestData.Nanos(s_now.AddHours(-2));
        var tenMinutesAgo = TestData.Nanos(s_now.AddMinutes(-10));
        var spans = new List<SpanStorageRow>(EarlierSpans + 5);
        for (var i = 0; i < EarlierSpans; i++)
            spans.Add(Span(1_000 + i, 1, null, twoDaysAgo + (ulong)i * 1_000, 2_000_000));

        // Starts in the window: three spans, 30 ms.
        spans.Add(Span(1, 1, null, tenMinutesAgo, 30_000_000));
        spans.Add(Span(1, 2, 1, tenMinutesAgo + 1_000_000, 10_000_000));
        spans.Add(Span(1, 3, 1, tenMinutesAgo + 2_000_000, 10_000_000));
        // Started two hours ago and has a span in the window: it started before the window and stays out of it.
        spans.Add(Span(2, 1, null, twoHoursAgo, 60_000_000));
        spans.Add(Span(2, 2, 1, tenMinutesAgo, 5_000_000));
        await store.EnqueueAsync(new SpanBatch(spans), context.CancellationToken);

        var tools = new NamiToolService(store);
        var lastHour = await Invoke(tools, "traces_slowest", "{}");
        Assert.AreEqual(TraceId(1),
            Assert.ContainsSingle(lastHour.GetProperty("traces").EnumerateArray()).GetProperty("trace_id").GetString());
        Assert.AreEqual(EarlierSpans + 5, lastHour.GetProperty("freshness").GetProperty("examined").GetInt64());
        var lastThreeHours = await Invoke(tools, "traces_slowest", """{"since":"-3h"}""");
        Assert.AreSequenceEqual(new[] { TraceId(2), TraceId(1) },
            lastThreeHours.GetProperty("traces").EnumerateArray().Select(static t => t.GetProperty("trace_id").GetString()).ToArray());

        // The plan of the query itself: no grouping takes more rows than the five spans of the two traces that touch
        // the window, while two thousand spans of earlier traces lie outside it.
        await using var connection = new DuckDBConnection(new DuckDBConnectionStringBuilder { DataSource = path }.ConnectionString);
        await connection.OpenAsync(context.CancellationToken);
        await using var explain = connection.CreateCommand();
        explain.CommandText = "EXPLAIN (ANALYZE, FORMAT json) " + DuckDbStore.TracesSlowestSql;
        explain.Parameters.Add(new DuckDBParameter { Value = Project });
        explain.Parameters.Add(new DuckDBParameter { Value = DBNull.Value });
        explain.Parameters.Add(new DuckDBParameter { Value = TestData.Nanos(s_now.AddHours(-1)) });
        explain.Parameters.Add(new DuckDBParameter { Value = TestData.Nanos(s_now) });
        explain.Parameters.Add(new DuckDBParameter { Value = DBNull.Value });
        explain.Parameters.Add(new DuckDBParameter { Value = 10 });
        explain.Parameters.Add(new DuckDBParameter { Value = EveryWrite });
        await using var reader = await explain.ExecuteReaderAsync(context.CancellationToken);
        Assert.IsTrue(await reader.ReadAsync(context.CancellationToken));
        var plan = JsonNode.Parse(reader.GetString(1))!;
        var groupings = new List<(string Operator, long Rows)>();
        CollectGroupingInputs(plan["operator"]!.AsArray(), groupings);
        Assert.IsNotEmpty(groupings, "the plan names no grouping operator; " + plan.ToJsonString());
        foreach (var (name, rows) in groupings)
            Assert.IsLessThanOrEqualTo(5L, rows, $"{name} took {rows} rows, so it read spans of earlier traces");
    }

    [TestMethod]
    public async Task TracesSlowest_AnAttributeSqlCannotDecideOnAnEarlierDay_LeavesTheWindowToSql()
    {
        var path = DatabasePath("slowest-ambiguous.duckdb");
        await using var store = new DuckDbStore(path, timeProvider: new FakeTimeProvider(s_now));
        var twoDaysAgo = TestData.Nanos(s_now.AddDays(-2));
        var tenMinutesAgo = TestData.Nanos(s_now.AddMinutes(-10));
        var spans = new List<SpanStorageRow>(EarlierSpans + 3);
        // A double is a value SQL cannot compare with a filter's text, so a filter on its key needs C# for that span.
        for (var i = 0; i < EarlierSpans; i++)
        {
            spans.Add(Span(1_000 + i, 1, null, twoDaysAgo + (ulong)i * 1_000, 2_000_000) with
            {
                AttributesJson = """{"tier":{"type":"double","value":1.5}}"""
            });
        }

        for (var i = 1; i <= 3; i++)
        {
            spans.Add(Span(1, i, i == 1 ? null : 1, tenMinutesAgo + (ulong)i * 1_000_000, 10_000_000) with
            {
                AttributesJson = """{"tier":"gold"}"""
            });
        }

        await store.EnqueueAsync(new SpanBatch(spans), context.CancellationToken);
        var answer = await Invoke(new NamiToolService(store), "traces_slowest",
            """{"attributes":[{"key":"tier","value":"gold"}]}""");
        Assert.AreEqual(TraceId(1),
            Assert.ContainsSingle(answer.GetProperty("traces").EnumerateArray()).GetProperty("trace_id").GetString());

        var filters = AttributeFilterMatcher.SerializeSqlFilters([new QueryAttributeFilter("tier", "gold")]);
        await using var connection = new DuckDBConnection(new DuckDBConnectionStringBuilder { DataSource = path }.ConnectionString);
        await connection.OpenAsync(context.CancellationToken);
        await using var check = connection.CreateCommand();
        check.CommandText = DuckDbStore.TracesSlowestHasAmbiguousSql;
        check.Parameters.Add(new DuckDBParameter { Value = Project });
        check.Parameters.Add(new DuckDBParameter { Value = DBNull.Value });
        check.Parameters.Add(new DuckDBParameter { Value = filters });
        check.Parameters.Add(new DuckDBParameter { Value = TestData.Nanos(s_now.AddHours(-1)) });
        check.Parameters.Add(new DuckDBParameter { Value = TestData.Nanos(s_now) });
        check.Parameters.Add(new DuckDBParameter { Value = EveryWrite });
        Assert.IsFalse(Assert.IsInstanceOfType<bool>(await check.ExecuteScalarAsync(context.CancellationToken)),
            "the undecidable spans of two days ago sent the last hour's traces to C#");
        check.Parameters[3].Value = TestData.Nanos(s_now.AddDays(-3));
        Assert.IsTrue(Assert.IsInstanceOfType<bool>(await check.ExecuteScalarAsync(context.CancellationToken)));

        // When C# does decide, it gets the window's traces only.
        await using var candidates = connection.CreateCommand();
        candidates.CommandText = "EXPLAIN (ANALYZE, FORMAT json) " + DuckDbStore.TracesSlowestCandidatesSql;
        candidates.Parameters.Add(new DuckDBParameter { Value = Project });
        candidates.Parameters.Add(new DuckDBParameter { Value = DBNull.Value });
        candidates.Parameters.Add(new DuckDBParameter { Value = TestData.Nanos(s_now.AddHours(-1)) });
        candidates.Parameters.Add(new DuckDBParameter { Value = TestData.Nanos(s_now) });
        candidates.Parameters.Add(new DuckDBParameter { Value = filters });
        candidates.Parameters.Add(new DuckDBParameter { Value = EveryWrite });
        await using var reader = await candidates.ExecuteReaderAsync(context.CancellationToken);
        Assert.IsTrue(await reader.ReadAsync(context.CancellationToken));
        var groupings = new List<(string Operator, long Rows)>();
        CollectGroupingInputs(JsonNode.Parse(reader.GetString(1))!["operator"]!.AsArray(), groupings);
        Assert.IsNotEmpty(groupings);
        foreach (var (name, rows) in groupings)
            Assert.IsLessThanOrEqualTo(3L, rows, $"{name} took {rows} rows, so C# would read spans of earlier traces");
    }

    [TestMethod]
    public async Task LogsSearch_HandsTheAnswerOnePageOfHits_AndTheCursorStillWalksEveryHitInOrder()
    {
        await using var inner = new DuckDbStore(DatabasePath("logs-pages.duckdb"), timeProvider: new FakeTimeProvider(s_now));
        var tenMinutesAgo = TestData.Nanos(s_now.AddMinutes(-10));
        var twoDaysAgo = TestData.Nanos(s_now.AddDays(-2));
        var logs = new List<LogStorageRow>();
        for (var i = 0; i < 1_000; i++)
            logs.Add(Log($"hit-{i:D4}", tenMinutesAgo + (ulong)i * 1_000, $"\"request 42 number {i:D4}\""));
        // A number body is matched on its text, which only the engine renders; it still pages in order.
        for (var i = 0; i < 5; i++)
            logs.Add(Log($"int-{i}", tenMinutesAgo + 500_500 + (ulong)i, """{"type":"int","value":"4242"}"""));
        for (var i = 0; i < 20; i++)
            logs.Add(Log($"miss-{i:D2}", tenMinutesAgo + (ulong)i * 3_000, "\"nothing to see\""));
        for (var i = 0; i < 50; i++)
            logs.Add(Log($"old-{i:D2}", twoDaysAgo + (ulong)i, "\"request 42 from an earlier day\""));
        await inner.InsertLogsAsync(logs, context.CancellationToken);

        var expected = logs.Where(static l => !l.LogId.StartsWith("old-", StringComparison.Ordinal) &&
                                              !l.LogId.StartsWith("miss-", StringComparison.Ordinal))
            .OrderByDescending(static l => l.TimeUnixNano).ThenBy(static l => l.LogId, StringComparer.Ordinal)
            .Select(static l => ToolValues.Body(l.Body)).ToArray();

        await using var store = new RecordingStore(inner);
        var tools = new NamiToolService(store);
        const int MaxBytes = 1024;
        var seen = new List<string>();
        var request = new JsonObject { ["query"] = "42", ["max_bytes"] = MaxBytes };
        for (var page = 0; page < 1_000; page++)
        {
            var answer = await Invoke(tools, "logs_search", request.ToJsonString());
            Assert.IsLessThanOrEqualTo(MaxBytes / 2, store.LastLogHits,
                $"page {page}: the store handed back {store.LastLogHits} hits, more than one page of {MaxBytes} bytes can hold");
            var freshness = answer.GetProperty("freshness");
            Assert.AreEqual(expected.Length, freshness.GetProperty("matched").GetInt32());
            Assert.AreEqual(logs.Count, freshness.GetProperty("examined").GetInt64());
            seen.AddRange(answer.GetProperty("records").EnumerateArray().Select(static r => r.GetProperty("body").GetString()!));
            if (!answer.TryGetProperty("next_cursor", out var cursor))
                break;
            request["cursor"] = cursor.GetString();
        }

        Assert.AreSequenceEqual(expected, seen.ToArray());
    }

    [TestMethod]
    public async Task TracesSlowest_FutureDatedChildSpan_ExcludedFromElapsedAndStatus()
    {
        await using var store = new DuckDbStore(DatabasePath("slowest-future-child.duckdb"),
            timeProvider: new FakeTimeProvider(s_now));
        var tenMinutesAgo = TestData.Nanos(s_now.AddMinutes(-10));
        var future = TestData.Nanos(s_now.AddHours(1));
        await store.EnqueueAsync(new SpanBatch([
            Span(1, 1, null, tenMinutesAgo, 20_000_000) with { AttributesJson = """{"env":"prod"}""" },
            Span(1, 2, 1, future, 10_000_000_000) with { StatusCode = 2, AttributesJson = """{"env":"prod"}""" }
        ]), context.CancellationToken);

        var tools = new NamiToolService(store);
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);
        foreach (var input in new[] { "{}", """{"attributes":[{"key":"env","value":"prod"}]}""" })
        {
            var answer = await Invoke(tools, "traces_slowest", input);
            var trace = Assert.ContainsSingle(answer.GetProperty("traces").EnumerateArray());
            Assert.AreEqual(TraceId(1), trace.GetProperty("trace_id").GetString());
            Assert.AreEqual(20.0, trace.GetProperty("duration_ms").GetDouble(), 0.01);
            Assert.AreEqual("ok", trace.GetProperty("status").GetString());
            _ = await ToolOracle.AnswerAsync(store, "traces_slowest", snapshot, input, context.CancellationToken);
        }
    }

    [TestMethod]
    public async Task SourcesStatusAndInstrumentationStatus_Filtered_IgnoreFutureDatedRecords()
    {
        await using var store = new DuckDbStore(DatabasePath("sources-future-filter.duckdb"),
            timeProvider: new FakeTimeProvider(s_now));
        var twoHoursAgo = TestData.Nanos(s_now.AddHours(-2));
        var future = TestData.Nanos(s_now.AddHours(1));
        await store.EnqueueAsync(new SpanBatch([
            Span(1, 1, null, twoHoursAgo, 1_000_000) with { AttributesJson = """{"env":"prod"}""" },
            Span(2, 1, null, future, 1_000_000) with { AttributesJson = """{"env":"prod"}""" }
        ]), context.CancellationToken);
        await store.InsertMetricsAsync([
            new MetricSeriesRow
            {
                ProjectId = Project,
                SeriesId = "future-series",
                MetricName = "checkout.latency",
                MetricKind = 1,
                Temporality = 2,
                IsMonotonic = 0,
                ServiceName = "checkout",
                ResourceJson = """{"service.name":"checkout"}""",
                AttributesJson = """{"env":"prod"}""",
                FirstSeenUnixNano = future,
                LastSeenUnixNano = future,
                InstrumentId = "inst-1"
            }
        ], [
            new MetricObservationRow
            {
                ProjectId = Project,
                SeriesId = "future-series",
                ObservationId = "obs-1",
                MeasurementId = "meas-1",
                TimeUnixNano = future,
                DataJson = """{"kind":"gauge","data":{"value":{"kind":"double","value":42}}}""",
                ExemplarsJson = "[]"
            }
        ], context.CancellationToken);

        var tools = new NamiToolService(store);
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);
        const string SourcesInput = """{"service":"checkout","since":"-1h","attributes":[{"key":"env","value":"prod"}]}""";
        var sources = await Invoke(tools, "sources_status", SourcesInput);
        var signals = Assert.ContainsSingle(sources.GetProperty("services").EnumerateArray())
            .GetProperty("signals").EnumerateArray().ToDictionary(static s => s.GetProperty("signal").GetString()!);
        Assert.AreEqual("silent", signals["traces"].GetProperty("kind").GetString());
        Assert.AreEqual("silent", signals["metrics"].GetProperty("kind").GetString());
        _ = await ToolOracle.AnswerAsync(store, "sources_status", snapshot, SourcesInput, context.CancellationToken);

        var instr = await Invoke(tools, "instrumentation_status", SourcesInput);
        var instrSignals = instr.GetProperty("coverage").GetProperty("signals")
            .EnumerateArray().ToDictionary(static s => s.GetProperty("signal").GetString()!);
        Assert.AreEqual("silent", instrSignals["traces"].GetProperty("kind").GetString(),
            "future span should not mark traces active");
        Assert.AreEqual("silent", instrSignals["metrics"].GetProperty("kind").GetString(),
            "future metric should not mark metrics active");
        _ = await ToolOracle.AnswerAsync(store, "instrumentation_status", snapshot, SourcesInput, context.CancellationToken);
    }

    private string DatabasePath(string name) =>
        Path.Combine(context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"), name);

    private async Task<JsonElement> Invoke(NamiToolService tools, string tool, string json)
    {
        using var input = JsonDocument.Parse(json);
        var result = await tools.InvokeAsync(tool, input.RootElement, Project, context.CancellationToken);
        Assert.IsFalse(result.IsError, $"{tool} {json}: {result.Content.GetRawText()}");
        return result.Content.Clone();
    }

    /// <summary>The rows each grouping or window operator of a DuckDB profile took in: its children's output.</summary>
    private static void CollectGroupingInputs(JsonArray operators, List<(string Operator, long Rows)> groupings)
    {
        foreach (var node in operators)
        {
            var children = node!["children"]?.AsArray() ?? [];
            var type = node["type"]!.GetValue<string>();
            if (type.Contains("GROUP_BY", StringComparison.Ordinal) || type.Contains("WINDOW", StringComparison.Ordinal))
                groupings.Add((type, children.Sum(static child => child!["intermediate_rows"]!.GetValue<long>())));
            CollectGroupingInputs(children, groupings);
        }
    }

    private static string TraceId(int trace) => trace.ToString("x32", CultureInfo.InvariantCulture);

    private static SpanStorageRow Span(int trace, int span, int? parent, ulong start, ulong duration) => new()
    {
        ProjectId = Project,
        TraceId = TraceId(trace),
        SpanId = span.ToString("x16", CultureInfo.InvariantCulture),
        ParentSpanId = parent?.ToString("x16", CultureInfo.InvariantCulture),
        Name = $"operation-{trace}-{span}",
        Kind = 2,
        StartTimeUnixNano = start,
        EndTimeUnixNano = start + duration,
        DurationNs = duration,
        StatusCode = 1,
        ServiceName = "checkout",
        ResourceJson = """{"service.name":"checkout"}"""
    };

    private static SpanStorageRow ExceptionSpan(int trace, ulong start, ulong end, ulong thrown) =>
        Span(trace, 1, null, start, end - start) with
        {
            Name = "charge_card",
            EventsJson = JsonSerializer.Serialize(
                new List<SpanEventJson> { new() { Name = "exception", TimeUnixNano = thrown, AttributesJson = """{"exception.type":"DeclinedError"}""" } },
                StorageJsonSerializerContext.Default.SpanEventJsonList)
        };

    private static LogStorageRow Log(string id, ulong time, string body) => new()
    {
        ProjectId = Project,
        LogId = id,
        TimeUnixNano = time,
        ObservedTimeUnixNano = time,
        SeverityNumber = 9,
        SeverityText = "INFO",
        Body = body,
        ServiceName = "checkout",
        ResourceJson = """{"service.name":"checkout"}"""
    };

    /// <summary>A store that remembers how many log hits the last logs_search read handed back.</summary>
    private sealed class RecordingStore(DuckDbStore inner) : INamiStore
    {
        internal int LastLogHits { get; private set; }

        public async Task<AnalyticalResult> QueryAnalyticsAsync(string projectId, string? snapshotId, AnalyticalQuery query,
            CancellationToken ct = default)
        {
            var result = await inner.QueryAnalyticsAsync(projectId, snapshotId, query, ct);
            if (result is LogsSearchQueryResult logs)
                LastLogHits = logs.Logs.Count;
            return result;
        }

        public ValueTask EnqueueAsync(SpanBatch batch, CancellationToken ct = default) => inner.EnqueueAsync(batch, ct);

        public Task InsertLogsAsync(IReadOnlyList<LogStorageRow> logs, CancellationToken ct = default) =>
            inner.InsertLogsAsync(logs, ct);

        public Task InsertMetricsAsync(IReadOnlyList<MetricSeriesRow> series, IReadOnlyList<MetricObservationRow> observations,
            CancellationToken ct = default) => inner.InsertMetricsAsync(series, observations, ct);

        public Task<(long Logs, long Spans, long MetricPoints, long MetricSeries)> DeleteExpiredAsync(ulong cutoffUnixNano,
            CancellationToken ct = default) => inner.DeleteExpiredAsync(cutoffUnixNano, ct);

        public StorageFileMetrics GetStorageFileMetrics() => inner.GetStorageFileMetrics();

        public Task<StorageStats> GetStorageStatsAsync(string projectId, CancellationToken ct = default) =>
            inner.GetStorageStatsAsync(projectId, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
