using DuckDB.NET.Data;
using Nami.Api.Contracts.Common;

namespace Nami.Collector.Storage;

/// <summary>The attribute keys and metric names a project's services sent in a window (conventions_check).</summary>
internal sealed partial class DuckDbStore
{
    // Every statement here takes $1 project, $2 service or NULL, $3 the filters as JSON ('[]' without any),
    // $4 the snapshot's number, $5 and $6 the window. A record counts once for a name it carries in several places.
    private const string SentFrom =
        "SELECT service, kind, name, count(*), max(seen) FROM (" +
        "SELECT service, seen, unnest(names, recursive := true) FROM records) GROUP BY service, kind, name";

    private const string RecordKeysSql =
        "list_distinct(flatten([coalesce(json_keys(attributes_json), []), coalesce(json_keys(resource_json), []), " +
        "coalesce(json_keys(scope_attributes_json), [])]))";

    // The attributes of a span's events, where exceptions are recorded, are names its instrumentation chose too.
    private const string SpanKeysSql =
        "list_distinct(list_concat(" + RecordKeysSql + ", flatten(list_transform(" +
        "coalesce(json_extract_string(events_json, '$[*].attributesJson'), []), lambda e: coalesce(json_keys(e), [])))))";

    private const string AsAttributes = ", lambda k: {'kind': 'attribute', 'name': k})";

    private const string SentSpansWindow =
        "FROM spans_at($1, $4) WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND start_time_unix_nano >= $5 AND start_time_unix_nano < $6 ";

    private const string LogTimeSql =
        "coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0)";

    private const string SentLogsWindow =
        "FROM logs_at($1, $4) WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND " + LogTimeSql + " >= $5 AND " + LogTimeSql + " < $6 ";

    private const string SentMetricsWindow =
        "FROM metric_series_at($1, $4) WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND last_seen_unix_nano >= $5 AND last_seen_unix_nano < $6 ";

    private const string SentSpansSql =
        "WITH records AS (SELECT coalesce(service_name, 'unknown') AS service, start_time_unix_nano AS seen, " +
        "list_transform(" + SpanKeysSql + AsAttributes + " AS names " + SentSpansWindow +
        "AND ($3 = '[]' OR " + RecordDefiniteP3 + ")) " + SentFrom;

    private const string SentLogsSql =
        "WITH records AS (SELECT coalesce(service_name, 'unknown') AS service, " + LogTimeSql + " AS seen, " +
        "list_transform(" + RecordKeysSql + AsAttributes + " AS names " + SentLogsWindow +
        "AND ($3 = '[]' OR " + RecordDefiniteP3 + ")) " + SentFrom;

    private const string SentMetricsSql =
        "WITH records AS (SELECT coalesce(service_name, 'unknown') AS service, last_seen_unix_nano AS seen, " +
        "list_append(list_transform(list_distinct(list_concat(coalesce(json_keys(attributes_json), []), " +
        "coalesce(json_keys(resource_json), [])))" + AsAttributes + ", {'kind': 'metric', 'name': metric_name}) AS names " +
        SentMetricsWindow + "AND ($3 = '[]' OR " + MetricDefiniteP3 + ")) " + SentFrom;

    // Records whose match SQL cannot decide, as in sources_status: read whole, and decided by AttributeFilterMatcher.
    // Their names come as JSON text: DuckDB.NET reads a LIST through reflection, which NativeAOT does not keep.
    private const string SentSpansAmbiguousSql =
        "SELECT coalesce(service_name, 'unknown'), start_time_unix_nano, attributes_json, resource_json, session_id, " +
        "CAST(to_json(" + SpanKeysSql + ") AS VARCHAR), NULL " + SentSpansWindow + "AND " + RecordMaybeP3 + " AND NOT " + RecordDefiniteP3;

    private const string SentLogsAmbiguousSql =
        "SELECT coalesce(service_name, 'unknown'), " + LogTimeSql + ", attributes_json, resource_json, session_id, " +
        "CAST(to_json(" + RecordKeysSql + ") AS VARCHAR), NULL " + SentLogsWindow + "AND " + RecordMaybeP3 + " AND NOT " + RecordDefiniteP3;

    private const string SentMetricsAmbiguousSql =
        "SELECT coalesce(service_name, 'unknown'), last_seen_unix_nano, attributes_json, resource_json, CAST(NULL AS VARCHAR), " +
        "CAST(to_json(list_distinct(list_concat(coalesce(json_keys(attributes_json), []), coalesce(json_keys(resource_json), [])))) AS VARCHAR), metric_name " +
        SentMetricsWindow + "AND " + MetricMaybeP3 + " AND NOT " + MetricDefiniteP3;

    private const string SentSpansCountSql = "SELECT count(*) " + SentSpansWindow + "AND $3 IS NOT NULL";
    private const string SentLogsCountSql = "SELECT count(*) " + SentLogsWindow + "AND $3 IS NOT NULL";
    private const string SentMetricsCountSql = "SELECT count(*) " + SentMetricsWindow + "AND $3 IS NOT NULL";

    private static NamesSentQueryResult RunNamesSentSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        IReadOnlyList<QueryAttributeFilter>? attributes,
        ulong startNano,
        ulong tracesEnd,
        ulong logsEnd,
        ulong metricsEnd,
        CancellationToken ct)
    {
        var filters = attributes is { Count: > 0 } ? attributes : null;
        var filtersJson = filters is null ? "[]" : AttributeFilterMatcher.SerializeSqlFilters(filters);
        var sent = new Dictionary<(string Kind, string Name, string Service, string Signal), (long Count, ulong LastSeen)>();
        long examined = 0;

        Read("traces", SentSpansSql, SentSpansAmbiguousSql, SentSpansCountSql, tracesEnd);
        Read("logs", SentLogsSql, SentLogsAmbiguousSql, SentLogsCountSql, logsEnd);
        Read("metrics", SentMetricsSql, SentMetricsAmbiguousSql, SentMetricsCountSql, metricsEnd);

        return new NamesSentQueryResult(snapshot,
        [
            .. sent.Select(static entry => new SentName(entry.Key.Kind, entry.Key.Name, entry.Key.Service, entry.Key.Signal,
                entry.Value.Count, entry.Value.LastSeen))
        ], examined);

        void Read(string signal, string definiteSql, string ambiguousSql, string countSql, ulong endNano)
        {
            using (var command = Command(definiteSql, endNano))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    Add((reader.GetString(1), reader.GetString(2), reader.GetString(0), signal), reader.GetInt64(3),
                        DuckDbValueReader.Read<ulong>(reader, 4, 0));
                }
            }

            if (filters is not null)
            {
                using var command = Command(ambiguousSql, endNano);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (!AttributeFilterMatcher.MatchesRecord(filters, DuckDbValueReader.ReadString(reader, 2),
                            DuckDbValueReader.ReadString(reader, 3), DuckDbValueReader.ReadString(reader, 4)))
                        continue;
                    var seen = DuckDbValueReader.Read<ulong>(reader, 1, 0);
                    using (var names = JsonDocument.Parse(reader.GetString(5)))
                    {
                        foreach (var key in names.RootElement.EnumerateArray())
                            Add(("attribute", key.GetString()!, reader.GetString(0), signal), 1, seen);
                    }

                    if (DuckDbValueReader.ReadString(reader, 6) is { } metric)
                        Add(("metric", metric, reader.GetString(0), signal), 1, seen);
                }
            }

            using var count = Command(countSql, endNano);
            examined += Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        DuckDBCommand Command(string sql, ulong endNano)
        {
            var command = connection.CreateCommand();
            command.Transaction = (DuckDBTransaction)tx;
            command.CommandText = sql;
            AddParameters(command, snapshot.ProjectId, (object?)service ?? DBNull.Value, filtersJson,
                snapshot.VisibleSequence, startNano, endNano);
            return command;
        }

        void Add((string, string, string, string) use, long count, ulong seen)
        {
            var before = sent.GetValueOrDefault(use);
            sent[use] = (before.Count + count, Math.Max(before.LastSeen, seen));
        }
    }
}
