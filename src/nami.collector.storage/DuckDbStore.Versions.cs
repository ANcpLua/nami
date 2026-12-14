using DuckDB.NET.Data;

namespace Nami.Collector.Storage;

/// <summary>
///     The writer's side of row versions (<see cref="VersionedTable" />): the counter every write takes its number
///     from, and what the writer remembers of the snapshots and of the history between its jobs.
/// </summary>
internal sealed partial class DuckDbStore
{
    // The writer alone reads and writes the four fields below: its jobs run one after the other.

    /// <summary>The number the last write took.</summary>
    private ulong _writeSequence;

    /// <summary>The number the newest snapshot reads up to.</summary>
    private ulong _newestSnapshotSequence;

    /// <summary>When the snapshot that lives longest expires; none is live from then on.</summary>
    private ulong _latestSnapshotExpiryUnixNano;

    /// <summary>The smallest <c>ended_seq</c> in the history tables, and 0 while they are empty.</summary>
    private ulong _oldestHistorySequence;

    /// <summary>
    ///     A write's number, and the number of the newest snapshot that is live when the write begins: a stored row
    ///     written up to that number is one a live snapshot may read. 0 when no snapshot is live or none has rows
    ///     to read.
    /// </summary>
    private readonly record struct WriteVersion(ulong Sequence, ulong NewestLiveSnapshot)
    {
        /// <summary>A live snapshot may read what this write replaces or removes.</summary>
        internal bool KeepsHistory => NewestLiveSnapshot is not 0;
    }

    /// <summary>What a sweep of expired snapshots left: when the next one expires and the oldest history row.</summary>
    private readonly record struct SnapshotSweep(ulong NextExpiryUnixNano, ulong OldestHistorySequence);

    /// <summary>
    ///     The next write's number. Taken inside the write's transaction, on the writer; a write that is rolled back
    ///     leaves its number unused.
    /// </summary>
    private WriteVersion BeginWrite()
    {
        var now = NamiTimeConversions.ToUnixNanoUnsigned(_timeProvider.GetUtcNow());
        return new WriteVersion(++_writeSequence,
            now < _latestSnapshotExpiryUnixNano ? _newestSnapshotSequence : 0);
    }

    /// <summary>After the write's transaction committed: remembers that the history holds rows from it.</summary>
    private void CommitWrite(WriteVersion version, long keptVersions)
    {
        if (keptVersions > 0 && _oldestHistorySequence is 0) _oldestHistorySequence = version.Sequence;
    }

    /// <summary>After a snapshot's transaction committed: later writes keep what it can read.</summary>
    private void CommitSnapshot(ulong sequence, ulong expiresUnixNano, SnapshotSweep sweep)
    {
        _newestSnapshotSequence = sequence;
        if (expiresUnixNano > _latestSnapshotExpiryUnixNano) _latestSnapshotExpiryUnixNano = expiresUnixNano;
        _earliestSnapshotExpiryUnixNano = sweep.NextExpiryUnixNano;
        _oldestHistorySequence = sweep.OldestHistorySequence;
    }

    /// <summary>At start: writes the read macros and reads the counter and the snapshot bounds back from the file.</summary>
    private void ReadVersionState(DuckDBConnection connection)
    {
        foreach (var table in VersionedTable.All) Execute(connection, null, table.ReadMacroDdl);
        using var command = connection.CreateCommand();
        command.CommandText = VersionedTable.NewestNumberSql;
        _writeSequence = Convert.ToUInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        command.CommandText =
            "SELECT coalesce(max(visible_seq), 0), coalesce(max(expires_unix_nano), 0) FROM read_snapshots";
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            _newestSnapshotSequence = DuckDbValueReader.Read<ulong>(reader, 0, 0);
            _latestSnapshotExpiryUnixNano = DuckDbValueReader.Read<ulong>(reader, 1, 0);
        }

        _oldestHistorySequence = ReadOldestHistorySequence(connection, null);
    }

    private static ulong ReadOldestHistorySequence(DuckDBConnection connection, DbTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = VersionedTable.OldestHistorySql;
        return Convert.ToUInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     Removes the history no live snapshot can read, all of it when none is live. Returns the smallest number
    ///     left, 0 for none, which the caller keeps once its transaction has committed.
    /// </summary>
    private ulong PurgeUnreadableHistory(DuckDBConnection connection, DbTransaction transaction, ulong now)
    {
        if (_oldestHistorySequence is 0) return 0;
        ulong oldestLive;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT min(visible_seq) FROM read_snapshots WHERE expires_unix_nano > $1";
            AddParameters(command, now);
            oldestLive = command.ExecuteScalar() is { } value and not DBNull
                ? Convert.ToUInt64(value, CultureInfo.InvariantCulture)
                : ulong.MaxValue;
        }

        // A snapshot reads a history row that ended after its own number, so nothing goes while the oldest live
        // snapshot is older than every row.
        if (oldestLive < _oldestHistorySequence) return _oldestHistorySequence;
        foreach (var table in VersionedTable.All) Execute(connection, transaction, table.PurgeSql, oldestLive);
        return ReadOldestHistorySequence(connection, transaction);
    }

    /// <summary>Runs one of <see cref="VersionedTable" />'s statements with its parameters; returns the rows it changed.</summary>
    private static long Execute(DuckDBConnection connection, DbTransaction? transaction, string versionedTableSql,
        params object[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // CA2100: the statements VersionedTable builds from the generated row types' constants; values are parameters.
        command.CommandText = versionedTableSql;
        AddParameters(command, parameters);
        return command.ExecuteNonQuery();
    }
}
