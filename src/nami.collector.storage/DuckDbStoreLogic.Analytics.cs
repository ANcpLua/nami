using System.Diagnostics;
using Nami.SemanticConventions;

namespace Nami.Collector.Storage;

internal static partial class DuckDbStoreLogic
{
    internal const string LogTimeSql =
        "coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0)";

    private const string FilterSchemaSql = """'[{"p":"VARCHAR","v":"VARCHAR","s":"BOOLEAN","c":"BOOLEAN","e":"BOOLEAN"}]'""";

    // Compile-time constant SQL predicates for two-valued (never NULL) attribute filter evaluation in DuckDB 2.0.
    // Every filter array is passed as a single bound JSON parameter parsed via from_json; no SQL text is built at runtime.
    private const string RecordDefiniteMatchBody =
        "((f.s AND session_id IS NOT NULL AND session_id = f.v)" +
        " OR (f.c AND ((attributes_json IS NOT NULL AND coalesce(json_type(json_extract(attributes_json, '$.\"gen_ai.conversation.id\"')) = 'VARCHAR' AND json_extract_string(attributes_json, '$.\"gen_ai.conversation.id\"') = f.v, FALSE))" +
        "   OR (resource_json IS NOT NULL AND coalesce(json_type(json_extract(resource_json, '$.\"gen_ai.conversation.id\"')) = 'VARCHAR' AND json_extract_string(resource_json, '$.\"gen_ai.conversation.id\"') = f.v, FALSE))))" +
        " OR (f.e AND attributes_json IS NOT NULL AND coalesce(CASE json_type(json_extract(attributes_json, f.p))" +
        "   WHEN 'VARCHAR' THEN json_extract_string(attributes_json, f.p) = f.v" +
        "   WHEN 'BOOLEAN' THEN (CASE WHEN TRY_CAST(json_extract(attributes_json, f.p) AS BOOLEAN) THEN 'true' ELSE 'false' END) = f.v" +
        "   WHEN 'OBJECT' THEN json_extract_string(json_extract(attributes_json, f.p), '$.type') = 'int'" +
        "     AND json_extract_string(json_extract(attributes_json, f.p), '$.value') = f.v" +
        "   ELSE FALSE END, FALSE))" +
        " OR (f.e AND resource_json IS NOT NULL AND coalesce(CASE json_type(json_extract(resource_json, f.p))" +
        "   WHEN 'VARCHAR' THEN json_extract_string(resource_json, f.p) = f.v" +
        "   WHEN 'BOOLEAN' THEN (CASE WHEN TRY_CAST(json_extract(resource_json, f.p) AS BOOLEAN) THEN 'true' ELSE 'false' END) = f.v" +
        "   WHEN 'OBJECT' THEN json_extract_string(json_extract(resource_json, f.p), '$.type') = 'int'" +
        "     AND json_extract_string(json_extract(resource_json, f.p), '$.value') = f.v" +
        "   ELSE FALSE END, FALSE)))";

    private const string RecordMaybeMatchBody =
        "(" + RecordDefiniteMatchBody +
        " OR NOT f.e" +
        " OR (f.e AND attributes_json IS NOT NULL AND coalesce(CASE json_type(json_extract(attributes_json, f.p))" +
        "   WHEN 'VARCHAR' THEN FALSE WHEN 'BOOLEAN' THEN FALSE WHEN 'NULL' THEN FALSE" +
        "   WHEN 'OBJECT' THEN coalesce(json_extract_string(json_extract(attributes_json, f.p), '$.type'), '') != 'int'" +
        "   ELSE json_type(json_extract(attributes_json, f.p)) IS NOT NULL END, FALSE))" +
        " OR (f.e AND resource_json IS NOT NULL AND coalesce(CASE json_type(json_extract(resource_json, f.p))" +
        "   WHEN 'VARCHAR' THEN FALSE WHEN 'BOOLEAN' THEN FALSE WHEN 'NULL' THEN FALSE" +
        "   WHEN 'OBJECT' THEN coalesce(json_extract_string(json_extract(resource_json, f.p), '$.type'), '') != 'int'" +
        "   ELSE json_type(json_extract(resource_json, f.p)) IS NOT NULL END, FALSE)))";

    private const string LogAliasDefiniteMatchBody =
        "((f.s AND l.session_id IS NOT NULL AND l.session_id = f.v)" +
        " OR (f.c AND ((l.attributes_json IS NOT NULL AND coalesce(json_type(json_extract(l.attributes_json, '$.\"gen_ai.conversation.id\"')) = 'VARCHAR' AND json_extract_string(l.attributes_json, '$.\"gen_ai.conversation.id\"') = f.v, FALSE))" +
        "   OR (l.resource_json IS NOT NULL AND coalesce(json_type(json_extract(l.resource_json, '$.\"gen_ai.conversation.id\"')) = 'VARCHAR' AND json_extract_string(l.resource_json, '$.\"gen_ai.conversation.id\"') = f.v, FALSE))))" +
        " OR (f.e AND l.attributes_json IS NOT NULL AND coalesce(CASE json_type(json_extract(l.attributes_json, f.p))" +
        "   WHEN 'VARCHAR' THEN json_extract_string(l.attributes_json, f.p) = f.v" +
        "   WHEN 'BOOLEAN' THEN (CASE WHEN TRY_CAST(json_extract(l.attributes_json, f.p) AS BOOLEAN) THEN 'true' ELSE 'false' END) = f.v" +
        "   WHEN 'OBJECT' THEN json_extract_string(json_extract(l.attributes_json, f.p), '$.type') = 'int'" +
        "     AND json_extract_string(json_extract(l.attributes_json, f.p), '$.value') = f.v" +
        "   ELSE FALSE END, FALSE))" +
        " OR (f.e AND l.resource_json IS NOT NULL AND coalesce(CASE json_type(json_extract(l.resource_json, f.p))" +
        "   WHEN 'VARCHAR' THEN json_extract_string(l.resource_json, f.p) = f.v" +
        "   WHEN 'BOOLEAN' THEN (CASE WHEN TRY_CAST(json_extract(l.resource_json, f.p) AS BOOLEAN) THEN 'true' ELSE 'false' END) = f.v" +
        "   WHEN 'OBJECT' THEN json_extract_string(json_extract(l.resource_json, f.p), '$.type') = 'int'" +
        "     AND json_extract_string(json_extract(l.resource_json, f.p), '$.value') = f.v" +
        "   ELSE FALSE END, FALSE)))";

    private const string LogAliasMaybeMatchBody =
        "(" + LogAliasDefiniteMatchBody +
        " OR NOT f.e" +
        " OR (f.e AND l.attributes_json IS NOT NULL AND coalesce(CASE json_type(json_extract(l.attributes_json, f.p))" +
        "   WHEN 'VARCHAR' THEN FALSE WHEN 'BOOLEAN' THEN FALSE WHEN 'NULL' THEN FALSE" +
        "   WHEN 'OBJECT' THEN coalesce(json_extract_string(json_extract(l.attributes_json, f.p), '$.type'), '') != 'int'" +
        "   ELSE json_type(json_extract(l.attributes_json, f.p)) IS NOT NULL END, FALSE))" +
        " OR (f.e AND l.resource_json IS NOT NULL AND coalesce(CASE json_type(json_extract(l.resource_json, f.p))" +
        "   WHEN 'VARCHAR' THEN FALSE WHEN 'BOOLEAN' THEN FALSE WHEN 'NULL' THEN FALSE" +
        "   WHEN 'OBJECT' THEN coalesce(json_extract_string(json_extract(l.resource_json, f.p), '$.type'), '') != 'int'" +
        "   ELSE json_type(json_extract(l.resource_json, f.p)) IS NOT NULL END, FALSE)))";

    private const string MetricDefiniteMatchBody =
        "((f.c AND ((attributes_json IS NOT NULL AND coalesce(json_type(json_extract(attributes_json, '$.\"gen_ai.conversation.id\"')) = 'VARCHAR' AND json_extract_string(attributes_json, '$.\"gen_ai.conversation.id\"') = f.v, FALSE))" +
        "   OR (resource_json IS NOT NULL AND coalesce(json_type(json_extract(resource_json, '$.\"gen_ai.conversation.id\"')) = 'VARCHAR' AND json_extract_string(resource_json, '$.\"gen_ai.conversation.id\"') = f.v, FALSE))))" +
        " OR (f.e AND attributes_json IS NOT NULL AND coalesce(CASE json_type(json_extract(attributes_json, f.p))" +
        "   WHEN 'VARCHAR' THEN json_extract_string(attributes_json, f.p) = f.v" +
        "   WHEN 'BOOLEAN' THEN (CASE WHEN TRY_CAST(json_extract(attributes_json, f.p) AS BOOLEAN) THEN 'true' ELSE 'false' END) = f.v" +
        "   WHEN 'OBJECT' THEN json_extract_string(json_extract(attributes_json, f.p), '$.type') = 'int'" +
        "     AND json_extract_string(json_extract(attributes_json, f.p), '$.value') = f.v" +
        "   ELSE FALSE END, FALSE))" +
        " OR (f.e AND resource_json IS NOT NULL AND coalesce(CASE json_type(json_extract(resource_json, f.p))" +
        "   WHEN 'VARCHAR' THEN json_extract_string(resource_json, f.p) = f.v" +
        "   WHEN 'BOOLEAN' THEN (CASE WHEN TRY_CAST(json_extract(resource_json, f.p) AS BOOLEAN) THEN 'true' ELSE 'false' END) = f.v" +
        "   WHEN 'OBJECT' THEN json_extract_string(json_extract(resource_json, f.p), '$.type') = 'int'" +
        "     AND json_extract_string(json_extract(resource_json, f.p), '$.value') = f.v" +
        "   ELSE FALSE END, FALSE)))";

    private const string MetricMaybeMatchBody =
        "(" + MetricDefiniteMatchBody +
        " OR NOT f.e" +
        " OR (f.e AND attributes_json IS NOT NULL AND coalesce(CASE json_type(json_extract(attributes_json, f.p))" +
        "   WHEN 'VARCHAR' THEN FALSE WHEN 'BOOLEAN' THEN FALSE WHEN 'NULL' THEN FALSE" +
        "   WHEN 'OBJECT' THEN coalesce(json_extract_string(json_extract(attributes_json, f.p), '$.type'), '') != 'int'" +
        "   ELSE json_type(json_extract(attributes_json, f.p)) IS NOT NULL END, FALSE))" +
        " OR (f.e AND resource_json IS NOT NULL AND coalesce(CASE json_type(json_extract(resource_json, f.p))" +
        "   WHEN 'VARCHAR' THEN FALSE WHEN 'BOOLEAN' THEN FALSE WHEN 'NULL' THEN FALSE" +
        "   WHEN 'OBJECT' THEN coalesce(json_extract_string(json_extract(resource_json, f.p), '$.type'), '') != 'int'" +
        "   ELSE json_type(json_extract(resource_json, f.p)) IS NOT NULL END, FALSE)))";

    private const string ResourceDefiniteMatchBody =
        "((f.c AND attributes_json IS NOT NULL AND coalesce(json_type(json_extract(attributes_json, '$.\"gen_ai.conversation.id\"')) = 'VARCHAR' AND json_extract_string(attributes_json, '$.\"gen_ai.conversation.id\"') = f.v, FALSE))" +
        " OR (f.e AND attributes_json IS NOT NULL AND coalesce(CASE json_type(json_extract(attributes_json, f.p))" +
        "   WHEN 'VARCHAR' THEN json_extract_string(attributes_json, f.p) = f.v" +
        "   WHEN 'BOOLEAN' THEN (CASE WHEN TRY_CAST(json_extract(attributes_json, f.p) AS BOOLEAN) THEN 'true' ELSE 'false' END) = f.v" +
        "   WHEN 'OBJECT' THEN json_extract_string(json_extract(attributes_json, f.p), '$.type') = 'int'" +
        "     AND json_extract_string(json_extract(attributes_json, f.p), '$.value') = f.v" +
        "   ELSE FALSE END, FALSE)))";

    private const string ResourceMaybeMatchBody =
        "(" + ResourceDefiniteMatchBody +
        " OR NOT f.e" +
        " OR (f.e AND attributes_json IS NOT NULL AND coalesce(CASE json_type(json_extract(attributes_json, f.p))" +
        "   WHEN 'VARCHAR' THEN FALSE WHEN 'BOOLEAN' THEN FALSE WHEN 'NULL' THEN FALSE" +
        "   WHEN 'OBJECT' THEN coalesce(json_extract_string(json_extract(attributes_json, f.p), '$.type'), '') != 'int'" +
        "   ELSE json_type(json_extract(attributes_json, f.p)) IS NOT NULL END, FALSE)))";

    internal const string RecordDefiniteP3 = "coalesce(list_bool_and(list_transform(from_json($3, " + FilterSchemaSql + "), lambda f: " + RecordDefiniteMatchBody + ")), FALSE)";
    internal const string RecordMaybeP3 = "coalesce(list_bool_and(list_transform(from_json($3, " + FilterSchemaSql + "), lambda f: " + RecordMaybeMatchBody + ")), FALSE)";
    internal const string MetricDefiniteP3 = "coalesce(list_bool_and(list_transform(from_json($3, " + FilterSchemaSql + "), lambda f: " + MetricDefiniteMatchBody + ")), FALSE)";
    internal const string MetricMaybeP3 = "coalesce(list_bool_and(list_transform(from_json($3, " + FilterSchemaSql + "), lambda f: " + MetricMaybeMatchBody + ")), FALSE)";
    private const string ResourceDefiniteP3 = "coalesce(list_bool_and(list_transform(from_json($3, " + FilterSchemaSql + "), lambda f: " + ResourceDefiniteMatchBody + ")), FALSE)";
    private const string ResourceMaybeP3 = "coalesce(list_bool_and(list_transform(from_json($3, " + FilterSchemaSql + "), lambda f: " + ResourceMaybeMatchBody + ")), FALSE)";
    private const string ResourceMaybeP4 = "coalesce(list_bool_and(list_transform(from_json($4, " + FilterSchemaSql + "), lambda f: " + ResourceMaybeMatchBody + ")), FALSE)";
    private const string LogAliasDefiniteP5 = "coalesce(list_bool_and(list_transform(from_json($5, " + FilterSchemaSql + "), lambda f: " + LogAliasDefiniteMatchBody + ")), FALSE)";
    private const string LogAliasMaybeP5 = "coalesce(list_bool_and(list_transform(from_json($5, " + FilterSchemaSql + "), lambda f: " + LogAliasMaybeMatchBody + ")), FALSE)";
    internal const string RecordDefiniteP5 = "coalesce(list_bool_and(list_transform(from_json($5, " + FilterSchemaSql + "), lambda f: " + RecordDefiniteMatchBody + ")), FALSE)";
    internal const string RecordMaybeP5 = "coalesce(list_bool_and(list_transform(from_json($5, " + FilterSchemaSql + "), lambda f: " + RecordMaybeMatchBody + ")), FALSE)";
    private const string RecordDefiniteP7 = "coalesce(list_bool_and(list_transform(from_json($7, " + FilterSchemaSql + "), lambda f: " + RecordDefiniteMatchBody + ")), FALSE)";
    private const string RecordDefiniteP9 = "coalesce(list_bool_and(list_transform(from_json($9, " + FilterSchemaSql + "), lambda f: " + RecordDefiniteMatchBody + ")), FALSE)";
    private const string RecordMaybeP9 = "coalesce(list_bool_and(list_transform(from_json($9, " + FilterSchemaSql + "), lambda f: " + RecordMaybeMatchBody + ")), FALSE)";

    internal const string SourcesSpansDefiniteSql =
        "SELECT coalesce(service_name, 'unknown'), max(greatest(start_time_unix_nano, end_time_unix_nano)) " +
        "FROM spans_at($1, $4) WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND greatest(start_time_unix_nano, end_time_unix_nano) <= $5 " +
        "AND " + RecordDefiniteP3 + " GROUP BY coalesce(service_name, 'unknown')";

    internal const string SourcesSpansAmbiguousSql =
        "SELECT coalesce(service_name, 'unknown'), greatest(start_time_unix_nano, end_time_unix_nano), attributes_json, resource_json, session_id " +
        "FROM spans_at($1, $4) WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND greatest(start_time_unix_nano, end_time_unix_nano) <= $5 " +
        "AND " + RecordMaybeP3 + " AND NOT " + RecordDefiniteP3;

    internal const string SourcesLogsDefiniteSql =
        "SELECT coalesce(service_name, 'unknown'), max(coalesce(nullif(received_time_unix_nano, 0), nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), 0)) " +
        "FROM logs_at($1, $4) WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND coalesce(nullif(received_time_unix_nano, 0), nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), 0) <= $5 " +
        "AND " + RecordDefiniteP3 + " GROUP BY coalesce(service_name, 'unknown')";

    internal const string SourcesLogsAmbiguousSql =
        "SELECT coalesce(service_name, 'unknown'), coalesce(nullif(received_time_unix_nano, 0), nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), 0), attributes_json, resource_json, session_id " +
        "FROM logs_at($1, $4) WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND coalesce(nullif(received_time_unix_nano, 0), nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), 0) <= $5 " +
        "AND " + RecordMaybeP3 + " AND NOT " + RecordDefiniteP3;

    internal const string SourcesMetricsDefiniteSql =
        "SELECT coalesce(service_name, 'unknown'), max(last_seen_unix_nano) " +
        "FROM metric_series_at($1, $4) WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND last_seen_unix_nano <= $5 " +
        "AND " + MetricDefiniteP3 + " GROUP BY coalesce(service_name, 'unknown')";

    internal const string SourcesMetricsAmbiguousSql =
        "SELECT coalesce(service_name, 'unknown'), last_seen_unix_nano, attributes_json, resource_json, CAST(NULL AS VARCHAR) " +
        "FROM metric_series_at($1, $4) WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) " +
        "AND last_seen_unix_nano <= $5 " +
        "AND " + MetricMaybeP3 + " AND NOT " + MetricDefiniteP3;

    internal const string SourcesResourcesDefiniteSql =
        "SELECT DISTINCT service_name FROM resource_observations_at($1, $4) " +
        "WHERE ($2 IS NULL OR service_name = $2) AND " + ResourceDefiniteP3;

    internal const string SourcesResourcesAmbiguousSql =
        "SELECT service_name, attributes_json FROM resource_observations_at($1, $4) " +
        "WHERE ($2 IS NULL OR service_name = $2) AND " + ResourceMaybeP3 +
        " AND NOT " + ResourceDefiniteP3;

    // Whether a log record carries an exception, as RecordedErrors.CarriesException decides it. Most records carry none, so
    // the key is looked for in the text before the attributes are parsed.
    private const string LogCarriesExceptionSql =
        "(coalesce(l.event_name = 'exception', FALSE)" +
        " OR CASE WHEN strpos(l.attributes_json, '\"exception.') > 0 THEN len(list_filter(" +
        "json_extract(l.attributes_json, ['$.\"exception.type\"', '$.\"exception.message\"']), lambda v: json_extract_string(v, '$') != '')) > 0" +
        " ELSE FALSE END" +
        " OR CASE WHEN l.event_name IS NULL AND strpos(l.attributes_json, '\"event.name\"') > 0" +
        " THEN coalesce(json_extract_string(l.attributes_json, '$.\"event.name\"') = 'exception', FALSE) ELSE FALSE END)";

    // How bad a record is: its severity number, or, where the sender gave none, what its severity text says. The names are
    // those of the OpenTelemetry logs data model and of its example mappings, and syslog's short forms; any other says nothing
    // (docs/specs/agent-tools.md, "What counts as an error"). The store keeps both columns as they were sent.
    internal const string LogSeveritySql =
        "(CASE WHEN l.severity_number > 0 THEN l.severity_number ELSE CASE upper(l.severity_text) " +
        "WHEN 'TRACE' THEN 1 WHEN 'FINEST' THEN 1 " +
        "WHEN 'DEBUG' THEN 5 WHEN 'VERBOSE' THEN 5 WHEN 'FINER' THEN 5 WHEN 'FINE' THEN 5 WHEN 'CONFIG' THEN 5 " +
        "WHEN 'INFO' THEN 9 WHEN 'INFORMATION' THEN 9 WHEN 'INFORMATIONAL' THEN 9 WHEN 'NOTICE' THEN 9 " +
        "WHEN 'WARN' THEN 13 WHEN 'WARNING' THEN 13 " +
        "WHEN 'ERROR' THEN 17 WHEN 'ERR' THEN 17 WHEN 'SEVERE' THEN 17 WHEN 'DPANIC' THEN 17 WHEN 'PANIC' THEN 17 WHEN 'ALERT' THEN 17 " +
        "WHEN 'FATAL' THEN 21 WHEN 'CRITICAL' THEN 21 WHEN 'CRIT' THEN 21 WHEN 'EMERGENCY' THEN 21 WHEN 'EMERG' THEN 21 " +
        "ELSE 0 END END)::UTINYINT";

    // DEBUG and TRACE (1 to 8): the program says that the exception is no problem.
    private const string LogIsAnErrorSql = "(" + LogSeveritySql + " NOT BETWEEN 1 AND 8 AND " + LogCarriesExceptionSql + ")";

    private const string LogWindowSql =
        "WHERE ($2 IS NULL OR l.service_name = $2) " +
        "AND coalesce(nullif(l.time_unix_nano, 0), nullif(l.observed_time_unix_nano, 0), l.received_time_unix_nano, 0) >= $3 " +
        "AND coalesce(nullif(l.time_unix_nano, 0), nullif(l.observed_time_unix_nano, 0), l.received_time_unix_nano, 0) < $4 ";

    // Of the attributes only those an error is told by leave the store: the stack traces of a whole window can be more than
    // the engine may hold.
    private const string LogExceptionAttributesSql =
        "json_object('event.name', json_extract(l.attributes_json, '$.\"event.name\"'), " +
        "'exception.type', json_extract(l.attributes_json, '$.\"exception.type\"'), " +
        "'exception.message', json_extract(l.attributes_json, '$.\"exception.message\"'), " +
        "'error.type', json_extract(l.attributes_json, '$.\"error.type\"'))";

    // Whom a caller called: client spans are named POST whoever that is, so a good call to one partner would else prove that a failed one
    // to another works again. Whoever answers a call has no partner here; its server.address is its own.
    private const string PartnerSql = "CASE WHEN kind IN (3, 4) THEN coalesce(json_extract_string(attributes_json, '$.\"" + ServerAttributes.Address +
        "\"'), json_extract_string(attributes_json, '$.\"" + OlderPartnerKey + "\"')) END";

    private const string PartnerOfLoggedSpanSql = "CASE WHEN s.kind IN (3, 4) THEN coalesce(json_extract_string(s.attributes_json, '$.\"" + ServerAttributes.Address +
        "\"'), json_extract_string(s.attributes_json, '$.\"" + OlderPartnerKey + "\"')) END";

#pragma warning disable CS0618 // An older key, read on purpose: programs still send it.
    private const string OlderPartnerKey = NetAttributes.PeerName;
#pragma warning restore CS0618

    internal const string ErrorsLogsUnfilteredSql =
        "SELECT l.trace_id, l.span_id, l.time_unix_nano, l.observed_time_unix_nano, l.received_time_unix_nano, " +
        "l.event_name, " + LogExceptionAttributesSql + ", s.name, l.service_name, l.scope_name, " + LogSeveritySql +
        ", s.start_time_unix_nano, s.status_code, " + PartnerOfLoggedSpanSql + " " +
        "FROM logs_at($1, $5) l LEFT JOIN spans_at($1, $5) s ON s.trace_id = l.trace_id AND s.span_id = l.span_id " +
        LogWindowSql + "AND " + LogIsAnErrorSql;

    internal const string ErrorsLogsFilteredSql =
        "SELECT l.trace_id, l.span_id, l.time_unix_nano, l.observed_time_unix_nano, l.received_time_unix_nano, " +
        "l.event_name, CASE WHEN " + LogAliasDefiniteP5 + " THEN " + LogExceptionAttributesSql + " ELSE l.attributes_json END, " +
        "s.name, l.service_name, l.scope_name, " + LogSeveritySql + ", s.start_time_unix_nano, s.status_code, " + PartnerOfLoggedSpanSql + ", " +
        LogAliasDefiniteP5 + " AS verified_in_sql, " +
        "CASE WHEN " + LogAliasDefiniteP5 + " THEN NULL ELSE l.session_id END, " +
        "CASE WHEN " + LogAliasDefiniteP5 + " THEN NULL ELSE l.resource_json END " +
        "FROM logs_at($1, $6) l LEFT JOIN spans_at($1, $6) s ON s.trace_id = l.trace_id AND s.span_id = l.span_id " +
        LogWindowSql + "AND " + LogIsAnErrorSql + " AND " + LogAliasMaybeP5;

    // What the records of a window come to, by service: how many there are, how many tell of an error, and how many of those
    // are lines at ERROR or above that carry no exception. errors_recent says with it what an answer without errors
    // rests on, and sources_status that a signal which is active is not all well. $5 is '[]' without filters; a record whose
    // match SQL cannot decide is read and decided by AttributeFilterMatcher, as in the statements above.
    private const string LogTellsOfAnErrorSql = "(" + LogSeveritySql + " >= 17 OR " + LogIsAnErrorSql + ")";

    private const string LogIsAnErrorLineSql = "(" + LogSeveritySql + " >= 17 AND NOT " + LogCarriesExceptionSql + ")";

    internal const string WindowLogsSql =
        "SELECT coalesce(l.service_name, 'unknown'), count(*), count(*) FILTER (WHERE " + LogTellsOfAnErrorSql + "), " +
        "count(*) FILTER (WHERE " + LogIsAnErrorLineSql + ") FROM logs_at($1, $6) l " + LogWindowSql +
        "AND ($5 = '[]' OR " + LogAliasDefiniteP5 + ") GROUP BY ALL";

    internal const string WindowLogsAmbiguousSql =
        "SELECT coalesce(l.service_name, 'unknown'), 1, " + LogTellsOfAnErrorSql + "::INT, " + LogIsAnErrorLineSql + "::INT, " +
        "l.attributes_json, l.resource_json, l.session_id FROM logs_at($1, $6) l " + LogWindowSql +
        "AND " + LogAliasMaybeP5 + " AND NOT " + LogAliasDefiniteP5;

    // Only spans that run during the window are read, not every span with an exception event since retention began.
    // Its error status counts at its start, or at its end when it began before the window; an exception event counts at its
    // own time and is looked for only on a span that runs during the window, so an event stamped outside its span's run
    // is not. The store refuses a span that ends before it starts since 1c9d135 (2026-11-16); such a span stored earlier
    // is not read here.
    private const string ErrorsSpansWindowSql =
        "WHERE ($2 IS NULL OR service_name = $2) AND start_time_unix_nano < $4 AND end_time_unix_nano >= $3 ";

    private const string ErrorsSpansCandidateSql =
        "(status_code = 2 OR (events_json IS NOT NULL AND strpos(events_json, '\"exception\"') > 0))";

    internal const string ErrorsSpansUnfilteredSql =
        "SELECT trace_id, span_id, name, start_time_unix_nano, end_time_unix_nano, status_code, attributes_json, events_json, service_name, " + PartnerSql + " " +
        "FROM spans_at($1, $5) " + ErrorsSpansWindowSql + "AND " + ErrorsSpansCandidateSql;

    internal const string ErrorsSpansFilteredSql =
        "SELECT trace_id, span_id, name, start_time_unix_nano, end_time_unix_nano, status_code, attributes_json, events_json, service_name, " + PartnerSql + ", " +
        RecordDefiniteP5 + " AS verified_in_sql, " +
        "CASE WHEN " + RecordDefiniteP5 + " THEN NULL ELSE session_id END, " +
        "CASE WHEN " + RecordDefiniteP5 + " THEN NULL ELSE resource_json END " +
        "FROM spans_at($1, $6) " + ErrorsSpansWindowSql + "AND " + ErrorsSpansCandidateSql + " AND " + RecordMaybeP5;

    // The same of the spans that run during the window; see WindowLogsSql. What the candidates above only may hold is decided
    // here: an event named exception, at its own time.
    private const string EventTimeSql =
        "coalesce(nullif(TRY_CAST(json_extract_string(e, '$.timeUnixNano') AS UBIGINT), 0), start_time_unix_nano)";

    private const string SpanTellsOfAnErrorSql =
        "(coalesce(status_code = 2, FALSE) OR CASE WHEN strpos(events_json, '\"exception\"') > 0 " +
        "THEN coalesce(len(list_filter(json_extract(events_json, '$[*]'), lambda e: json_extract_string(e, '$.name') = 'exception' " +
        "AND " + EventTimeSql + " >= $3 AND " + EventTimeSql + " < $4)), 0) > 0 ELSE FALSE END)";

    internal const string WindowSpansSql =
        "SELECT coalesce(service_name, 'unknown'), count(*), count(*) FILTER (WHERE " + SpanTellsOfAnErrorSql + "), 0 " +
        "FROM spans_at($1, $6) " + ErrorsSpansWindowSql + "AND ($5 = '[]' OR " + RecordDefiniteP5 + ") GROUP BY ALL";

    internal const string WindowSpansAmbiguousSql =
        "SELECT coalesce(service_name, 'unknown'), 1, " + SpanTellsOfAnErrorSql + "::INT, 0, " +
        "attributes_json, resource_json, session_id FROM spans_at($1, $6) " + ErrorsSpansWindowSql +
        "AND " + RecordMaybeP5 + " AND NOT " + RecordDefiniteP5;

    // What ran on both sides of a change, by the program, the name of the span and whom it called: $7 is the moment of the change, $8 the names an
    // error was recorded under. The start of an operation says which side it belongs to, because what began before the change ran the
    // program as it was.
    private const string AroundChangeWindowSql = ErrorsSpansWindowSql + "AND list_contains(from_json($8, '[\"VARCHAR\"]'), name) ";

    private const string NotFailedSql = "status_code IS DISTINCT FROM 2";

    internal const string SpansAroundChangeSql =
        "SELECT coalesce(service_name, 'unknown'), name, " + PartnerSql + ", count(*) FILTER (WHERE start_time_unix_nano < $7 AND " + NotFailedSql + "), " +
        "max(start_time_unix_nano) FILTER (WHERE start_time_unix_nano < $7 AND " + NotFailedSql + "), " +
        "count(*) FILTER (WHERE start_time_unix_nano >= $7), count(*) FILTER (WHERE start_time_unix_nano >= $7 AND " + NotFailedSql + ") " +
        "FROM spans_at($1, $6) " + AroundChangeWindowSql + "AND ($5 = '[]' OR " + RecordDefiniteP5 + ") GROUP BY ALL";

    internal const string SpansAroundChangeAmbiguousSql =
        "SELECT coalesce(service_name, 'unknown'), name, " + PartnerSql + ", (start_time_unix_nano < $7 AND " + NotFailedSql + ")::BIGINT, " +
        "CASE WHEN start_time_unix_nano < $7 AND " + NotFailedSql + " THEN start_time_unix_nano END, " +
        "(start_time_unix_nano >= $7)::BIGINT, (start_time_unix_nano >= $7 AND " + NotFailedSql + ")::BIGINT, " +
        "attributes_json, resource_json, session_id FROM spans_at($1, $6) " + AroundChangeWindowSql +
        "AND " + RecordMaybeP5 + " AND NOT " + RecordDefiniteP5;

    // A trace starts with its earliest span, so every span of a trace that starts in the window starts there or later:
    // the spans from the window's start ($3) on hold each such trace whole, and the per-trace work reads no earlier
    // span. Only the check whether a trace also has a span before the window, and so started before it and stays out
    // of the answer as it always did, reads the trace ids of earlier spans.
    // visible_spans is the first CTE of each statement that uses this: the spans its snapshot reads, named there
    // because the snapshot's number has another parameter position in each statement.
    private const string WindowTracesSql =
        "window_spans AS (" +
        "  SELECT trace_id, span_id, parent_span_id, name, start_time_unix_nano, end_time_unix_nano, status_code, " +
        "    service_name, session_id, attributes_json, resource_json " +
        "  FROM visible_spans WHERE start_time_unix_nano >= $3 AND start_time_unix_nano < $4" +
        "), started_before AS (" +
        "  SELECT DISTINCT trace_id FROM visible_spans WHERE start_time_unix_nano < $3 " +
        "    AND trace_id IN (SELECT trace_id FROM visible_spans WHERE start_time_unix_nano >= $3 AND start_time_unix_nano < $4)" +
        "), window_traces AS (" +
        "  SELECT * FROM window_spans w WHERE NOT EXISTS (SELECT 1 FROM started_before b WHERE b.trace_id = w.trace_id)" +
        ")";

    internal const string TracesSlowestHasAmbiguousSql =
        "SELECT EXISTS (SELECT 1 FROM spans_at($1, $6) WHERE start_time_unix_nano >= $4 AND start_time_unix_nano < $5 " +
        "AND ($2 IS NULL OR service_name = $2) AND " + RecordMaybeP3 + " AND NOT " + RecordDefiniteP3 + ")";

    internal const string TracesSlowestFilteredSql =
        "WITH visible_spans AS NOT MATERIALIZED (SELECT * FROM spans_at($1, $8)), " + WindowTracesSql +
        ", matching_traces AS (" +
        "  SELECT DISTINCT trace_id FROM window_traces WHERE ($2 IS NULL OR service_name = $2) AND " + RecordDefiniteP7 +
        "), trace_spans AS (" +
        "  SELECT s.trace_id, s.span_id, s.parent_span_id, s.name, s.start_time_unix_nano, s.end_time_unix_nano, s.status_code " +
        "  FROM window_traces s INNER JOIN matching_traces m ON m.trace_id = s.trace_id" +
        "), roots AS (" +
        "  SELECT s.trace_id, s.span_id, s.parent_span_id, s.name, s.start_time_unix_nano, s.end_time_unix_nano, s.status_code, " +
        "    CASE WHEN s.parent_span_id IS NULL THEN 0 " +
        "         WHEN NOT EXISTS (SELECT 1 FROM trace_spans p WHERE p.trace_id = s.trace_id AND p.span_id = s.parent_span_id) THEN 0 " +
        "         ELSE 1 END AS root_rank " +
        "  FROM trace_spans s" +
        "), per_trace AS (" +
        "  SELECT trace_id, arg_min(name, (root_rank, start_time_unix_nano, span_id)) AS root_name, " +
        "    min(start_time_unix_nano) AS trace_start, " +
        "    CASE WHEN max(end_time_unix_nano) > min(start_time_unix_nano) THEN max(end_time_unix_nano) - min(start_time_unix_nano) ELSE 0::UBIGINT END AS elapsed_ns, " +
        "    CASE WHEN bool_or(status_code = 2) THEN 'error' WHEN bool_or(status_code = 1) THEN 'ok' ELSE 'unset' END AS status, " +
        "    bool_and(parent_span_id IS NOT NULL) AND bool_or(root_rank = 0) AS root_missing, " +
        "    count(*) FILTER (WHERE parent_span_id IS NULL) AS root_count " +
        "  FROM roots GROUP BY trace_id" +
        "), filtered AS (" +
        "  SELECT trace_id, root_name, elapsed_ns, trace_start, status, root_missing, root_count FROM per_trace " +
        "  WHERE trace_start >= $3 AND trace_start < $4 AND ($5 IS NULL OR root_name = $5)" +
        ") SELECT trace_id, root_name, elapsed_ns, trace_start, status, count(*) OVER () AS matched_count, root_missing, root_count " +
        "FROM filtered ORDER BY elapsed_ns DESC, trace_id ASC LIMIT $6";

    internal const string TracesSlowestCandidatesSql =
        "WITH visible_spans AS NOT MATERIALIZED (SELECT * FROM spans_at($1, $6)), " + WindowTracesSql +
        ", candidate_traces AS (" +
        "  SELECT DISTINCT trace_id FROM window_traces WHERE ($2 IS NULL OR service_name = $2) AND " + RecordMaybeP5 +
        ") SELECT s.trace_id, s.span_id, s.parent_span_id, s.name, s.start_time_unix_nano, s.end_time_unix_nano, " +
        "s.status_code, s.service_name, s.session_id, s.attributes_json, s.resource_json " +
        "FROM window_traces s INNER JOIN candidate_traces c ON c.trace_id = s.trace_id";

    /// <summary>traces_slowest without attribute filters; the window's traces as in <see cref="WindowTracesSql" />.</summary>
    internal const string TracesSlowestSql = """
        WITH window_spans AS (
            SELECT trace_id, span_id, parent_span_id, name, start_time_unix_nano, end_time_unix_nano, status_code, service_name
            FROM spans_at($1, $7)
            WHERE start_time_unix_nano >= $3 AND start_time_unix_nano < $4
        ),
        started_before AS (
            SELECT DISTINCT trace_id
            FROM spans_at($1, $7)
            WHERE start_time_unix_nano < $3
              AND trace_id IN (SELECT trace_id FROM spans_at($1, $7) WHERE start_time_unix_nano >= $3 AND start_time_unix_nano < $4)
        ),
        trace_spans AS (
            SELECT * FROM window_spans w
            WHERE NOT EXISTS (SELECT 1 FROM started_before b WHERE b.trace_id = w.trace_id)
        ),
        roots AS (
            SELECT
                s.trace_id,
                s.span_id,
                s.parent_span_id,
                s.name,
                s.start_time_unix_nano,
                s.end_time_unix_nano,
                s.status_code,
                s.service_name,
                CASE
                    WHEN s.parent_span_id IS NULL THEN 0
                    WHEN NOT EXISTS (
                        SELECT 1 FROM trace_spans p
                        WHERE p.trace_id = s.trace_id AND p.span_id = s.parent_span_id
                    ) THEN 0
                    ELSE 1
                END AS root_rank
            FROM trace_spans s
        ),
        per_trace AS (
            SELECT
                trace_id,
                arg_min(name, (root_rank, start_time_unix_nano, span_id)) AS root_name,
                min(start_time_unix_nano) AS trace_start,
                CASE WHEN max(end_time_unix_nano) > min(start_time_unix_nano)
                     THEN max(end_time_unix_nano) - min(start_time_unix_nano)
                     ELSE 0::UBIGINT END AS elapsed_ns,
                CASE WHEN bool_or(status_code = 2) THEN 'error'
                     WHEN bool_or(status_code = 1) THEN 'ok'
                     ELSE 'unset' END AS status,
                bool_and(parent_span_id IS NOT NULL) AND bool_or(root_rank = 0) AS root_missing,
                count(*) FILTER (WHERE parent_span_id IS NULL) AS root_count,
                coalesce(bool_or($2 IS NULL OR service_name = $2), false) AS matches_service
            FROM roots
            GROUP BY trace_id
        ),
        filtered AS (
            SELECT trace_id, root_name, elapsed_ns, trace_start, status, root_missing, root_count
            FROM per_trace
            WHERE trace_start >= $3 AND trace_start < $4
              AND matches_service
              AND ($5 IS NULL OR root_name = $5)
        )
        SELECT
            trace_id,
            root_name,
            elapsed_ns,
            trace_start,
            status,
            count(*) OVER () AS matched_count,
            root_missing,
            root_count
        FROM filtered
        ORDER BY elapsed_ns DESC, trace_id ASC
        LIMIT $6
        """;

    private const string LogExceptionValueDefiniteP5 =
        "coalesce(CASE json_type(v)" +
        " WHEN 'VARCHAR' THEN strpos(json_extract_string(v, '$'), $5) > 0" +
        " WHEN 'BOOLEAN' THEN strpos(CASE WHEN TRY_CAST(v AS BOOLEAN) THEN 'true' ELSE 'false' END, $5) > 0" +
        " WHEN 'OBJECT' THEN json_extract_string(v, '$.type') = 'int' AND strpos(json_extract_string(v, '$.value'), $5) > 0" +
        " ELSE FALSE END, FALSE)";

    private const string LogExceptionValueAmbiguous =
        "coalesce(CASE json_type(v)" +
        " WHEN 'VARCHAR' THEN FALSE WHEN 'BOOLEAN' THEN FALSE WHEN 'NULL' THEN FALSE" +
        " WHEN 'OBJECT' THEN coalesce(json_extract_string(v, '$.type'), '') != 'int'" +
        " ELSE json_type(v) IS NOT NULL END, FALSE)";

    // True when exception.type is absent, JSON null, or empty string — matching RecordedErrors.Attribute(...) is null.
    private const string LogExceptionTypeAbsentSql =
        "coalesce(json_type(json_extract(l.attributes_json, '$.\"exception.type\"')) = 'NULL'" +
        " OR (json_type(json_extract(l.attributes_json, '$.\"exception.type\"')) = 'VARCHAR'" +
        "     AND json_extract_string(l.attributes_json, '$.\"exception.type\"') = ''), TRUE)";

    private const string LogErrorTypeExtractSql = "json_extract(l.attributes_json, '$.\"error.type\"')";

    // The text stands in the exception a record carries (using StoredAttributeJson.Text semantics for strings,
    // booleans, and typed int objects; other typed JSON values defer to C# verification), or in the fallback name
    // when exception.type is absent/empty (RecordedErrors.NameOfException).
    private const string LogExceptionDefiniteQuerySql =
        "(CASE WHEN strpos(l.attributes_json, '\"exception.') > 0 THEN len(list_filter(json_extract(l.attributes_json, " +
        "['$.\"exception.type\"', '$.\"exception.message\"', '$.\"exception.stacktrace\"']), " +
        "lambda v: " + LogExceptionValueDefiniteP5 + ")) > 0 ELSE FALSE END" +
        " OR CASE WHEN " + LogCarriesExceptionSql + " AND " + LogExceptionTypeAbsentSql +
        " THEN CASE WHEN coalesce(json_type(" + LogErrorTypeExtractSql + ") = 'NULL'" +
        "   OR (json_type(" + LogErrorTypeExtractSql + ") = 'VARCHAR'" +
        "       AND json_extract_string(l.attributes_json, '$.\"error.type\"') = ''), TRUE)" +
        " THEN strpos('exception', $5) > 0" +
        " ELSE coalesce(CASE json_type(" + LogErrorTypeExtractSql + ")" +
        "   WHEN 'VARCHAR' THEN strpos(json_extract_string(l.attributes_json, '$.\"error.type\"'), $5) > 0" +
        "   WHEN 'BOOLEAN' THEN strpos(CASE WHEN TRY_CAST(" + LogErrorTypeExtractSql + " AS BOOLEAN) THEN 'true' ELSE 'false' END, $5) > 0" +
        "   WHEN 'OBJECT' THEN json_extract_string(" + LogErrorTypeExtractSql + ", '$.type') = 'int'" +
        "     AND strpos(json_extract_string(" + LogErrorTypeExtractSql + ", '$.value'), $5) > 0" +
        "   ELSE FALSE END, FALSE) END ELSE FALSE END)";

    private const string LogExceptionAmbiguousQuerySql =
        "(CASE WHEN strpos(l.attributes_json, '\"exception.') > 0 THEN len(list_filter(json_extract(l.attributes_json, " +
        "['$.\"exception.type\"', '$.\"exception.message\"', '$.\"exception.stacktrace\"']), " +
        "lambda v: " + LogExceptionValueAmbiguous + ")) > 0 ELSE FALSE END" +
        " OR CASE WHEN " + LogCarriesExceptionSql + " AND " + LogExceptionTypeAbsentSql +
        " AND strpos(l.attributes_json, '\"error.type\"') > 0" +
        " THEN coalesce(CASE json_type(" + LogErrorTypeExtractSql + ")" +
        "   WHEN 'VARCHAR' THEN FALSE WHEN 'BOOLEAN' THEN FALSE WHEN 'NULL' THEN FALSE" +
        "   WHEN 'OBJECT' THEN coalesce(json_extract_string(" + LogErrorTypeExtractSql + ", '$.type'), '') != 'int'" +
        "   ELSE json_type(" + LogErrorTypeExtractSql + ") IS NOT NULL END, FALSE) ELSE FALSE END)";

    private const string LogExceptionSearchAttributesSql =
        "json_object('exception.type', json_extract(l.attributes_json, '$.\"exception.type\"'), " +
        "'exception.message', json_extract(l.attributes_json, '$.\"exception.message\"'), " +
        "'exception.stacktrace', json_extract(l.attributes_json, '$.\"exception.stacktrace\"'), " +
        "'error.type', json_extract(l.attributes_json, '$.\"error.type\"'))";

    private const string LogsSearchQueryDefiniteSql =
        "($5 IS NULL OR (body IS NOT NULL AND json_valid(body) AND json_type(body) = 'VARCHAR' AND strpos(json_extract_string(body, '$'), $5) > 0) OR " +
        LogExceptionDefiniteQuerySql + ")";

    // $5 the text or NULL, $6 the snapshot's number, $7 the lowest severity or NULL, $8 whether stack traces are asked for.
    // SQL has the last word on VARCHAR bodies and string/boolean/int exception attributes; any other stored JSON value
    // passes through as ambiguous (column 12 = FALSE) and is checked in C# with StoredAttributeJson.Text.
    private const string LogsSearchHitPrefixSql =
        "SELECT log_id, trace_id, span_id, time_unix_nano, observed_time_unix_nano, received_time_unix_nano, " +
        "severity_number, severity_text, body, ";

    private const string LogsSearchHitSuffixSql =
        ", CASE WHEN " + LogCarriesExceptionSql + " THEN " + LogExceptionAttributesSql + " END, " +
        "CASE WHEN $8 THEN json_extract(l.attributes_json, '$.\"exception.stacktrace\"') END, " +
        LogsSearchQueryDefiniteSql + ", " +
        "CASE WHEN NOT " + LogsSearchQueryDefiniteSql + " THEN " + LogExceptionSearchAttributesSql + " END";

    private const string LogsSearchHitWithServiceSql = LogsSearchHitPrefixSql + "service_name" + LogsSearchHitSuffixSql;
    private const string LogsSearchHitWithoutServiceSql = LogsSearchHitPrefixSql + "CAST(NULL AS VARCHAR)" + LogsSearchHitSuffixSql;

    private const string LogsSearchWindowSql =
        " FROM logs_at($1, $6) l " + LogWindowSql +
        "AND ($7 IS NULL OR " + LogSeveritySql + " >= $7) " +
        "AND ($5 IS NULL OR (body IS NOT NULL AND (NOT json_valid(body) OR json_type(body) != 'VARCHAR' OR strpos(json_extract_string(body, '$'), $5) > 0)) " +
        "OR " + LogExceptionDefiniteQuerySql + " OR " + LogExceptionAmbiguousQuerySql + ") ";

    private const string LogsSearchOrderSql =
        " ORDER BY coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0) DESC, log_id ASC";

    private const string LogsSearchUnfilteredTailSql =
        ", CASE WHEN $9 THEN l.attributes_json END" + LogsSearchWindowSql + LogsSearchOrderSql;

    private const string LogsSearchFilteredTailSql =
        ", " + RecordDefiniteP9 + " AS verified_in_sql, " +
        "CASE WHEN " + RecordDefiniteP9 + " THEN NULL ELSE session_id END, " +
        "CASE WHEN NOT $10 AND " + RecordDefiniteP9 + " THEN NULL ELSE attributes_json END, " +
        "CASE WHEN " + RecordDefiniteP9 + " THEN NULL ELSE resource_json END" +
        LogsSearchWindowSql + "AND " + RecordMaybeP9 + LogsSearchOrderSql;

    internal const string LogsSearchUnfilteredSql = LogsSearchHitWithServiceSql + LogsSearchUnfilteredTailSql;
    internal const string LogsSearchUnfilteredNoServiceSql = LogsSearchHitWithoutServiceSql + LogsSearchUnfilteredTailSql;
    internal const string LogsSearchFilteredSql = LogsSearchHitWithServiceSql + LogsSearchFilteredTailSql;
    internal const string LogsSearchFilteredNoServiceSql = LogsSearchHitWithoutServiceSql + LogsSearchFilteredTailSql;

    internal const string ChangesRecentUnfilteredSql =
        "SELECT " + ResourceObservationRow.SelectColumnList +
        " FROM resource_observations_at($1, $4) WHERE observed_unix_nano < $2" +
        " AND ($3 IS NULL OR service_name = $3)" +
        " ORDER BY service_name ASC, observed_unix_nano ASC, sequence_number ASC";

    internal const string ChangesRecentFilteredSql =
        "SELECT " + ResourceObservationRow.SelectColumnList +
        " FROM resource_observations_at($1, $5) WHERE observed_unix_nano < $2" +
        " AND ($3 IS NULL OR service_name = $3) AND " + ResourceMaybeP4 +
        " ORDER BY service_name ASC, observed_unix_nano ASC, sequence_number ASC";

    internal const string TracesGetSql =
        "SELECT " + SpanStorageRow.SelectColumnList +
        " FROM spans_at($1, $4) WHERE trace_id = $2 AND start_time_unix_nano < $3" +
        " ORDER BY start_time_unix_nano ASC, span_id ASC";

    internal sealed record SlowTraceSpanCandidate(
        string TraceId,
        string SpanId,
        string? ParentSpanId,
        string Name,
        ulong StartTimeUnixNano,
        ulong EndTimeUnixNano,
        byte StatusCode,
        string? ServiceName,
        string? SessionId,
        string? AttributesJson,
        string? ResourceJson);

    internal static WindowSpec SelectWindowSpec(AnalyticalQuery query) => query switch
    {
        SourcesStatusQuery q => q.Window,
        ErrorsRecentQuery q => q.Window,
        TracesSlowestQuery q => q.Window,
        LogsSearchQuery q => q.Window,
        ChangesRecentQuery q => q.Window,
        TracesGetQuery q => q.Window,
        SessionsSearchQuery q => q.Window,
        SessionsGetQuery q => q.Window,
        NamesSentQuery q => q.Window,
        InstrumentationStatusQuery q => q.Window,
        InterfacesStatusQuery q => q.Window,
        null => throw new UnreachableException()
    };

    /// <summary>The moment of the change a question names; only the two tools that compare what ran around one have it.</summary>
    internal static WindowSpec? SelectChangedAt(AnalyticalQuery query) => query switch
    {
        ErrorsRecentQuery q => q.ChangedAt,
        InterfacesStatusQuery q => q.ChangedAt,
        SourcesStatusQuery or TracesSlowestQuery or LogsSearchQuery or ChangesRecentQuery or TracesGetQuery or SessionsSearchQuery
            or SessionsGetQuery or NamesSentQuery or InstrumentationStatusQuery => null,
        null => throw new UnreachableException()
    };

    internal static string SelectLogsSearchSql(bool hasFilter, bool selectServiceFromSql) =>
        (hasFilter, selectServiceFromSql) switch
        {
            (true, true) => LogsSearchFilteredSql,
            (true, false) => LogsSearchFilteredNoServiceSql,
            (false, true) => LogsSearchUnfilteredSql,
            (false, false) => LogsSearchUnfilteredNoServiceSql
        };

    internal static Dictionary<string, ulong> ComputeWatermarks(
        IReadOnlyList<SignalWatermarkRow> signals, string? service)
    {
        var result = new Dictionary<string, ulong>(StringComparer.Ordinal);
        for (var i = 0; i < signals.Count; i++)
        {
            var row = signals[i];
            if (service is not null && row.ServiceName != service)
                continue;
            if (!result.TryGetValue(row.Signal, out var current) || row.WatermarkUnixNano > current)
                result[row.Signal] = row.WatermarkUnixNano;
        }

        return result;
    }

    internal static ulong SignalWindowEnd(ulong endNano, IReadOnlyDictionary<string, ulong> watermarks, string signal) =>
        watermarks.TryGetValue(signal, out var wm) ? Math.Min(endNano, wm) : endNano;

    internal static (List<SlowTraceCandidate> Traces, int MatchedCount) RankSlowTraceCandidates(
        IReadOnlyList<SlowTraceSpanCandidate> candidates,
        string? service,
        IReadOnlyList<QueryAttributeFilter> attributes,
        string? operation,
        int limit,
        ulong startNano,
        ulong tracesEnd)
    {
        var byTrace = new Dictionary<string, List<SlowTraceSpanCandidate>>(StringComparer.Ordinal);
        for (var i = 0; i < candidates.Count; i++)
        {
            var span = candidates[i];
            if (!byTrace.TryGetValue(span.TraceId, out var list))
            {
                list = [];
                byTrace[span.TraceId] = list;
            }

            list.Add(span);
        }

        var ranked = new List<SlowTraceCandidate>();
        foreach (var (_, list) in byTrace)
        {
            var matchedSpan = false;
            for (var i = 0; i < list.Count; i++)
            {
                var span = list[i];
                if ((service is null || span.ServiceName == service) &&
                    AttributeFilterMatcher.MatchesRecord(attributes, span.AttributesJson, span.ResourceJson,
                        span.SessionId))
                {
                    matchedSpan = true;
                    break;
                }
            }

            if (!matchedSpan)
                continue;

            list.Sort(static (left, right) =>
            {
                var cmp = left.StartTimeUnixNano.CompareTo(right.StartTimeUnixNano);
                return cmp != 0 ? cmp : string.CompareOrdinal(left.SpanId, right.SpanId);
            });
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var traceStart = ulong.MaxValue;
            var traceEnd = 0UL;
            var hasError = false;
            var hasOk = false;
            long rootCount = 0;
            for (var i = 0; i < list.Count; i++)
            {
                var span = list[i];
                ids.Add(span.SpanId);
                if (span.ParentSpanId is null) rootCount++;
                if (span.StartTimeUnixNano < traceStart) traceStart = span.StartTimeUnixNano;
                if (span.EndTimeUnixNano > traceEnd) traceEnd = span.EndTimeUnixNano;
                if (span.StatusCode == 2) hasError = true;
                else if (span.StatusCode == 1) hasOk = true;
            }

            if (traceStart < startNano || traceStart >= tracesEnd)
                continue;

            var root = list[0];
            var orphaned = false;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].ParentSpanId is null || !ids.Contains(list[i].ParentSpanId!))
                {
                    root = list[i];
                    orphaned = root.ParentSpanId is not null;
                    break;
                }
            }

            var rootMissing = orphaned && list.TrueForAll(static span => span.ParentSpanId is not null);

            if (operation is not null && root.Name != operation)
                continue;

            var elapsed = traceEnd > traceStart ? traceEnd - traceStart : 0UL;
            var status = hasError ? "error" : hasOk ? "ok" : "unset";
            ranked.Add(new SlowTraceCandidate(root.TraceId, root.Name, elapsed, traceStart, status, rootMissing,
                rootCount));
        }

        ranked.Sort(static (left, right) =>
        {
            var cmp = right.ElapsedNs.CompareTo(left.ElapsedNs);
            return cmp != 0 ? cmp : string.CompareOrdinal(left.TraceId, right.TraceId);
        });

        var matchedCount = ranked.Count;
        if (ranked.Count > limit)
            ranked.RemoveRange(limit, ranked.Count - limit);

        return (ranked, matchedCount);
    }

    internal static bool LogMatchesQuery(string query, string? bodyJson, bool carriesException,
        string? exceptionSearchJson)
    {
        if ((StoredAttributeJson.Text(StoredAttributeJson.Value(bodyJson)) ?? "")
            .Contains(query, StringComparison.Ordinal))
            return true;
        if (exceptionSearchJson is null)
            return false;
        var exceptionType = StoredAttributeJson.Text(StoredAttributeJson.Attribute(exceptionSearchJson, "exception.type"));
        if (exceptionType is { Length: > 0 } && exceptionType.Contains(query, StringComparison.Ordinal))
            return true;
        var exceptionMessage = StoredAttributeJson.Text(StoredAttributeJson.Attribute(exceptionSearchJson, "exception.message"));
        if (exceptionMessage is { Length: > 0 } && exceptionMessage.Contains(query, StringComparison.Ordinal))
            return true;
        var exceptionStacktrace = StoredAttributeJson.Text(StoredAttributeJson.Attribute(exceptionSearchJson, "exception.stacktrace"));
        if (exceptionStacktrace is { Length: > 0 } && exceptionStacktrace.Contains(query, StringComparison.Ordinal))
            return true;
        if (carriesException && string.IsNullOrEmpty(exceptionType))
        {
            var errorType = StoredAttributeJson.Text(StoredAttributeJson.Attribute(exceptionSearchJson, "error.type"));
            var name = errorType is { Length: > 0 } ? errorType : "exception";
            if (name.Contains(query, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
