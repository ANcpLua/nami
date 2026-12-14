using System.IO.Compression;
using DuckDB.NET.Data;
using static System.Threading.Volatile;

namespace Nami.Collector.Storage;

internal sealed partial class DuckDbStore
{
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
                    "SELECT captured_at_unix_nano, watermarks_json, payload FROM read_snapshots WHERE project_id = $1 AND snapshot_id = $2 AND expires_unix_nano > $3";
                AddParameters(read, projectId, snapshotId, now);
                ulong storedCapturedAt;
                string watermarksJson;
                byte[]? payload;
                await using (var rows = read.ExecuteReader())
                {
                    if (!rows.Read()) throw new SnapshotUnavailableException();
                    storedCapturedAt = DuckDbValueReader.Read<ulong>(rows, 0, 0);
                    watermarksJson = DuckDbValueReader.ReadString(rows, 1) ?? "[]";
                    payload = DuckDbValueReader.ReadBytes(rows, 2);
                }

                TelemetrySnapshot restored;
                if (payload is not null)
                {
                    restored = DecompressSnapshot(payload);
                }
                else
                {
                    var signals = DeserializeSignals(watermarksJson);
                    var tables = ReadProjectTables(connection, transaction, projectId, token);
                    restored = new TelemetrySnapshot(snapshotId, projectId,
                        NamiTimeConversions.NanosToDateTimeOffset(storedCapturedAt),
                        tables.Spans, tables.Logs, tables.Metrics, signals,
                        tables.Resources, tables.Stabilities, tables.Discoveries);
                }

                token.ThrowIfCancellationRequested();
                transaction.Commit();
                return restored;
            }

            var currentSignals = AdvanceAndReadSignalWatermarks(connection, transaction, projectId, now, token);
            var currentTables = ReadProjectTables(connection, transaction, projectId, token);
            var snapshot = new TelemetrySnapshot(Guid.NewGuid().ToString("N"), projectId, capturedAt,
                currentTables.Spans, currentTables.Logs, currentTables.Metrics, currentSignals,
                currentTables.Resources, currentTables.Stabilities, currentTables.Discoveries);
            var watermarksText = SerializeSignals(currentSignals);
            var encodedPayload = CompressSnapshot(snapshot);
            token.ThrowIfCancellationRequested();
            var expires = NamiTimeConversions.ToUnixNanoUnsigned(capturedAt + _snapshotLifetime);
            var stored = new ReadSnapshotRow
            {
                ProjectId = projectId,
                SnapshotId = snapshot.Id,
                CapturedAtUnixNano = now,
                ExpiresUnixNano = expires,
                WatermarksJson = watermarksText,
                Payload = encodedPayload
            };
            InsertSnapshotRow(connection, transaction, stored);
            var nextExpiry = MaybePurgeExpiredSnapshots(connection, transaction, now, expires);

            token.ThrowIfCancellationRequested();
            transaction.Commit();
            _earliestSnapshotExpiryUnixNano = nextExpiry;
            return snapshot;
        }, cancelAfterClaim: true, ct);

    /// <summary>
    ///     Creates a lightweight Copy-on-Write snapshot barrier on the writer queue (&lt;0.3 ms, payload NULL).
    ///     Subsequent concurrent reads run vectorized DuckDB 2.0 SQL on the MVCC reader pool; the payload is
    ///     materialized only if a later write or retention job mutates this project before the snapshot expires.
    /// </summary>
    private Task<SnapshotHandle> CreateLiveSnapshotAsync(string projectId, CancellationToken ct) =>
        ExecuteWriteAsync<SnapshotHandle>(async (connection, token) =>
        {
            var capturedAt = _timeProvider.GetUtcNow();
            var now = NamiTimeConversions.ToUnixNanoUnsigned(capturedAt);
            await using var transaction = connection.BeginTransaction();
            using var rollbackUninterrupted = WriterInterrupt.EndBeforeTheTransactionDoes();

            var signals = AdvanceAndReadSignalWatermarks(connection, transaction, projectId, now, token);
            var snapshotId = Guid.NewGuid().ToString("N");
            var expires = NamiTimeConversions.ToUnixNanoUnsigned(capturedAt + _snapshotLifetime);
            var stored = new ReadSnapshotRow
            {
                ProjectId = projectId,
                SnapshotId = snapshotId,
                CapturedAtUnixNano = now,
                ExpiresUnixNano = expires,
                WatermarksJson = SerializeSignals(signals),
                Payload = null
            };
            InsertSnapshotRow(connection, transaction, stored);
            var nextExpiry = MaybePurgeExpiredSnapshots(connection, transaction, now, expires);

            token.ThrowIfCancellationRequested();
            transaction.Commit();
            _earliestSnapshotExpiryUnixNano = nextExpiry;
            Write(ref _hasUnfrozenSnapshots, 1);
            return new SnapshotHandle(snapshotId, projectId, capturedAt, signals);
        }, cancelAfterClaim: true, ct);

    /// <summary>
    ///     Copy-on-Write barrier called inside a writer transaction BEFORE mutating telemetry tables.
    ///     Freezes any unexpired <c>payload IS NULL</c> snapshots for affected projects into compressed payloads
    ///     within the same ACID transaction so MVCC readers either observe the pre-mutation live tables or the
    ///     frozen payload, never a torn view.
    ///     Returns <c>true</c> when no unexpired unfrozen snapshots remain after this transaction commits; callers
    ///     must pass that flag to <see cref="CommitSnapshotFreeze" /> only AFTER <c>CommitAsync</c> succeeds so a
    ///     rolled-back write never clears <see cref="_hasUnfrozenSnapshots" />.
    /// </summary>
    private bool FreezeLiveSnapshotsIfNeeded(DuckDBConnection connection, DbTransaction transaction,
        IEnumerable<string>? projectIds, CancellationToken ct)
    {
        if (Read(ref _hasUnfrozenSnapshots) is 0)
            return false;

        var now = NamiTimeConversions.ToUnixNanoUnsigned(_timeProvider.GetUtcNow());
        HashSet<string>? filter = null;
        if (projectIds is not null)
        {
            filter = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in projectIds)
                filter.Add(id);
            if (filter.Count is 0)
                return false;
        }

        var pending = new Dictionary<string, List<(string SnapshotId, ulong CapturedAt, string WatermarksJson)>>(
            StringComparer.Ordinal);
        var unfrozenOtherProjects = 0;
        using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText =
                "SELECT project_id, snapshot_id, captured_at_unix_nano, watermarks_json FROM read_snapshots WHERE payload IS NULL AND expires_unix_nano > $1";
            AddParameters(query, now);
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var proj = reader.GetString(0);
                if (filter is not null && !filter.Contains(proj))
                {
                    unfrozenOtherProjects++;
                    continue;
                }

                if (!pending.TryGetValue(proj, out var list))
                {
                    list = [];
                    pending[proj] = list;
                }

                list.Add((reader.GetString(1), DuckDbValueReader.Read<ulong>(reader, 2, 0),
                    DuckDbValueReader.ReadString(reader, 3) ?? "[]"));
            }
        }

        if (pending.Count is 0)
            return unfrozenOtherProjects is 0;

        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE read_snapshots SET payload = $1 WHERE project_id = $2 AND snapshot_id = $3";
        update.Prepare();
        var pPayload = new DuckDBParameter();
        var pProject = new DuckDBParameter();
        var pSnapshot = new DuckDBParameter();
        update.Parameters.Add(pPayload);
        update.Parameters.Add(pProject);
        update.Parameters.Add(pSnapshot);

        foreach (var (proj, snapshots) in pending)
        {
            ct.ThrowIfCancellationRequested();
            var tables = ReadProjectTables(connection, transaction, proj, ct);
            foreach (var (snapId, capturedAtNano, watermarksJson) in snapshots)
            {
                ct.ThrowIfCancellationRequested();
                var signals = DeserializeSignals(watermarksJson);
                var snapshot = new TelemetrySnapshot(snapId, proj,
                    NamiTimeConversions.NanosToDateTimeOffset(capturedAtNano),
                    tables.Spans, tables.Logs, tables.Metrics, signals,
                    tables.Resources, tables.Stabilities, tables.Discoveries);
                pPayload.Value = CompressSnapshot(snapshot);
                pProject.Value = proj;
                pSnapshot.Value = snapId;
                update.ExecuteNonQuery();
            }
        }

        return unfrozenOtherProjects is 0;
    }

    private void CommitSnapshotFreeze(bool allSnapshotsFrozen)
    {
        if (allSnapshotsFrozen)
            Write(ref _hasUnfrozenSnapshots, 0);
    }

    private static bool HasUnfrozenSnapshots(DuckDBConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM read_snapshots WHERE payload IS NULL LIMIT 1)";
        return cmd.ExecuteScalar() is true;
    }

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

    private ulong MaybePurgeExpiredSnapshots(DuckDBConnection connection, DbTransaction transaction,
        ulong now, ulong insertedExpiry)
    {
        var tracked = _earliestSnapshotExpiryUnixNano;
        if (tracked is not 0 && now < tracked)
            return insertedExpiry < tracked ? insertedExpiry : tracked;

        PurgeExpiredSnapshots(connection, transaction, now);
        using var minCmd = connection.CreateCommand();
        minCmd.Transaction = transaction;
        minCmd.CommandText = "SELECT min(expires_unix_nano) FROM read_snapshots";
        var scalar = minCmd.ExecuteScalar();
        return scalar is null or DBNull
            ? insertedExpiry
            : Convert.ToUInt64(scalar, CultureInfo.InvariantCulture);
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
        string projectId, CancellationToken ct) =>
        new(
            ReadTable(connection, transaction, projectId, "spans", SpanStorageRow.SelectColumnList,
                "start_time_unix_nano, trace_id, span_id", SpanStorageRow.MapFromReader, ct),
            ReadTable(connection, transaction, projectId, "logs", LogStorageRow.SelectColumnList,
                "time_unix_nano, log_id", LogStorageRow.MapFromReader, ct),
            ReadTable(connection, transaction, projectId, "metric_series", MetricSeriesRow.SelectColumnList,
                "series_id", MetricSeriesRow.MapFromReader, ct),
            ReadTable(connection, transaction, projectId, "resource_observations",
                ResourceObservationRow.SelectColumnList, "observed_unix_nano, sequence_number",
                ResourceObservationRow.MapFromReader, ct),
            ReadTable(connection, transaction, projectId, "attribute_stability",
                AttributeStabilityRow.SelectColumnList, "attribute_key", AttributeStabilityRow.MapFromReader, ct),
            ReadTable(connection, transaction, projectId, "attribute_discovery",
                AttributeDiscoveryRow.SelectColumnList, "original_key", AttributeDiscoveryRow.MapFromReader, ct));

    private static List<T> ReadTable<T>(DuckDBConnection connection, DbTransaction transaction,
        string projectId, string table, string columns, string order, Func<DbDataReader, T> mapper,
        CancellationToken ct)
    {
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT " + columns + " FROM " + table + " WHERE project_id = $1 ORDER BY " + order;
        AddParameters(read, projectId);
        using var rows = read.ExecuteReader();
        var result = new List<T>();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            result.Add(mapper(rows));
        }

        return result;
    }

    private static byte[] CompressSnapshot(TelemetrySnapshot snapshot)
    {
        using var compressed = new MemoryStream();
        using (var encoder = new BrotliStream(compressed, CompressionLevel.Fastest, true))
            JsonSerializer.Serialize(encoder, snapshot, StorageJsonSerializerContext.Default.TelemetrySnapshot);
        return compressed.ToArray();
    }

    private static TelemetrySnapshot DecompressSnapshot(byte[] payload)
    {
        using var compressed = new MemoryStream(payload, false);
        using var decoded = new BrotliStream(compressed, CompressionMode.Decompress);
        return JsonSerializer.Deserialize(decoded, StorageJsonSerializerContext.Default.TelemetrySnapshot)
               ?? throw new SnapshotUnavailableException();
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
        string signal, IEnumerable<ArrivingResource> arriving, CancellationToken cancellationToken)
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
                long sequence = 1;
                string? storedJson = null;
                using (var latestReader = obsLatestCmd.ExecuteReader())
                {
                    if (latestReader.Read())
                    {
                        sequence = latestReader.GetInt64(0) + 1;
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
                    SequenceNumber = sequence,
                    AttributesJson = json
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
