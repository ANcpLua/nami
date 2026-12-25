using DuckDB.NET.Data;

namespace Nami.Collector.Storage;

internal sealed partial class DuckDbStore
{
    /// <summary>
    ///     The rows of a project as a snapshot reads them: as the named snapshot does, or, without an id, as a new
    ///     snapshot taken now does. Nothing is copied into the snapshot; what keeps its answer the same is
    ///     <see cref="VersionedTable" />. The two attribute tables are the stored ones at the time of the call: no tool
    ///     reads them through a snapshot.
    ///     <para>
    ///         No product code calls this since 4a2d4b0, so it is no part of <see cref="INamiStore" />: a tool reads
    ///         through <see cref="QueryAnalyticsAsync" />. The tests read the rows a store holds through it and hand
    ///         them to their oracle (tests/Nami.IntegrationTests/ToolOracle.cs).
    ///     </para>
    /// </summary>
    public Task<TelemetrySnapshot> ReadSnapshotAsync(string projectId, string? snapshotId = null,
        CancellationToken ct = default) =>
        ExecuteWriteAsync<TelemetrySnapshot>(async (connection, token) =>
        {
            var capturedAt = _timeProvider.GetUtcNow();
            var now = NamiTimeConversions.ToUnixNanoUnsigned(capturedAt);
            await using var transaction = connection.BeginTransaction();
            using var rollbackUninterrupted = WriterInterrupt.EndBeforeTheTransactionDoes();
            if (snapshotId is not null)
            {
                await using var read = connection.CreateCommand();
                read.Transaction = transaction;
                read.CommandText =
                    "SELECT captured_at_unix_nano, watermarks_json, visible_seq FROM read_snapshots WHERE project_id = $1 AND snapshot_id = $2 AND expires_unix_nano > $3";
                AddParameters(read, projectId, snapshotId, now);
                ulong storedCapturedAt;
                string watermarksJson;
                ulong visibleSequence;
                await using (var rows = read.ExecuteReader())
                {
                    if (!rows.Read()) throw new SnapshotUnavailableException();
                    storedCapturedAt = DuckDbValueReader.Read<ulong>(rows, 0, 0);
                    watermarksJson = DuckDbValueReader.ReadString(rows, 1) ?? "[]";
                    visibleSequence = DuckDbValueReader.Read<ulong>(rows, 2, 0);
                }

                var tables = ReadProjectTables(connection, transaction, projectId, visibleSequence, token);
                var restored = new TelemetrySnapshot(snapshotId, projectId,
                    NamiTimeConversions.NanosToDateTimeOffset(storedCapturedAt),
                    tables.Spans, tables.Logs, tables.Metrics, DeserializeSignals(watermarksJson),
                    tables.Resources, tables.Stabilities, tables.Discoveries);
                token.ThrowIfCancellationRequested();
                transaction.Commit();
                return restored;
            }

            var currentSignals = AdvanceAndReadSignalWatermarks(connection, transaction, projectId, now, token);
            var sequence = _writeSequence;
            var currentTables = ReadProjectTables(connection, transaction, projectId, sequence, token);
            var snapshot = new TelemetrySnapshot(Guid.NewGuid().ToString("N"), projectId, capturedAt,
                currentTables.Spans, currentTables.Logs, currentTables.Metrics, currentSignals,
                currentTables.Resources, currentTables.Stabilities, currentTables.Discoveries);
            token.ThrowIfCancellationRequested();
            var expires = NamiTimeConversions.ToUnixNanoUnsigned(capturedAt + _snapshotLifetime);
            InsertSnapshotRow(connection, transaction, new ReadSnapshotRow
            {
                ProjectId = projectId,
                SnapshotId = snapshot.Id,
                CapturedAtUnixNano = now,
                ExpiresUnixNano = expires,
                WatermarksJson = SerializeSignals(currentSignals),
                VisibleSeq = sequence
            });
            var sweep = MaybePurgeExpiredSnapshots(connection, transaction, now, expires);

            token.ThrowIfCancellationRequested();
            transaction.Commit();
            CommitSnapshot(sequence, expires, sweep);
            return snapshot;
        }, cancelAfterClaim: true, ct);

    /// <summary>
    ///     Takes a snapshot on the writer queue: one row that holds the receipt frontier of each signal and the
    ///     number of the last write. The read then runs on the reader pool against the rows as that number reads
    ///     them (<see cref="VersionedTable" />).
    /// </summary>
    private Task<SnapshotHandle> CreateLiveSnapshotAsync(string projectId, CancellationToken ct) =>
        ExecutePriorityWriteAsync<SnapshotHandle>(async (connection, token) =>
        {
            var capturedAt = _timeProvider.GetUtcNow();
            var now = NamiTimeConversions.ToUnixNanoUnsigned(capturedAt);
            await using var transaction = connection.BeginTransaction();
            using var rollbackUninterrupted = WriterInterrupt.EndBeforeTheTransactionDoes();

            var signals = AdvanceAndReadSignalWatermarks(connection, transaction, projectId, now, token);
            var snapshotId = Guid.NewGuid().ToString("N");
            var sequence = _writeSequence;
            var expires = NamiTimeConversions.ToUnixNanoUnsigned(capturedAt + _snapshotLifetime);
            InsertSnapshotRow(connection, transaction, new ReadSnapshotRow
            {
                ProjectId = projectId,
                SnapshotId = snapshotId,
                CapturedAtUnixNano = now,
                ExpiresUnixNano = expires,
                WatermarksJson = SerializeSignals(signals),
                VisibleSeq = sequence
            });
            var sweep = MaybePurgeExpiredSnapshots(connection, transaction, now, expires);

            token.ThrowIfCancellationRequested();
            transaction.Commit();
            CommitSnapshot(sequence, expires, sweep);
            return new SnapshotHandle(snapshotId, projectId, capturedAt, signals, sequence);
        }, cancelAfterClaim: true, ct);

    private static List<SignalWatermarkRow> AdvanceAndReadSignalWatermarks(DuckDBConnection connection,
        DbTransaction transaction, string projectId, ulong now, CancellationToken ct)
    {
        using var frontier = connection.CreateCommand();
        frontier.Transaction = transaction;
        frontier.CommandText =
            "UPDATE signal_watermarks SET watermark_unix_nano = greatest(watermark_unix_nano, $2) WHERE project_id = $1 RETURNING " +
            SignalWatermarkRow.SelectColumnList;
        AddParameters(frontier, projectId, now);
        var signals = new List<SignalWatermarkRow>();
        using var reader = frontier.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            signals.Add(SignalWatermarkRow.MapFromReader(reader));
        }

        signals.Sort(static (left, right) =>
        {
            var cmp = string.CompareOrdinal(left.Signal, right.Signal);
            return cmp != 0 ? cmp : string.CompareOrdinal(left.ServiceName, right.ServiceName);
        });
        return signals;
    }

    private static void InsertSnapshotRow(DuckDBConnection connection, DbTransaction transaction,
        ReadSnapshotRow stored)
    {
        using var write = connection.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = ReadSnapshotRow.InsertSql;
        ReadSnapshotRow.AddParameters(write, stored);
        write.ExecuteNonQuery();
    }

    /// <summary>
    ///     Once the earliest snapshot has expired: removes the expired ones and, with them, the history no live
    ///     snapshot can read any more. The caller keeps the result after its transaction committed.
    /// </summary>
    private SnapshotSweep MaybePurgeExpiredSnapshots(DuckDBConnection connection, DbTransaction transaction,
        ulong now, ulong insertedExpiry)
    {
        var tracked = _earliestSnapshotExpiryUnixNano;
        if (tracked is not 0 && now < tracked)
            return new SnapshotSweep(insertedExpiry < tracked ? insertedExpiry : tracked, _oldestHistorySequence);

        PurgeExpiredSnapshots(connection, transaction, now);
        var oldestHistory = PurgeUnreadableHistory(connection, transaction, now);
        using var minCmd = connection.CreateCommand();
        minCmd.Transaction = transaction;
        minCmd.CommandText = "SELECT min(expires_unix_nano) FROM read_snapshots";
        var scalar = minCmd.ExecuteScalar();
        return new SnapshotSweep(scalar is null or DBNull
            ? insertedExpiry
            : Convert.ToUInt64(scalar, CultureInfo.InvariantCulture), oldestHistory);
    }

    private static void PurgeExpiredSnapshots(DuckDBConnection connection, DbTransaction transaction, ulong now)
    {
        using var sweep = connection.CreateCommand();
        sweep.Transaction = transaction;
        sweep.CommandText = "DELETE FROM read_snapshots WHERE expires_unix_nano <= $1";
        AddParameters(sweep, now);
        sweep.ExecuteNonQuery();
    }

    private static ProjectTables ReadProjectTables(DuckDBConnection connection, DbTransaction transaction,
        string projectId, ulong sequence, CancellationToken ct) =>
        new(
            ReadTable(connection, transaction, projectId, VersionedTable.Spans, SpanStorageRow.SelectColumnList,
                "start_time_unix_nano, trace_id, span_id", SpanStorageRow.MapFromReader, ct, sequence),
            ReadTable(connection, transaction, projectId, VersionedTable.Logs, LogStorageRow.SelectColumnList,
                "time_unix_nano, log_id", LogStorageRow.MapFromReader, ct, sequence),
            ReadTable(connection, transaction, projectId, VersionedTable.MetricSeries,
                MetricSeriesRow.SelectColumnList, "series_id", MetricSeriesRow.MapFromReader, ct, sequence),
            ReadTable(connection, transaction, projectId, VersionedTable.ResourceObservations,
                ResourceObservationRow.SelectColumnList, "observed_unix_nano, sequence_number",
                ResourceObservationRow.MapFromReader, ct, sequence),
            ReadTable(connection, transaction, projectId, "attribute_stability",
                AttributeStabilityRow.SelectColumnList, "attribute_key", AttributeStabilityRow.MapFromReader, ct),
            ReadTable(connection, transaction, projectId, "attribute_discovery",
                AttributeDiscoveryRow.SelectColumnList, "original_key", AttributeDiscoveryRow.MapFromReader, ct));

    /// <summary>The rows of a versioned table as the snapshot with this number reads them.</summary>
    private static List<T> ReadTable<T>(DuckDBConnection connection, DbTransaction transaction,
        string projectId, VersionedTable table, string columns, string order, Func<DbDataReader, T> mapper,
        CancellationToken ct, ulong sequence) =>
        ReadTable(connection, transaction, table.ReadMacro + "($1, $2)", columns, order, mapper, ct, projectId,
            sequence);

    /// <summary>The stored rows of a table no tool reads through a snapshot.</summary>
    private static List<T> ReadTable<T>(DuckDBConnection connection, DbTransaction transaction,
        string projectId, string table, string columns, string order, Func<DbDataReader, T> mapper,
        CancellationToken ct) =>
        ReadTable(connection, transaction, table + " WHERE project_id = $1", columns, order, mapper, ct, projectId);

    private static List<T> ReadTable<T>(DuckDBConnection connection, DbTransaction transaction, string source,
        string columns, string order, Func<DbDataReader, T> mapper, CancellationToken ct,
        params object[] parameters)
    {
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        // CA2100: source is a table or macro named by the two overloads above; the values are parameters.
        read.CommandText = "SELECT " + columns + " FROM " + source + " ORDER BY " + order;
        AddParameters(read, parameters);
        using var rows = read.ExecuteReader();
        var result = new List<T>();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            result.Add(mapper(rows));
        }

        return result;
    }

    private static string SerializeSignals(List<SignalWatermarkRow> signals) =>
        JsonSerializer.Serialize(signals, StorageJsonSerializerContext.Default.SignalWatermarkRowList);

    private static List<SignalWatermarkRow> DeserializeSignals(string json) =>
        JsonSerializer.Deserialize(json, StorageJsonSerializerContext.Default.SignalWatermarkRowList) ?? [];

    private readonly record struct ProjectTables(
        List<SpanStorageRow> Spans,
        List<LogStorageRow> Logs,
        List<MetricSeriesRow> Metrics,
        List<ResourceObservationRow> Resources,
        List<AttributeStabilityRow> Stabilities,
        List<AttributeDiscoveryRow> Discoveries);

    private const int MaxResourceRowsPerStatement = 100;
    private const int MaxLatestResourceCacheEntries = 4096;

    // Writer-only cache of the latest resource observation per (project_id, service_name). Eliminates the per-batch
    // unindexed ORDER BY sequence_number DESC LIMIT 1 scan on resource_observations. Mutated only after commit and
    // invalidated on metadata retention or project deletion.
    private readonly Dictionary<(string Project, string Service), (long Number, string? Json)> _latestResources = new();

    internal int LatestResourceCacheCount => _latestResources.Count;

    /// <summary>
    ///     What an export says about its services: that each was seen now, and each change of its resource. The last
    ///     observation of each service comes from the writer's cache on a hit and from the store on a miss; the caller
    ///     commits the returned updates into the cache once its transaction commits.
    /// </summary>
    private Dictionary<(string Project, string Service), (long Number, string? Json)> RecordIngestion(
        DuckDBConnection connection, DbTransaction transaction, string signal, ulong sequence,
        IEnumerable<ArrivingResource> arriving, CancellationToken cancellationToken)
    {
        var received = NamiTimeConversions.ToUnixNanoUnsigned(_timeProvider.GetUtcNow());
        var latest = new Dictionary<(string Project, string Service), (long Number, string? Json)>();
        var changes = new List<ResourceObservationRow>();
        foreach (var resource in arriving)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var service = resource.ServiceName ?? "unknown";
            var key = (resource.ProjectId, service);
            if (!latest.TryGetValue(key, out var last))
            {
                RecordSignal(connection, transaction, new SignalWatermarkRow
                {
                    ProjectId = resource.ProjectId,
                    Signal = signal,
                    ServiceName = service,
                    LastSeenUnixNano = received,
                    WatermarkUnixNano = received
                });
                if (!_latestResources.TryGetValue(key, out last))
                    last = ReadLatestResource(connection, transaction, resource.ProjectId, service);
                latest[key] = last;
            }

            var json = resource.ResourceJson ?? "{}";
            if (last.Json == json) continue;
            latest[key] = (last.Number + 1, json);
            changes.Add(new ResourceObservationRow
            {
                ProjectId = resource.ProjectId,
                ServiceName = service,
                ObservationId = Guid.NewGuid().ToString("N"),
                ObservedUnixNano = received,
                SequenceNumber = last.Number + 1,
                AttributesJson = json,
                IngestSeq = sequence
            });
        }

        for (var offset = 0; offset < changes.Count; offset += MaxResourceRowsPerStatement)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(MaxResourceRowsPerStatement, changes.Count - offset);
            using var write = connection.CreateCommand();
            write.Transaction = transaction;
            // CA2100: the generated row type's multi-row INSERT of $n placeholders; the values are parameters.
            write.CommandText = ResourceObservationRow.BuildMultiRowInsertSql(count);
            for (var i = 0; i < count; i++) ResourceObservationRow.AddParameters(write, changes[offset + i]);
            write.ExecuteNonQuery();
        }

        return latest;
    }

    private void CommitLatestResources(Dictionary<(string Project, string Service), (long Number, string? Json)> latest)
    {
        if (latest.Count is 0) return;
        if (_latestResources.Count + latest.Count > MaxLatestResourceCacheEntries)
            _latestResources.Clear();
        foreach (var (key, value) in latest)
            _latestResources[key] = value;
    }

    private void InvalidateLatestResources() => _latestResources.Clear();

    private void InvalidateLatestResourcesForProject(string projectId)
    {
        List<(string Project, string Service)>? toRemove = null;
        foreach (var key in _latestResources.Keys)
        {
            if (key.Project == projectId)
                (toRemove ??= []).Add(key);
        }

        if (toRemove is null) return;
        foreach (var key in toRemove)
            _latestResources.Remove(key);
    }

    private static void RecordSignal(DuckDBConnection connection, DbTransaction transaction, SignalWatermarkRow row)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SignalWatermarkRow.InsertSql;
        SignalWatermarkRow.AddParameters(command, row);
        command.ExecuteNonQuery();
    }

    private static (long Number, string? Json) ReadLatestResource(DuckDBConnection connection, DbTransaction transaction,
        string projectId, string service)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT sequence_number, attributes_json FROM resource_observations WHERE project_id = $1 AND service_name = $2 ORDER BY sequence_number DESC LIMIT 1";
        AddParameters(command, projectId, service);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0), DuckDbValueReader.ReadString(reader, 1)) : (0, null);
    }
}
