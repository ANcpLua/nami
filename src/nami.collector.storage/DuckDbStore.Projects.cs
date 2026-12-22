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

    /// <summary>Every table that holds rows of a project, from the generated schema; the snapshots go last.</summary>
    private static readonly string[] s_projectTables =
    [
        .. DuckDbGeneratedSchema.AuthoritativeTables.Concat(DuckDbGeneratedSchema.DerivedTables)
            .Where(static table => table.Columns.Any(static column => column.Name == "project_id"))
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

        var now = Moment.Of(_timeProvider);
        var stored = new List<HostedProject>();
        command.CommandText = "SELECT " + ProjectRow.SelectColumnList + " FROM " + ProjectRow.TableName;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var row = ProjectRow.MapFromReader(reader);
                stored.Add(new HostedProject(ProjectCount.Of(row, services.GetValueOrDefault(row.ProjectId) ?? [], now)));
            }
        }

        // The operator's way to end a project whose keys they do not have; the first sweep deletes what is in it.
        var removed = (options.Remove ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var project in stored)
            if (removed.Contains(project.Id, StringComparer.Ordinal)) project.MarkDeleting();
        return new HostedProjects(options, stored, _timeProvider);
    }

    /// <summary>Creates a project whose keys have these hashes, or says why nami takes no more.</summary>
    public async Task<(HostedProject? Project, Refusal? Refusal)> CreateProjectAsync(string readKeyHash,
        string ingestKeyHash, CancellationToken ct = default)
    {
        var projects = Projects ?? throw new InvalidOperationException("This copy is not hosted.");
        if (projects.RefusesCreation() is { } refusal) return (null, refusal);
        var now = projects.Now;
        var project = new HostedProject(ProjectCount.Of(new ProjectRow
        {
            ProjectId = "p_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)),
            ReadKeyHash = readKeyHash,
            IngestKeyHash = ingestKeyHash,
            CreatedUnixNano = now.UnixNano,
            LastAskedDay = 0,
            LastSentDay = 0,
            UsageMonth = 0,
            MonthRecords = 0,
            MonthBytes = 0,
            RefusedFromUnixNano = 0,
            RefusedUntilUnixNano = 0,
            RefusedReason = "",
            Deleting = 0
        }, [], now));
        await ExecutePriorityWriteAsync<int>((connection, _) =>
        {
            StoreProject(connection, null, project.Row);
            return new ValueTask<int>(0);
        }, ct: ct).ConfigureAwait(false);
        projects.Add(project);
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
        if (!isNews) return key;
        try
        {
            await ExecutePriorityWriteAsync<int>((connection, _) =>
            {
                // A deletion that began meanwhile stores the row itself, and one that is over must not get it back.
                if (key.Project.Row is { Deleting: 0 } row) StoreProject(connection, null, row);
                return new ValueTask<int>(0);
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not (OperationCanceledException or ObjectDisposedException))
        {
            // Memory knows of the use, and the hourly round stores it. What they came for may still work, as reads do without a writer.
            DuckDbStoreLog.ProjectUseNotStored(_logger, error);
        }

        return key;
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
            StoreProject(connection, null, project.Row);
            return new ValueTask<int>(0);
        }, ct: ct).ConfigureAwait(false);
        // One statement a job, so that exports of other projects are taken in between.
        foreach (var table in s_projectTables)
            await ExecuteMaintenanceWriteAsync((connection, _) => new ValueTask<long>(DeleteRowsOf(connection, table, project.Id)), ct)
                .ConfigureAwait(false);
        await ExecuteMaintenanceWriteAsync(
            (connection, _) => new ValueTask<long>(DeleteRowsOf(connection, ProjectRow.TableName, project.Id)), ct).ConfigureAwait(false);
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
            await DeleteProjectAsync(project, ct).ConfigureAwait(false);
            deleted++;
        }

        if (deleted > 0) await CheckpointAsync(ct).ConfigureAwait(false);
        await ExecuteMaintenanceWriteAsync((connection, _) =>
        {
            foreach (var project in projects.All)
                if (!project.IsDeleting) StoreProject(connection, null, project.Row);
            LookAtTheStore(connection, null, projects);
            return new ValueTask<int>(0);
        }, ct).ConfigureAwait(false);
        return deleted;
    }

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
        if (projects.Charge(weight.ProjectId, weight.Records, weight.Bytes, weight.Services) is not { } row) return default;
        StoreProject(connection, transaction, row);
        return new ProjectCharge(projects.Find(weight.ProjectId), row, weight.Services);
    }

    private static void CommitCharge(in ProjectCharge charge)
    {
        if (charge.Project is not { } project || charge.Row is not { } row) return;
        var services = charge.Services ?? ImmutableHashSet<string>.Empty;
        project.Change(count => HostedRules.Stored(count, row, services));
    }

    /// <summary>What a write weighs, counted on the caller's thread and on hosted copies alone.</summary>
    private WriteWeight Weigh<T>(IReadOnlyList<T> rows, Func<T, long> bytes, Func<T, (string Project, string? Service)> of,
        long moreBytes = 0)
    {
        if (Projects is null || rows.Count is 0) return default;
        var total = moreBytes;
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

    private readonly record struct ProjectCharge(HostedProject? Project, ProjectRow? Row, IReadOnlySet<string>? Services);
}
