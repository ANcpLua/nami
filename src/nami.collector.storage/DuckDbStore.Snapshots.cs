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

    private const int MaxStabilityRowsPerStatement = 300;

    private List<(string Project, string Key)> RecordIngestion(DuckDBConnection connection, DbTransaction transaction,
        string signal, ulong sequence, IEnumerable<ArrivingResource> arriving, CancellationToken cancellationToken)
    {
        var received = NamiTimeConversions.ToUnixNanoUnsigned(_timeProvider.GetUtcNow());
        var seenSignals = new HashSet<(string Project, string Service)>();
        var seenAttributes = new HashSet<(string Project, string Key)>();
        var seenJson = new HashSet<(string Project, string Content)>();
        var seenRenames = new HashSet<(string Project, string Key)>();
        var lastResources = new Dictionary<(string Project, string Service), string>();
        var stabilities = new List<AttributeStabilityRow>();
        var newlyRecordedKeys = new List<(string Project, string Key)>();

        DuckDBCommand? signalCmd = null;
        DuckDBCommand? discoveryCmd = null;
        DuckDBCommand? obsLatestCmd = null;
        DuckDBCommand? obsInsertCmd = null;

        try
        {
            foreach (var resource in arriving)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var service = resource.ServiceName ?? "unknown";
                if (seenSignals.Add((resource.ProjectId, service)))
                {
                    if (signalCmd is null)
                    {
                        signalCmd = connection.CreateCommand();
                        signalCmd.Transaction = transaction;
                        signalCmd.CommandText = SignalWatermarkRow.InsertSql;
                        signalCmd.Prepare();
                    }

                    signalCmd.Parameters.Clear();
                    SignalWatermarkRow.AddParameters(signalCmd, new SignalWatermarkRow
                    {
                        ProjectId = resource.ProjectId,
                        Signal = signal,
                        ServiceName = service,
                        LastSeenUnixNano = received,
                        WatermarkUnixNano = received
                    });
                    signalCmd.ExecuteNonQuery();
                }

                ExtractTopLevelKeys(resource.ProjectId, resource.AttributesJson, seenJson, seenAttributes, stabilities,
                    newlyRecordedKeys);
                ExtractTopLevelKeys(resource.ProjectId, resource.RecordAttributesJson, seenJson, seenAttributes,
                    stabilities, newlyRecordedKeys);
                ExtractTopLevelKeys(resource.ProjectId, resource.ScopeAttributesJson, seenJson, seenAttributes,
                    stabilities, newlyRecordedKeys);

                if (resource.Renames is { Count: > 0 } renames)
                {
                    for (var i = 0; i < renames.Count; i++)
                    {
                        var rename = renames[i];
                        if (!seenRenames.Add((resource.ProjectId, rename.OriginalKey))) continue;
                        if (discoveryCmd is null)
                        {
                            discoveryCmd = connection.CreateCommand();
                            discoveryCmd.Transaction = transaction;
                            discoveryCmd.CommandText = AttributeDiscoveryRow.InsertSql;
                            discoveryCmd.Prepare();
                        }

                        var firstDot = rename.OriginalKey.IndexOf('.', StringComparison.Ordinal);
                        discoveryCmd.Parameters.Clear();
                        AttributeDiscoveryRow.AddParameters(discoveryCmd, new AttributeDiscoveryRow
                        {
                            ProjectId = resource.ProjectId,
                            OriginalKey = rename.OriginalKey,
                            CanonicalKey = rename.CanonicalKey,
                            Namespace = firstDot < 0 ? rename.OriginalKey : rename.OriginalKey[..firstDot],
                            FirstSeenUnixNano = received,
                            LastSeenUnixNano = received
                        });
                        discoveryCmd.ExecuteNonQuery();
                    }
                }

                var json = resource.AttributesJson ?? "{}";
                var resourceKey = (resource.ProjectId, service);
                if (lastResources.TryGetValue(resourceKey, out var lastResource) && lastResource == json) continue;
                lastResources[resourceKey] = json;

                if (obsLatestCmd is null)
                {
                    obsLatestCmd = connection.CreateCommand();
                    obsLatestCmd.Transaction = transaction;
                    obsLatestCmd.CommandText =
                        "SELECT sequence_number, attributes_json FROM resource_observations WHERE project_id = $1 AND service_name = $2 ORDER BY sequence_number DESC LIMIT 1";
                    obsLatestCmd.Prepare();
                }

                obsLatestCmd.Parameters.Clear();
                AddParameters(obsLatestCmd, resource.ProjectId, service);
                long observation = 1;
                string? storedJson = null;
                using (var latestReader = obsLatestCmd.ExecuteReader())
                {
                    if (latestReader.Read())
                    {
                        observation = latestReader.GetInt64(0) + 1;
                        storedJson = DuckDbValueReader.ReadString(latestReader, 1);
                    }
                }

                if (storedJson == json) continue;

                if (obsInsertCmd is null)
                {
                    obsInsertCmd = connection.CreateCommand();
                    obsInsertCmd.Transaction = transaction;
                    obsInsertCmd.CommandText = ResourceObservationRow.InsertSql;
                    obsInsertCmd.Prepare();
                }

                obsInsertCmd.Parameters.Clear();
                ResourceObservationRow.AddParameters(obsInsertCmd, new ResourceObservationRow
                {
                    ProjectId = resource.ProjectId,
                    ServiceName = service,
                    ObservationId = Guid.NewGuid().ToString("N"),
                    ObservedUnixNano = received,
                    SequenceNumber = observation,
                    AttributesJson = json,
                    IngestSeq = sequence
                });
                obsInsertCmd.ExecuteNonQuery();
            }

            // One statement per key held the single writer for about 50 s on an export carrying 20,000 keys.
            for (var offset = 0; offset < stabilities.Count; offset += MaxStabilityRowsPerStatement)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(MaxStabilityRowsPerStatement, stabilities.Count - offset);
                using var write = connection.CreateCommand();
                write.Transaction = transaction;
                // CA2100: the generated row type's multi-row INSERT of $n placeholders; the keys are parameters.
                write.CommandText = AttributeStabilityRow.BuildMultiRowInsertSql(count);
                for (var i = 0; i < count; i++) AttributeStabilityRow.AddParameters(write, stabilities[offset + i]);
                write.ExecuteNonQuery();
            }
        }
        finally
        {
            signalCmd?.Dispose();
            discoveryCmd?.Dispose();
            obsLatestCmd?.Dispose();
            obsInsertCmd?.Dispose();
        }

        return newlyRecordedKeys;
    }

    private void CommitRecordedStabilityKeys(List<(string Project, string Key)> keys)
    {
        for (var i = 0; i < keys.Count; i++)
            _recordedStabilityKeys.Add(keys[i]);
    }

    private void ExtractTopLevelKeys(
        string projectId,
        string? content,
        HashSet<(string Project, string Content)> seenJson,
        HashSet<(string Project, string Key)> seenAttributes,
        List<AttributeStabilityRow> stabilities,
        List<(string Project, string Key)> newlyRecordedKeys)
    {
        if (content is null || !seenJson.Add((projectId, content)))
            return;

        var byteCount = Encoding.UTF8.GetByteCount(content);
        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            var written = Encoding.UTF8.GetBytes(content, rented);
            var reader = new Utf8JsonReader(rented.AsSpan(0, written));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                    continue;
                var key = reader.GetString()!;
                var pair = (projectId, key);
                if (seenAttributes.Add(pair) && !_recordedStabilityKeys.Contains(pair))
                {
                    stabilities.Add(new AttributeStabilityRow
                    {
                        ProjectId = projectId,
                        AttributeKey = key,
                        Stability = AttributeStabilityWire.Name(key)
                    });
                    newlyRecordedKeys.Add(pair);
                }

                if (!reader.Read())
                    break;
                reader.Skip();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
