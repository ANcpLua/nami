namespace Nami.Collector.Storage;

internal sealed partial class DuckDbStore
{
    public Task<IReadOnlyList<MetricObservationRow>> ListMetricPointsAsync(
        string projectId, string metricName, string seriesId, int limit, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        return ExecuteReadAsync<IReadOnlyList<MetricObservationRow>>(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT " + MetricObservationRow.SelectColumnList +
                                  " FROM metric_observations WHERE project_id = $1 AND series_id = $2 " +
                                  "AND EXISTS (SELECT 1 FROM metric_series s WHERE s.project_id = $1 " +
                                  "AND s.series_id = $2 AND s.metric_name = $3) " +
                                  "ORDER BY time_unix_nano DESC, observation_id LIMIT $4";
            AddParameters(command, projectId, seriesId, metricName, limit);
            var rows = new List<MetricObservationRow>();
            using var reader = command.ExecuteReader();
            while (reader.Read()) rows.Add(MetricObservationRow.MapFromReader(reader));
            return rows;
        }, ct);
    }
}
