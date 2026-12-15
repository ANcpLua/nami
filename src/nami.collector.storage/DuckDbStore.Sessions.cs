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

    private const string SessionsEvidenceCountSql = "SELECT count(*) FROM logs_at($1, $2)";

    private static SessionsSearchQueryResult RunSessionsSearchSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        IReadOnlyList<AttributeFilter>? attributes,
        ulong startNano,
        ulong logsEnd,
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

        var logs = new List<SessionLogCandidate>();

        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        if (attributes is { Count: > 0 })
        {
            cmd.CommandText = SessionsSearchFilteredSql;
            AddParameters(cmd, snapshot.ProjectId, (object?)service ?? DBNull.Value, startNano, logsEnd,
                AttributeFilterMatcher.SerializeSqlFilters(attributes), snapshot.VisibleSequence);
        }
        else
        {
            cmd.CommandText = SessionsSearchUnfilteredSql;
            AddParameters(cmd, snapshot.ProjectId, (object?)service ?? DBNull.Value, startNano, logsEnd,
                snapshot.VisibleSequence);
        }

        ReadSessionLogCandidates(cmd, logs, ct);
        return new SessionsSearchQueryResult(snapshot, logs, evidenceCount);
    }

    private static SessionsGetQueryResult RunSessionsGetSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string sessionId,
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

        if (sessionLogs.Count == 0)
            return new SessionsGetQueryResult(snapshot, sessionLogs, []);

        var earliestCommitCandidate = FindEarliestCommitCandidateTime(sessionLogs);
        if (earliestCommitCandidate is not { } minCommitTime)
            return new SessionsGetQueryResult(snapshot, sessionLogs, []);

        var externalGateLogs = new List<SessionLogCandidate>();
        using (var external = connection.CreateCommand())
        {
            external.Transaction = tx;
            external.CommandText = SessionsExternalGateLogsSql;
            AddParameters(external, snapshot.ProjectId, sessionId, minCommitTime, logsEnd, snapshot.VisibleSequence);
            ReadSessionLogCandidates(external, externalGateLogs, ct);
        }

        return new SessionsGetQueryResult(snapshot, sessionLogs, externalGateLogs);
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
}
