using Nami.SemanticConventions;

namespace Nami.Collector.Storage;

/// <summary>
///     The call a trace made over and over, for the traces that stand in an answer of <c>traces_slowest</c>. What counts as the same call
///     and why is in docs/specs/agent-tools.md, "The same call, over and over"; the test oracle finds it a second time in loops.
///     <para>
///         Parameters: <c>$1</c> project, <c>$2</c> the trace ids as JSON, <c>$3</c> and <c>$4</c> the window in which the traces of the
///         answer began, <c>$5</c> the snapshot's number.
///     </para>
/// </summary>
internal static class RepeatedCallsSql
{
    /// <summary>Fewer calls than this cost little, and a page that asks for its five parts is no loop.</summary>
    internal const int Often = 10;

    internal const int MaxTargetLength = 512;

    /// <summary>One row for a trace at most: of the calls it made often enough, those that took the most of its time.</summary>
    internal static readonly string RepeatedCallsOfTracesSql = $$"""
        WITH calls AS (
            SELECT trace_id, span_id, parent_span_id, coalesce(service_name, 'unknown') AS service, name, coalesce(status_code = 2, FALSE) AS failed,
                 start_time_unix_nano AS started, end_time_unix_nano AS ended,
                nullif(concat({{CallNames.SentSql("", ServerAttributes.Address)}}, ':' || {{CallNames.SentSql("", ServerAttributes.Port)}}), '') AS server,
                {{CallNames.TargetSql("")}} AS target
            FROM spans_at($1, $5)
            WHERE trace_id IN (SELECT unnest(from_json($2, '["VARCHAR"]'))) AND start_time_unix_nano >= $3 AND start_time_unix_nano < $4
                AND kind IN ({{InterfaceNames.Client}}, {{InterfaceNames.Producer}})
        ), made AS (
            -- Two libraries may record one call, a data mapper and the driver under it: then one span stands in the other and asks the same.
            SELECT c.* FROM calls c LEFT JOIN calls p ON p.trace_id = c.trace_id AND p.span_id = c.parent_span_id AND p.target = c.target WHERE p.span_id IS NULL
        ), placed AS (
            -- Calls at the same time cover their time once: each adds what lies behind the end of all that started before it.
            SELECT *, max(ended) OVER (PARTITION BY trace_id, service, name, server, target ORDER BY started, span_id
                ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS covered_to FROM made
        ), counted AS (
            SELECT trace_id, service, name, server, target, count(*) AS calls, count(*) FILTER (failed) AS failed,
                CAST(sum(CASE WHEN ended > greatest(started, coalesce(covered_to, 0)) THEN ended - greatest(started, coalesce(covered_to, 0)) ELSE 0 END) AS UBIGINT) AS covered
            FROM placed GROUP BY ALL HAVING count(*) >= {{Often}}
        )
        SELECT trace_id, service, name, server, left(target, {{MaxTargetLength}}), calls, covered, failed FROM counted
        QUALIFY row_number() OVER (PARTITION BY trace_id ORDER BY covered DESC, calls DESC, service, name, server NULLS FIRST, target NULLS FIRST) = 1
        """;
}
