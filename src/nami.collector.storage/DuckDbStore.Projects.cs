using System.Collections.Immutable;
using DuckDB.NET.Data;

namespace Nami.Collector.Storage;

/// <summary>
///     The projects of a hosted copy in the store (<see cref="HostedProjects" />): the table of their keys and counts,
///     the count of each write inside the write's own transaction, and the deletion of a project with everything in it.
/// </summary>
internal sealed partial class DuckDbStore
{
    private static readonly TimeSpan s_storeLook = TimeSpan.FromSeconds(10);

    /// <summary>Every table that holds rows of a project beside its own, from the generated schema; the snapshots go last.</summary>
    private static readonly string[] s_projectTables =
    [
        .. DuckDbGeneratedSchema.AuthoritativeTables.Concat(DuckDbGeneratedSchema.DerivedTables).Concat(DuckDbGeneratedSchema.HostedTables)
            .Where(static table => table.Name != ProjectRow.TableName && table.Columns.Any(static column => column.Name == "project_id"))
            .Select(static table => table.Name)
            .OrderBy(static name => name == ReadSnapshotRow.TableName)
    ];

    private long _storeLookedAt;

    /// <summary>The projects strangers created here; null on every copy but a hosted one.</summary>
    public HostedProjects? Projects { get; }

    private HostedProjects OpenProjects(DuckDBConnection connection, HostedOptions options)
    {
        using (var transaction = connection.BeginTransaction())
        {
            CreateSchema(connection, transaction, DuckDbGeneratedSchema.HostedDdl);
            var mismatches = FindSchemaMismatches(connection, transaction, DuckDbGeneratedSchema.HostedTables);
            if (mismatches.Count > 0)
            {
                throw new NamiSchemaMismatchException(
                    $"The table {string.Join(", ", mismatches)} of this hosted store differs from this build, and nami does not rewrite it.");
            }

            transaction.Commit();
        }

        var services = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT project_id, service_name FROM signal_watermarks";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!services.TryGetValue(reader.GetString(0), out var names)) services[reader.GetString(0)] = names = [];
                names.Add(reader.GetString(1));
            }
        }

        command.CommandText = "SELECT " + RefusedTimeRow.SelectColumnList + " FROM " + RefusedTimeRow.TableName + " ORDER BY project_id, from_unix_nano";
        ILookup<string, RefusedTimeRow> gaps;
        using (var reader = command.ExecuteReader())
        {
            var rows = new List<RefusedTimeRow>();
            while (reader.Read()) rows.Add(RefusedTimeRow.MapFromReader(reader));
            gaps = rows.ToLookup(static row => row.ProjectId, StringComparer.Ordinal);
        }

        // A copy that never noted its time begins at nothing. Its projects stay for longer then, which is the side to err on.
        ulong runningNano = 0, lastUtcUnixNano = 0;
        command.CommandText = "SELECT " + RunningTimeRow.SelectColumnList + " FROM " + RunningTimeRow.TableName + " WHERE id = 1";
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                var row = RunningTimeRow.MapFromReader(reader);
                runningNano = row.RunningNano;
                lastUtcUnixNano = row.LastUtcUnixNano;
            }
        }

        var ran = TimeSpan.FromTicks((long)(runningNano / 100));
        var now = new Moment(_timeProvider.GetUtcNow(), ran);
        var downtime = gaps[""].ToList();
        // Record a global downtime gap when the copy was off longer than an exporter's retry window; skip backward clock jumps.
        if (lastUtcUnixNano > 0 && now.UnixNano > lastUtcUnixNano && now.UnixNano - lastUtcUnixNano > HostedLimits.DowntimeGraceUnixNano)
        {
            var gap = new RefusedTimeRow
            {
                ProjectId = "",
                FromUnixNano = lastUtcUnixNano,
                UntilUnixNano = now.UnixNano,
                Reason = HostedLimits.NotRunningReason
            };
            using (var transaction = connection.BeginTransaction())
            {
                StoreGap(connection, transaction, gap);
                StoreRunningTime(connection, transaction, now);
                transaction.Commit();
            }

            var existing = downtime.FindIndex(item => item.FromUnixNano == gap.FromUnixNano && item.Reason == gap.Reason);
            if (existing >= 0) downtime[existing] = gap;
            else downtime.Add(gap);
            downtime.Sort(static (one, other) => one.FromUnixNano.CompareTo(other.FromUnixNano));
        }

        var stored = new List<HostedProject>();
        command.CommandText = "SELECT " + ProjectRow.SelectColumnList + " FROM " + ProjectRow.TableName;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var row = ProjectRow.MapFromReader(reader);
                var count = ProjectCount.Of(row, services.GetValueOrDefault(row.ProjectId) ?? [], gaps[row.ProjectId], now);
                stored.Add(new HostedProject(count) { Stored = count });
            }
        }

        // The operator's way to end a project whose keys they do not have; the first sweep deletes what is in it.
        var removed = (options.Remove ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var project in stored)
            if (removed.Contains(project.Id, StringComparer.Ordinal)) project.MarkDeleting();
        return new HostedProjects(options, stored, _timeProvider, ran, downtime: downtime);
    }

    /// <summary>Creates a project whose keys have these hashes, the sample or somebody's own, or says why nami takes no more.</summary>
    public async Task<(HostedProject? Project, Refusal? Refusal)> CreateProjectAsync(string readKeyHash,
        string ingestKeyHash, bool sample = false, CancellationToken ct = default)
    {
        var projects = Projects ?? throw new InvalidOperationException("This copy is not hosted.");
        if (projects.BeginCreation(out var now) is { } refusal) return (null, refusal);
        var project = new HostedProject(ProjectCount.Of(new ProjectRow
        {
            ProjectId = (sample ? ProjectCount.SampleIdPrefix : "p_") + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)),
            ReadKeyHash = readKeyHash,
            IngestKeyHash = ingestKeyHash,
            CreatedUnixNano = now.UnixNano,
            CreatedRunningNano = now.RunningNano,
            LastAskedDay = 0,
            LastSentDay = 0,
            UsageMonth = 0,
            MonthRecords = 0,
            MonthBytes = 0,
            Deleting = 0
        }, [], [], now));
        try
        {
            await ExecutePriorityWriteAsync<int>((connection, _) =>
            {
                StoreProject(connection, null, project.Row);
                project.Stored = project.Count;
                return new ValueTask<int>(0);
            }, ct: ct).ConfigureAwait(false);
        }
        catch
        {
            projects.RollbackCreation(now.UnixNano);
            throw;
        }

        projects.CompleteCreation(project);
        return (project, null);
    }

    /// <summary>
    ///     The project a key opens, by the key's hash; null for an unknown key and for a project that is being deleted. This is
    ///     a use of the project. The first of a day is stored before it is answered, so that a stop does not forget it, and is
    ///     not the caller's to cancel: they came.
    /// </summary>
    public async ValueTask<ProjectKey?> OpenProjectAsync(string keyHash)
    {
        if (Projects is not { } projects || projects.Open(keyHash, out var isNews) is not { } key) return null;
        if (isNews) await StoreNewsAsync(key.Project).ConfigureAwait(false);
        return key;
    }

    /// <summary>
    ///     What stands in the way of an export of this project before anything of it is read. When telemetry is lost with it,
    ///     the store knows since when before the sender does, so that no stop turns the gap into silence.
    /// </summary>
    public async ValueTask<Refusal?> RefuseExportAsync(HostedProject project)
    {
        if (Projects is not { } projects) return null;
        var refusal = projects.RefusesExport(project, out var isNews);
        if (isNews) await StoreNewsAsync(project).ConfigureAwait(false);
        return refusal;
    }

    /// <summary>Stores what just happened to a project, before anybody is answered.</summary>
    private async Task StoreNewsAsync(HostedProject project)
    {
        try
        {
            await ExecutePriorityWriteAsync<int>((connection, _) =>
            {
                StoreCounts(connection, [project]);
                return new ValueTask<int>(0);
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not (OperationCanceledException or ObjectDisposedException))
        {
            // Memory knows it, and the hourly round stores it. What they came for may still work, as reads do without a writer.
            DuckDbStoreLog.ProjectNewsNotStored(_logger, error);
        }
    }

    /// <summary>
    ///     Deletes a project with everything in it. Its keys open nothing from the first moment on, and a stop in between
    ///     loses nothing: the row says that the project is being deleted, and the next sweep goes on.
    /// </summary>
    public async Task DeleteProjectAsync(HostedProject project, CancellationToken ct = default)
    {
        var projects = Projects ?? throw new InvalidOperationException("This copy is not hosted.");
        project.MarkDeleting();
        await ExecutePriorityWriteAsync<int>((connection, _) =>
        {
            StoreCounts(connection, [project]);
            return new ValueTask<int>(0);
        }, ct: ct).ConfigureAwait(false);
        // One statement a job, so that exports of other projects are taken in between.
        foreach (var table in s_projectTables)
        {
            await ExecuteMaintenanceWriteAsync((connection, _) =>
            {
                var deleted = DeleteRowsOf(connection, table, project.Id);
                if (table == ResourceObservationRow.TableName)
                    InvalidateLatestResourcesForProject(project.Id);
                return new ValueTask<long>(deleted);
            }, ct).ConfigureAwait(false);
        }
        await ExecuteMaintenanceWriteAsync((connection, _) =>
        {
            var rows = DeleteRowsOf(connection, ProjectRow.TableName, project.Id);
            project.Stored = null;
            return new ValueTask<long>(rows);
        }, ct).ConfigureAwait(false);
        projects.Remove(project);
    }

    /// <summary>
    ///     The hourly round of a hosted copy: stores what was counted in memory alone, deletes the projects nobody used,
    ///     and looks at the size of the store. Returns the number of projects deleted.
    /// </summary>
    public async Task<int> SweepProjectsAsync(CancellationToken ct = default)
    {
        if (Projects is not { } projects) return 0;
        var deleted = 0;
        foreach (var project in projects.All)
        {
            // Decided when its turn comes: somebody may have come back while the round deleted another one.
            if (!projects.Ends(project)) continue;
            try
            {
                await DeleteProjectAsync(project, ct).ConfigureAwait(false);
                deleted++;
            }
            catch (Exception error) when (error is not (OperationCanceledException or ObjectDisposedException))
            {
                // Its keys open nothing any more, and the next round goes on with it. What the others wait for does not wait for it.
                DuckDbStoreLog.ProjectNotDeleted(_logger, error);
            }
        }

        if (deleted > 0) await CheckpointAsync(ct).ConfigureAwait(false);
        projects.PruneDeleted();
        await ExecuteMaintenanceWriteAsync((connection, _) =>
        {
            StoreCounts(connection, projects.All);
            StoreRunningTime(connection, null, projects.Now);
            LookAtTheStore(connection, null, projects);
            return new ValueTask<int>(0);
        }, ct).ConfigureAwait(false);
        return deleted;
    }

    /// <summary>Lightweight heartbeat persisting the current running time and UTC timestamp for crash-gap accuracy.</summary>
    public Task RecordRunningTimeAsync(CancellationToken ct = default) =>
        Projects is not { } projects
            ? Task.CompletedTask
            : ExecuteMaintenanceWriteAsync((connection, _) =>
            {
                StoreRunningTime(connection, null, projects.Now);
                return new ValueTask<int>(0);
            }, ct);

    /// <summary>
    ///     Gives DuckDB's buffers back: a lower limit makes it drop every page nobody uses, and the old limit follows at once.
    /// </summary>
    public Task ReleaseBuffersAsync(CancellationToken ct = default) =>
        ExecuteMaintenanceWriteAsync((connection, _) =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT current_setting('memory_limit')";
            var limit = command.ExecuteScalar() as string ?? throw new InvalidOperationException("DuckDB names no memory limit.");
            try
            {
                ExecutePragma(connection, "SET memory_limit = '16MB'");
            }
            finally
            {
                // CA2100: DuckDB's own rendering of its setting.
                ExecutePragma(connection, $"SET memory_limit = '{EscapeSqlLiteral(limit)}'");
            }

            return new ValueTask<int>(0);
        }, ct);

    /// <summary>
    ///     Counts a write for its project inside the write's transaction, or ends the write with the limit it would pass.
    ///     The caller calls <see cref="CommitCharge" /> once the transaction has committed.
    /// </summary>
    private ProjectCharge Charge(DuckDBConnection connection, DbTransaction transaction, in WriteWeight weight)
    {
        if (Projects is not { } projects) return default;
        if (_storeLookedAt is 0 || _timeProvider.GetElapsedTime(_storeLookedAt) > s_storeLook)
            LookAtTheStore(connection, transaction, projects);
        if (projects.Charge(weight.ProjectId, weight.Records, weight.Bytes, weight.Services) is not { } charged) return default;
        StoreProject(connection, transaction, charged.Row);
        foreach (var gap in charged.Closed) StoreGap(connection, transaction, gap);
        return new ProjectCharge(projects.Find(weight.ProjectId), charged, weight.Services);
    }

    private static void CommitCharge(in ProjectCharge charge)
    {
        if (charge.Project is not { } project || charge.Charged is not { } charged) return;
        var services = charge.Services ?? ImmutableHashSet<string>.Empty;
        project.Change(count => HostedRules.Stored(count, charged, services));
        if (project.Stored is not { } stored) return;
        project.Stored = stored with
        {
            Row = charged.Row,
            Gaps = [.. stored.Gaps.Where(gap => !charged.Closed.Any(closed => (closed.FromUnixNano, closed.Reason) == (gap.FromUnixNano, gap.Reason))), .. charged.Closed]
        };
    }

    /// <summary>What a write weighs, counted on the caller's thread and on hosted copies alone.</summary>
    private WriteWeight Weigh<T>(IReadOnlyList<T> rows, Func<T, long> bytes, Func<T, (string Project, string? Service)> of)
    {
        if (Projects is null || rows.Count is 0) return default;
        long total = 0;
        var services = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            total += bytes(row);
            services.Add(of(row).Service ?? "unknown");
        }

        return new WriteWeight(of(rows[0]).Project, rows.Count, total, services);
    }

    private void LookAtTheStore(DuckDBConnection connection, DbTransaction? transaction, HostedProjects projects)
    {
        _storeLookedAt = _timeProvider.GetTimestamp();
        var files = GetStorageFileMetrics();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Blocks in use, not the size of the file: DuckDB uses freed blocks again before the file grows.
        command.CommandText = "SELECT coalesce(max(used_blocks * block_size), 0) FROM pragma_database_size()";
        var used = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) + files.WalFileSizeBytes;
        var full = HostedRules.IsFull(projects.Options, used, files.StorageFreeBytes);
        if (full && !projects.IsFull)
        {
            DuckDbStoreLog.HostedStoreFull(_logger, used, projects.Options.StoreMegabytes * 1_000_000, files.StorageFreeBytes, string.Join(", ", projects.All
                .OrderByDescending(static project => project.Row.MonthBytes).Take(5)
                .Select(static project => project.Id)));
        }

        projects.IsFull = full;
    }

    /// <summary>
    ///     Stores what memory alone knows of these projects: right when it happened, and with every round and at a clean stop
    ///     what could not be stored then. A project whose deletion is over does not come back.
    /// </summary>
    private static void StoreCounts(DuckDBConnection connection, IEnumerable<HostedProject> projects)
    {
        List<(HostedProject Project, ProjectCount Count)> news = [];
        foreach (var project in projects)
        {
            var count = project.Count;
            if (project.Stored is { } stored && (stored.Row != count.Row || count.Gaps.Any(gap => !stored.Gaps.Contains(gap)))) news.Add((project, count));
        }

        if (news.Count is 0) return;
        using (var transaction = connection.BeginTransaction())
        using (WriterInterrupt.EndBeforeTheTransactionDoes())
        {
            foreach (var (project, count) in news)
            {
                StoreProject(connection, transaction, count.Row);
                foreach (var gap in count.Gaps)
                    if (!project.Stored!.Gaps.Contains(gap)) StoreGap(connection, transaction, gap);
            }

            transaction.Commit();
        }

        foreach (var (project, count) in news) project.Stored = count;
    }

    /// <summary>
    ///     At a clean stop: what could not be stored when it happened, and the time since the last round. In this order, because
    ///     time in which a use was lost must not count against its project. Returns what went wrong; the stop goes on.
    /// </summary>
    private static Exception? StoreLastCounts(DuckDBConnection connection, HostedProjects projects)
    {
        try
        {
            StoreCounts(connection, projects.All);
            StoreRunningTime(connection, null, projects.Now);
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }

    private static void StoreRunningTime(DuckDBConnection connection, DbTransaction? transaction, Moment now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = RunningTimeRow.InsertSql;
        RunningTimeRow.AddParameters(command, new RunningTimeRow
        {
            Id = 1,
            RunningNano = now.RunningNano,
            LastUtcUnixNano = now.UnixNano
        });
        command.ExecuteNonQuery();
    }

    private static void StoreGap(DuckDBConnection connection, DbTransaction? transaction, RefusedTimeRow gap)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = RefusedTimeRow.InsertSql;
        RefusedTimeRow.AddParameters(command, gap);
        command.ExecuteNonQuery();
    }

    private static void StoreProject(DuckDBConnection connection, DbTransaction? transaction, ProjectRow row)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ProjectRow.InsertSql;
        ProjectRow.AddParameters(command, row);
        command.ExecuteNonQuery();
    }

    private static long DeleteRowsOf(DuckDBConnection connection, string table, string projectId)
    {
        using var command = connection.CreateCommand();
        // CA2100: the table is one of the generated schema's names; the project is a parameter.
        command.CommandText = "DELETE FROM " + QuoteIdentifier(table) + " WHERE project_id = $1";
        AddParameters(command, projectId);
        return command.ExecuteNonQuery();
    }

    private readonly record struct WriteWeight(string ProjectId, long Records, long Bytes, IReadOnlySet<string> Services);

    private readonly record struct ProjectCharge(HostedProject? Project, Charged? Charged, IReadOnlySet<string>? Services);
}
