using System.Text.Json;
using DuckDB.NET.Data;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;
using OpenTelemetry.Proto.Collector.Metrics.V1;

namespace Nami.IntegrationTests;

/// <summary>
///     The projects of a hosted copy in the store (docs/specs/hosted.md): what is counted and when it is refused, what a
///     deletion removes, and what time does to a project. The clock is the test's. Each limit by itself, as a pure rule, is
///     in Nami.UnitTests/Hosting/HostedRulesTests; the whole way of a person runs against the published binary in
///     Nami.EndToEndTests/Hosted.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class HostedProjectsTests(TestContext context)
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly Clock _clock = new();

    /// <summary>The test's clock. Its date can jump, as a system's does when it is set, while the time that passes does not.</summary>
    private sealed class Clock() : FakeTimeProvider(s_now)
    {
        internal TimeSpan Jumped { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Jumped;

        public override long GetTimestamp() => base.GetUtcNow().Ticks;
    }

    private string DataPath => Path.Combine(context.TestTempDirectory ?? throw new InvalidOperationException("No test directory"), "hosted.duckdb");

    private DuckDbStore Open(HostedOptions? options = null, string? path = null) =>
        new(path ?? DataPath, timeProvider: _clock, hosted: options ?? new HostedOptions { Mode = "on" });

    /// <summary>What a hard stop leaves on the volume at this moment: a copy of the files while the store is open.</summary>
    private async Task<string> HardStopAsync()
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(DataPath)!, "stopped-" + Guid.NewGuid().ToString("N"))).FullName, "hosted.duckdb");
        // Not File.Copy: .NET asks for a lock of its own, and DuckDB has locked the file.
        foreach (var suffix in (string[])["", ".wal"])
            if (File.Exists(DataPath + suffix))
                Assert.AreEqual(0, (await ProcessRunner.RunAsync("cp", [DataPath + suffix, path + suffix], Path.GetDirectoryName(path)!, context.CancellationToken)).ExitCode);
        return path;
    }

    private async Task<HostedProject> CreateAsync(DuckDbStore store, string name)
    {
        var (project, refusal) = await store.CreateProjectAsync(HostedProjects.Hash("read " + name), HostedProjects.Hash("send " + name), sample: name == "sample", context.CancellationToken);
        Assert.IsNull(refusal);
        return project!;
    }

    /// <summary>Somebody comes with a key, "read" or "send" and the project's name: the project it opens, or null.</summary>
    private static async Task<HostedProject?> ComeAsync(DuckDbStore store, string key) => (await store.OpenProjectAsync(HostedProjects.Hash(key)))?.Project;

    private Task SendAsync(DuckDbStore store, string project, int records, string service = "app", string body = "text", string id = "") =>
        store.InsertLogsAsync([.. Enumerable.Range(0, records).Select(index => new LogStorageRow
        {
            ProjectId = project, LogId = $"{service}-{id}-{index}-{_clock.GetUtcNow().Ticks}", SeverityNumber = 9, Body = body, ServiceName = service,
            TimeUnixNano = Nanos(), ReceivedTimeUnixNano = Nanos(), ResourceJson = $$"""{"service.name":"{{service}}"}"""
        })], context.CancellationToken);

    /// <summary>One export of metrics as a program sends it: a gauge for each name, each with these values. A trace makes an exemplar of the first.</summary>
    private async Task SendMetricsAsync(DuckDbStore store, string project, string[] names, (ulong At, int Value)[] values, string description = "", string? trace = null)
    {
        var points = values.Select((value, index) =>
        {
            var exemplars = trace is null || index > 0 ? "" : $$""","exemplars":[{"timeUnixNano":"{{value.At}}","asInt":"1","traceId":"{{trace}}","spanId":"{{trace[..16]}}"}]""";
            return $$"""{"timeUnixNano":"{{value.At}}","asInt":"{{value.Value}}"{{exemplars}} }""";
        });
        var metrics = names.Select(name => $$"""{"name":"{{name}}","description":"{{description}}","gauge":{"dataPoints":[{{string.Join(',', points)}}]} }""");
        var request = ExportMetricsServiceRequest.Parser.ParseJson(TestData.ProtobufJson(
            $$"""{"resourceMetrics":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"quiet"} }]},"scopeMetrics":[{"scope":{"name":"Quiet.Runtime"},"metrics":[{{string.Join(',', metrics)}}]}]}]}"""));
        var rows = MetricStorageMapper.ToStorageRows(OtlpConverter.ConvertMetrics(request, Nanos()), project);
        await store.InsertMetricsAsync(rows.Series, rows.Observations, context.CancellationToken);
    }

    /// <summary>The values nami holds of a gauge of <see cref="SendMetricsAsync" />, as their times.</summary>
    private async Task<ulong[]> TimesOfAsync(DuckDbStore store, string project, string name)
    {
        var stream = Assert.ContainsSingle(row => row.MetricName == name, (await store.ReadSnapshotAsync(project, ct: context.CancellationToken)).Metrics);
        return [.. (await store.ListMetricPointsAsync(project, name, stream.SeriesId, 100, context.CancellationToken)).Select(static row => row.TimeUnixNano)];
    }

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
            Assert.IsNull(await ComeAsync(store, "read sample"));
            second = (await CreateAsync(store, "sample")).Id;
        }

        await using (var store = Open(new HostedOptions { Mode = "on", Remove = first }))
        {
            Assert.AreEqual(second, (await ComeAsync(store, "read sample"))?.Id, "Both rows are in the store.");
            Assert.IsTrue((await ComeAsync(store, "read sample"))!.Count.IsSample, "The store knows after a restart that it is the sample.");
            Assert.IsFalse((await CreateAsync(store, "a")).Count.IsSample);
            Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken));
            Assert.AreEqual(second, (await ComeAsync(store, "read sample"))?.Id);
            Assert.AreEqual(second, (await ComeAsync(store, "send sample"))?.Id);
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
            command.CommandText = $"SELECT count(*) FROM {QuoteIdentifier(table)} WHERE project_id = $1";
            command.Parameters.Clear();
            command.Parameters.Add(new DuckDBParameter { Value = project });
            if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) is > 0 and var count) rows[table] = count;
        }

        return rows;
    }

    private static string QuoteIdentifier(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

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
            Assert.IsNotNull(await store.RefuseExportAsync(project), "At the limit an export is refused before it is read.");
        }

        // The count is part of the store: a restart gives nobody a new month.
        await using var again = Open(options);
        var kept = again.Projects!.Find(id)!;
        Assert.AreEqual(10, kept.Row.MonthRecords);
        await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(again, id, 1, id: "z"));
        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 1, 0, 0, 1, TimeSpan.Zero));
        Assert.IsNull(await again.RefuseExportAsync(kept));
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
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task Metrics_OfAQuietService_AreOneRecordForEachStreamAMonth_AndLeaveRoomForItsErrors()
    {
        // What an idle service of .NET sends: 48 streams, again and again. Until 2026-12-23 each value was a record, and a month was over after 14 hours.
        var names = Enumerable.Range(0, 48).Select(static index => $"quiet.{index}").ToArray();
        string id;
        await using (var store = Open(new HostedOptions { Mode = "on", ProjectRecords = 100 }))
        {
            var project = await CreateAsync(store, "a");
            id = project.Id;
            await SendMetricsAsync(store, id, names, [(Nanos(), 1000)]);
            var first = project.Row;
            Assert.AreEqual(48, first.MonthRecords);
            for (var sent = 0; sent < 72; sent++)
            {
                _clock.Advance(TimeSpan.FromMinutes(20));
                await SendMetricsAsync(store, id, names, [(Nanos(), 1001 + sent)]);
            }

            Assert.AreEqual((48L, first.MonthBytes), (project.Row.MonthRecords, project.Row.MonthBytes), "A day of it costs what the first minute did.");
            Assert.AreSequenceEqual(new[] { Nanos() }, await TimesOfAsync(store, id, "quiet.7"), "The newest value is there, and no other.");
            await SendAsync(store, id, 52);
            Assert.IsNotNull(await store.RefuseExportAsync(project), "Now the month is full.");

            _clock.SetUtcNow(new DateTimeOffset(2027, 1, 1, 0, 1, 0, TimeSpan.Zero));
            await SendMetricsAsync(store, id, names, [(Nanos(), 1000)]);
            _clock.Advance(TimeSpan.FromMinutes(1));
            await SendMetricsAsync(store, id, names, [(Nanos(), 1000)]);
            Assert.AreEqual(48, project.Row.MonthRecords, "The same streams count once in each month.");
        }

        var rows = RowsOf(id);
        Assert.AreEqual((48L, 48L, 48L), (rows["metric_series"], rows["metric_observations"], rows["metric_points"]));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Metric_ThatComesLate_OrTwiceInOneExport_LeavesTheNewestValue_AndNothingOfTheOthers()
    {
        string id;
        await using (var store = Open())
        {
            var project = await CreateAsync(store, "a");
            id = project.Id;
            var now = Nanos();
            await SendMetricsAsync(store, id, ["m"], [(now, 1)], trace: "0af7651916cd43dd8448eb211c80319c");
            await SendMetricsAsync(store, id, ["m"], [(now - 5, 2)]);
            Assert.AreSequenceEqual(new[] { now }, await TimesOfAsync(store, id, "m"), "What comes late does not replace a newer value.");
            await SendMetricsAsync(store, id, ["m"], [(now + 9, 3), (now + 7, 4)]);
            Assert.AreSequenceEqual(new[] { now + 9 }, await TimesOfAsync(store, id, "m"));
            Assert.AreEqual(1, project.Row.MonthRecords);
        }

        var rows = RowsOf(id);
        Assert.AreEqual((1L, 1L), (rows["metric_observations"], rows["metric_points"]));
        Assert.IsFalse(rows.ContainsKey("metric_exemplars"), "The exemplar went with its value.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Metric_ThatBeginsSmallAndGrows_CountsByWhatItGrows()
    {
        await using var store = Open(new HostedOptions { Mode = "on", ProjectMegabytes = 1 });
        var project = await CreateAsync(store, "a");
        var names = Enumerable.Range(0, 40).Select(static index => $"m{index}").ToArray();
        await SendMetricsAsync(store, project.Id, names, [(Nanos(), 1)]);
        var grown = 0;
        await Assert.ThrowsExactlyAsync<ProjectLimitException>(async () =>
        {
            for (; grown < names.Length; grown++)
            {
                _clock.Advance(TimeSpan.FromMinutes(1));
                await SendMetricsAsync(store, project.Id, [names[grown]], [(Nanos(), 1)], new string('x', 60_000));
            }
        });
        Assert.AreEqual(16, grown, "1,000,000 bytes hold sixteen streams of 60 KB, also when they began with a few hundred.");
        Assert.AreEqual(40, project.Row.MonthRecords);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Metrics_OfAHostedProject_AnswerLikeThoseOfTheOperator_WhichKeepEveryValue()
    {
        string id;
        await using (var store = Open())
        {
            id = (await CreateAsync(store, "a")).Id;
            for (var sent = 0; sent < 5; sent++)
            {
                foreach (var project in (string[])[id, "own"]) await SendMetricsAsync(store, project, ["process.cpu.time", "http.server.duration"], [(Nanos(), sent)], "What it is");
                _clock.Advance(TimeSpan.FromHours(5));
            }

            foreach (var (tool, input) in ((string, string)[])[("sources_status", "{}"), ("sources_status", """{"since":"-7h"}"""), ("sources_status", """{"since":"-1h"}"""),
                         ("instrumentation_status", """{"service":"quiet","since":"-24h"}"""), ("conventions_check", """{"since":"-24h"}""")])
                Assert.AreEqual(await AnswerAsync("own", tool, input), await AnswerAsync(id, tool, input), tool + " " + input);

            async Task<string> AnswerAsync(string project, string tool, string input)
            {
                using var call = JsonDocument.Parse(input);
                var answer = await new NamiToolService(store).InvokeAsync(tool, call.RootElement, project, context.CancellationToken);
                Assert.IsFalse(answer.IsError, answer.Content.GetRawText());
                // The one thing that is each answer's own.
                return answer.Content.GetRawText().Replace(answer.Content.GetProperty("snapshot_id").GetString()!, "", StringComparison.Ordinal);
            }
        }

        Assert.AreEqual(10, RowsOf("own")["metric_observations"]);
        Assert.AreEqual(2, RowsOf(id)["metric_observations"]);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Retention_TakesAMetricStream_OnceItsOneValueIsTooOld()
    {
        await using var store = Open();
        var id = (await CreateAsync(store, "a")).Id;
        await SendMetricsAsync(store, id, ["silent", "sending"], [(Nanos(), 1)]);
        _clock.Advance(TimeSpan.FromDays(15));
        await SendMetricsAsync(store, id, ["sending"], [(Nanos(), 2)]);
        Assert.AreSequenceEqual(new[] { Nanos() }, await TimesOfAsync(store, id, "sending"), "The older value went when the newer one came.");
        await store.DeleteExpiredAsync(Nanos() - 14UL * 86_400 * 1_000_000_000, context.CancellationToken);
        Assert.AreEqual("sending", Assert.ContainsSingle((await store.ReadSnapshotAsync(id, ct: context.CancellationToken)).Metrics).MetricName);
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
                await StorageTestData.SeedTraces(store, OtlpData.Traces(Nanos(), 3, project: id), context.CancellationToken);
                await StorageTestData.SeedLogs(store, OtlpData.Logs(Nanos(), project: id), clock, context.CancellationToken);
                await StorageTestData.SeedMetrics(store, OtlpData.Metrics(Nanos(), project: id), context.CancellationToken);
                // A live snapshot and a span sent again with another name: the replaced version goes to the history.
                Assert.IsNotNull(await store.QueryAnalyticsAsync(id, null, new SourcesStatusQuery(new WindowSpec(null, TimeSpan.FromHours(1), null)), context.CancellationToken));
                await StorageTestData.SeedTraces(store, OtlpData.Traces(Nanos(), 3, project: id).Replace("\"name\":\"", "\"name\":\"again ", StringComparison.Ordinal), context.CancellationToken);
            }
        }

        before = RowsOf(gone);
        foreach (var table in (string[])["spans", "span_history", "logs", "metric_series", "metric_observations", "metric_points", "signal_watermarks", "resource_observations", "read_snapshots", "projects"])
            Assert.IsTrue(before.ContainsKey(table), $"The test fills {table}: {string.Join(", ", before.Keys)}");
        var others = RowsOf(stays);
        await using (var store = Open())
        {
            var project = (await ComeAsync(store, "read gone"))!;
            await store.DeleteProjectAsync(project, context.CancellationToken);
            Assert.IsNull(await ComeAsync(store, "read gone"));
            Assert.IsNull(await ComeAsync(store, "send gone"));
            Assert.IsNull(store.Projects!.Find(gone));
            Assert.IsNotNull(await ComeAsync(store, "send stays"));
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
            Assert.AreSame(busy, await ComeAsync(store, "read used"), "Asking is use.");
            half.MarkDeleting();
            Assert.IsNull(await ComeAsync(store, "send interrupted"), "Its keys open nothing from the first moment on.");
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

    // Alexander's sentence of 2026-12-22: "nie etwas löschen das benutzt ist". Whoever comes with a key of a project uses it.

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Use_ThatIsRefused_KeepsAProject_WhoseMonthWasSpentOnItsFirstDay()
    {
        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var store = Open(new HostedOptions { Mode = "on", ProjectRecords = 10 });
        var project = await CreateAsync(store, "busy");
        _clock.Advance(TimeSpan.FromSeconds(1));
        await SendAsync(store, project.Id, 10);
        for (var day = 2; day <= 31; day++)
        {
            _clock.Advance(TimeSpan.FromDays(1));
            Assert.AreSame(project, await ComeAsync(store, "send busy"), $"January {day}");
            Assert.Contains("again on 2027-02-01", (await store.RefuseExportAsync(project))!.Value.Message);
            Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken), $"It sends every day, also on January {day}.");
        }

        _clock.Advance(TimeSpan.FromDays(1));
        Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken), "nami took nothing for 31 days, and every day it was used.");
        await SendAsync(store, project.Id, 1);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Use_WhileTheRoundDeletesAnotherProject_KeepsTheOneThatIsUsed()
    {
        DuckDbStore? open = null;
        string? used = null;
        var names = new Dictionary<string, string>();
        await using (var store = DuckDbStore.CreateForTesting(static source => new DuckDBConnection(source), DataPath, timeProvider: _clock, hosted: new HostedOptions { Mode = "on" }, beforeQueue: async () =>
                     {
                         // The round is at its first deletion: now somebody comes back to the other project, whose time is over too.
                         if (used is null && open?.Projects is { } projects && projects.All.Any(static project => project.IsDeleting))
                         {
                             used = projects.All.Single(static project => !project.IsDeleting).Id;
                             Assert.IsNotNull(await ComeAsync(open, "read " + names[used]));
                         }
                     }))
        {
            foreach (var name in (string[])["a", "b"])
            {
                var project = await CreateAsync(store, name);
                names[project.Id] = name;
                _clock.Advance(TimeSpan.FromSeconds(1));
                await SendAsync(store, project.Id, 3);
            }

            _clock.Advance(TimeSpan.FromDays(31));
            open = store;
            Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken));
            Assert.IsNotNull(await ComeAsync(store, "read " + names[used!]));
        }

        Assert.AreEqual(3, RowsOf(used!)["logs"]);
        Assert.IsEmpty(RowsOf(names.Keys.Single(id => id != used)));
    }

    [TestMethod]
    [DataRow(false, 0, 8, ArgumentsDisplayName = "Its first use, and then a week")]
    [DataRow(true, 29, 2, ArgumentsDisplayName = "A question after 29 days, and then two more")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Use_RightBeforeAStop_IsNotForgotten(bool sent, int silentDays, int daysAfter)
    {
        string id;
        await using (var store = Open())
        {
            id = (await CreateAsync(store, "asks")).Id;
            _clock.Advance(TimeSpan.FromSeconds(1));
            if (sent) await SendAsync(store, id, 1);
            _clock.Advance(TimeSpan.FromDays(silentDays));
            Assert.IsNotNull(await ComeAsync(store, "read asks"));
        }

        await using (var store = Open())
        {
            _clock.Advance(TimeSpan.FromDays(daysAfter));
            Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken));
            Assert.IsNotNull(store.Projects!.Find(id));
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Sending_ByAForgottenProgram_KeepsAProjectFor90Days_AndNotForEver()
    {
        await using var store = Open();
        var project = await CreateAsync(store, "forgotten");
        for (var day = 0; day < 90; day++)
        {
            Assert.AreSame(project, await ComeAsync(store, "send forgotten"), $"Day {day}");
            await SendAsync(store, project.Id, 1);
            _clock.Advance(TimeSpan.FromDays(1) - TimeSpan.FromSeconds(1));
            Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken), $"One second before the end of day {day}");
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken), "It sent a day ago, and nobody has asked for 90.");
        Assert.IsNull(await ComeAsync(store, "send forgotten"));
        Assert.IsNull(await ComeAsync(store, "read forgotten"));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Use_IsWrittenOnceADay_ForEachKey()
    {
        var writes = 0;
        await using var store = DuckDbStore.CreateForTesting(static source => new DuckDBConnection(source), DataPath, timeProvider: _clock, hosted: new HostedOptions { Mode = "on" }, beforeWrite: _ =>
        {
            writes++;
            return ValueTask.CompletedTask;
        });
        await CreateAsync(store, "often");
        for (var day = 0; day < 3; day++)
        {
            writes = 0;
            for (var request = 0; request < 20; request++)
            {
                Assert.IsNotNull(await ComeAsync(store, "read often"));
                Assert.IsNotNull(await ComeAsync(store, "send often"));
            }

            Assert.AreEqual(2, writes, $"Day {day}");
            _clock.Advance(TimeSpan.FromDays(1));
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Use_ThatCannotBeStored_StillOpensTheProject_AndTheRoundStoresIt()
    {
        var broken = false;
        string id;
        await using (var store = DuckDbStore.CreateForTesting(static source => new DuckDBConnection(source), DataPath, timeProvider: _clock, hosted: new HostedOptions { Mode = "on" },
                         beforeWrite: _ => broken ? throw new IOException("The volume does not answer.") : ValueTask.CompletedTask))
        {
            id = (await CreateAsync(store, "asks")).Id;
            broken = true;
            Assert.IsNotNull(await ComeAsync(store, "read asks"));
            broken = false;
            Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken));
        }

        await using var again = Open();
        _clock.Advance(TimeSpan.FromDays(8));
        Assert.AreEqual(0, await again.SweepProjectsAsync(context.CancellationToken));
        Assert.IsNotNull(again.Projects!.Find(id));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task WhatCouldNotBeStored_WhenItHappened_IsNotLostAtACleanStop()
    {
        var options = new HostedOptions { Mode = "on", ProjectRecords = 5 };
        var broken = false;
        string asks, refused, deleted;
        await using (var store = DuckDbStore.CreateForTesting(static source => new DuckDBConnection(source), DataPath, timeProvider: _clock, hosted: options,
                         beforeWrite: _ => broken ? throw new IOException("The volume does not answer.") : ValueTask.CompletedTask))
        {
            asks = (await CreateAsync(store, "asks")).Id;
            var project = await CreateAsync(store, "refused");
            refused = project.Id;
            await SendAsync(store, refused, 5);
            var unwanted = await CreateAsync(store, "deleted");
            deleted = unwanted.Id;
            _clock.Advance(TimeSpan.FromDays(6));
            broken = true;
            await Assert.ThrowsExactlyAsync<IOException>(() => store.DeleteProjectAsync(unwanted, context.CancellationToken));
            Assert.IsNotNull(await ComeAsync(store, "read asks"));
            Assert.IsNotNull(await store.RefuseExportAsync(project));
        }

        await using var again = Open(options);
        Assert.IsNull(await ComeAsync(again, "read deleted"), "Its deletion was asked for.");
        Assert.AreEqual(1, await again.SweepProjectsAsync(context.CancellationToken));
        Assert.IsNull(again.Projects!.Find(deleted));
        _clock.Advance(TimeSpan.FromDays(2));
        Assert.AreEqual(0, await again.SweepProjectsAsync(context.CancellationToken), "It was used on its sixth day.");
        Assert.IsNotNull(again.Projects!.Find(asks));
        Assert.AreEqual(1, (await NotRecordedAsync(again, refused, "-3d")).GetArrayLength());
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Gap_AfterTheClockWasSetBack_IsInTheAnswerAtOnce()
    {
        await using var store = Open(new HostedOptions { Mode = "on", ProjectRecords = 5 });
        var project = await CreateAsync(store, "gap");
        await SendAsync(store, project.Id, 5);
        _clock.Jumped = TimeSpan.FromHours(2);
        Assert.IsNotNull(await store.RefuseExportAsync(project));
        _clock.Jumped = TimeSpan.Zero;
        Assert.IsNotNull(await store.RefuseExportAsync(project));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(1, (await NotRecordedAsync(store, project.Id, "-1h")).GetArrayLength());
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Export_ThatWaitedWhileItsProjectWasDeleted_IsNotStored()
    {
        string id;
        await using (var store = Open())
        {
            var project = await CreateAsync(store, "gone");
            id = project.Id;
            // Its key was good and no limit was in the way when it came. Then it waited for its place.
            Assert.IsNotNull(await ComeAsync(store, "send gone"));
            Assert.IsNull(await store.RefuseExportAsync(project));
            await store.DeleteProjectAsync(project, context.CancellationToken);
            Assert.Contains("was deleted", (await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, id, 1))).Message);
            await SendAsync(store, "operator", 1);
        }

        Assert.IsEmpty(RowsOf(id));
        Assert.AreEqual(1, RowsOf("operator")["logs"], "A project of the operator is none of the hosted ones, and was not deleted.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Round_GoesOn_WhenOneProjectCannotBeDeleted()
    {
        var fails = 0;
        await using var store = DuckDbStore.CreateForTesting(static source => new DuckDBConnection(source), DataPath, timeProvider: _clock, hosted: new HostedOptions { Mode = "on" },
            beforeWrite: _ => fails-- > 0 ? throw new IOException("The volume does not answer.") : ValueTask.CompletedTask);
        await CreateAsync(store, "a");
        await CreateAsync(store, "b");
        _clock.Advance(TimeSpan.FromDays(7));
        fails = 1;
        Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken), "The other one.");
        Assert.IsTrue(store.Projects!.All.Single().IsDeleting, "Its keys open nothing, and the next round goes on.");
        Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken));
        Assert.IsEmpty(store.Projects!.All);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Use_ThatIsStoredAfterTheDeletion_DoesNotBringTheProjectBack()
    {
        DuckDbStore? open = null;
        HostedProject? project = null;
        await using (var store = DuckDbStore.CreateForTesting(static source => new DuckDBConnection(source), DataPath, timeProvider: _clock, hosted: new HostedOptions { Mode = "on" }, beforeQueue: async () =>
                     {
                         // The use is decided and about to be stored. Its owner deletes the project before that.
                         if (open is not { } waiting) return;
                         open = null;
                         await waiting.DeleteProjectAsync(project!, context.CancellationToken);
                     }))
        {
            project = await CreateAsync(store, "gone");
            open = store;
            await ComeAsync(store, "read gone");
            Assert.IsNull(await ComeAsync(store, "read gone"));
        }

        Assert.IsEmpty(RowsOf(project.Id));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    [DataRow(true, ArgumentsDisplayName = "Refused before it is read")]
    [DataRow(false, ArgumentsDisplayName = "Refused by the write it would have been")]
    public async Task Gap_OfRefusedTelemetry_IsKnownAfterAHardStop_FromTheFirstRefusalOn(bool beforeItIsRead)
    {
        var options = new HostedOptions { Mode = "on", ProjectRecords = 5 };
        await using var store = Open(options);
        var project = await CreateAsync(store, "gap");
        await SendAsync(store, project.Id, 5);
        _clock.Advance(TimeSpan.FromMinutes(5));
        var from = Nanos();
        if (beforeItIsRead) Assert.IsNotNull(await store.RefuseExportAsync(project), "The month is spent.");
        else await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, project.Id, 1, id: "lost"));

        // No round and no clean stop came in between.
        await using var again = Open(options, await HardStopAsync());
        _clock.Advance(TimeSpan.FromMinutes(5));
        var said = Assert.ContainsSingle((await NotRecordedAsync(again, project.Id, "-1h")).EnumerateArray().ToArray());
        Assert.AreEqual(from, (ulong)(said.GetProperty("since").GetDateTimeOffset() - DateTimeOffset.UnixEpoch).Ticks * 100);
        Assert.AreEqual(JsonValueKind.Null, said.GetProperty("until").ValueKind);
        Assert.Contains("limit for the month", said.GetProperty("reason").GetString()!);
    }

    /// <summary>What an answer of a tool over this window says nami refused; an undefined element when it says nothing.</summary>
    private async Task<JsonElement> NotRecordedAsync(DuckDbStore store, string project, string since)
    {
        using var input = JsonDocument.Parse($$"""{"since":"{{since}}"}""");
        var answer = await new NamiToolService(store).InvokeAsync("errors_recent", input.RootElement, project, context.CancellationToken);
        Assert.IsFalse(answer.IsError, answer.Content.GetRawText());
        var freshness = answer.Content.GetProperty("freshness");
        if (freshness.TryGetProperty("not_recorded", out var said)) Assert.IsFalse(freshness.GetProperty("complete").GetBoolean());
        return said;
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Gaps_OfTwoDays_AreBothInAnAnswer_UntilTheTelemetryOfTheirTimeIsGone()
    {
        var options = new HostedOptions { Mode = "on", ProjectRecords = 10 };
        string id;
        await using (var store = Open(options))
        {
            id = (await CreateAsync(store, "gaps")).Id;
            for (var gap = 0; gap < 2; gap++)
            {
                await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, id, 11));
                _clock.Advance(TimeSpan.FromHours(1));
                await SendAsync(store, id, 1);
                _clock.Advance(TimeSpan.FromDays(3));
            }
        }

        await using (var store = Open(options))
        {
            Assert.AreEqual(2, (await NotRecordedAsync(store, id, "-7d")).GetArrayLength(), "The later gap does not hide the earlier one.");
            Assert.AreEqual(1, (await NotRecordedAsync(store, id, "-4d")).GetArrayLength());
            Assert.AreEqual(JsonValueKind.Undefined, (await NotRecordedAsync(store, id, "-2d")).ValueKind);

            // The round of a copy that keeps five days.
            await store.DeleteExpiredAsync(Nanos() - 5UL * 86_400 * 1_000_000_000, context.CancellationToken);
            Assert.AreEqual(1, (await NotRecordedAsync(store, id, "-7d")).GetArrayLength());
        }

        Assert.AreEqual(1, RowsOf(id)["refused_times"]);
        await using (var store = Open(options)) await store.DeleteProjectAsync(store.Projects!.Find(id)!, context.CancellationToken);
        Assert.IsEmpty(RowsOf(id));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Use_WhileNamiItselfWasOff_CouldNotBeSeen_SoNothingGoesAtTheStart()
    {
        string id;
        await using (var store = Open())
        {
            id = (await CreateAsync(store, "daily")).Id;
            _clock.Advance(TimeSpan.FromDays(1));
            await SendAsync(store, id, 1);
            Assert.IsNotNull(await store.OpenProjectAsync(HostedProjects.Hash("read daily")));
            await store.SweepProjectsAsync(context.CancellationToken);
        }

        // The host switched everything off for a month. Its program went on sending every day, and nobody was there.
        _clock.Advance(TimeSpan.FromDays(33));
        await using (var store = Open())
        {
            Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken), "nami was off, not the project.");
            Assert.IsNotNull(await store.OpenProjectAsync(HostedProjects.Hash("read daily")));
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Outage_RightBeforeTheDeadline_MovesItByAsLong()
    {
        string id;
        await using (var store = Open())
        {
            id = (await CreateAsync(store, "unused")).Id;
            _clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(10));
        }

        _clock.Advance(TimeSpan.FromHours(2));
        await using (var store = Open())
        {
            Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken), "Two hours in which nobody could come.");
            _clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
            Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken), "One second before");
            _clock.Advance(TimeSpan.FromSeconds(1));
            Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken), "A clean stop forgets none of the time nami was there.");
        }

        Assert.IsEmpty(RowsOf(id));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HardStop_ForgetsTheTimeSinceTheLastRound_WhichKeepsAProjectLonger()
    {
        await using var store = Open();
        await CreateAsync(store, "unused");
        _clock.Advance(TimeSpan.FromDays(6));
        await store.SweepProjectsAsync(context.CancellationToken);
        _clock.Advance(TimeSpan.FromMinutes(59));

        await using var again = Open(path: await HardStopAsync());
        _clock.Advance(TimeSpan.FromDays(1) - TimeSpan.FromSeconds(1));
        Assert.AreEqual(0, await again.SweepProjectsAsync(context.CancellationToken), "Seven days and 59 minutes, of which nami knows seven days less a second.");
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(1, await again.SweepProjectsAsync(context.CancellationToken));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Clock_ThatJumpsWhileNamiRuns_DeletesNothing_AndKeepsNothingForEver()
    {
        await using var store = Open();
        await CreateAsync(store, "unused");
        var asked = await CreateAsync(store, "asked");
        Assert.IsNotNull(await ComeAsync(store, "read asked"));
        foreach (var days in (int[])[60, -60, -60, 60])
        {
            _clock.Jumped += TimeSpan.FromDays(days);
            Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken), $"{days} days");
            Assert.IsNotNull(await ComeAsync(store, "read asked"));
        }

        _clock.Advance(TimeSpan.FromDays(7));
        Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken), "Seven days that nami was there.");
        Assert.AreSame(asked, store.Projects!.All.Single());
        _clock.Advance(TimeSpan.FromDays(24));
        Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Store_InWhichNoTimeWasEverNoted_LosesNothingAtTheStart()
    {
        await using (var store = Open())
        {
            await CreateAsync(store, "unused");
            _clock.Advance(TimeSpan.FromDays(6));
            Assert.IsNotNull(await CreateAsync(store, "asks"));
            Assert.IsNotNull(await ComeAsync(store, "read asks"));
        }

        using (var connection = new DuckDBConnection("DataSource=" + DataPath))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM running_time";
            Assert.AreEqual(1, command.ExecuteNonQuery());
        }

        _clock.Advance(TimeSpan.FromDays(33));
        await using (var store = Open())
        {
            Assert.AreEqual(0, await store.SweepProjectsAsync(context.CancellationToken));
            _clock.Advance(TimeSpan.FromDays(7));
            Assert.AreEqual(1, await store.SweepProjectsAsync(context.CancellationToken), "The time begins anew, and then it counts.");
            Assert.IsNotNull(await ComeAsync(store, "read asks"));
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Creation_HasADailyNumberAndATotal_AndADeletionDoesNotMakeRoomForToday()
    {
        await using var store = Open(new HostedOptions { Mode = "on", ProjectsPerDay = 2, Projects = 3 });
        var first = await CreateAsync(store, "1");
        await CreateAsync(store, "2");
        await store.DeleteProjectAsync(first, context.CancellationToken);
        var (none, refusal) = await store.CreateProjectAsync("r", "s", ct: context.CancellationToken);
        Assert.IsNull(none);
        Assert.Contains("as many projects as it does in a day. Try again in 24 hours", refusal!.Value.Message);
        _clock.Advance(TimeSpan.FromDays(1));
        await CreateAsync(store, "3");
        await CreateAsync(store, "4");
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Contains("holds as many projects as it takes", (await store.CreateProjectAsync("r", "s", ct: context.CancellationToken)).Refusal!.Value.Message);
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
            Assert.IsNull(await ComeAsync(store, "read abuse"));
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
        Assert.Contains("full and takes no new projects", (await store.CreateProjectAsync("r", "s", ct: context.CancellationToken)).Refusal!.Value.Message);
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
        Assert.AreEqual((from, 0UL), Gap());
        await SendAsync(store, project.Id, 1, id: "fits");
        Assert.AreEqual((from, Nanos()), Gap());
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, project.Id, 1, id: "z"));
        Assert.AreEqual((from, 0UL), Gap(), "The same gap goes on.");
        (ulong, ulong) Gap() => Assert.ContainsSingle(project.Count.Gaps) is var gap ? (gap.FromUnixNano, gap.UntilUnixNano) : default;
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
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ProcessorTime_AboveTheShareOfThisCopy_RefusesExportsAndQuestions()
    {
        await using var store = Open();
        var project = await CreateAsync(store, "a");
        var used = TimeSpan.FromHours(5);
        var projects = new HostedProjects(new HostedOptions { Mode = "on", CpuPercent = 10 }, [project], _clock, processorTime: () => used);
        Assert.IsNull(projects.RefusesExport(project, out _), "What was used before nami started is not counted.");
        used += TimeSpan.FromSeconds(359);
        Assert.IsNull(projects.RefusesCall(project), "A tenth of a core, saved up for an hour, is 360 seconds.");
        used += TimeSpan.FromSeconds(31);
        var export = projects.RefusesExport(project, out var isNews)!.Value;
        Assert.Contains("has used the computing time it has for now. Try again in 6 minutes", export.Message);
        Assert.AreEqual(301, export.RetryAfterSeconds);
        Assert.Contains("has used the computing time it has for now. nami answers this project again in 16 minutes", projects.RefusesCall(project)!.Value.Message);
        Assert.IsTrue(isNews, "Five minutes are longer than an exporter waits: this telemetry is lost.");
        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.IsNull(projects.RefusesExport(project, out _));
        Assert.Contains("again in 10 minutes", projects.RefusesCall(project)!.Value.Message, "Questions rest until there is enough for a few of them.");
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.IsNull(projects.RefusesCall(project));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Metric_WithDuplicateSeriesInOneExport_IsCountedAndStoredOnce()
    {
        string id;
        await using (var store = Open())
        {
            var project = await CreateAsync(store, "dup");
            id = project.Id;
            var t1 = Nanos();
            var longDesc = new string('d', 500);
            await SendDuplicateSeriesAsync(store, id, t1, "short", longDesc);
            Assert.AreEqual(1, project.Row.MonthRecords, "Duplicate SeriesId in one export must not double-charge records.");
            var bytesAfterFirst = project.Row.MonthBytes;
            Assert.IsGreaterThan(500, bytesAfterFirst, "Max series row bytes must be charged when duplicates differ in description length.");

            // Updating the same stream with duplicate series rows at a newer time must neither double-charge nor fail.
            _clock.Advance(TimeSpan.FromMinutes(1));
            await SendDuplicateSeriesAsync(store, id, Nanos(), "short", longDesc);
            Assert.AreEqual(1, project.Row.MonthRecords);
            Assert.AreEqual(bytesAfterFirst, project.Row.MonthBytes, "Same-size replacement in the same month adds 0 bytes.");
        }

        var rows = RowsOf(id);
        Assert.AreEqual((1L, 1L, 1L), (rows["metric_series"], rows["metric_observations"], rows["metric_points"]));

        async Task SendDuplicateSeriesAsync(DuckDbStore store, string project, ulong at, string firstDesc, string secondDesc)
        {
            var request = ExportMetricsServiceRequest.Parser.ParseJson(TestData.ProtobufJson(
                $$$"""{"resourceMetrics":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"quiet"}}]},"scopeMetrics":[{"scope":{"name":"Quiet.Runtime"},"metrics":[{"name":"dup.metric","description":"{{{firstDesc}}}","gauge":{"dataPoints":[{"timeUnixNano":"{{{at}}}","asInt":"1"}]}}]}]}]}"""));
            var rows = MetricStorageMapper.ToStorageRows(OtlpConverter.ConvertMetrics(request, Nanos()), project);
            var first = rows.Series[0];
            var duplicateSeries = new[] { first, first with { Description = secondDesc } };
            await store.InsertMetricsAsync(duplicateSeries, rows.Observations, context.CancellationToken);
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task CreateProject_WhenWriteFails_RollsBackDailyCreationSlot()
    {
        var broken = true;
        await using var store = DuckDbStore.CreateForTesting(static source => new DuckDBConnection(source), DataPath,
            timeProvider: _clock, hosted: new HostedOptions { Mode = "on", ProjectsPerDay = 1 },
            beforeWrite: _ => broken ? throw new IOException("disk full") : ValueTask.CompletedTask);
        await Assert.ThrowsExactlyAsync<IOException>(() => store.CreateProjectAsync(HostedProjects.Hash("r1"), HostedProjects.Hash("s1"), ct: context.CancellationToken));
        broken = false;
        var (created, refusal) = await store.CreateProjectAsync(HostedProjects.Hash("r1"), HostedProjects.Hash("s1"), ct: context.CancellationToken);
        Assert.IsNull(refusal);
        Assert.IsNotNull(created);
        var (second, secondRefusal) = await store.CreateProjectAsync(HostedProjects.Hash("r2"), HostedProjects.Hash("s2"), ct: context.CancellationToken);
        Assert.IsNull(second);
        Assert.IsNotNull(secondRefusal);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Downtime_LongerThanGrace_ReportsNotRunningForExistingProject_NotForNewProject_AndHonorsGraceAndClockBack()
    {
        var options = new HostedOptions { Mode = "on", ProjectRecords = 5 };
        string existingId;
        ulong outageStart;
        await using (var store = Open(options))
        {
            existingId = (await CreateAsync(store, "existing")).Id;
            await SendAsync(store, existingId, 5);
            outageStart = Nanos();
        }

        // 2-hour outage: exceeds 60s grace.
        _clock.Advance(TimeSpan.FromHours(2));
        var outageEnd = Nanos();
        string createdAfterId;
        await using (var store = Open(options))
        {
            createdAfterId = (await CreateAsync(store, "after")).Id;
            _clock.Advance(TimeSpan.FromMinutes(5));
            await SendAsync(store, createdAfterId, 1);

            var existingMissing = (await NotRecordedAsync(store, existingId, "-3h")).EnumerateArray().ToArray();
            var gap = Assert.ContainsSingle(existingMissing);
            Assert.AreEqual(HostedLimits.NotRunningReason, gap.GetProperty("reason").GetString());
            Assert.AreEqual(outageStart, (ulong)(gap.GetProperty("since").GetDateTimeOffset() - DateTimeOffset.UnixEpoch).Ticks * 100);
            Assert.AreEqual(outageEnd, (ulong)(gap.GetProperty("until").GetDateTimeOffset() - DateTimeOffset.UnixEpoch).Ticks * 100);

            // Brand-new project created after restart does not inherit the earlier outage.
            Assert.AreEqual(JsonValueKind.Undefined, (await NotRecordedAsync(store, createdAfterId, "-3h")).ValueKind);
            // Window strictly after restart does not report the earlier outage.
            Assert.AreEqual(JsonValueKind.Undefined, (await NotRecordedAsync(store, existingId, "-1m")).ValueKind);

            // Monthly limit refusal after restart merges with the downtime gap in chronological order.
            await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, existingId, 1, id: "over"));
            _clock.Advance(TimeSpan.FromMinutes(1));
            var merged = (await NotRecordedAsync(store, existingId, "-3h")).EnumerateArray().ToArray();
            Assert.HasCount(2, merged);
            Assert.AreEqual(HostedLimits.NotRunningReason, merged[0].GetProperty("reason").GetString());
            Assert.Contains("limit for the month", merged[1].GetProperty("reason").GetString()!);
        }

        // Fast restart within 60s grace must not add a second downtime gap.
        _clock.Advance(TimeSpan.FromSeconds(30));
        await using (var store = Open(options))
        {
            var merged = (await NotRecordedAsync(store, existingId, "-4h")).EnumerateArray().ToArray();
            Assert.HasCount(2, merged);
        }

        // Backward clock jump across restart must not add a downtime gap; retention deletes expired downtime gaps.
        _clock.Jumped = TimeSpan.FromHours(-2);
        await using (var store = Open(options))
        {
            Assert.HasCount(1, store.Projects!.Downtime);
            _clock.Jumped = TimeSpan.Zero;
            _clock.Advance(TimeSpan.FromDays(15));
            await store.DeleteExpiredAsync(Nanos() - 14UL * 86_400 * 1_000_000_000, context.CancellationToken);
            Assert.IsEmpty(store.Projects!.Downtime);
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ConcurrentProjectCreations_NeverExceedMaxProjectsLimit()
    {
        var writeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = false;
        await using var store = DuckDbStore.CreateForTesting(static source => new DuckDBConnection(source), DataPath,
            timeProvider: _clock, hosted: new HostedOptions { Mode = "on", Projects = 2, ProjectsPerDay = 100 },
            beforeWrite: async _ =>
            {
                if (!gated) return;
                writeEntered.TrySetResult();
                await allowWrite.Task.ConfigureAwait(false);
            });

        // Create 1 of 2 allowed projects before enabling the barrier.
        _ = await CreateAsync(store, "seed");
        gated = true;

        // Fire 8 concurrent creations for the single remaining slot.
        var tasks = Enumerable.Range(0, 8)
            .Select(i => store.CreateProjectAsync(HostedProjects.Hash($"cr{i}"), HostedProjects.Hash($"cs{i}"), ct: context.CancellationToken))
            .ToArray();
        await writeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);
        allowWrite.TrySetResult();
        var results = await Task.WhenAll(tasks);

        _ = Assert.ContainsSingle(results.Where(static r => r.Project is not null), "Only one concurrent creation may take the final project slot.");
        Assert.AreEqual(7, results.Count(static r => r.Refusal is not null));
        Assert.HasCount(2, store.Projects!.All);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedTurn_ReChecksRefusalAfterWaitingInTurns()
    {
        var options = new HostedOptions { Mode = "on" };
        await using var store = Open(options);
        var project = await CreateAsync(store, "turn-race");
        var projects = store.Projects;
        Assert.IsNotNull(projects);

        // Call 1 acquires project.Turns, then exhausts the project's call allowance so releasing it places
        // the project into Rest before Call 2 resumes from project.Turns.
        Task<Nami.Hosting.HostedTurn?> secondTask;
        using (var first = await Nami.Hosting.HostedTurn.WaitAsync(projects, project.Id, context.CancellationToken))
        {
            Assert.IsNotNull(first);
            Assert.IsNull(first.Refusal);

            // Call 2 passes the initial pre-wait RefusesCall check and queues behind Call 1 in project.Turns.
            secondTask = Nami.Hosting.HostedTurn.WaitAsync(projects, project.Id, context.CancellationToken);
            // Yield briefly so secondTask enters project.Turns.EnterAsync before Call 1 finishes.
            await Task.Delay(50, context.CancellationToken);
            Assert.IsFalse(secondTask.IsCompleted);

            first.Took(TimeSpan.FromSeconds(HostedLimits.CallUnits + 10));
        }

        using var second = await secondTask;
        Assert.IsNotNull(second);
        Assert.IsNotNull(second.Refusal, "Queued call must re-check RefusesCall after waiting in Turns and observe Rest.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ChunkedOversizedHttpExport_RecordsDecompressedBytesBeforeThrowing413()
    {
        var limits = new IngestLimits { MaxRequestWireBytes = 4096, MaxRequestDecompressedBytes = 4096 };
        var contextHttp = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        contextHttp.Request.ContentType = "application/x-protobuf";
        // Chunked transfer: ContentLength is null, body exceeds limit by 512 bytes.
        contextHttp.Request.Body = new MemoryStream(new byte[4096 + 512]);
        contextHttp.Request.ContentLength = null;

        await Assert.ThrowsExactlyAsync<OtlpPayloadTooLargeException>(() =>
            OtlpPayloadParser.ParseTraceRequestAsync(contextHttp.Request, OtlpPayloadEncoding.Protobuf, limits,
                context.CancellationToken));

        var recorded = contextHttp.Items[OtlpPayloadParser.ReceivedBytes] as long?;
        Assert.IsNotNull(recorded);
        Assert.IsGreaterThan(4096L, recorded.Value, "Read bytes must be recorded even when ReadBoundedStreamAsync throws 413.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task EntityReads_ReportNotRecordedGapsOverlappingEntityTimes_EvenWhenOlderThanDefaultSince()
    {
        var options = new HostedOptions { Mode = "on", ProjectRecords = 5 };
        await using var store = Open(options);
        var id = (await CreateAsync(store, "entity-gap")).Id;
        var traceId = 7.ToString("x32", System.Globalization.CultureInfo.InvariantCulture);
        const string sessionId = "session-gap-1";

        var t0 = Nanos();
        await store.EnqueueAsync(new SpanBatch(
        [
            new SpanStorageRow
            {
                ProjectId = id, TraceId = traceId, SpanId = 1.ToString("x16", System.Globalization.CultureInfo.InvariantCulture),
                Name = "root", Kind = 2, StartTimeUnixNano = t0, EndTimeUnixNano = t0 + 1_000_000, DurationNs = 1_000_000,
                StatusCode = 0, ServiceName = "app", ResourceJson = """{"service.name":"app"}"""
            }
        ]), context.CancellationToken);
        await store.InsertLogsAsync(
        [
            new LogStorageRow
            {
                ProjectId = id, LogId = "s1", SessionId = sessionId, TimeUnixNano = t0, ObservedTimeUnixNano = t0,
                ReceivedTimeUnixNano = t0, SeverityNumber = 9, EventName = "api_request", Body = "\"claude_code.api_request\"",
                ServiceName = "claude-code", ResourceJson = """{"service.name":"claude-code"}"""
            }
        ], context.CancellationToken);

        _clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.ThrowsExactlyAsync<ProjectLimitException>(() => SendAsync(store, id, 6));

        _clock.Advance(TimeSpan.FromSeconds(60));
        var t2 = Nanos();
        await store.EnqueueAsync(new SpanBatch(
        [
            new SpanStorageRow
            {
                ProjectId = id, TraceId = traceId, SpanId = 2.ToString("x16", System.Globalization.CultureInfo.InvariantCulture),
                ParentSpanId = 1.ToString("x16", System.Globalization.CultureInfo.InvariantCulture),
                Name = "child", Kind = 1, StartTimeUnixNano = t2, EndTimeUnixNano = t2 + 1_000_000, DurationNs = 1_000_000,
                StatusCode = 0, ServiceName = "app", ResourceJson = """{"service.name":"app"}"""
            }
        ]), context.CancellationToken);
        await store.InsertLogsAsync(
        [
            new LogStorageRow
            {
                ProjectId = id, LogId = "s2", SessionId = sessionId, TimeUnixNano = t2, ObservedTimeUnixNano = t2,
                ReceivedTimeUnixNano = t2, SeverityNumber = 9, EventName = "api_request", Body = "\"claude_code.api_request\"",
                ServiceName = "claude-code", ResourceJson = """{"service.name":"claude-code"}"""
            }
        ], context.CancellationToken);

        _clock.Advance(TimeSpan.FromHours(3));
        var tools = new NamiToolService(store);

        using var traceInput = JsonDocument.Parse($$"""{"trace_id":"{{traceId}}"}""");
        var traceAnswer = await tools.InvokeAsync("traces_get", traceInput.RootElement, id, context.CancellationToken);
        Assert.IsFalse(traceAnswer.IsError, traceAnswer.Content.GetRawText());
        var traceFreshness = traceAnswer.Content.GetProperty("freshness");
        Assert.IsFalse(traceFreshness.GetProperty("complete").GetBoolean(), traceFreshness.GetRawText());
        Assert.AreEqual(1, traceFreshness.GetProperty("not_recorded").GetArrayLength());

        using var sessionInput = JsonDocument.Parse($$"""{"session_id":"{{sessionId}}"}""");
        var sessionAnswer = await tools.InvokeAsync("sessions_get", sessionInput.RootElement, id, context.CancellationToken);
        Assert.IsFalse(sessionAnswer.IsError, sessionAnswer.Content.GetRawText());
        var sessionFreshness = sessionAnswer.Content.GetProperty("freshness");
        Assert.IsFalse(sessionFreshness.GetProperty("complete").GetBoolean(), sessionFreshness.GetRawText());
        Assert.AreEqual(1, sessionFreshness.GetProperty("not_recorded").GetArrayLength());
    }
}
