using System.Collections.Frozen;
using DuckDB.NET.Data;
using Nami.Api.Contracts.Common;

namespace Nami.Collector.Storage;

internal sealed partial class DuckDbStore
{
    private const string SessionLogSelectColumns =
        "SELECT log_id, session_id, " +
        "coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0), " +
        "service_name, event_name, body, trace_id, span_id, attributes_json, resource_json ";

    private const string SessionsSearchUnfilteredSql =
        SessionLogSelectColumns +
        "FROM logs_at($1, $5) " +
        "WHERE session_id IS NOT NULL " +
        "AND ($2 IS NULL OR service_name = $2) " +
        "AND coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0) >= $3 " +
        "AND coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0) < $4";

    private const string SessionsSearchFilteredSql =
        SessionLogSelectColumns +
        "FROM logs_at($1, $6) " +
        "WHERE session_id IS NOT NULL " +
        "AND ($2 IS NULL OR service_name = $2) " +
        "AND coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0) >= $3 " +
        "AND coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0) < $4 " +
        "AND " + RecordMaybeP5;

    private const string SessionsGetLogsSql =
        SessionLogSelectColumns +
        "FROM logs_at($1, $4) " +
        "WHERE session_id = $2 " +
        "AND coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0) < $3";

    private const string SessionsExternalGateLogsSql =
        SessionLogSelectColumns +
        "FROM logs_at($1, $5) " +
        "WHERE session_id IS NOT NULL " +
        "AND session_id != $2 " +
        "AND coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0) >= $3 " +
        "AND coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0) < $4 " +
        "AND (event_name = 'tool_result' OR body = '\"claude_code.tool_result\"' " +
        "OR (attributes_json IS NOT NULL AND json_extract_string(attributes_json, '$.\"event.name\"') = 'tool_result')) " +
        "AND ((attributes_json IS NOT NULL AND json_extract_string(attributes_json, '$.\"vcs.ref.head.revision\"') IS NOT NULL) " +
        "OR (resource_json IS NOT NULL AND json_extract_string(resource_json, '$.\"vcs.ref.head.revision\"') IS NOT NULL))";

    private const string SessionsEvidenceCountSql =
        "SELECT (SELECT count(*) FROM logs_at($1, $2)) + (SELECT count(*) FROM spans_at($1, $2))";

    // Identifies which candidate session_ids (from window logs and spans) have at least one Claude Code
    // api_request/tool_result log visible up to logsEnd (independent of window start, service, or attribute filters),
    // matching BuildDetail's rule that Claude Code log sessions ignore their GenAI spans and naming their source.
    private const string SessionsClaudeCodeIdsSql =
        "SELECT DISTINCT l.session_id " +
        "FROM logs_at($1, $4) l " +
        "WHERE l.session_id IN (SELECT unnest(from_json($2, '[\"VARCHAR\"]'))) " +
        "AND coalesce(nullif(l.time_unix_nano, 0), nullif(l.observed_time_unix_nano, 0), l.received_time_unix_nano, 0) < $3 " +
        "AND (l.event_name IN ('api_request', 'tool_result') " +
        "OR (l.body IS NOT NULL AND (l.body IN ('\"claude_code.api_request\"', '\"claude_code.tool_result\"') " +
        "OR (json_valid(l.body) AND json_type(l.body) = 'VARCHAR' " +
        "AND json_extract_string(l.body, '$') IN ('claude_code.api_request', 'claude_code.tool_result')))) " +
        "OR (l.event_name IS NULL AND l.attributes_json IS NOT NULL " +
        "AND strpos(l.attributes_json, '\"event.name\"') > 0 " +
        "AND json_type(json_extract(l.attributes_json, '$.\"event.name\"')) = 'VARCHAR' " +
        "AND json_extract_string(l.attributes_json, '$.\"event.name\"') IN ('api_request', 'tool_result')))";

    private const string SessionSpanGenAiPredicate =
        "(nullif(s.gen_ai_operation_name, '') IS NOT NULL " +
        "OR s.gen_ai_input_tokens IS NOT NULL " +
        "OR s.gen_ai_output_tokens IS NOT NULL " +
        "OR s.gen_ai_cache_read_input_tokens IS NOT NULL " +
        "OR s.gen_ai_cache_write_input_tokens IS NOT NULL)";

    // Prefer span.session_id over gen_ai.conversation.id so Claude Code subagent spans (which carry the parent's
    // session.id alongside a distinct subagent gen_ai.conversation.id) roll into their parent session, while
    // standard GenAI spans without session.id (such as agy and Microsoft.Extensions.AI) resolve via conversation ID.
    private const string SessionSpanResolvedIdExpr =
        "coalesce(" +
        "nullif(s.session_id, ''), " +
        "CASE WHEN s.attributes_json IS NOT NULL " +
        "AND json_type(json_extract(s.attributes_json, '$.\"gen_ai.conversation.id\"')) = 'VARCHAR' " +
        "THEN nullif(json_extract_string(s.attributes_json, '$.\"gen_ai.conversation.id\"'), '') " +
        "ELSE NULL END)";

    // Identifies which candidate session_ids have at least one GenAI span visible up to tracesEnd (independent of
    // window start, service, or attribute filters), so a session read whole by sessions_get and one listed by
    // sessions_search name the same telemetry_source.
    private const string SessionsGenAiIdsSql =
        "SELECT DISTINCT " + SessionSpanResolvedIdExpr + " AS session_id " +
        "FROM spans_at($1, $4) s " +
        "WHERE s.start_time_unix_nano < $3 " +
        "AND " + SessionSpanGenAiPredicate + " " +
        "AND " + SessionSpanResolvedIdExpr + " IN (SELECT unnest(from_json($2, '[\"VARCHAR\"]')))";

    private const string SessionSpanCteColumns =
        "SELECT s.span_id, s.trace_id, " +
        SessionSpanResolvedIdExpr + " AS session_id, " +
        "s.start_time_unix_nano, s.end_time_unix_nano, s.duration_ns, s.status_code, s.status_message, " +
        "s.name, s.service_name, s.gen_ai_operation_name, s.gen_ai_request_model, s.gen_ai_response_model, " +
        "s.gen_ai_input_tokens, s.gen_ai_output_tokens, s.gen_ai_cache_read_input_tokens, " +
        "s.gen_ai_cache_write_input_tokens, s.attributes_json, s.resource_json ";

    private const string SessionSpanOuterColumns =
        "SELECT span_id, trace_id, session_id, start_time_unix_nano, end_time_unix_nano, duration_ns, " +
        "status_code, status_message, name, service_name, gen_ai_operation_name, gen_ai_request_model, " +
        "gen_ai_response_model, gen_ai_input_tokens, gen_ai_output_tokens, gen_ai_cache_read_input_tokens, " +
        "gen_ai_cache_write_input_tokens, attributes_json, resource_json ";

    private const string SessionSpanSearchTail =
        "WHERE ($2 IS NULL OR s.service_name = $2) " +
        "AND s.start_time_unix_nano >= $3 " +
        "AND s.start_time_unix_nano < $4 " +
        "AND " + SessionSpanGenAiPredicate +
        ") " +
        SessionSpanOuterColumns +
        "FROM session_spans " +
        "WHERE session_id IS NOT NULL";

    private const string SessionsSearchSpansUnfilteredSql =
        "WITH session_spans AS (" + SessionSpanCteColumns + "FROM spans_at($1, $5) s " + SessionSpanSearchTail;

    private const string SessionsSearchSpansFilteredSql =
        "WITH session_spans AS (" + SessionSpanCteColumns + "FROM spans_at($1, $6) s " + SessionSpanSearchTail +
        " AND " + RecordMaybeP5;

    private const string SessionsGetSpansSql =
        "WITH session_spans AS (" +
        SessionSpanCteColumns +
        "FROM spans_at($1, $4) s " +
        "WHERE s.start_time_unix_nano < $3 " +
        "AND " + SessionSpanGenAiPredicate +
        ") " +
        SessionSpanOuterColumns +
        "FROM session_spans " +
        "WHERE session_id = $2";

    private static SessionsSearchQueryResult RunSessionsSearchSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        IReadOnlyList<QueryAttributeFilter>? attributes,
        ulong startNano,
        ulong tracesEnd,
        ulong logsEnd,
        ulong sourceTracesEnd,
        ulong sourceLogsEnd,
        CancellationToken ct)
    {
        long evidenceCount;
        using (var countCmd = connection.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = SessionsEvidenceCountSql;
            AddParameters(countCmd, snapshot.ProjectId, snapshot.VisibleSequence);
            evidenceCount = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var filtersJson = attributes is { Count: > 0 }
            ? AttributeFilterMatcher.SerializeSqlFilters(attributes)
            : null;

        var logs = new List<SessionLogCandidate>();
        using (var cmd = connection.CreateCommand())
        {
            ConfigureSessionsSearchCommand(cmd, tx, SessionsSearchUnfilteredSql, SessionsSearchFilteredSql,
                snapshot, service, startNano, logsEnd, filtersJson);
            ReadSessionLogCandidates(cmd, logs, ct);
        }

        var spans = new List<SessionSpanCandidate>();
        using (var spanCmd = connection.CreateCommand())
        {
            ConfigureSessionsSearchCommand(spanCmd, tx, SessionsSearchSpansUnfilteredSql, SessionsSearchSpansFilteredSql,
                snapshot, service, startNano, tracesEnd, filtersJson);
            ReadSessionSpanCandidates(spanCmd, spans, ct);
        }

        var candidateIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < logs.Count; i++)
            candidateIds.Add(logs[i].SessionId);
        for (var i = 0; i < spans.Count; i++)
            candidateIds.Add(spans[i].SessionId);

        var candidatesJson = candidateIds.Count == 0 ? null : SerializeSessionIdsJson(candidateIds);
        // Resolve whole-session source flags against the unfiltered snapshot watermarks so a lagging queried
        // service (for example service="heavy") still keeps telemetry_source parity with sessions_get.
        var claudeCodeSessionIds = ReadSessionIds(connection, tx, SessionsClaudeCodeIdsSql, snapshot, candidatesJson,
            sourceLogsEnd, ct);
        var genAiSessionIds = ReadSessionIds(connection, tx, SessionsGenAiIdsSql, snapshot, candidatesJson,
            sourceTracesEnd, ct);

        return new SessionsSearchQueryResult(snapshot, logs, spans, claudeCodeSessionIds, genAiSessionIds,
            evidenceCount);
    }

    private static IReadOnlySet<string> ReadSessionIds(
        DuckDBConnection connection,
        DbTransaction tx,
        string sql,
        SnapshotHandle snapshot,
        string? candidatesJson,
        ulong end,
        CancellationToken ct)
    {
        if (candidatesJson is null)
            return FrozenSet<string>.Empty;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        AddParameters(cmd, snapshot.ProjectId, candidatesJson, end, snapshot.VisibleSequence);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (!reader.IsDBNull(0))
                ids.Add(reader.GetString(0));
        }

        return ids;
    }

    private static void ConfigureSessionsSearchCommand(
        DuckDBCommand cmd,
        DbTransaction tx,
        string unfilteredSql,
        string filteredSql,
        SnapshotHandle snapshot,
        string? service,
        ulong startNano,
        ulong signalEnd,
        string? filtersJson)
    {
        cmd.Transaction = tx;
        if (filtersJson is not null)
        {
            cmd.CommandText = filteredSql;
            AddParameters(cmd, snapshot.ProjectId, (object?)service ?? DBNull.Value, startNano, signalEnd,
                filtersJson, snapshot.VisibleSequence);
        }
        else
        {
            cmd.CommandText = unfilteredSql;
            AddParameters(cmd, snapshot.ProjectId, (object?)service ?? DBNull.Value, startNano, signalEnd,
                snapshot.VisibleSequence);
        }
    }

    private static SessionsGetQueryResult RunSessionsGetSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string sessionId,
        ulong tracesEnd,
        ulong logsEnd,
        CancellationToken ct)
    {
        var sessionLogs = new List<SessionLogCandidate>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = SessionsGetLogsSql;
            AddParameters(cmd, snapshot.ProjectId, sessionId, logsEnd, snapshot.VisibleSequence);
            ReadSessionLogCandidates(cmd, sessionLogs, ct);
        }

        var sessionSpans = new List<SessionSpanCandidate>();
        using (var spanCmd = connection.CreateCommand())
        {
            spanCmd.Transaction = tx;
            spanCmd.CommandText = SessionsGetSpansSql;
            AddParameters(spanCmd, snapshot.ProjectId, sessionId, tracesEnd, snapshot.VisibleSequence);
            ReadSessionSpanCandidates(spanCmd, sessionSpans, ct);
        }

        if (sessionLogs.Count == 0)
            return new SessionsGetQueryResult(snapshot, sessionLogs, [], sessionSpans);

        var earliestCommitCandidate = FindEarliestCommitCandidateTime(sessionLogs);
        if (earliestCommitCandidate is not { } minCommitTime)
            return new SessionsGetQueryResult(snapshot, sessionLogs, [], sessionSpans);

        var externalGateLogs = new List<SessionLogCandidate>();
        using (var external = connection.CreateCommand())
        {
            external.Transaction = tx;
            external.CommandText = SessionsExternalGateLogsSql;
            AddParameters(external, snapshot.ProjectId, sessionId, minCommitTime, logsEnd, snapshot.VisibleSequence);
            ReadSessionLogCandidates(external, externalGateLogs, ct);
        }

        return new SessionsGetQueryResult(snapshot, sessionLogs, externalGateLogs, sessionSpans);
    }

    private static string SerializeSessionIdsJson(HashSet<string> sessionIds)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var sessionId in sessionIds)
                writer.WriteStringValue(sessionId);
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static ulong? FindEarliestCommitCandidateTime(List<SessionLogCandidate> sessionLogs)
    {
        ulong? earliest = null;
        for (var i = 0; i < sessionLogs.Count; i++)
        {
            var log = sessionLogs[i];
            if (!MayHoldCommitRevision(log.AttributesJson) && !MayHoldCommitRevision(log.ResourceJson))
                continue;

            var time = log.EffectiveTimeUnixNano;
            if (earliest is null || time < earliest.Value)
                earliest = time;
        }

        return earliest;
    }

    private static bool MayHoldCommitRevision(string? json) =>
        json is not null &&
        (json.Contains("vcs.ref.head.revision", StringComparison.Ordinal) ||
         json.Contains("git_commit_id", StringComparison.Ordinal) ||
         json.Contains("\\u", StringComparison.Ordinal));

    private static void ReadSessionLogCandidates(DuckDBCommand cmd, List<SessionLogCandidate> target,
        CancellationToken ct)
    {
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            target.Add(new SessionLogCandidate(
                reader.GetString(0),
                reader.GetString(1),
                DuckDbValueReader.Read<ulong>(reader, 2, 0),
                DuckDbValueReader.ReadString(reader, 3),
                DuckDbValueReader.ReadString(reader, 4),
                DuckDbValueReader.ReadString(reader, 5),
                DuckDbValueReader.ReadString(reader, 6),
                DuckDbValueReader.ReadString(reader, 7),
                DuckDbValueReader.ReadString(reader, 8),
                DuckDbValueReader.ReadString(reader, 9)));
        }
    }

    private static void ReadSessionSpanCandidates(DuckDBCommand cmd, List<SessionSpanCandidate> target,
        CancellationToken ct)
    {
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            target.Add(new SessionSpanCandidate(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                DuckDbValueReader.Read<ulong>(reader, 3, 0),
                DuckDbValueReader.Read<ulong>(reader, 4, 0),
                DuckDbValueReader.Read<ulong>(reader, 5, 0),
                DuckDbValueReader.Read<byte>(reader, 6, 0),
                DuckDbValueReader.ReadString(reader, 7),
                reader.GetString(8),
                DuckDbValueReader.ReadString(reader, 9),
                DuckDbValueReader.ReadString(reader, 10),
                DuckDbValueReader.ReadString(reader, 11),
                DuckDbValueReader.ReadString(reader, 12),
                DuckDbValueReader.Read<long>(reader, 13),
                DuckDbValueReader.Read<long>(reader, 14),
                DuckDbValueReader.Read<long>(reader, 15),
                DuckDbValueReader.Read<long>(reader, 16),
                DuckDbValueReader.ReadString(reader, 17),
                DuckDbValueReader.ReadString(reader, 18)));
        }
    }
}
