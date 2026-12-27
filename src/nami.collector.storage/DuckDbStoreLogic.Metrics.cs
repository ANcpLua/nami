namespace Nami.Collector.Storage;

internal static partial class DuckDbStoreLogic
{
    /// <summary>The streams a parameter names, as a list in JSON.</summary>
    internal const string NamedStreamsSql = "series_id IN (SELECT unnest(from_json($2, '[\"VARCHAR\"]')))";

    /// <summary>
    ///     Pre-computed stream state from an export before querying held rows: the series that have observations,
    ///     the newest observation per stream, the largest series byte weight per stream, and the distinct stream IDs.
    /// </summary>
    internal sealed record PreparedStreamExport(
        IReadOnlyList<MetricSeriesRow> PersistedSeries,
        IReadOnlyDictionary<string, MetricObservationRow> NewestByStream,
        IReadOnlyDictionary<string, long> SeriesBytesByStream,
        string[] StreamIds);

    /// <summary>What an export of a hosted project changes: the series and values to store, the streams that lose the one they have, and what counts.</summary>
    internal sealed record StreamNews(
        IReadOnlyList<MetricSeriesRow> Series,
        List<MetricObservationRow> Values,
        List<string> Replaced,
        long Records,
        long Bytes);

    internal static bool HasUniqueObservationKeys(IReadOnlyList<MetricObservationRow> rows)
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

    /// <summary>
    ///     Picks the newest observation of each stream in an export (of two values with one time, the first stands),
    ///     computes the stored byte weight of each observed series, and drops unobserved series rows.
    /// </summary>
    internal static PreparedStreamExport PrepareNewestStreams(
        IReadOnlyList<MetricSeriesRow> series,
        IReadOnlyList<MetricObservationRow> observations)
    {
        var newest = new Dictionary<string, MetricObservationRow>(series.Count, StringComparer.Ordinal);
        for (var i = 0; i < observations.Count; i++)
        {
            var row = observations[i];
            if (!newest.TryGetValue(row.SeriesId, out var other) || row.TimeUnixNano > other.TimeUnixNano)
                newest[row.SeriesId] = row;
        }

        var seriesBytes = new Dictionary<string, long>(series.Count, StringComparer.Ordinal);
        var hasUnobservedSeries = false;
        for (var i = 0; i < series.Count; i++)
        {
            var row = series[i];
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

        return new PreparedStreamExport(persistedSeries, newest, seriesBytes, [.. newest.Keys]);
    }

    /// <summary>
    ///     Applies <see cref="HostedRules.Stream" /> to a prepared export against what nami currently holds for those
    ///     streams, returning the observations to persist, replaced stream IDs, and record/byte usage charges.
    /// </summary>
    internal static StreamNews SelectNewestStreamNews(
        PreparedStreamExport prepared,
        IReadOnlyDictionary<string, StreamSize> held,
        Moment now)
    {
        List<MetricObservationRow> values = [];
        List<string> replaced = [];
        long records = 0, bytes = 0;
        foreach (var (seriesId, rowBytes) in prepared.SeriesBytesByStream)
        {
            var value = prepared.NewestByStream[seriesId];
            StreamSize? before = held.TryGetValue(seriesId, out var found) ? found : null;
            var counts = HostedRules.Stream(before, new StreamSize(value.TimeUnixNano,
                rowBytes, MetricObservationRow.StoredBytes(value)), now);
            records += counts.Records;
            bytes += counts.Bytes;
            if (!counts.Stores) continue;
            values.Add(value);
            if (before is not null) replaced.Add(seriesId);
        }

        return new StreamNews(prepared.PersistedSeries, values, replaced, records, bytes);
    }
}
