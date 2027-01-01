using Nami.SemanticConventions;

namespace Nami.Collector.Storage;

/// <summary>
///     The statements of <c>interfaces_status</c>. One of them reads every operation nami keeps and gives a row for each interface: what
///     it did lately and before, since when it fails, how long it paused, how the latest failure reads and what the other end recorded.
///     What the numbers mean for the state of an interface is decided in C# (<c>InterfacesStatusTool</c>), and the test oracle counts them a
///     second time in loops over the stored rows.
///     <para>
///         Parameters: <c>$1</c> project, <c>$2</c> service or NULL, <c>$3</c> and <c>$4</c> the window, <c>$5</c> the filters as JSON
///         (<c>[]</c> without any), <c>$6</c> the snapshot's number, <c>$7</c> the moment of the question, <c>$8</c> the paths of the keys
///         to split by, <c>$9</c> the spans that match filters SQL cannot decide, <c>$10</c> the moment of a change or NULL.
///     </para>
/// </summary>
internal static class InterfacesSql
{
    /// <summary>The time a silence is compared with: a week, so that a weekend is held against a weekend.</summary>
    internal const ulong WeekNano = 7 * 24 * HourNano;

    internal const ulong HourNano = 3_600_000_000_000;

    internal const int MaxOtherSides = 5;

    internal const int MaxKeys = 5;

    /// <summary>What stands for the name of a span among the keys that hold a text.</summary>
    internal const string SpanName = "span.name";

    /// <summary>The longest message of an error an answer needs; a longer one is cut here, before it leaves the store.</summary>
    internal const int MaxMessageLength = 1024;

    private const string SpansSql =
        "WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2) AND start_time_unix_nano < $4 ";

    /// <summary>
    ///     The spans whose match with the filters SQL cannot decide: <see cref="AttributeFilterMatcher" /> does, and the other statements
    ///     get those that match. Its parameters are those of the main statement but for <c>$3</c>, the snapshot's number.
    /// </summary>
    internal const string UndecidedSql =
        "SELECT trace_id, span_id, attributes_json, resource_json, session_id FROM spans_at($1, $3) " + SpansSql +
        "AND " + DuckDbStoreLogic.RecordMaybeP5 + " AND NOT " + DuckDbStoreLogic.RecordDefiniteP5;

    /// <summary>How far back nami's spans reach: <c>$1</c> project, <c>$2</c> service or NULL, <c>$3</c> the snapshot's number.</summary>
    internal const string KeptSinceSql =
        "SELECT min(start_time_unix_nano) FROM spans_at($1, $3) WHERE ($2 IS NULL OR coalesce(service_name, 'unknown') = $2)";

    /// <summary>
    ///     Which keys of any span hold a text the question asks for, whatever its case, the spans that are no operation of an interface
    ///     included: <c>$3</c> the snapshot's number, <c>$6</c> the spans that match undecided filters, <c>$7</c> the texts, the others as
    ///     above. Each span is searched whole first; the keys come from the latest 1,000 that hold the text.
    /// </summary>
    internal static readonly string KeysOfNamesSql = $$"""
        WITH asked AS (
            SELECT unnest(from_json($7, '["VARCHAR"]')) AS asked
        ), searched AS (
            SELECT span_id, trace_id, start_time_unix_nano AS started, name, attributes_json, resource_json,
                lower(concat_ws(chr(10), name, array_to_string(json_extract_string(attributes_json, '$.*'), chr(10)),
                    array_to_string(json_extract_string(resource_json, '$.*'), chr(10)))) AS text
            FROM spans_at($1, $3) {{SpansSql}}
                AND ($5 = '[]' OR {{DuckDbStoreLogic.RecordDefiniteP5}} OR list_contains(from_json($6, '["VARCHAR"]'), trace_id || span_id))
        ), held AS (
            SELECT a.asked, s.* FROM asked a JOIN searched s ON contains(s.text, lower(a.asked))
            QUALIFY row_number() OVER (PARTITION BY a.asked ORDER BY s.started DESC, s.trace_id, s.span_id) <= 1000
        ), pairs AS (
            SELECT asked, '{{SpanName}}' AS key, name AS value FROM held
            UNION ALL SELECT asked, j.key, json_extract_string(j.value, '$') FROM held, json_each(held.attributes_json) j
            UNION ALL SELECT asked, j.key, json_extract_string(j.value, '$') FROM held, json_each(held.resource_json) j
        )
        SELECT asked, key FROM pairs WHERE contains(lower(value), lower(asked)) GROUP BY asked, key
        QUALIFY row_number() OVER (PARTITION BY asked ORDER BY count(*) DESC, key) <= {{MaxKeys}}
        ORDER BY asked, count(*) DESC, key
        """;

    // The span and log attributes that tell what an error was; the rest, stack traces above all, stays in the store.
    private static readonly string s_errorAttributes = Picked("f.attributes_json",
        [ErrorAttributes.Type, .. InterfaceNames.StatusCodes.SelectMany(InterfaceNames.KeysOf)]);

    private static readonly string[] s_exceptionKeys = [ExceptionAttributes.Type, ExceptionAttributes.Message, ErrorAttributes.Type];

    /// <summary>Every key an interface may be named by, each looked up once for a span: the whole list takes one reading of its JSON.</summary>
    private static readonly string[] s_keys =
    [
        .. InterfaceNames.Protocols.SelectMany(static protocol => (string[])[protocol.ToldBy, .. protocol.NamedBy]).Concat(InterfaceNames.OtherEnd)
            .SelectMany(InterfaceNames.KeysOf).Append(RpcServiceKey).Distinct(StringComparer.Ordinal)
    ];

#pragma warning disable CS0618 // An older gRPC client sends the service apart; today's method name holds both.
    private const string RpcServiceKey = RpcAttributes.Service;
#pragma warning restore CS0618

    internal static readonly string InterfacesStatusSql = $$"""
        WITH calls AS (
            SELECT coalesce(service_name, 'unknown') AS service, kind, name, trace_id, span_id, parent_span_id,
                start_time_unix_nano AS started, end_time_unix_nano AS ended, duration_ns AS took, status_code,
                CASE WHEN kind < 2 THEN attributes_json END AS own,
                json_extract_string(attributes_json, [{{string.Join(", ", s_keys.Select(static key => $"'{ValuePath(key)}', '{TextPath(key)}'"))}}]) AS a,
                list_transform(from_json($8, '["VARCHAR"]'), lambda p: CAST(coalesce(
                    json_extract(attributes_json, p), json_extract(resource_json, p)) AS VARCHAR)) AS split
            FROM spans_at($1, $6) {{SpansSql}} AND (kind BETWEEN 2 AND 5 OR (kind < 2 AND parent_span_id IS NULL))
                AND ($5 = '[]' OR {{DuckDbStoreLogic.RecordDefiniteP5}} OR list_contains(from_json($9, '["VARCHAR"]'), trace_id || span_id))
        ), told AS (
            SELECT *, CASE {{string.Concat(InterfaceNames.Protocols.Select(static (protocol, index) =>
                $"WHEN kind IN ({string.Join(", ", protocol.Kinds)}) AND {Value(protocol.ToldBy)} IS NOT NULL THEN {index + 1} "))}}ELSE 0 END AS protocol
            FROM calls
        ), logged AS (
            -- What the log records at ERROR or above say of the span they were written in; of several the latest.
            SELECT coalesce(l.service_name, 'unknown') AS service, l.trace_id, l.span_id,
                arg_max({{Picked("l.attributes_json", s_exceptionKeys)}}, ({{DuckDbStoreLogic.LogTimeSql}}, l.log_id)) AS exception,
                arg_max(left(coalesce(json_extract_string(l.body, '$'), ''), {{MaxMessageLength}}), ({{DuckDbStoreLogic.LogTimeSql}}, l.log_id)) AS body
            FROM logs_at($1, $6) l WHERE l.trace_id IS NOT NULL AND l.span_id IS NOT NULL AND {{DuckDbStoreLogic.LogSeveritySql}} >= 17
            GROUP BY coalesce(l.service_name, 'unknown'), l.trace_id, l.span_id
        ), judged AS (
            SELECT t.* EXCLUDE (a), CASE protocol {{string.Concat(InterfaceNames.Protocols.Select(static (protocol, index) =>
                $"WHEN {index + 1} THEN [{string.Join(", ", protocol.NamedBy.Select(NameValue))}] "))}}
                ELSE CASE WHEN kind IN (3, 4) THEN [name, {{string.Join(", ", InterfaceNames.OtherEnd.Select(NameValue))}}] ELSE [name] END END AS names,
                coalesce(status_code = 2, FALSE) OR l.span_id IS NOT NULL AS failed
            FROM told t LEFT JOIN logged l ON l.service = t.service AND l.trace_id = t.trace_id AND l.span_id = t.span_id
        ), keyed AS (
            SELECT *, hash(service, kind, protocol, names, split) AS interface FROM judged
        ), ordered AS (
            SELECT *, max(started) FILTER (NOT failed) OVER whole AS succeeded, max(started) OVER whole AS latest,
                max(ended) OVER whole AS latest_ended,
                max(started) FILTER (NOT failed AND started < $10::UBIGINT) OVER whole AS succeeded_before_change,
                started - lag(started) OVER (PARTITION BY interface ORDER BY started) AS pause
            FROM keyed WINDOW whole AS (PARTITION BY interface)
        ), placed AS (
            SELECT *, failed AND started > coalesce(succeeded, 0) AS in_run,
                failed AND started < $10::UBIGINT AND started > coalesce(succeeded_before_change, 0) AS in_run_before_change FROM ordered
        ), dated AS (
            -- Lately is the window, further back where the present failure began or where only the last operation is left.
            SELECT *, least($3, latest, min(started) FILTER (in_run) OVER (PARTITION BY interface)) AS lately,
                max(took) FILTER (failed AND started < $10::UBIGINT AND (started >= $3 OR in_run_before_change)) OVER (PARTITION BY interface) AS longest_failure FROM placed
        ), counted AS (
            SELECT interface, any_value(service) AS service, any_value(kind) AS kind, any_value(protocol) AS protocol,
                any_value(names) AS names, any_value(split) AS split, arg_max(name, (started, trace_id, span_id)) AS operation,
                min(lately) AS lately, min(started) AS first, max(started) AS latest, max(ended) AS ended,
                count(*) FILTER (started >= lately) AS recent, count(*) FILTER (started >= lately AND failed) AS recent_failed,
                count(*) AS operations, count(*) FILTER (failed) AS failed, count(*) FILTER (started >= $3 AND NOT failed) AS window_successes,
                max(succeeded) AS last_success, max(started) FILTER (failed) AS last_failure,
                min(started) FILTER (in_run) AS failing_since, count(*) FILTER (in_run) AS in_a_row,
                quantile_disc(took, [0.25, 0.5, 0.75, 1.0]) FILTER (started >= lately AND NOT failed) AS recent_took,
                quantile_disc(took, [0.25, 0.5, 0.75, 1.0]) FILTER (started < lately AND NOT failed) AS took_before,
                max(pause, 3) AS pauses, arg_max(trace_id, (started, trace_id, span_id)) AS latest_trace,
                count(*) FILTER (started + {{WeekNano}} > latest_ended AND started + {{WeekNano}} < $7) AS week_before,
                count(DISTINCT CASE WHEN started + {{WeekNano}} > latest_ended THEN (started + {{WeekNano}} - latest_ended) // {{HourNano}} END) FILTER (started + {{WeekNano}} > latest_ended AND started + {{WeekNano}} < $7) AS week_before_hours,
                arg_max(trace_id, (started, trace_id, span_id)) FILTER (failed) AS failed_trace,
                arg_max(span_id, (started, trace_id, span_id)) FILTER (failed) AS failed_span,
                count(*) FILTER (started >= $3 AND started < $10::UBIGINT) AS before_change,
                count(*) FILTER (started >= $3 AND started < $10::UBIGINT AND failed) AS failed_before_change,
                count(*) FILTER (in_run_before_change) AS in_a_row_before_change, min(started) FILTER (in_run_before_change) AS failing_before_change,
                count(*) FILTER (started >= $10::UBIGINT) AS after_change, count(*) FILTER (started >= $10::UBIGINT AND failed) AS failed_after_change,
                -- A failure of these would not have ended yet, if it took as long as the longest before the change.
                count(*) FILTER (started >= $10::UBIGINT AND NOT failed AND started + coalesce(longest_failure, 0) >= $4) AS too_recent
            FROM dated GROUP BY interface
        ), ends AS (
            SELECT s.trace_id, s.span_id, s.parent_span_id, s.kind, coalesce(s.service_name, 'unknown') AS service, s.duration_ns AS took,
                coalesce(s.status_code = 2, FALSE) OR l.span_id IS NOT NULL AS failed
            FROM spans_at($1, $6) s LEFT JOIN logged l ON l.service = coalesce(s.service_name, 'unknown') AND l.trace_id = s.trace_id AND l.span_id = s.span_id
            WHERE s.kind BETWEEN 2 AND 5 AND s.start_time_unix_nano < $4
        ), met AS (
            -- A call and what answered it: the server's span is a child of the client's, the consumer's of the producer's.
            SELECT d.interface, e.service, d.started >= d.lately AS recent, d.failed AS failed_here, bool_or(e.failed) AS failed, max(e.took) AS took
            FROM dated d JOIN ends e ON e.trace_id = d.trace_id AND e.parent_span_id = d.span_id AND e.kind = CASE d.kind WHEN 3 THEN 2 WHEN 4 THEN 5 END
            GROUP BY d.interface, e.service, d.trace_id, d.span_id, d.started >= d.lately, d.failed
            UNION ALL
            SELECT d.interface, e.service, d.started >= d.lately, d.failed, e.failed, e.took
            FROM dated d JOIN ends e ON e.trace_id = d.trace_id AND e.span_id = d.parent_span_id AND e.kind = CASE d.kind WHEN 2 THEN 3 WHEN 5 THEN 4 END
        ), sides AS (
            SELECT interface, service, count(*) FILTER (recent) AS operations, count(*) FILTER (recent AND failed) AS failed,
                count(*) FILTER (recent AND failed_here) AS failed_here, quantile_disc(took, 0.5) FILTER (recent) AS median
            FROM met GROUP BY interface, service
            QUALIFY row_number() OVER (PARTITION BY interface ORDER BY count(*) FILTER (recent) DESC, count(*) DESC, service) <= {{MaxOtherSides}}
        ), listed AS (
            SELECT interface, to_json(list({'service': service, 'operations': operations, 'failed': failed, 'failedHere': failed_here, 'medianNano': median}
                ORDER BY operations DESC, service)) AS sides
            FROM sides GROUP BY interface
        ), values_of AS (
            SELECT d.interface, j.key, count(*) AS carried, count(DISTINCT CAST(j.value AS VARCHAR)) AS different
            FROM dated d, json_each(d.own) j GROUP BY d.interface, j.key HAVING different >= 2 AND carried >= 2 * different
            QUALIFY row_number() OVER (PARTITION BY d.interface ORDER BY carried DESC, different DESC, j.key) <= {{MaxKeys}}
        ), varied AS (
            SELECT interface, list(key ORDER BY carried DESC, different DESC, key) AS keys FROM values_of GROUP BY interface
        )
        SELECT c.service, c.kind, c.protocol, CAST(to_json(c.names) AS VARCHAR), CAST(to_json(c.split) AS VARCHAR), c.operation,
            c.lately, c.first, c.latest, c.ended, c.recent, c.recent_failed, c.operations, c.failed, c.window_successes,
            c.last_success, c.last_failure, c.failing_since, c.in_a_row,
            CAST(to_json(c.recent_took) AS VARCHAR), CAST(to_json(c.took_before) AS VARCHAR), CAST(to_json(c.pauses) AS VARCHAR),
            c.week_before, c.week_before_hours, c.failed_trace, coalesce(f.status_code = 2, FALSE), f.status_message, {{s_errorAttributes}},
            {{Picked("json_extract_string(list_last(list_filter(json_extract(f.events_json, '$[*]'), lambda e: json_extract_string(e, '$.name') = 'exception')), '$.attributesJson')", s_exceptionKeys)}},
            l.exception, l.body, CAST(s.sides AS VARCHAR), c.latest_trace, CAST(to_json(v.keys) AS VARCHAR),
            c.before_change, c.failed_before_change, c.in_a_row_before_change, c.failing_before_change, c.after_change, c.failed_after_change, c.too_recent
        FROM counted c LEFT JOIN spans_at($1, $6) f ON f.trace_id = c.failed_trace AND f.span_id = c.failed_span
            LEFT JOIN logged l ON l.service = c.service AND l.trace_id = c.failed_trace AND l.span_id = c.failed_span
            LEFT JOIN listed s ON s.interface = c.interface
            LEFT JOIN varied v ON v.interface = c.interface
        """;

    // A stored number is an object with its text in value; every other text stands under the key itself.
    private static string TextPath(string key) => $"$.\"{key}\"";

    private static string ValuePath(string key) => TextPath(key) + ".value";

    private static string Value(string key) => "coalesce(" + string.Join(", ", InterfaceNames.KeysOf(key).Select(Found)) + ")";

    private static string Found(string key)
    {
        var index = Array.IndexOf(s_keys, key);
        return $"a[{(2 * index) + 1}], a[{(2 * index) + 2}]";
    }

    private static string NameValue(string key)
    {
        if (InterfaceNames.SpokenForBy(key) is { } other) return $"CASE WHEN {Value(other)} IS NULL THEN {Value(key)} END";
        if (key != RpcAttributes.Method) return Value(key);
        var service = $"coalesce({Found(RpcServiceKey)})";
        return $"CASE WHEN {service} IS NOT NULL AND strpos({Value(key)}, '/') = 0 THEN {service} || '/' || {Value(key)} ELSE {Value(key)} END";
    }

    private static string Picked(string json, IEnumerable<string> keys) =>
        "CAST(json_object(" + string.Join(", ", keys.Select(key => $"'{key}', json_extract({json}, '{TextPath(key)}')")) + ") AS VARCHAR)";
}
