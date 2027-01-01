using Nami.Collector.Ingestion;

namespace Nami.Collector.Storage;

/// <summary>
///     Where programs sent numbers of people (<see cref="PersonalNumbers" />), told by what stands in their place. A record counts once for
///     a place and a kind, however many numbers it held there. docs/specs/agent-tools.md, "Numbers of people".
///     <para>
///         Parameters: <c>$1</c> project, <c>$2</c> service or NULL, <c>$3</c> and <c>$4</c> the window, <c>$5</c> the snapshot's number.
///     </para>
/// </summary>
internal static class PersonalNumbersSql
{
    /// <summary>The places that are no attribute; each has a space or is a single word no attribute key of the conventions has.</summary>
    internal const string Body = "log body", EventName = "log event name", SpanName = "span name", StatusMessage = "span status message", SpanEventName = "span event name";

    private const string Marked = "'" + PersonalNumbers.MarkerStart + "'";

    private const string KindsOf =
        $$"""
        found AS (
            SELECT DISTINCT service, record, place, unnest(regexp_extract_all(said, '\[REDACTED:([a-z_]+)\]', 1)) AS kind FROM said WHERE strpos(said, {{Marked}}) > 0
        )
        SELECT service, place, kind, count(*) FROM found
        WHERE kind IN ('{{PersonalNumbers.SocialSecurityNumber}}', '{{PersonalNumbers.Iban}}', '{{PersonalNumbers.PaymentCard}}') GROUP BY ALL
        """;

    internal const string LogsSql =
        $$"""
        WITH marked AS MATERIALIZED (
            SELECT coalesce(service_name, 'unknown') AS service, log_id AS record, body, event_name, attributes_json, resource_json FROM logs_at($1, $5)
            WHERE ($2 IS NULL OR service_name = $2) AND {{DuckDbStoreLogic.LogTimeSql}} >= $3 AND {{DuckDbStoreLogic.LogTimeSql}} < $4
                AND strpos(concat_ws(' ', body, event_name, attributes_json, resource_json), {{Marked}}) > 0
        ), said AS (
            SELECT service, record, '{{Body}}' AS place, CAST(body AS VARCHAR) AS said FROM marked
            UNION ALL SELECT service, record, '{{EventName}}', event_name FROM marked
            UNION ALL SELECT service, record, j.key, CAST(j.value AS VARCHAR) FROM marked, json_each(marked.attributes_json) j
            UNION ALL SELECT service, record, j.key, CAST(j.value AS VARCHAR) FROM marked, json_each(marked.resource_json) j
        ), {{KindsOf}}
        """;

    internal const string SpansSql =
        $$"""
        WITH marked AS MATERIALIZED (
            SELECT coalesce(service_name, 'unknown') AS service, trace_id || span_id AS record, name, status_message, attributes_json, resource_json, events_json FROM spans_at($1, $5)
            WHERE ($2 IS NULL OR service_name = $2) AND start_time_unix_nano < $4 AND end_time_unix_nano >= $3
                AND strpos(concat_ws(' ', name, status_message, attributes_json, resource_json, events_json), {{Marked}}) > 0
        ), event_items AS (
            SELECT service, record, unnest(json_extract(events_json, '$[*]')) AS item FROM marked WHERE events_json IS NOT NULL
        ), events AS (
            SELECT service, record, json_extract_string(item, '$.name') AS event_name, json_extract_string(item, '$.attributesJson') AS attributes_json FROM event_items
        ), said AS (
            SELECT service, record, '{{SpanName}}' AS place, name AS said FROM marked
            UNION ALL SELECT service, record, '{{StatusMessage}}', status_message FROM marked
            UNION ALL SELECT service, record, '{{SpanEventName}}', event_name FROM events
            UNION ALL SELECT service, record, j.key, CAST(j.value AS VARCHAR) FROM marked, json_each(marked.attributes_json) j
            UNION ALL SELECT service, record, j.key, CAST(j.value AS VARCHAR) FROM marked, json_each(marked.resource_json) j
            UNION ALL SELECT service, record, j.key, CAST(j.value AS VARCHAR) FROM events, json_each(events.attributes_json) j
        ), {{KindsOf}}
        """;
}
