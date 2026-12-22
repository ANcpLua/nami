using DuckDB.NET.Data;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;

namespace Nami.IntegrationTests;

/// <summary>
///     The projects of a hosted copy in the store (docs/specs/hosted.md): what is counted and when it is refused, what a
///     deletion removes, and what time does to a project. The clock is the test's; the whole way of a person runs
///     against the published binary in Nami.EndToEndTests/Hosted.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class HostedProjectsTests(TestContext context)
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _clock = new(s_now);

    private string DataPath => Path.Combine(context.TestTempDirectory ?? throw new InvalidOperationException("No test directory"), "hosted.duckdb");

    private DuckDbStore Open(HostedOptions? options = null) =>
        new(DataPath, timeProvider: _clock, hosted: options ?? new HostedOptions { Mode = "on" });

    private async Task<HostedProject> CreateAsync(DuckDbStore store, string name)
    {
        var (project, refusal) = await store.CreateProjectAsync(HostedProjects.Hash("read " + name), HostedProjects.Hash("send " + name), context.CancellationToken);
        Assert.IsNull(refusal);
        return project!;
    }

    private Task SendAsync(DuckDbStore store, string project, int records, string service = "app", string body = "text", string id = "") =>
        store.InsertLogsAsync([.. Enumerable.Range(0, records).Select(index => new LogStorageRow
        {
            ProjectId = project, LogId = $"{service}-{id}-{index}-{_clock.GetUtcNow().Ticks}", SeverityNumber = 9, Body = body, ServiceName = service,
            TimeUnixNano = Nanos(), ReceivedTimeUnixNano = Nanos(), ResourceJson = $$"""{"service.name":"{{service}}"}"""
        })], context.CancellationToken);

    private ulong Nanos() => (ulong)(_clock.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks * 100;

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Keys_OfAProjectMadeAnewDuringItsDeletion_OpenTheNewOne()
    {
        string first;
        await using (var store = Open())
        {
            first = (await CreateAsync(store, "sample")).Id;
            await SendAsync(store, first, 2);
        }

        // The operator removes it by its id: it is marked at the start and goes with the first round, and the host does not wait for that.
        string second;
        await using (var store = Open(new HostedOptions { Mode = "on", Remove = first }))
        {
            Assert.IsNull(store.Projects!.Open(HostedProjects.Hash("read sample")));
            second = (await CreateAsync(store, "sample")).Id;
        }

        await using (var store = Open(new HostedOptions { Mode = "on", Remove = first }))
        {
            Assert.AreEqual(second, store.Projects!.Open(HostedProjects.Hash("read sample"))?.Project.Id, "Both rows are in the store.");
            Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken));
            Assert.AreEqual(second, store.Projects.Open(HostedProjects.Hash("read sample"))?.Project.Id);
            Assert.AreEqual(second, store.Projects.Open(HostedProjects.Hash("send sample"))?.Project.Id);
        }

        Assert.IsEmpty(RowsOf(first));
    }

    /// <summary>The rows of a project in every table that has a project_id.</summary>
    private Dictionary<string, long> RowsOf(string project)
    {
        using var connection = new DuckDBConnection("DataSource=" + DataPath);
        connection.Open();
        var tables = new List<string>();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT table_name FROM duckdb_columns() WHERE column_name = 'project_id' AND schema_name = 'main'";
        using (var reader = command.ExecuteReader())
            while (reader.Read()) tables.Add(reader.GetString(0));
        var rows = new Dictionary<string, long>();
        foreach (var table in tables)
        {
            command.CommandText = "SELECT count(*) FROM \"" + table.Replace("\"", "\"\"", StringComparison.Ordinal) + "\" WHERE project_id = $1";
            command.Parameters.Clear();
            command.Parameters.Add(new DuckDBParameter { Value = project });
            if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) is > 0 and var count) rows[table] = count;
        }

        return rows;
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Month_CountsWhatWasStored_RefusesTheWholeExportThatWouldPassIt_AndOpensWithTheNext()
    {
        var options = new HostedOptions { Mode = "on", ProjectRecords = 10 };
        string id;
        await using (var store = Open(options))
        {
            var project = await CreateAsync(store, "a");
            id = project.Id;
            await SendAsync(store, id, 8);
            var refused = await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, id, 3, id: "x"));
            Assert.Contains("10 records or 100 MB", refused.Message);
            Assert.Contains("again on 2027-01-01 (UTC)", refused.Message);
            Assert.IsNull(refused.Refusal.RetryAfterSeconds, "Sending it again this month does not help.");
            Assert.AreEqual(8, project.Row.MonthRecords, "Nothing of the refused export was stored or counted.");
            Assert.HasCount(8, (await store.ReadSnapshotAsync(id, ct: context.CancellationToken)).Logs);
            await SendAsync(store, id, 2, id: "y");
            Assert.IsNotNull(store.Projects!.RefusesExport(project), "At the limit an export is refused before it is read.");
        }

        // The count is part of the store: a restart gives nobody a new month.
        await using var again = Open(options);
        var kept = again.Projects!.Find(id)!;
        Assert.AreEqual(10, kept.Row.MonthRecords);
        await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(again, id, 1, id: "z"));
        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 1, 0, 0, 1, TimeSpan.Zero));
        Assert.IsNull(again.Projects!.RefusesExport(kept));
        await SendAsync(again, id, 1);
        Assert.AreEqual(1, kept.Row.MonthRecords);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Bytes_AreThoseOfTheRows_EachWithItsOwnCopyOfTheResource()
    {
        await using var store = Open(new HostedOptions { Mode = "on", ProjectMegabytes = 1 });
        var project = await CreateAsync(store, "a");
        // Many small exports with a large resource: on the wire each is tiny, in the store each record holds the resource.
        var resource = $$"""{"service.name":"app","big":"{{new string('x', 60_000)}}"}""";
        var sent = 0;
        await Assert.ThrowsExactlyAsync<ProjectLimitException>(async () =>
        {
            for (; sent < 100; sent++)
                await store.InsertLogsAsync([new LogStorageRow
                {
                    ProjectId = project.Id, LogId = "l" + sent.ToString(System.Globalization.CultureInfo.InvariantCulture), SeverityNumber = 9,
                    ServiceName = "app", TimeUnixNano = Nanos(), ReceivedTimeUnixNano = Nanos(), ResourceJson = resource
                }], context.CancellationToken);
        });
        Assert.AreEqual(16, sent, "1,000,000 bytes hold sixteen records of 60 KB.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Services_AreLimitedInNumberAndLength()
    {
        await using var store = Open();
        var project = await CreateAsync(store, "a");
        for (var index = 0; index < HostedLimits.Services; index++) await SendAsync(store, project.Id, 1, "s" + index);
        await SendAsync(store, project.Id, 1, "s0", id: "known");
        Assert.Contains("at most 50 services", (await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, project.Id, 1, "one more"))).Message);
        Assert.Contains("at most 200 characters", (await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, project.Id, 1, new string('s', 201)))).Message);
        // One export that brings many at once is counted as a whole.
        var other = await CreateAsync(store, "b");
        await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => store.InsertLogsAsync([.. Enumerable.Range(0, 51).Select(index => new LogStorageRow
        {
            ProjectId = other.Id, LogId = "l" + index, SeverityNumber = 9, ServiceName = "s" + index, TimeUnixNano = Nanos(), ReceivedTimeUnixNano = Nanos()
        })], context.CancellationToken));
        Assert.AreEqual(0, other.Row.MonthRecords);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Deletion_LeavesNothingOfTheProjectInAnyTable_AndEverythingOfTheOthers()
    {
        string gone, stays;
        Dictionary<string, long> before;
        await using (var store = Open())
        {
            var first = await CreateAsync(store, "gone");
            var second = await CreateAsync(store, "stays");
            (gone, stays) = (first.Id, second.Id);
            foreach (var id in (string[])[gone, stays])
            {
                var clock = _clock;
                await StorageTestData.SeedTraces(store, Nami.Tests.Infrastructure.OtlpData.Traces(Nanos(), 3, project: id), context.CancellationToken);
                await StorageTestData.SeedLogs(store, Nami.Tests.Infrastructure.OtlpData.Logs(Nanos(), project: id), clock, context.CancellationToken);
                await StorageTestData.SeedMetrics(store, Nami.Tests.Infrastructure.OtlpData.Metrics(Nanos(), project: id), context.CancellationToken);
                // A live snapshot and a span sent again with another name: the replaced version goes to the history.
                Assert.IsNotNull(await store.QueryAnalyticsAsync(id, null, new SourcesStatusQuery(new WindowSpec(null, TimeSpan.FromHours(1), null)), context.CancellationToken));
                await StorageTestData.SeedTraces(store, Nami.Tests.Infrastructure.OtlpData.Traces(Nanos(), 3, project: id).Replace("\"name\":\"", "\"name\":\"again ", StringComparison.Ordinal), context.CancellationToken);
            }
        }

        before = RowsOf(gone);
        foreach (var table in (string[])["spans", "span_history", "logs", "metric_series", "metric_observations", "metric_points", "signal_watermarks", "resource_observations", "read_snapshots", "projects"])
            Assert.IsTrue(before.ContainsKey(table), $"The test fills {table}: {string.Join(", ", before.Keys)}");
        var others = RowsOf(stays);
        await using (var store = Open())
        {
            var project = store.Projects!.Open(HostedProjects.Hash("read gone"))!.Value.Project;
            await store.DeleteProjectAsync(project, context.CancellationToken);
            Assert.IsNull(store.Projects!.Open(HostedProjects.Hash("read gone")));
            Assert.IsNull(store.Projects!.Open(HostedProjects.Hash("send gone")));
            Assert.IsNull(store.Projects!.Find(gone));
            Assert.IsNotNull(store.Projects!.Open(HostedProjects.Hash("send stays")));
        }

        Assert.IsEmpty(RowsOf(gone), string.Join(", ", RowsOf(gone)));
        Assert.AreSequenceEqual(others.OrderBy(static pair => pair.Key, StringComparer.Ordinal).ToArray(), RowsOf(stays).OrderBy(static pair => pair.Key, StringComparer.Ordinal).ToArray());
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Time_DeletesAProjectNobodyUses_AndGoesOnWithADeletionAStopInterrupted()
    {
        string unused, used, interrupted;
        await using (var store = Open())
        {
            unused = (await CreateAsync(store, "unused")).Id;
            var busy = await CreateAsync(store, "used");
            used = busy.Id;
            _clock.Advance(TimeSpan.FromSeconds(1));
            await SendAsync(store, used, 1);
            var half = await CreateAsync(store, "interrupted");
            interrupted = half.Id;
            _clock.Advance(TimeSpan.FromSeconds(1));
            await SendAsync(store, interrupted, 1);
            _clock.Advance(TimeSpan.FromDays(6.9));
            Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken));
            _clock.Advance(TimeSpan.FromDays(0.2));
            Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken), "Seven days without a first use.");
            Assert.IsNull(store.Projects!.Find(unused));
            // Reading counts as use, and the sweep stores it.
            busy.Used(store.Projects!.Now);
            half.MarkDeleting();
            Assert.IsNull(store.Projects!.Open(HostedProjects.Hash("send interrupted")), "Its keys open nothing from the first moment on.");
            await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, interrupted, 1, id: "late"));
            await store.SweepProjectsAsync(context.CancellationToken);
        }

        Assert.IsEmpty(RowsOf(interrupted));
        await using (var store = Open())
        {
            _clock.Advance(TimeSpan.FromDays(29));
            Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken));
            _clock.Advance(TimeSpan.FromDays(2));
            Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken), "Thirty days without an export or a question.");
        }

        Assert.IsEmpty(RowsOf(used));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Creation_HasADailyNumberAndATotal_AndADeletionDoesNotMakeRoomForToday()
    {
        await using var store = Open(new HostedOptions { Mode = "on", ProjectsPerDay = 2, Projects = 3 });
        var first = await CreateAsync(store, "1");
        await CreateAsync(store, "2");
        await store.DeleteProjectAsync(first, context.CancellationToken);
        var (none, refusal) = await store.CreateProjectAsync("r", "s", context.CancellationToken);
        Assert.IsNull(none);
        Assert.Contains("as many projects as it does in a day. Try again in 24 hours", refusal!.Value.Message);
        _clock.Advance(TimeSpan.FromDays(1));
        await CreateAsync(store, "3");
        await CreateAsync(store, "4");
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Contains("holds as many projects as it takes", (await store.CreateProjectAsync("r", "s", context.CancellationToken)).Refusal!.Value.Message);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Operator_RemovesAProjectByItsId_AtTheNextStart()
    {
        string id;
        await using (var store = Open())
        {
            id = (await CreateAsync(store, "abuse")).Id;
            await SendAsync(store, id, 5);
        }

        await using (var store = Open(new HostedOptions { Mode = "on", Remove = "p_other, " + id }))
        {
            Assert.IsNull(store.Projects!.Open(HostedProjects.Hash("read abuse")));
            Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken));
        }

        Assert.IsEmpty(RowsOf(id));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Ceiling_OfTheWholeCopy_RefusesEverybodyUntilThereIsRoom()
    {
        await using var store = Open(new HostedOptions { Mode = "on", StoreMegabytes = 3 });
        var project = await CreateAsync(store, "a");
        var random = new Random(1);
        var refused = await Assert.ThrowsExactlyAsync<ProjectLimitException>(async () =>
        {
            for (var round = 0; round < 60; round++)
            {
                var noise = new byte[60_000];
                random.NextBytes(noise);
                await SendAsync(store, project.Id, 4, body: Convert.ToBase64String(noise), id: round.ToString(System.Globalization.CultureInfo.InvariantCulture));
                _clock.Advance(TimeSpan.FromSeconds(11));
            }
        });
        Assert.Contains("This nami is full", refused.Message);
        Assert.Contains("full and takes no new projects", (await store.CreateProjectAsync("r", "s", context.CancellationToken)).Refusal!.Value.Message);
        await store.DeleteProjectAsync(project, context.CancellationToken);
        await store.CheckpointAsync(context.CancellationToken);
        await store.SweepProjectsAsync(context.CancellationToken);
        await SendAsync(store, (await CreateAsync(store, "b")).Id, 1);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Refused_IsRememberedAsOneGap_FromTheFirstRefusalToTheNextExportNamiTook()
    {
        await using var store = Open(new HostedOptions { Mode = "on", ProjectRecords = 5 });
        var project = await CreateAsync(store, "a");
        await SendAsync(store, project.Id, 4);
        await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, project.Id, 2, id: "x"));
        var from = Nanos();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, project.Id, 2, id: "y"));
        Assert.AreEqual((from, 0UL), (project.Row.RefusedFromUnixNano, project.Row.RefusedUntilUnixNano));
        await SendAsync(store, project.Id, 1, id: "fits");
        Assert.AreEqual((from, Nanos()), (project.Row.RefusedFromUnixNano, project.Row.RefusedUntilUnixNano));
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, project.Id, 1, id: "z"));
        Assert.AreEqual((from, 0UL), (project.Row.RefusedFromUnixNano, project.Row.RefusedUntilUnixNano), "The same gap goes on.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Retention_TakesEveryExpiredSpan_AlsoOneThatARunningTraceStillNames()
    {
        await using var store = Open();
        var project = await CreateAsync(store, "a");
        var old = Nanos();
        await store.EnqueueAsync(new SpanBatch([Span("parent", null, old)]), context.CancellationToken);
        _clock.Advance(TimeSpan.FromDays(15));
        await store.EnqueueAsync(new SpanBatch([Span("child", "parent", Nanos())]), context.CancellationToken);
        await store.DeleteExpiredAsync(Nanos() - 14UL * 86_400 * 1_000_000_000, context.CancellationToken);
        Assert.AreEqual("child", Assert.ContainsSingle((await store.ReadSnapshotAsync(project.Id, ct: context.CancellationToken)).Spans).SpanId);

        SpanStorageRow Span(string id, string? parent, ulong at) => new()
        {
            ProjectId = project.Id, TraceId = "trace", SpanId = id, ParentSpanId = parent, Name = id, Kind = 1, StartTimeUnixNano = at, EndTimeUnixNano = at, DurationNs = 0,
            StatusCode = 0, ServiceName = "app"
        };
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Turns_AreTakenInOrder_AndACallerThatLeftIsPassedOver()
    {
        var turns = new Turns(3);
        Assert.IsTrue(await turns.EnterAsync(context.CancellationToken));
        using var leaves = new CancellationTokenSource();
        var second = turns.EnterAsync(leaves.Token);
        var third = turns.EnterAsync(context.CancellationToken);
        Assert.IsFalse(await turns.EnterAsync(context.CancellationToken), "A fourth is told at once.");
        Assert.IsFalse(second.IsCompleted);
        await leaves.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => second);
        turns.Leave();
        Assert.IsTrue(await third);
        turns.Leave();
        Assert.IsTrue(await turns.EnterAsync(context.CancellationToken));
    }

    [TestMethod]
    public void Allowance_IsUsedUpAndGrowsBack()
    {
        var allowance = new Allowance(100, 60, _clock);
        allowance.Take(99);
        Assert.AreEqual(0, allowance.SecondsToWait());
        allowance.Take(31);
        Assert.AreEqual(1801, allowance.SecondsToWait(), "Thirty units at sixty an hour.");
        _clock.Advance(TimeSpan.FromMinutes(31));
        Assert.AreEqual(0, allowance.SecondsToWait());
        _clock.Advance(TimeSpan.FromDays(10));
        allowance.Take(101);
        Assert.IsGreaterThan(0, allowance.SecondsToWait(), "Nobody saves up more than the most.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ProcessorTime_AboveTheShareOfThisCopy_RefusesExportsAndQuestions()
    {
        await using var store = Open();
        var project = await CreateAsync(store, "a");
        var used = TimeSpan.FromHours(5);
        var projects = new HostedProjects(new HostedOptions { Mode = "on", CpuPercent = 10 }, [project], _clock, () => used);
        Assert.IsNull(projects.RefusesExport(project), "What was used before nami started is not counted.");
        used += TimeSpan.FromSeconds(359);
        Assert.IsNull(projects.RefusesCall(project), "A tenth of a core, saved up for an hour, is 360 seconds.");
        used += TimeSpan.FromSeconds(31);
        var export = projects.RefusesExport(project)!.Value;
        Assert.Contains("has used the computing time it has for now. Try again in 6 minutes", export.Message);
        Assert.AreEqual(301, export.RetryAfterSeconds);
        Assert.AreEqual(export.Message, projects.RefusesCall(project)!.Value.Message);
        Assert.AreNotEqual(0UL, project.Row.RefusedFromUnixNano, "Five minutes are longer than an exporter waits: this telemetry is lost.");
        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.IsNull(projects.RefusesExport(project));
    }
}
