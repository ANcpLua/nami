using DuckDB.NET.Data;

namespace Nami.Collector.Storage;

internal sealed partial class DuckDbStore
{
    private static readonly StagedInsert<MetricSeriesRow> s_metricSeriesStage = new(MetricSeriesRow.StageTableName,
        MetricSeriesRow.CreateStageSql, MetricSeriesRow.StageKeyOccurrencesSql, MetricSeriesRow.MergeStageSql,
        MetricSeriesRow.MergeStageOccurrenceSql, MetricSeriesRow.DropStageSql, MetricSeriesRow.AppendStageRow,
        MetricSeriesRow.InsertSql, MetricSeriesRow.AddParameters, MetricSeriesRow.InsertPlainSql,
        MetricSeriesRow.MergePlainStageSql, MetricSeriesRow.AppendStageBatchArrow,
        new RowVersions<MetricSeriesRow>(VersionedTable.MetricSeries,
            static (row, sequence) => row.StampIngest(sequence)));

    /// <summary>The metric series retention removes: those no observation belongs to any more.</summary>
    private const string OrphanedMetricSeriesSql = """
        NOT EXISTS (
            SELECT 1 FROM metric_observations AS p
            WHERE p.project_id = metric_series.project_id
              AND p.series_id = metric_series.series_id
        )
        """;

    private static readonly string s_keepOrphanedMetricSeriesSql =
        VersionedTable.MetricSeries.KeepWhereSql(OrphanedMetricSeriesSql, 1, 2);

    private static readonly StagedInsert<MetricObservationRow> s_metricObservationStage = new(
        MetricObservationRow.StageTableName, MetricObservationRow.CreateStageSql,
        MetricObservationRow.StageKeyOccurrencesSql, MetricObservationRow.MergeStageSql,
        MetricObservationRow.MergeStageOccurrenceSql, MetricObservationRow.DropStageSql,
        MetricObservationRow.AppendStageRow, MetricObservationRow.InsertSql, MetricObservationRow.AddParameters,
        MetricObservationRow.InsertPlainSql, MetricObservationRow.MergePlainStageSql,
        MetricObservationRow.AppendStageBatchArrow);

    public async Task InsertMetricsAsync(
        IReadOnlyList<MetricSeriesRow> series,
        IReadOnlyList<MetricObservationRow> observations,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (observations.Count is 0)
            return;

        // A project of the operator keeps every value; a hosted one the newest of each stream (HostedRules.Stream).
        var newestOnly = Projects?.Find(observations[0].ProjectId) is not null;
        var weight = Weigh(series, MetricSeriesRow.StoredBytes, static row => (row.ProjectId, row.ServiceName));
        var uniqueObservations = HasUniqueObservationKeys(observations);
        await ExecuteWriteAsync(async (con, token) =>
        {
            if (uniqueObservations)
            {
                try
                {
                    await WriteMetricsTransactionAsync(con, series, observations, weight, newestOnly,
                        useConflictPath: false, token).ConfigureAwait(false);
                    return;
                }
                catch (DuckDBException error) when (IsPrimaryKeyViolation(error))
                {
                    token.ThrowIfCancellationRequested();
                    WriterInterrupt.Resume();
                }
            }

            await WriteMetricsTransactionAsync(con, series, observations, weight, newestOnly,
                useConflictPath: true, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async ValueTask WriteMetricsTransactionAsync(
        DuckDBConnection con,
        IReadOnlyList<MetricSeriesRow> series,
        IReadOnlyList<MetricObservationRow> observations,
        WriteWeight weight,
        bool newestOnly,
        bool useConflictPath,
        CancellationToken token)
    {
        await using var tx = await con.BeginTransactionAsync(token).ConfigureAwait(false);
        using var rollbackUninterrupted = WriterInterrupt.EndBeforeTheTransactionDoes();
        var news = newestOnly ? NewestOfEachStream(con, tx, series, observations) : null;
        var values = news?.Values ?? observations;
        var persistedSeries = news?.Series ?? series;
        var charge = Charge(con, tx, news is null ? weight : weight with { Records = news.Records, Bytes = news.Bytes });
        var version = BeginWrite();
        // Series first: a point is only reachable through its series row, so writing the
        // point first would expose an unjoinable sample to a concurrent reader.
        var kept = InsertRowsStaged(con, tx, persistedSeries, s_metricSeriesStage, token, version: version);
        // An export's first observation of a timestamp is the one that arrived first.
        var arriving = new Dictionary<MetricObservationKey, MetricObservationRow>(values.Count);
        foreach (var row in values)
            arriving.TryAdd(new MetricObservationKey(row.ProjectId, row.SeriesId, row.TimeUnixNano), row);
        List<MetricObservationKey> changed = [.. arriving.Keys];
        var replacedExisting = news is { Replaced.Count: > 0 };
        if (replacedExisting)
        {
            var seen = new HashSet<MetricObservationKey>(arriving.Keys);
            foreach (var deleted in DeleteValues(con, tx, observations[0].ProjectId, news!.Replaced))
            {
                if (seen.Add(deleted))
                    changed.Add(deleted);
            }
        }
        if (useConflictPath)
            InsertRowsStaged(con, tx, values, s_metricObservationStage, token);
        else
            InsertRowsPlain(con, tx, values, s_metricObservationStage, token);
        RefreshMetricProjections(con, tx, changed, arriving, token,
            allowPlainPointInsert: !useConflictPath && !replacedExisting,
            noArrivingExemplars: values.All(static row => row.ExemplarsJson is null or "[]"));

        var resources = RecordIngestion(con, tx, "metrics", version.Sequence,
            persistedSeries.Select(static row => new ArrivingResource(row.ProjectId, row.ServiceName, row.ResourceJson)), token);
        await tx.CommitAsync(token).ConfigureAwait(false);
        CommitWrite(version, kept);
        CommitCharge(charge);
        CommitLatestResources(resources);
    }

    private static bool HasUniqueObservationKeys(IReadOnlyList<MetricObservationRow> rows)
    {
        if (rows.Count is 1)
            return rows[0].ProjectId is not null && rows[0].SeriesId is not null && rows[0].ObservationId is not null;
        var seen = new HashSet<(string ProjectId, string SeriesId, string ObservationId)>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.ProjectId is null || row.SeriesId is null || row.ObservationId is null ||
                !seen.Add((row.ProjectId, row.SeriesId, row.ObservationId)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>What an export of a hosted project changes: the series and values to store, the streams that lose the one they have, and what counts.</summary>
    private sealed record StreamNews(IReadOnlyList<MetricSeriesRow> Series, List<MetricObservationRow> Values,
        List<string> Replaced, long Records, long Bytes);

    /// <summary>The streams a parameter names, as a list in JSON.</summary>
    private const string NamedStreams = "series_id IN (SELECT unnest(from_json($2, '[\"VARCHAR\"]')))";

    /// <summary>
    ///     The newest value of each stream of an export, where it is newer than the one nami holds, and what the export counts.
    ///     Of two values with one time the first stands.
    /// </summary>
    private StreamNews NewestOfEachStream(DuckDBConnection connection, DbTransaction transaction,
        IReadOnlyList<MetricSeriesRow> series, IReadOnlyList<MetricObservationRow> observations)
    {
        var newest = new Dictionary<string, MetricObservationRow>(series.Count, StringComparer.Ordinal);
        foreach (var row in observations)
        {
            if (!newest.TryGetValue(row.SeriesId, out var other) || row.TimeUnixNano > other.TimeUnixNano)
                newest[row.SeriesId] = row;
        }

        var seriesBytes = new Dictionary<string, long>(series.Count, StringComparer.Ordinal);
        var hasUnobservedSeries = false;
        foreach (var row in series)
        {
            if (!newest.ContainsKey(row.SeriesId))
            {
                hasUnobservedSeries = true;
                continue;
            }

            var stored = MetricSeriesRow.StoredBytes(row);
            if (!seriesBytes.TryGetValue(row.SeriesId, out var existing) || stored > existing)
                seriesBytes[row.SeriesId] = stored;
        }

        var persistedSeries = hasUnobservedSeries
            ? series.Where(row => newest.ContainsKey(row.SeriesId)).ToList()
            : series;

        var held = ReadStreams(connection, transaction, observations[0].ProjectId, [.. newest.Keys]);
        var now = Projects!.Now;
        List<MetricObservationRow> values = [];
        List<string> replaced = [];
        long records = 0, bytes = 0;
        foreach (var (seriesId, rowBytes) in seriesBytes)
        {
            var value = newest[seriesId];
            StreamSize? before = held.TryGetValue(seriesId, out var found) ? found : null;
            var counts = HostedRules.Stream(before, new StreamSize(value.TimeUnixNano,
                rowBytes, MetricObservationRow.StoredBytes(value)), now);
            records += counts.Records;
            bytes += counts.Bytes;
            if (!counts.Stores) continue;
            values.Add(value);
            if (before is not null) replaced.Add(seriesId);
        }

        return new StreamNews(persistedSeries, values, replaced, records, bytes);
    }

    /// <summary>What nami holds of these streams, by their ID; a stream it does not know is not in it.</summary>
    private static Dictionary<string, StreamSize> ReadStreams(DuckDBConnection connection, DbTransaction transaction,
        string projectId, IReadOnlyList<string> streams)
    {
        var held = new Dictionary<string, StreamSize>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        AddParameters(command, projectId, JsonSerializer.Serialize(streams, StorageJsonSerializerContext.Default.IReadOnlyListString));
        command.CommandText = "SELECT " + MetricSeriesRow.SelectColumnList + " FROM metric_series WHERE project_id = $1 AND " + NamedStreams;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var row = MetricSeriesRow.MapFromReader(reader);
                held[row.SeriesId] = new StreamSize(0, MetricSeriesRow.StoredBytes(row), 0);
            }
        }

        command.CommandText = "SELECT " + MetricObservationRow.SelectColumnList + " FROM metric_observations WHERE project_id = $1 AND " + NamedStreams;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var row = MetricObservationRow.MapFromReader(reader);
                if (held.TryGetValue(row.SeriesId, out var stream) && row.TimeUnixNano >= stream.TimeUnixNano)
                {
                    var valueBytes = MetricObservationRow.StoredBytes(row);
                    held[row.SeriesId] = stream with
                    {
                        TimeUnixNano = row.TimeUnixNano,
                        ValueBytes = row.TimeUnixNano > stream.TimeUnixNano ? valueBytes : Math.Max(stream.ValueBytes, valueBytes)
                    };
                }
            }
        }

        return held;
    }

    /// <summary>Deletes the value of each of these streams and returns where they were, for the projections to follow.</summary>
    private static List<MetricObservationKey> DeleteValues(DuckDBConnection connection, DbTransaction transaction,
        string projectId, IReadOnlyList<string> streams)
    {
        var deleted = new List<MetricObservationKey>(streams.Count);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM metric_observations WHERE project_id = $1 AND " + NamedStreams + " RETURNING series_id, time_unix_nano";
        AddParameters(command, projectId, JsonSerializer.Serialize(streams, StorageJsonSerializerContext.Default.IReadOnlyListString));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            deleted.Add(new MetricObservationKey(projectId, reader.GetString(0), DuckDbValueReader.Read<ulong>(reader, 1, 0)));
        return deleted;
    }

    public Task<MetricRetentionResult> DeleteExpiredMetricsBatchAsync(
        ulong cutoffUnixNano,
        int batchSize,
        CancellationToken ct = default)
    {
        if (batchSize < 1)
            throw new ArgumentOutOfRangeException(nameof(batchSize), batchSize, "Batch size must be positive.");

        return ExecuteMaintenanceWriteAsync(async (con, token) =>
        {
            await using var transaction = await con.BeginTransactionAsync(token).ConfigureAwait(false);
            using var rollbackUninterrupted = WriterInterrupt.EndBeforeTheTransactionDoes();
            var version = BeginWrite();

            var maxFutureUnixNano = MaxFutureUnixNano();
            var deletedPoints = 0;
            var affected = new HashSet<MetricObservationKey>();
            await using (var command = con.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                                      DELETE FROM metric_observations
                                      WHERE (project_id, series_id, observation_id) IN (
                                          SELECT project_id, series_id, observation_id
                                          FROM metric_observations
                                          WHERE time_unix_nano < $1 OR time_unix_nano > $3
                                          ORDER BY time_unix_nano, project_id, series_id, observation_id
                                          LIMIT $2
                                      )
                                      RETURNING project_id, series_id, time_unix_nano
                                      """;
                command.Parameters.Add(new DuckDBParameter { Value = cutoffUnixNano });
                command.Parameters.Add(new DuckDBParameter { Value = batchSize });
                command.Parameters.Add(new DuckDBParameter { Value = maxFutureUnixNano });
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    deletedPoints++;
                    affected.Add(new MetricObservationKey(reader.GetString(0), reader.GetString(1),
                        DuckDbValueReader.Read<ulong>(reader, 2, 0)));
                }
            }

            RefreshMetricProjections(con, transaction, [.. affected], null, token);

            await using (var command = con.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText =
                    "DELETE FROM metric_exemplars e WHERE NOT EXISTS (SELECT 1 FROM metric_points p WHERE p.project_id = e.project_id AND p.series_id = e.series_id AND p.time_unix_nano = e.time_unix_nano)";
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            // A series with no points left is unreachable: nothing can query it and it would
            // otherwise keep advertising a metric name that has no data behind it.
            var deletedSeries = 0;
            long kept = 0;
            await using (var command = con.CreateCommand())
            {
                command.Transaction = transaction;
                // What a live snapshot can still read is kept first.
                if (version.KeepsHistory)
                    kept = Execute(con, transaction, s_keepOrphanedMetricSeriesSql, version.Sequence,
                        version.NewestLiveSnapshot);

                command.CommandText = "DELETE FROM metric_series WHERE " + OrphanedMetricSeriesSql +
                                      " RETURNING series_id";
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                    deletedSeries++;
            }

            await transaction.CommitAsync(token).ConfigureAwait(false);
            CommitWrite(version, kept);
            return new MetricRetentionResult(deletedPoints, deletedSeries);
        }, ct);
    }

}
