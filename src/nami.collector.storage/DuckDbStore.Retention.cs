using DuckDB.NET.Data;

namespace Nami.Collector.Storage;

internal sealed partial class DuckDbStore
{
    private const int RetentionBatchSize = 1000;
    private static readonly TimeSpan s_shutdownCheckpointTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The keys of the next batch of expired logs: <c>$1</c> is the cutoff and <c>$2</c> the batch size.</summary>
    private const string ExpiredLogsSql = """
        SELECT project_id, log_id
        FROM logs
        WHERE COALESCE(NULLIF(time_unix_nano, 0), NULLIF(observed_time_unix_nano, 0), received_time_unix_nano, 0) < $1
           OR (received_time_unix_nano > 0 AND received_time_unix_nano < $1)
        ORDER BY COALESCE(NULLIF(time_unix_nano, 0), NULLIF(observed_time_unix_nano, 0), received_time_unix_nano, 0), project_id, log_id
        LIMIT $2
        """;

    /// <summary>
    ///     The keys of the next batch of expired spans that nothing holds (see
    ///     <see cref="DeleteExpiredSpansBatchInternalAsync" />): <c>$1</c> is the cutoff, <c>$2</c> is the batch size,
    ///     and <c>$3</c> is the upper bound above which future-dated spans are swept and cannot hold ancestors.
    /// </summary>
    private const string ExpiredSpansSql = """
        WITH RECURSIVE held(project_id, trace_id, span_id) AS (
            SELECT parent.project_id, parent.trace_id, parent.span_id
            FROM spans AS parent
            JOIN spans AS child
              ON child.project_id = parent.project_id
             AND child.trace_id = parent.trace_id
             AND child.parent_span_id = parent.span_id
            WHERE (parent.end_time_unix_nano < $1 OR parent.end_time_unix_nano > $3)
              AND (
                  (child.end_time_unix_nano >= $1 AND child.end_time_unix_nano <= $3)
                  OR EXISTS (
                      SELECT 1
                      FROM logs AS child_log
                      WHERE child_log.project_id = child.project_id
                        AND child_log.trace_id IS NULL
                        AND child_log.span_id = child.span_id
                  )
              )
            UNION
            SELECT parent.project_id, parent.trace_id, parent.span_id
            FROM held
            JOIN spans AS child
              ON child.project_id = held.project_id
             AND child.trace_id = held.trace_id
             AND child.span_id = held.span_id
            JOIN spans AS parent
              ON parent.project_id = child.project_id
             AND parent.trace_id = child.trace_id
             AND parent.span_id = child.parent_span_id
            WHERE (parent.end_time_unix_nano < $1 OR parent.end_time_unix_nano > $3)
        )
        SELECT candidate.project_id, candidate.trace_id, candidate.span_id
        FROM spans AS candidate
        WHERE (candidate.end_time_unix_nano < $1 OR candidate.end_time_unix_nano > $3)
          AND NOT EXISTS (
              SELECT 1
              FROM held
              WHERE held.project_id = candidate.project_id
                AND held.trace_id = candidate.trace_id
                AND held.span_id = candidate.span_id
          )
          AND NOT EXISTS (
              SELECT 1
              FROM logs AS child_log
              WHERE child_log.project_id = candidate.project_id
                AND (
                    child_log.trace_id = candidate.trace_id
                    OR (child_log.trace_id IS NULL AND child_log.span_id = candidate.span_id)
                )
          )
        ORDER BY candidate.end_time_unix_nano, candidate.project_id,
                 candidate.trace_id, candidate.span_id
        LIMIT $2
        """;

    /// <summary>
    ///     The same on a hosted copy, where every expired span goes, whatever refers to it. What nami promises there is
    ///     that nothing is kept past its time, and the walk above takes one step for each generation of a trace, which a
    ///     stranger could make tens of thousands deep.
    /// </summary>
    private const string ExpiredHostedSpansSql = """
        SELECT project_id, trace_id, span_id FROM spans
        WHERE end_time_unix_nano < $1 OR end_time_unix_nano > $3
        ORDER BY end_time_unix_nano, project_id, trace_id, span_id
        LIMIT $2
        """;

    /// <summary>
    ///     The resource observations retention removes: all before the cutoff (<c>$1</c>) but the last of each
    ///     service, because a change inside the retained window needs its predecessor.
    /// </summary>
    private const string ExpiredResourcesSql = """
        observed_unix_nano < $1 AND sequence_number < (
            SELECT max(previous.sequence_number) FROM resource_observations AS previous
            WHERE previous.project_id = resource_observations.project_id
              AND previous.service_name = resource_observations.service_name
              AND previous.observed_unix_nano < $1)
        """;

    // What a live snapshot can still read is kept before retention removes it. The statements name the same rows
    // as the DELETE that follows them in the same transaction, and take the write's number and the newest live
    // snapshot's after the DELETE's own parameters.
    private static readonly string s_keepExpiredLogsSql =
        VersionedTable.Logs.KeepWhereSql("(project_id, log_id) IN (" + ExpiredLogsSql + ")", 3, 4);

    private static readonly string s_keepExpiredSpansSql =
        VersionedTable.Spans.KeepWhereSql("(project_id, trace_id, span_id) IN (" + ExpiredSpansSql + ")", 4, 5);

    private static readonly string s_keepExpiredHostedSpansSql =
        VersionedTable.Spans.KeepWhereSql("(project_id, trace_id, span_id) IN (" + ExpiredHostedSpansSql + ")", 4, 5);

    private static readonly string s_keepExpiredResourcesSql =
        VersionedTable.ResourceObservations.KeepWhereSql(ExpiredResourcesSql, 2, 3);

    public async Task<(long Logs, long Spans, long MetricPoints, long MetricSeries)> DeleteExpiredAsync(
        ulong cutoffUnixNano, CancellationToken ct = default)
    {
        long logs = 0, spans = 0, metricPoints = 0, metricSeries = 0, metadata = 0;
        try
        {
            // Logs first: a span stays while a log of its trace remains.
            while (true)
            {
                var deleted = await DeleteExpiredLogsBatchAsync(cutoffUnixNano, RetentionBatchSize, ct)
                    .ConfigureAwait(false);
                logs += deleted;
                if (deleted < RetentionBatchSize)
                    break;
            }

            // Which expired spans go does not depend on the ones already gone, so a short pass is the last one.
            while (true)
            {
                var deleted = await DeleteExpiredSpansBatchAsync(cutoffUnixNano, RetentionBatchSize, ct)
                    .ConfigureAwait(false);
                spans += deleted;
                if (deleted < RetentionBatchSize)
                    break;
            }

            while (true)
            {
                var deleted = await DeleteExpiredMetricsBatchAsync(cutoffUnixNano, RetentionBatchSize, ct)
                    .ConfigureAwait(false);
                metricPoints += deleted.Points;
                metricSeries += deleted.Series;
                if (deleted.Points < RetentionBatchSize)
                    break;
            }

            metadata = await DeleteExpiredMetadataAsync(cutoffUnixNano, ct).ConfigureAwait(false);
        }
        finally
        {
            if (logs + spans + metricPoints + metricSeries + metadata > 0)
                await CheckpointAfterDeletionAsync(ct).ConfigureAwait(false);
        }

        return (logs, spans, metricPoints, metricSeries);
    }

    private async Task CheckpointAfterDeletionAsync(CancellationToken ct)
    {
        if (!ct.IsCancellationRequested)
        {
            await CheckpointAsync(ct).ConfigureAwait(false);
            return;
        }

        // Shutdown cancelled the sweep after it removed rows; reclaim their space within a bounded time.
        using var timeout = new CancellationTokenSource(s_shutdownCheckpointTimeout, _timeProvider);
        await CheckpointAsync(timeout.Token).ConfigureAwait(false);
    }

    public Task<int> DeleteExpiredLogsBatchAsync(
        ulong cutoffUnixNano,
        int batchSize,
        CancellationToken ct = default)
    {
        if (batchSize < 1)
            throw new ArgumentOutOfRangeException(nameof(batchSize), batchSize, "Batch size must be positive.");
        return ExecuteMaintenanceWriteAsync(
            (con, token) => DeleteExpiredLogsBatchInternalAsync(con, cutoffUnixNano, batchSize, token),
            ct);
    }

    public Task<int> DeleteExpiredSpansBatchAsync(
        ulong cutoffUnixNano,
        int batchSize,
        CancellationToken ct = default)
    {
        if (batchSize < 1)
            throw new ArgumentOutOfRangeException(nameof(batchSize), batchSize, "Batch size must be positive.");
        return ExecuteMaintenanceWriteAsync(
            (con, token) => DeleteExpiredSpansBatchInternalAsync(con, cutoffUnixNano, batchSize, token),
            ct);
    }

    public Task<long> DeleteExpiredMetadataAsync(ulong cutoffUnixNano, CancellationToken ct = default) =>
        ExecuteMaintenanceWriteAsync(async (con, token) =>
        {
            await using var transaction = await con.BeginTransactionAsync(token).ConfigureAwait(false);
            using var rollbackUninterrupted = WriterInterrupt.EndBeforeTheTransactionDoes();
            var version = BeginWrite();
            var kept = version.KeepsHistory
                ? Execute(con, transaction, s_keepExpiredResourcesSql, cutoffUnixNano, version.Sequence,
                    version.NewestLiveSnapshot)
                : 0;
            await using var command = con.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM resource_observations WHERE " + ExpiredResourcesSql;
            AddParameters(command, cutoffUnixNano);
            long deleted = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            command.Parameters.Clear();
            var now = NamiTimeConversions.ToUnixNanoUnsigned(_timeProvider.GetUtcNow());
            command.CommandText = "DELETE FROM read_snapshots WHERE expires_unix_nano <= $1";
            AddParameters(command, now);
            deleted += await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            if (Projects is not null)
            {
                // A gap goes with the telemetry of its time: no answer reaches back to it any more.
                command.Parameters.Clear();
                command.CommandText = "DELETE FROM refused_times WHERE until_unix_nano <> 0 AND until_unix_nano < $1";
                AddParameters(command, cutoffUnixNano);
                deleted += await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            // The history this sweep wrote stays: the snapshots it was kept for are live.
            var oldestHistory = PurgeUnreadableHistory(con, transaction, now);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            InvalidateLatestResources();
            _oldestHistorySequence = oldestHistory is 0 && kept > 0 ? version.Sequence : oldestHistory;
            Projects?.ForgetDowntime(cutoffUnixNano);
            foreach (var project in Projects?.All ?? [])
            {
                project.Change(count => HostedRules.Forgotten(count, cutoffUnixNano));
                if (project.Stored is { } stored) project.Stored = HostedRules.Forgotten(stored, cutoffUnixNano);
            }

            return deleted;
        }, ct);

    public Task CheckpointAsync(CancellationToken ct = default) =>
        ExecuteMaintenanceWriteAsync(async (con, token) =>
        {
            if (_reads is null)
            {
                await using var memCmd = con.CreateCommand();
                memCmd.CommandText = "CHECKPOINT";
                await memCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return 0;
            }

            // Quiesce active MVCC reader transactions without aborting them so plain CHECKPOINT never collides
            // with an in-flight read and fails the retention cycle.
            Task? waitReaders = null;
            lock (_readerStateLock)
            {
                _checkpointWaiting++;
                _checkpointClear.Reset();
                if (_activeReaders > 0)
                {
                    _readersDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    waitReaders = _readersDrained.Task;
                }
            }

            try
            {
                if (waitReaders is not null)
                    await waitReaders.WaitAsync(token).ConfigureAwait(false);

                await using var command = con.CreateCommand();
                command.CommandText = "CHECKPOINT";
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return 0;
            }
            finally
            {
                lock (_readerStateLock)
                {
                    if (--_checkpointWaiting == 0)
                    {
                        _readersDrained = null;
                        _checkpointClear.Set();
                    }
                }
            }
        }, ct);

    public StorageFileMetrics GetStorageFileMetrics()
    {
        ThrowIfDisposed();
        if (_isInMemory)
            return new StorageFileMetrics(0, 0, 0, long.MaxValue);

        var databaseBytes = File.Exists(_databasePath) ? new FileInfo(_databasePath).Length : 0;
        var walPath = $"{_databasePath}.wal";
        var walBytes = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
        var managedBytes = checked(databaseBytes + walBytes);
        // The file system asked is the one the directory is on, links followed: the operating system resolves the
        // path. Matching its spelling against the mount points picked "/" for a link into another volume.
        var databaseDirectory = Path.GetDirectoryName(_databasePath)!;

        return new StorageFileMetrics(
            databaseBytes,
            walBytes,
            managedBytes,
            new DriveInfo(databaseDirectory).AvailableFreeSpace);
    }

    private async ValueTask<int> DeleteExpiredLogsBatchInternalAsync(
        DuckDBConnection con,
        ulong cutoffUnixNano,
        int batchSize,
        CancellationToken ct)
    {
        await using var transaction = await con.BeginTransactionAsync(ct).ConfigureAwait(false);
        using var rollbackUninterrupted = WriterInterrupt.EndBeforeTheTransactionDoes();
        var version = BeginWrite();
        var kept = version.KeepsHistory
            ? Execute(con, transaction, s_keepExpiredLogsSql, cutoffUnixNano, batchSize, version.Sequence,
                version.NewestLiveSnapshot)
            : 0;
        await using var command = con.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM logs WHERE (project_id, log_id) IN (" + ExpiredLogsSql +
                              ") RETURNING log_id";
        command.Parameters.Add(new DuckDBParameter { Value = cutoffUnixNano });
        command.Parameters.Add(new DuckDBParameter { Value = batchSize });

        var deleted = 0;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                deleted++;
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        CommitWrite(version, kept);
        return deleted;
    }

    /// <summary>
    ///     An expired span stays only while something holds it: a log of its trace, a log without a trace id that
    ///     names it, or a span below it that stays, because it has not expired or a log names it. The spans held
    ///     from below are collected by walking up from those spans, parent by parent; UNION ends the walk at a
    ///     span it has already seen. A span that names itself as its parent, and spans that name each other in a
    ///     circle, hold nothing by that alone and go with the rest of their expired trace.
    /// </summary>
    private async ValueTask<int> DeleteExpiredSpansBatchInternalAsync(
        DuckDBConnection con,
        ulong cutoffUnixNano,
        int batchSize,
        CancellationToken ct)
    {
        var maxFutureUnixNano = MaxFutureUnixNano();
        await using var transaction = await con.BeginTransactionAsync(ct).ConfigureAwait(false);
        using var rollbackUninterrupted = WriterInterrupt.EndBeforeTheTransactionDoes();
        var version = BeginWrite();
        var kept = version.KeepsHistory
            ? Execute(con, transaction, Projects is null ? s_keepExpiredSpansSql : s_keepExpiredHostedSpansSql, cutoffUnixNano, batchSize, maxFutureUnixNano,
                version.Sequence, version.NewestLiveSnapshot)
            : 0;
        await using var command = con.CreateCommand();
        command.Transaction = transaction;
        // CA2100: both statements are constants of this file; the values are parameters.
        command.CommandText = "DELETE FROM spans WHERE (project_id, trace_id, span_id) IN (" +
                              (Projects is null ? ExpiredSpansSql : ExpiredHostedSpansSql) + ") RETURNING span_id";
        command.Parameters.Add(new DuckDBParameter { Value = cutoffUnixNano });
        command.Parameters.Add(new DuckDBParameter { Value = batchSize });
        command.Parameters.Add(new DuckDBParameter { Value = maxFutureUnixNano });

        var deleted = 0;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                deleted++;
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        CommitWrite(version, kept);
        return deleted;
    }
}
