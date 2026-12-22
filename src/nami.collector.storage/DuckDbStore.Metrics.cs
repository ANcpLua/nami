using DuckDB.NET.Data;

namespace Nami.Collector.Storage;

internal sealed partial class DuckDbStore
{
    private static readonly StagedInsert<MetricSeriesRow> s_metricSeriesStage = new(MetricSeriesRow.StageTableName,
        MetricSeriesRow.CreateStageSql, MetricSeriesRow.StageKeyOccurrencesSql, MetricSeriesRow.MergeStageSql,
        MetricSeriesRow.MergeStageOccurrenceSql, MetricSeriesRow.DropStageSql, MetricSeriesRow.AppendStageRow,
        MetricSeriesRow.InsertSql, MetricSeriesRow.AddParameters, MetricSeriesRow.AppendStageBatchArrow,
        new RowVersions<MetricSeriesRow>(VersionedTable.MetricSeries,
            static (row, sequence) => row.StampIngest(sequence), MetricSeriesRow.InsertNewSql,
            MetricSeriesRow.MergeNewStageSql));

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
        MetricObservationRow.AppendStageBatchArrow);

    public async Task InsertMetricsAsync(
        IReadOnlyList<MetricSeriesRow> series,
        IReadOnlyList<MetricObservationRow> observations,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (observations.Count is 0)
            return;

        // Every data point is a record; the series it belongs to is counted with its bytes.
        var catalog = Weigh(series, MetricSeriesRow.StoredBytes, static row => (row.ProjectId, row.ServiceName));
        var weight = Weigh(observations, MetricObservationRow.StoredBytes, static row => (row.ProjectId, null), catalog.Bytes)
            with
        { Services = catalog.Services };
        await ExecuteWriteAsync(async (con, token) =>
        {
            await using var tx = await con.BeginTransactionAsync(token).ConfigureAwait(false);
            using var rollbackUninterrupted = WriterInterrupt.EndBeforeTheTransactionDoes();
            var charge = Charge(con, tx, weight);
            var version = BeginWrite();
            // Series first: a point is only reachable through its series row, so writing the
            // point first would expose an unjoinable sample to a concurrent reader.
            var kept = InsertRowsStaged(con, tx, series, s_metricSeriesStage, token, version: version);
            InsertRowsStaged(con, tx, observations, s_metricObservationStage, token);
            // An export's first observation of a timestamp is the one that arrived first.
            var arriving = new Dictionary<MetricObservationKey, MetricObservationRow>(observations.Count);
            foreach (var row in observations)
                arriving.TryAdd(new MetricObservationKey(row.ProjectId, row.SeriesId, row.TimeUnixNano), row);
            RefreshMetricProjections(con, tx, [.. arriving.Keys], arriving, token);

            RecordIngestion(con, tx, "metrics", version.Sequence,
                series.Select(static row => new ArrivingResource(row.ProjectId, row.ServiceName, row.ResourceJson)), token);
            await tx.CommitAsync(token).ConfigureAwait(false);
            CommitWrite(version, kept);
            CommitCharge(charge);
        }, ct).ConfigureAwait(false);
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
