using System.Collections.Frozen;
using DuckDB.NET.Data;

namespace Nami.Collector.Storage;

internal sealed partial class DuckDbStore
{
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
            countCmd.CommandText = DuckDbStoreLogic.SessionsEvidenceCountSql;
            AddParameters(countCmd, snapshot.ProjectId, snapshot.VisibleSequence);
            evidenceCount = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var filtersJson = attributes is { Count: > 0 }
            ? AttributeFilterMatcher.SerializeSqlFilters(attributes)
            : null;

        var logs = new List<SessionLogCandidate>();
        using (var cmd = connection.CreateCommand())
        {
            ConfigureSessionsSearchCommand(cmd, tx, DuckDbStoreLogic.SessionsSearchUnfilteredSql,
                DuckDbStoreLogic.SessionsSearchFilteredSql, snapshot, service, startNano, logsEnd, filtersJson);
            ReadSessionLogCandidates(cmd, logs, ct);
        }

        var spans = new List<SessionSpanCandidate>();
        using (var spanCmd = connection.CreateCommand())
        {
            ConfigureSessionsSearchCommand(spanCmd, tx, DuckDbStoreLogic.SessionsSearchSpansUnfilteredSql,
                DuckDbStoreLogic.SessionsSearchSpansFilteredSql, snapshot, service, startNano, tracesEnd, filtersJson);
            ReadSessionSpanCandidates(spanCmd, spans, ct);
        }

        var candidatesJson = DuckDbStoreLogic.SerializeCandidateSessionIdsJson(logs, spans);
        // Resolve whole-session source flags against the unfiltered snapshot watermarks so a lagging queried
        // service (for example service="heavy") still keeps telemetry_source parity with sessions_get.
        var claudeCodeSessionIds = ReadSessionIds(connection, tx, DuckDbStoreLogic.SessionsClaudeCodeIdsSql, snapshot,
            candidatesJson, sourceLogsEnd, ct);
        var genAiSessionIds = ReadSessionIds(connection, tx, DuckDbStoreLogic.SessionsGenAiIdsSql, snapshot,
            candidatesJson, sourceTracesEnd, ct);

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
            cmd.CommandText = DuckDbStoreLogic.SessionsGetLogsSql;
            AddParameters(cmd, snapshot.ProjectId, sessionId, logsEnd, snapshot.VisibleSequence);
            ReadSessionLogCandidates(cmd, sessionLogs, ct);
        }

        var sessionSpans = new List<SessionSpanCandidate>();
        using (var spanCmd = connection.CreateCommand())
        {
            spanCmd.Transaction = tx;
            spanCmd.CommandText = DuckDbStoreLogic.SessionsGetSpansSql;
            AddParameters(spanCmd, snapshot.ProjectId, sessionId, tracesEnd, snapshot.VisibleSequence);
            ReadSessionSpanCandidates(spanCmd, sessionSpans, ct);
        }

        return new SessionsGetQueryResult(snapshot, sessionLogs, sessionSpans);
    }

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
