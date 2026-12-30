using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DuckDB.NET.Data;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

/// <summary>
///     A snapshot answers the same for as long as it lives, and no write copies the project to keep it so
///     (DuckDbStore.Versions.cs). Every test takes a snapshot with a tool call, reads all six tools on it, changes
///     the store the way the test names, and reads the six tools on the same snapshot again: the answers are equal
///     byte for byte. The history tables hold only what a write replaced or retention removed, and nothing once the
///     snapshot has expired. Two more tests hold the structure: the tables <see cref="VersionedTable" /> declares
///     are the ones the schema versions, and no statement reads such a table past its read macro unseen.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed partial class SnapshotVersionTests(TestContext context)
{
    private const string Project = "default";

    private static readonly DateTimeOffset s_now =
        DateTimeOffset.Parse("2026-12-14T00:00:00Z", CultureInfo.InvariantCulture);

    private static readonly string[] s_historyTables =
        ["span_history", "log_history", "metric_series_history", "resource_observation_history"];

    private static readonly string s_trace = 1.ToString("x32", CultureInfo.InvariantCulture);

    private const string Storage = "src/nami.collector.storage/";
    private static readonly string[] s_productDirectories = ["src", "internal"];

    /// <summary>
    ///     Every statement in src/ and internal/ that names a versioned table itself, as file, method and table.
    ///     Each reads or removes the rows as they are stored now, and none answers a tool: the health check's
    ///     counts, the last resource observation a new one is compared with, the series a list of metric points
    ///     belongs to, the stream a hosted project gets the next value of, and retention, which chooses what has expired. A statement that answers a tool names the table's read macro instead
    ///     (<see cref="VersionedTable.ReadMacro" />); one that names the table reads what a later write stored, and
    ///     the snapshot's answer changes with it.
    /// </summary>
    private static readonly string[] s_storedRowReads =
    [
        Storage + "DuckDbStore.cs GetStorageStatsAsync: logs",
        Storage + "DuckDbStore.cs GetStorageStatsAsync: spans",
        Storage + "DuckDbStore.Snapshots.cs ReadLatestResource: resource_observations",
        Storage + "DuckDbStore.Retention.cs (no method): logs",
        Storage + "DuckDbStore.Retention.cs (no method): resource_observations",
        Storage + "DuckDbStore.Retention.cs (no method): spans",
        Storage + "DuckDbStore.Retention.cs DeleteExpiredLogsBatchInternalAsync: logs",
        Storage + "DuckDbStore.Retention.cs DeleteExpiredMetadataAsync: resource_observations",
        Storage + "DuckDbStore.Retention.cs DeleteExpiredSpansBatchInternalAsync: spans",
        Storage + "DuckDbStore.Metrics.cs DeleteExpiredMetricsBatchAsync: metric_series",
        Storage + "DuckDbStore.Metrics.cs ReadStreams: metric_series",
        Storage + "DuckDbStore.MetricObservations.cs ListMetricPointsAsync: metric_series"
    ];

    [TestMethod]
    public void VersionedTables_AreTheTablesTheSchemaVersions_AndEachHistoryIsItsRowWithAnEnd()
    {
        var schema = DuckDbGeneratedSchema.AuthoritativeTables.ToDictionary(static table => table.Name,
            StringComparer.Ordinal);
        Assert.AreSequenceEqual(
            schema.Values.Where(static table => table.Columns.Any(static column => column.Name == "ingest_seq") &&
                                                table.Columns.All(static column => column.Name != "ended_seq"))
                .Select(static table => table.Name).Order(StringComparer.Ordinal).ToArray(),
            VersionedTable.All.Select(static table => table.Table).Order(StringComparer.Ordinal).ToArray(),
            "A table with ingest_seq needs its line in VersionedTable, and a line there its column.");
        Assert.AreSequenceEqual(
            schema.Values.Where(static table => table.Columns.Any(static column => column.Name == "ended_seq"))
                .Select(static table => table.Name).Order(StringComparer.Ordinal).ToArray(),
            VersionedTable.All.Select(static table => table.History).Order(StringComparer.Ordinal).ToArray(),
            "A history table belongs to exactly one VersionedTable.");
        foreach (var table in VersionedTable.All)
        {
            var row = schema[table.Table];
            var history = schema[table.History];
            Assert.AreSequenceEqual(
                row.Columns.Select(static column => column.Name + " " + column.SqlType).Append("ended_seq UBIGINT")
                    .ToArray(),
                history.Columns.Select(static column => column.Name + " " + column.SqlType).ToArray(),
                table.History + " holds the columns of " + table.Table + " and ended_seq after them.");
            Assert.AreSequenceEqual(
                Key(row).Append("ended_seq").ToArray(), Key(history).ToArray(),
                table.History + " is keyed like " + table.Table + ", and by the write that ended the version.");
        }

        static IEnumerable<string> Key(DuckDbExpectedTable table) => table.Columns
            .Where(static column => column.PrimaryKeyOrdinal >= 0)
            .OrderBy(static column => column.PrimaryKeyOrdinal).Select(static column => column.Name);
    }

    [TestMethod]
    public void Statements_NameAVersionedTableItself_OnlyWhereReviewed()
    {
        var root = ProcessRunner.RepositoryRoot;
        var versioned = VersionedTable.All.Select(static table => table.Table).ToHashSet(StringComparer.Ordinal);
        var reads = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in s_productDirectories.SelectMany(directory =>
                     Directory.GetFiles(Path.Combine(root, directory), "*.cs", SearchOption.AllDirectories)))
        {
            if (path.Contains("/obj/", StringComparison.Ordinal) || path.Contains("/bin/", StringComparison.Ordinal))
                continue;
            var file = Path.GetRelativePath(root, path).Replace('\\', '/');
            var syntax = CSharpSyntaxTree.ParseText(File.ReadAllText(path), cancellationToken: context.CancellationToken)
                .GetRoot(context.CancellationToken);
            // SQL lives in string literals: plain, raw and the text parts of interpolated strings.
            foreach (var token in syntax.DescendantTokens().Where(static token =>
                         token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.SingleLineRawStringLiteralToken
                             or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.InterpolatedStringTextToken))
            {
                foreach (Match source in TableSource().Matches(token.ValueText))
                {
                    var table = source.Groups["table"].Value;
                    if (!versioned.Contains(table)) continue;
                    var method = token.Parent?.AncestorsAndSelf().OfType<MethodDeclarationSyntax>().FirstOrDefault()
                        ?.Identifier.ValueText ?? "(no method)";
                    reads.Add($"{file} {method}: {table}");
                }
            }
        }

        var unseen = reads.Except(s_storedRowReads, StringComparer.Ordinal).ToArray();
        Assert.IsEmpty(unseen,
            "These statements name a versioned table itself. One that answers a tool reads it through the table's " +
            "read macro with the project and the snapshot's number, as in spans_at($1, $n); one that has to read " +
            "the rows as stored now joins the reviewed list: " + string.Join("; ", unseen));
        var gone = s_storedRowReads.Except(reads, StringComparer.Ordinal).ToArray();
        Assert.IsEmpty(gone, "The reviewed list names what no longer exists: " + string.Join("; ", gone));
    }

    [GeneratedRegex("""\b(?:FROM|JOIN)\s+"?(?<table>[A-Za-z_][A-Za-z0-9_]*)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TableSource();

    [TestMethod]
    public async Task Snapshot_NewRecordsWrittenAfterIt_ReplaysByteIdentically_AndNothingIsKept()
    {
        var path = StorePath("new-records.duckdb");
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(path, timeProvider: clock);
        var tools = new NamiToolService(store);
        await SeedAsync(store, clock, "checkout", "1.0.0", "order accepted");
        var (snapshot, before) = await ReadAllAsync(tools, "-60m");

        // Three exports of records the store has not seen, one per signal, with a deploy among them.
        clock.Advance(TimeSpan.FromSeconds(30));
        var later = TestData.Nanos(clock.GetUtcNow().AddSeconds(-1));
        await store.EnqueueAsync(new SpanBatch([
            Span(2.ToString("x32", CultureInfo.InvariantCulture), 2, "refund", later, 2, "2.0.0")
        ]), context.CancellationToken);
        await store.InsertLogsAsync([Log("log-2", "order refunded", later, null, null, "billing")],
            context.CancellationToken);
        await StorageTestData.SeedMetrics(store, OtlpData.Metrics(later, service: "billing"),
            context.CancellationToken);

        AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));
        foreach (var table in s_historyTables) Assert.AreEqual(0L, Count(path, table), table);

        // A read without the snapshot sees what arrived.
        var (_, after) = await ReadAllAsync(tools, "-60m");
        Assert.AreNotEqual(before["traces_slowest"], after["traces_slowest"]);
        Assert.AreNotEqual(before["changes_recent"], after["changes_recent"]);
        Assert.AreNotEqual(before["sessions_search"], after["sessions_search"]);
    }

    [TestMethod]
    public async Task Snapshot_RecordsReplacedAfterIt_ReadsTheVersionsItSaw()
    {
        var path = StorePath("replaced.duckdb");
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(path, timeProvider: clock);
        var tools = new NamiToolService(store);
        await SeedAsync(store, clock, "checkout", "1.0.0", "order accepted");
        var (snapshot, before) = await ReadAllAsync(tools, "-60m");

        // The same span and the same log record again with other content, and the same metric series with a later
        // point: each replaces a row the snapshot read.
        clock.Advance(TimeSpan.FromSeconds(30));
        var start = TestData.Nanos(s_now.AddMinutes(-5));
        await store.EnqueueAsync(new SpanBatch([Span(s_trace, 1, "checkout failed", start, 2, "1.0.0")]),
            context.CancellationToken);
        await store.InsertLogsAsync([Log("log-1", "order rejected", start, s_trace, 1)], context.CancellationToken);
        await StorageTestData.SeedMetrics(store, OtlpData.Metrics(TestData.Nanos(clock.GetUtcNow().AddSeconds(-1))),
            context.CancellationToken);

        AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));
        Assert.AreEqual(1L, Count(path, "span_history"));
        Assert.AreEqual(1L, Count(path, "log_history"));
        Assert.AreEqual(1L, Count(path, "metric_series_history"));

        // The span is replaced once more. The version the snapshot read is already kept, and no snapshot was
        // taken since, so nobody read the version in between: nothing more is kept.
        await store.EnqueueAsync(new SpanBatch([Span(s_trace, 1, "checkout retried", start, 1, "1.0.0")]),
            context.CancellationToken);
        AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));
        Assert.AreEqual(1L, Count(path, "span_history"));

        // A read without the snapshot takes a new one and sees the rows as they are stored now.
        var (_, after) = await ReadAllAsync(tools, "-60m");
        Assert.Contains("checkout retried", after["traces_get"]);
        Assert.DoesNotContain("checkout retried", before["traces_get"]);
        Assert.Contains("order rejected", after["logs_search"]);

        // That snapshot read the stored version, so the next replacement keeps it too.
        await store.EnqueueAsync(new SpanBatch([Span(s_trace, 1, "checkout settled", start, 1, "1.0.0")]),
            context.CancellationToken);
        Assert.AreEqual(2L, Count(path, "span_history"));
        AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));
    }

    [TestMethod]
    public async Task Snapshot_RecordsSentAgainUnchanged_KeepNoHistoryAndTheirVersion()
    {
        var path = StorePath("unchanged.duckdb");
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(path, timeProvider: clock);
        var tools = new NamiToolService(store);
        await SeedAsync(store, clock, "checkout", "1.0.0", "order accepted");
        var (snapshot, before) = await ReadAllAsync(tools, "-60m");
        var versions = Versions(path);

        // A sender's retry: the same span and the same log record, equal in every field, one alone and in a batch
        // with a new record.
        clock.Advance(TimeSpan.FromSeconds(30));
        var start = TestData.Nanos(s_now.AddMinutes(-5));
        await store.EnqueueAsync(new SpanBatch([Span(s_trace, 1, "checkout", start, 1, "1.0.0")]),
            context.CancellationToken);
        await store.InsertLogsAsync([Log("log-1", "order accepted", start, s_trace, 1)], context.CancellationToken);
        await store.EnqueueAsync(new SpanBatch([
            Span(s_trace, 1, "checkout", start, 1, "1.0.0"),
            Span(s_trace, 2, "checkout child", start + 1_000_000, 1, "1.0.0")
        ]), context.CancellationToken);

        AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));
        foreach (var table in s_historyTables) Assert.AreEqual(0L, Count(path, table), table);
        var after = Versions(path);
        Assert.AreEqual(versions["spans:" + 1.ToString("x16", CultureInfo.InvariantCulture)],
            after["spans:" + 1.ToString("x16", CultureInfo.InvariantCulture)], "The span is the version it was.");
        Assert.AreEqual(versions["logs:log-1"], after["logs:log-1"], "The log record is the version it was.");
    }

    [TestMethod]
    public async Task Snapshot_RetentionAfterIt_ReadsWhatRetentionRemoved_AndTheHistoryGoesWithTheSnapshot()
    {
        var path = StorePath("retention.duckdb");
        // Telemetry of forty days ago, received then. Its service was observed with three resources, one per
        // record below; retention keeps the last of a service and removes the two before it.
        var old = TestData.Nanos(s_now.AddDays(-40));
        var oldTrace = 9.ToString("x32", CultureInfo.InvariantCulture);
        var clock = new FakeTimeProvider(s_now.AddDays(-40));
        await using var store = new DuckDbStore(path, timeProvider: clock);
        var tools = new NamiToolService(store);
        await store.EnqueueAsync(new SpanBatch([Span(oldTrace, 9, "archived", old, 1, "0.9.0", "archive")]),
            context.CancellationToken);
        await store.EnqueueAsync(new SpanBatch([Span(oldTrace, 10, "archived again", old, 1, "0.9.1", "archive")]),
            context.CancellationToken);
        await store.InsertLogsAsync([Log("log-old", "archived", old, oldTrace, 9, "archive")],
            context.CancellationToken);
        clock.SetUtcNow(s_now);
        await SeedAsync(store, clock, "checkout", "1.0.0", "order accepted");
        var (snapshot, before) = await ReadAllAsync(tools, "-60d", trace: oldTrace, session: "session-archive");
        Assert.Contains("archived", before["traces_get"]);
        Assert.Contains("session-archive", before["sessions_get"]);

        clock.Advance(TimeSpan.FromMinutes(1));
        var deleted = await store.DeleteExpiredAsync(TestData.Nanos(s_now.AddDays(-30)), context.CancellationToken);
        Assert.AreEqual(1L, deleted.Logs);
        Assert.AreEqual(2L, deleted.Spans);

        AssertSameAnswers(before, await ReadAllAsync(tools, "-60d", snapshot, oldTrace, "session-archive"));
        Assert.AreEqual(2L, Count(path, "span_history"));
        Assert.AreEqual(1L, Count(path, "log_history"));
        Assert.AreEqual(2L, Count(path, "resource_observation_history"));
        using (var gone = JsonDocument.Parse($$"""{"trace_id":"{{oldTrace}}","since":"-60d"}"""))
        {
            var fresh = await tools.InvokeAsync("traces_get", gone.RootElement, Project, context.CancellationToken);
            Assert.IsTrue(fresh.IsError, "A read without the snapshot no longer finds what retention removed.");
        }

        using (var goneSession = JsonDocument.Parse("""{"session_id":"session-archive","since":"-60d"}"""))
        {
            var fresh = await tools.InvokeAsync("sessions_get", goneSession.RootElement, Project,
                context.CancellationToken);
            Assert.IsTrue(fresh.IsError, "A read without the snapshot no longer finds the expired session.");
        }

        // Half an hour later the snapshot has expired; the next read takes the history with it.
        clock.Advance(TimeSpan.FromMinutes(31));
        using (var expired = JsonDocument.Parse($$"""{"snapshot_id":"{{snapshot}}"}"""))
        {
            var refused = await tools.InvokeAsync("sources_status", expired.RootElement, Project,
                context.CancellationToken);
            Assert.IsTrue(refused.IsError);
        }

        _ = await ReadAllAsync(tools, "-60m");
        foreach (var table in s_historyTables) Assert.AreEqual(0L, Count(path, table), table);
    }

    [TestMethod]
    public async Task Snapshot_AcrossARestart_ReplaysByteIdentically_AndLaterWritesStayOutOfIt()
    {
        var path = StorePath("restart.duckdb");
        var clock = new FakeTimeProvider(s_now);
        string snapshot;
        Dictionary<string, string> before;
        var start = TestData.Nanos(s_now.AddMinutes(-5));
        await using (var store = new DuckDbStore(path, timeProvider: clock))
        {
            var tools = new NamiToolService(store);
            await SeedAsync(store, clock, "checkout", "1.0.0", "order accepted");
            (snapshot, before) = await ReadAllAsync(tools, "-60m");
            clock.Advance(TimeSpan.FromSeconds(30));
            await store.EnqueueAsync(new SpanBatch([Span(s_trace, 1, "checkout failed", start, 2, "1.0.0")]),
                context.CancellationToken);
        }

        clock.Advance(TimeSpan.FromSeconds(30));
        await using (var store = new DuckDbStore(path, timeProvider: clock))
        {
            var tools = new NamiToolService(store);
            AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));

            // The counter goes on above the numbers the file holds: a write of the restarted engine is later than
            // the snapshot, and it keeps what the snapshot read.
            await store.EnqueueAsync(new SpanBatch([
                Span(3.ToString("x32", CultureInfo.InvariantCulture), 3, "after restart", start, 1, "1.0.0")
            ]), context.CancellationToken);
            await store.InsertLogsAsync([Log("log-1", "order rejected", start, s_trace, 1)],
                context.CancellationToken);
            AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));
            Assert.AreEqual(1L, Count(path, "span_history"));
            Assert.AreEqual(1L, Count(path, "log_history"));
        }
    }

    [TestMethod]
    public async Task Snapshot_WriteThatIsRolledBack_KeepsNothing_AndTheNextWriteKeepsWhatItReplaces()
    {
        var path = StorePath("rolled-back.duckdb");
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(path, timeProvider: clock);
        var tools = new NamiToolService(store);
        await SeedAsync(store, clock, "checkout", "1.0.0", "order accepted");
        var (snapshot, before) = await ReadAllAsync(tools, "-60m");
        var start = TestData.Nanos(s_now.AddMinutes(-5));

        // The second row has no log id, which the table refuses: the write keeps the stored log-1 and is then
        // rolled back as a whole.
        await Assert.ThrowsAsync<DuckDBException>(() => store.InsertLogsAsync([
            Log("log-1", "order rejected", start, s_trace, 1),
            Log(null!, "no id", start, null, null)
        ], context.CancellationToken));
        Assert.AreEqual(0L, Count(path, "log_history"));
        AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));

        clock.Advance(TimeSpan.FromSeconds(10));
        await store.InsertLogsAsync([Log("log-1", "order rejected", start, s_trace, 1)], context.CancellationToken);
        Assert.AreEqual(1L, Count(path, "log_history"));
        AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));
    }

    [TestMethod]
    public async Task Snapshot_ConflictFallbackWithMultipleOccurrencesAndTraceIdKeep_PreservesSnapshotAndUnkeepsUnchanged()
    {
        var path = StorePath("conflict-fallback.duckdb");
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(path, timeProvider: clock);
        var tools = new NamiToolService(store);
        await SeedAsync(store, clock, "checkout", "1.0.0", "order accepted");
        var start = TestData.Nanos(s_now.AddMinutes(-5));
        // Seed a second span and second log (without trace_id) before taking the snapshot.
        await store.EnqueueAsync(new SpanBatch([Span(s_trace, 2, "payment", start, 1, "1.0.0")]),
            context.CancellationToken);
        await store.InsertLogsAsync([Log("log-2", "payment settled", start, null, null)], context.CancellationToken);
        var (snapshot, before) = await ReadAllAsync(tools, "-60m");
        var initialVersions = Versions(path);

        // 1. Colliding span batch mixing an unchanged span (span 1), a changed span (span 2), and a new span (span 3):
        //    exercises plain-INSERT fallback, trace_id index KeepStagedByTraceIdSql, and RETURNING-based unkeep.
        clock.Advance(TimeSpan.FromSeconds(15));
        await store.EnqueueAsync(new SpanBatch([
            Span(s_trace, 1, "checkout", start, 1, "1.0.0"),
            Span(s_trace, 2, "payment failed", start, 2, "1.0.0"),
            Span(s_trace, 3, "retry", start + 1_000_000, 1, "1.0.0")
        ]), context.CancellationToken);
        AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));
        Assert.AreEqual(1L, Count(path, "span_history"), "Only the changed span (span 2) stays in span_history.");
        var afterSpans = Versions(path);
        Assert.AreEqual(initialVersions["spans:" + 1.ToString("x16", CultureInfo.InvariantCulture)],
            afterSpans["spans:" + 1.ToString("x16", CultureInfo.InvariantCulture)],
            "Unchanged span 1 keeps its original ingest_seq.");
        Assert.AreNotEqual(initialVersions["spans:" + 2.ToString("x16", CultureInfo.InvariantCulture)],
            afterSpans["spans:" + 2.ToString("x16", CultureInfo.InvariantCulture)],
            "Changed span 2 advances its ingest_seq.");

        // 2. Colliding log batch with repeated keys (occurrences > 1): log-1 repeated unchanged, log-2 repeated and changed.
        //    Exercises MergeOccurrenceSql + RETURNING-based unkeep without touching the main table.
        clock.Advance(TimeSpan.FromSeconds(15));
        await store.InsertLogsAsync([
            Log("log-1", "order accepted", start, s_trace, 1),
            Log("log-1", "order accepted", start, s_trace, 1),
            Log("log-2", "payment retrying", start, null, null),
            Log("log-2", "payment failed", start, null, null)
        ], context.CancellationToken);
        AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));
        Assert.AreEqual(1L, Count(path, "log_history"), "Only changed log-2 stays in log_history; unchanged log-1 is unkept.");
        var afterLogs = Versions(path);
        Assert.AreEqual(initialVersions["logs:log-1"], afterLogs["logs:log-1"]);
        Assert.AreNotEqual(initialVersions["logs:log-2"], afterLogs["logs:log-2"]);

        // 3. Redelivered metric observation collides on metric_observations and falls back cleanly.
        var metricTime = TestData.Nanos(s_now.AddMinutes(-4));
        await StorageTestData.SeedMetrics(store, OtlpData.Metrics(metricTime, service: "checkout"),
            context.CancellationToken);
        AssertSameAnswers(before, await ReadAllAsync(tools, "-60m", snapshot));
    }

    private string StorePath(string file) => Path.Combine(
        context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"), file);

    /// <summary>One span with an exception event, one log record of it and one metric point of a service.</summary>
    private async Task SeedAsync(DuckDbStore store, FakeTimeProvider clock, string service, string version,
        string body)
    {
        var start = TestData.Nanos(s_now.AddMinutes(-5));
        await store.EnqueueAsync(new SpanBatch([Span(s_trace, 1, service, start, 1, version, service)]),
            context.CancellationToken);
        await store.InsertLogsAsync([Log("log-1", body, start, s_trace, 1, service)], context.CancellationToken);
        await StorageTestData.SeedMetrics(store, OtlpData.Metrics(TestData.Nanos(clock.GetUtcNow().AddMinutes(-4)),
            service: service), context.CancellationToken);
    }

    private static SpanStorageRow Span(string trace, int span, string name, ulong start, byte status, string version,
        string service = "checkout") => new()
    {
        ProjectId = Project,
        TraceId = trace,
        SpanId = span.ToString("x16", CultureInfo.InvariantCulture),
        Name = name,
        Kind = 2,
        StartTimeUnixNano = start,
        EndTimeUnixNano = start + 10_000_000,
        DurationNs = 10_000_000,
        StatusCode = status,
        ServiceName = service,
        AttributesJson = """{"http.request.method":"POST"}""",
        ResourceJson = $$"""{"service.name":"{{service}}","service.version":"{{version}}"}"""
    };

    private static LogStorageRow Log(string id, string body, ulong time, string? trace, int? span,
        string service = "checkout") => new()
    {
        ProjectId = Project,
        LogId = id,
        TraceId = trace,
        SpanId = span?.ToString("x16", CultureInfo.InvariantCulture),
        SessionId = "session-" + service,
        TimeUnixNano = time,
        ObservedTimeUnixNano = time,
        SeverityNumber = 9,
        SeverityText = "INFO",
        Body = "\"" + body + "\"",
        ServiceName = service,
        ResourceJson = $$"""{"service.name":"{{service}}"}"""
    };

    /// <summary>
    ///     The answers of every tool, and of sources_status with an attribute filter (the read of the metric
    ///     series), on one snapshot: the named one, or the one the first call takes.
    /// </summary>
    private async Task<(string Snapshot, Dictionary<string, string> Answers)> ReadAllAsync(NamiToolService tools,
        string since, string? snapshot = null, string? trace = null, string? session = null)
    {
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        var calls = new (string Name, string Tool, string Arguments)[]
        {
            ("sources_status", "sources_status", ""),
            ("sources_status filtered", "sources_status",
                "\"attributes\":[{\"key\":\"service.name\",\"value\":\"checkout\"}],"),
            ("errors_recent", "errors_recent", ""),
            ("traces_slowest", "traces_slowest", ""),
            ("traces_get", "traces_get", $"\"trace_id\":\"{trace ?? s_trace}\","),
            ("logs_search", "logs_search", "\"query\":\"or\","),
            ("changes_recent", "changes_recent", ""),
            ("conventions_check", "conventions_check", "\"names\":[\"service.name\"],"),
            ("instrumentation_status", "instrumentation_status", "\"service\":\"checkout\","),
            ("interfaces_status", "interfaces_status", "\"names\":[\"GET\",\"nowhere\"],"),
            ("sessions_search", "sessions_search", ""),
            ("sessions_get", "sessions_get", $"\"session_id\":\"{session ?? "session-checkout"}\",")
        };
        foreach (var (name, tool, arguments) in calls)
        {
            var text = "{" + arguments + $"\"since\":\"{since}\"" +
                       (snapshot is null ? "" : $",\"snapshot_id\":\"{snapshot}\"") + "}";
            using var input = JsonDocument.Parse(text);
            var answer = await tools.InvokeAsync(tool, input.RootElement, Project, context.CancellationToken);
            Assert.IsFalse(answer.IsError, name + " " + text + ": " + answer.Content.GetRawText());
            snapshot ??= answer.Content.GetProperty("snapshot_id").GetString();
            answers[name] = answer.Content.GetRawText();
        }

        return (snapshot!, answers);
    }

    private static void AssertSameAnswers(Dictionary<string, string> expected, (string, Dictionary<string, string>) read)
    {
        foreach (var (name, answer) in expected)
            Assert.AreEqual(answer, read.Item2[name], name + " answered differently on the same snapshot.");
    }

    private static long Count(string path, string table)
    {
        using var probe = new DuckDBConnection($"DataSource={path}");
        probe.Open();
        using var command = probe.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {QuoteIdentifier(table)}";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string QuoteIdentifier(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>The number each span and log row carries, by table and id.</summary>
    private static Dictionary<string, ulong> Versions(string path)
    {
        using var probe = new DuckDBConnection($"DataSource={path}");
        probe.Open();
        using var command = probe.CreateCommand();
        command.CommandText =
            "SELECT 'spans:' || span_id, ingest_seq FROM spans UNION ALL SELECT 'logs:' || log_id, ingest_seq FROM logs";
        using var reader = command.ExecuteReader();
        var versions = new Dictionary<string, ulong>(StringComparer.Ordinal);
        while (reader.Read())
            versions[reader.GetString(0)] = Convert.ToUInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
        return versions;
    }
}
