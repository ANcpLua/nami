using DuckDB.NET.Data;
using Nami.Api.Contracts.Common;

namespace Nami.Collector.Storage;

/// <summary>The attribute keys and metric names a project's services sent in a window (conventions_check).</summary>
internal sealed partial class DuckDbStore
{
    // Every statement here takes $1 project, $2 service or NULL, $3 the filters as JSON ('[]' without any),
    // $4 the snapshot's number, $5 and $6 the window. A record counts once for a name it carries in several places.
    // Long service names are hashed once per distinct service in the services CTE rather than per record, and
    // carried once via UNION ALL instead of appended to every record's list.
    private const string ServiceIsShorterThanItsHash = "strlen(service) < 64";

    private const string ServicesCteHead =
        "WITH services AS (SELECT service, if(" + ServiceIsShorterThanItsHash + ", service, sha256(service)) AS service_key " +
        "FROM (SELECT DISTINCT coalesce(service_name, 'unknown') AS service ";

    private const string CountedUnderEachService =
        "SELECT service_key, kind, name, cnt, last_seen FROM (" +
        "SELECT service_key, 'service' AS kind, service AS name, 0::BIGINT AS cnt, 0::UBIGINT AS last_seen " +
        "FROM services WHERE NOT (" + ServiceIsShorterThanItsHash + ") " +
        "UNION ALL " +
        "SELECT service_key, kind, name, count(*) AS cnt, max(seen) AS last_seen " +
        "FROM (SELECT service_key, seen, unnest(names, recursive := true) FROM records) " +
        "GROUP BY service_key, kind, name" +
        ") ORDER BY service_key, kind = 'service' DESC";

    private const string RecordKeysSql =
        "list_distinct(flatten([coalesce(json_keys(attributes_json), []), coalesce(json_keys(resource_json), []), " +
        "coalesce(json_keys(scope_attributes_json), [])]))";

    // The attributes of a span's events, where exceptions are recorded, are names its instrumentation chose too.
    private const string SpanKeysSql =
        "list_distinct(list_concat(" + RecordKeysSql + ", flatten(list_transform(" +
        "coalesce(json_extract_string(events_json, '$[*].attributesJson'), []), lambda e: coalesce(json_keys(e), [])))))";

    private const string AsAttributes = ", lambda k: {'kind': 'attribute', 'name': k})";

    private const string SentSpansWhere =
        "WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND start_time_unix_nano >= $5 AND start_time_unix_nano < $6 ";

    private const string SentSpansWindow = "FROM spans_at($1, $4) " + SentSpansWhere;

    private const string LogTimeSql =
        "coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0)";

    private const string SentLogsWhere =
        "WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND " + LogTimeSql + " >= $5 AND " + LogTimeSql + " < $6 ";

    private const string SentLogsWindow = "FROM logs_at($1, $4) " + SentLogsWhere;

    private const string SentMetricsWhere =
        "WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND last_seen_unix_nano >= $5 AND last_seen_unix_nano < $6 ";

    private const string SentMetricsWindow = "FROM metric_series_at($1, $4) " + SentMetricsWhere;

    private const string SentSpansSql =
        ServicesCteHead + SentSpansWindow + ")), " +
        "records AS (SELECT services.service_key, start_time_unix_nano AS seen, " +
        "list_transform(" + SpanKeysSql + AsAttributes + " AS names " +
        "FROM spans_at($1, $4) JOIN services ON coalesce(service_name, 'unknown') = services.service " +
        SentSpansWhere + "AND ($3 = '[]' OR " + RecordDefiniteP3 + ")) " + CountedUnderEachService;

    private const string SentLogsSql =
        ServicesCteHead + SentLogsWindow + ")), " +
        "records AS (SELECT services.service_key, " + LogTimeSql + " AS seen, " +
        "list_transform(" + RecordKeysSql + AsAttributes + " AS names " +
        "FROM logs_at($1, $4) JOIN services ON coalesce(service_name, 'unknown') = services.service " +
        SentLogsWhere + "AND ($3 = '[]' OR " + RecordDefiniteP3 + ")) " + CountedUnderEachService;

    private const string SentMetricsSql =
        ServicesCteHead + SentMetricsWindow + ")), " +
        "records AS (SELECT services.service_key, last_seen_unix_nano AS seen, " +
        "list_append(list_transform(" + RecordKeysSql + AsAttributes + ", {'kind': 'metric', 'name': metric_name}) AS names " +
        "FROM metric_series_at($1, $4) JOIN services ON coalesce(service_name, 'unknown') = services.service " +
        SentMetricsWhere + "AND ($3 = '[]' OR " + MetricDefiniteP3 + ")) " + CountedUnderEachService;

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
        "CAST(to_json(" + RecordKeysSql + ") AS VARCHAR), metric_name " +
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
        var namesByService = new Dictionary<string, SentNames>(StringComparer.Ordinal);
        long examined = 0;

        Read("traces", SentSpansSql, SentSpansAmbiguousSql, SentSpansCountSql, tracesEnd);
        Read("logs", SentLogsSql, SentLogsAmbiguousSql, SentLogsCountSql, logsEnd);
        Read("metrics", SentMetricsSql, SentMetricsAmbiguousSql, SentMetricsCountSql, metricsEnd);

        return new NamesSentQueryResult(snapshot, namesByService, examined);

        void Read(string signal, string definiteSql, string ambiguousSql, string countSql, ulong endNano)
        {
            using (var command = Command(definiteSql, endNano))
            using (var reader = command.ExecuteReader())
            {
                string? currentKey = null;
                SentNames? names = null;
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    var (key, kind, name) = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
                    if (key != currentKey) (currentKey, names) = (key, NamesOf(kind == "service" ? name : key));
                    if (kind != "service") names!.Add(kind, name, signal, reader.GetInt64(3), DuckDbValueReader.Read<ulong>(reader, 4, 0));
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
                    var names = NamesOf(reader.GetString(0));
                    var seen = DuckDbValueReader.Read<ulong>(reader, 1, 0);
                    using (var keys = JsonDocument.Parse(reader.GetString(5)))
                    {
                        foreach (var key in keys.RootElement.EnumerateArray())
                            names.Add("attribute", key.GetString()!, signal, 1, seen);
                    }

                    if (DuckDbValueReader.ReadString(reader, 6) is { } metric)
                        names.Add("metric", metric, signal, 1, seen);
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

        SentNames NamesOf(string service)
        {
            if (!namesByService.TryGetValue(service, out var names)) namesByService[service] = names = [];
            return names;
        }
    }
}
