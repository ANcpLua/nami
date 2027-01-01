using Nami.SemanticConventions;

namespace Nami.Collector.Storage;

/// <summary>
///     The call a trace made over and over, for the traces that stand in an answer of <c>traces_slowest</c>. What counts as the same call
///     and why is in docs/specs/agent-tools.md, "The same call, over and over"; the test oracle finds it a second time in loops.
///     <para>
///         Parameters: <c>$1</c> project, <c>$2</c> the trace ids as JSON, <c>$3</c> where the spans end that the answer may hold, <c>$4</c>
///         the snapshot's number.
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
            SELECT trace_id, span_id, coalesce(service_name, 'unknown') AS service, name, start_time_unix_nano AS started, end_time_unix_nano AS ended,
                nullif(concat({{CallNames.SentSql("", ServerAttributes.Address)}}, ':' || {{CallNames.SentSql("", ServerAttributes.Port)}}), '') AS server,
                {{CallNames.TargetSql("")}} AS target
            FROM spans_at($1, $4)
            WHERE trace_id IN (SELECT unnest(from_json($2, '["VARCHAR"]'))) AND start_time_unix_nano < $3 AND kind IN ({{InterfaceNames.Client}}, {{InterfaceNames.Producer}})
        ), placed AS (
            -- Calls at the same time cover their time once: each adds what lies behind the end of all that started before it.
            SELECT *, max(ended) OVER (PARTITION BY trace_id, service, name, server, target ORDER BY started, span_id
                ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS covered_to FROM calls
        ), counted AS (
            SELECT trace_id, service, name, server, target, count(*) AS calls,
                CAST(sum(CASE WHEN ended > greatest(started, coalesce(covered_to, 0)) THEN ended - greatest(started, coalesce(covered_to, 0)) ELSE 0 END) AS UBIGINT) AS covered
            FROM placed GROUP BY ALL HAVING count(*) >= {{Often}}
        )
        SELECT trace_id, service, name, server, left(target, {{MaxTargetLength}}), calls, covered FROM counted
        QUALIFY row_number() OVER (PARTITION BY trace_id ORDER BY covered DESC, calls DESC, service, name, server NULLS FIRST, target NULLS FIRST) = 1
        """;
}
