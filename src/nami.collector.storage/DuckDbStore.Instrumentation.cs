using DuckDB.NET.Data;

namespace Nami.Collector.Storage;

/// <summary>Observed OTLP instrumentation scopes, telemetry SDKs, and signal activity for one service (<c>instrumentation_status</c>).</summary>
internal sealed partial class DuckDbStore
{
    internal const int MaxObservedResourceSdks = DuckDbStoreLogic.MaxObservedResourceSdks;

    private static InstrumentationStatusQueryResult RunInstrumentationStatusSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string service,
        string? signal,
        string? scopePrefix,
        IReadOnlyList<QueryAttributeFilter>? attributes,
        ulong startNano,
        ulong tracesEnd,
        ulong logsEnd,
        ulong endNano,
        CancellationToken ct)
    {
        var filters = attributes is { Count: > 0 } ? attributes : null;
        var filtersJson = filters is null ? "[]" : AttributeFilterMatcher.SerializeSqlFilters(filters);
        var includeTraces = signal is null or "traces";
        var includeMetrics = signal is null or "metrics";
        var includeLogs = signal is null or "logs";

        var scopes = new List<ObservedScopeCandidate>();
        var sdks = new Dictionary<ObservedSdkCandidate, ulong>();
        long examined = 0;

        if (includeTraces)
        {
            examined += ExecuteCount(connection, tx, DuckDbStoreLogic.InstrSpansCountSql, snapshot.ProjectId, service,
                snapshot.VisibleSequence, startNano, tracesEnd);
            var hasAmbiguous = filters is not null && ExecuteExists(connection, tx, DuckDbStoreLogic.InstrSpansHasAmbiguousSql,
                snapshot.ProjectId, service, filtersJson, snapshot.VisibleSequence, startNano, tracesEnd);
            if (hasAmbiguous)
                ReadCandidatesWithCSharpFilter(connection, tx, snapshot, service, filtersJson, filters, scopePrefix,
                    "traces", DuckDbStoreLogic.InstrSpansCandidatesSql, includeInstruments: false, resolveLogEventName: false,
                    startNano, tracesEnd, scopes, sdks, ct);
            else
                ReadSignalPureSql(connection, tx, snapshot, service, filtersJson, scopePrefix, "traces",
                    DuckDbStoreLogic.InstrSpansScopesSql, DuckDbStoreLogic.InstrSpansSdksSql, hasInstrumentCount: false,
                    startNano, tracesEnd, scopes, sdks, ct);
        }

        if (includeMetrics)
        {
            examined += ExecuteCount(connection, tx, DuckDbStoreLogic.InstrMetricsCountSql, snapshot.ProjectId, service,
                snapshot.VisibleSequence, startNano, endNano);
            var hasAmbiguous = filters is not null && ExecuteExists(connection, tx, DuckDbStoreLogic.InstrMetricsHasAmbiguousSql,
                snapshot.ProjectId, service, filtersJson, snapshot.VisibleSequence, startNano, endNano);
            if (hasAmbiguous)
                ReadCandidatesWithCSharpFilter(connection, tx, snapshot, service, filtersJson, filters, scopePrefix,
                    "metrics", DuckDbStoreLogic.InstrMetricsCandidatesSql, includeInstruments: true, resolveLogEventName: false,
                    startNano, endNano, scopes, sdks, ct);
            else
                ReadSignalPureSql(connection, tx, snapshot, service, filtersJson, scopePrefix, "metrics",
                    DuckDbStoreLogic.InstrMetricsScopesSql, DuckDbStoreLogic.InstrMetricsSdksSql, hasInstrumentCount: true,
                    startNano, endNano, scopes, sdks, ct);
        }

        if (includeLogs)
        {
            examined += ExecuteCount(connection, tx, DuckDbStoreLogic.InstrLogsCountSql, snapshot.ProjectId, service,
                snapshot.VisibleSequence, startNano, logsEnd);
            var hasAmbiguous = ExecuteExists(connection, tx, DuckDbStoreLogic.InstrLogsHasAmbiguousSql, snapshot.ProjectId, service,
                filtersJson, snapshot.VisibleSequence, startNano, logsEnd);
            if (hasAmbiguous)
                ReadCandidatesWithCSharpFilter(connection, tx, snapshot, service, filtersJson, filters, scopePrefix,
                    "logs", DuckDbStoreLogic.InstrLogsCandidatesSql, includeInstruments: false, resolveLogEventName: true,
                    startNano, logsEnd, scopes, sdks, ct);
            else
                ReadSignalPureSql(connection, tx, snapshot, service, filtersJson, scopePrefix, "logs",
                    DuckDbStoreLogic.InstrLogsScopesSql, DuckDbStoreLogic.InstrLogsSdksSql, hasInstrumentCount: false,
                    startNano, logsEnd, scopes, sdks, ct);
        }

        // The latest resource_observations_at row (< endNano): the build report of the service as it runs now, whatever
        // the window and filters, and the unfiltered SDK fallback only when zero records matched in the window (when
        // unfiltered, every window record matches, so examined == 0).
        BuildReportCandidate? buildReport = null;
        using (var latestCmd = connection.CreateCommand())
        {
            latestCmd.Transaction = (DuckDBTransaction)tx;
            latestCmd.CommandText = DuckDbStoreLogic.InstrLatestResourceObservationSql;
            AddParameters(latestCmd, snapshot.ProjectId, service, endNano, snapshot.VisibleSequence);
            using var reader = latestCmd.ExecuteReader();
            if (reader.Read())
            {
                var latestResource = DuckDbValueReader.ReadString(reader, 0);
                buildReport = DuckDbStoreLogic.ReadBuildReport(latestResource, DuckDbValueReader.Read<ulong>(reader, 1, 0));
                if (signal is null && filters is null && examined == 0 &&
                    DuckDbStoreLogic.TryExtractSdkFromResourceJson(latestResource) is { } sdk)
                    sdks.Observe(sdk, 0);
            }
        }

        List<SignalActivity>? filteredSignals = null;
        if (filters is not null)
        {
            var signalMax = new Dictionary<(string Service, string Signal), ulong>();
            void RecordSignal(string svc, string sig, ulong lastSeen) => RecordMaxSignal(signalMax, svc, sig, lastSeen);

            if (includeTraces)
                AggregateSignalQuery(connection, tx, snapshot, service, filtersJson, filters,
                    DuckDbStoreLogic.SourcesSpansDefiniteSql, DuckDbStoreLogic.SourcesSpansAmbiguousSql, "traces", tracesEnd,
                    RecordSignal, ct);
            if (includeLogs)
                AggregateSignalQuery(connection, tx, snapshot, service, filtersJson, filters,
                    DuckDbStoreLogic.SourcesLogsDefiniteSql, DuckDbStoreLogic.SourcesLogsAmbiguousSql, "logs", logsEnd,
                    RecordSignal, ct);
            if (includeMetrics)
                AggregateSignalQuery(connection, tx, snapshot, service, filtersJson, filters,
                    DuckDbStoreLogic.SourcesMetricsDefiniteSql, DuckDbStoreLogic.SourcesMetricsAmbiguousSql, "metrics", endNano,
                    RecordSignal, ct);

            filteredSignals = new List<SignalActivity>(signalMax.Count);
            foreach (var ((svc, sig), lastSeen) in signalMax)
                filteredSignals.Add(new SignalActivity(svc, sig, lastSeen));
        }

        var (orderedSdks, sdksTruncated) = DuckDbStoreLogic.OrderAndCapSdks(sdks);
        return new InstrumentationStatusQueryResult(snapshot, service, signal, scopePrefix, scopes, orderedSdks,
            sdksTruncated, examined, filteredSignals, buildReport);
    }

    private static void RecordMaxSignal(
        Dictionary<(string Service, string Signal), ulong> signalMax, string service, string signal, ulong lastSeen)
    {
        var key = (service, signal);
        if (!signalMax.TryGetValue(key, out var current) || lastSeen > current)
            signalMax[key] = lastSeen;
    }

    private static long ExecuteCount(
        DuckDBConnection connection, DbTransaction tx, string sql, string projectId, string service,
        ulong visibleSeq, ulong startNano, ulong endNano)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = (DuckDBTransaction)tx;
        cmd.CommandText = sql;
        AddParameters(cmd, projectId, service, visibleSeq, startNano, endNano);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static bool ExecuteExists(
        DuckDBConnection connection, DbTransaction tx, string sql, string projectId, string service,
        string filtersJson, ulong visibleSeq, ulong startNano, ulong endNano)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = (DuckDBTransaction)tx;
        cmd.CommandText = sql;
        AddParameters(cmd, projectId, service, filtersJson, visibleSeq, startNano, endNano);
        return cmd.ExecuteScalar() is true;
    }

    private static void ReadSignalPureSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string service,
        string filtersJson,
        string? scopePrefix,
        string signal,
        string scopesSql,
        string sdksSql,
        bool hasInstrumentCount,
        ulong startNano,
        ulong endNano,
        List<ObservedScopeCandidate> scopes,
        Dictionary<ObservedSdkCandidate, ulong> sdks,
        CancellationToken ct)
    {
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = (DuckDBTransaction)tx;
            cmd.CommandText = scopesSql;
            AddParameters(cmd, snapshot.ProjectId, service, filtersJson, snapshot.VisibleSequence, startNano, endNano,
                (object?)scopePrefix ?? DBNull.Value);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var scopeName = DuckDbValueReader.ReadString(reader, 0);
                var scopeVersion = DuckDbValueReader.ReadString(reader, 1);
                var scopeSchemaUrl = DuckDbValueReader.ReadString(reader, 2);
                var recordCount = reader.GetInt64(3);
                long? instrumentCount = hasInstrumentCount ? reader.GetInt64(4) : null;
                var lastSeenCol = hasInstrumentCount ? 5 : 4;
                var sampleCol = hasInstrumentCount ? 6 : 5;
                var lastSeen = DuckDbValueReader.Read<ulong>(reader, lastSeenCol, 0);
                var sampleNames = DuckDbStoreLogic.ParseSampleNamesJson(DuckDbValueReader.ReadString(reader, sampleCol));
                scopes.Add(new ObservedScopeCandidate(signal, scopeName, scopeVersion, scopeSchemaUrl, recordCount,
                    instrumentCount, lastSeen, sampleNames));
            }
        }

        using (var sdkCmd = connection.CreateCommand())
        {
            sdkCmd.Transaction = (DuckDBTransaction)tx;
            sdkCmd.CommandText = sdksSql;
            AddParameters(sdkCmd, snapshot.ProjectId, service, filtersJson, snapshot.VisibleSequence, startNano, endNano);
            using var reader = sdkCmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var sdk = DuckDbStoreLogic.CreateObservedSdkFromRawJson(
                    DuckDbValueReader.ReadString(reader, 0),
                    DuckDbValueReader.ReadString(reader, 1),
                    DuckDbValueReader.ReadString(reader, 2),
                    DuckDbValueReader.ReadString(reader, 3));
                if (sdk is not null)
                    sdks.Observe(sdk, DuckDbValueReader.Read<ulong>(reader, 4, 0));
            }
        }
    }

    private static void ReadCandidatesWithCSharpFilter(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string service,
        string filtersJson,
        IReadOnlyList<QueryAttributeFilter>? filters,
        string? scopePrefix,
        string signal,
        string candidatesSql,
        bool includeInstruments,
        bool resolveLogEventName,
        ulong startNano,
        ulong signalEnd,
        List<ObservedScopeCandidate> scopes,
        Dictionary<ObservedSdkCandidate, ulong> sdks,
        CancellationToken ct)
    {
        var candidates = new List<DuckDbStoreLogic.InstrumentationRecordCandidate>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = (DuckDBTransaction)tx;
            cmd.CommandText = candidatesSql;
            AddParameters(cmd, snapshot.ProjectId, service, filtersJson, snapshot.VisibleSequence, startNano, signalEnd);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                candidates.Add(new DuckDbStoreLogic.InstrumentationRecordCandidate(
                    DuckDbValueReader.ReadString(reader, 0),
                    DuckDbValueReader.ReadString(reader, 1),
                    DuckDbValueReader.ReadString(reader, 2),
                    DuckDbValueReader.Read<ulong>(reader, 3, 0),
                    DuckDbValueReader.ReadString(reader, 4),
                    includeInstruments ? DuckDbValueReader.ReadString(reader, 5) : null,
                    DuckDbValueReader.ReadString(reader, 6),
                    DuckDbValueReader.ReadString(reader, 7),
                    DuckDbValueReader.ReadString(reader, 8)));
            }
        }

        var (matchedScopes, matchedSdks) = DuckDbStoreLogic.AggregateInstrumentationCandidates(
            signal, candidates, filters, scopePrefix, includeInstruments, resolveLogEventName);
        scopes.AddRange(matchedScopes);
        foreach (var (sdk, seen) in matchedSdks)
            sdks.Observe(sdk, seen);
    }

    internal static ObservedSdkCandidate? TryExtractSdkFromResourceJson(string? resourceJson) =>
        DuckDbStoreLogic.TryExtractSdkFromResourceJson(resourceJson);

    internal static BuildReportCandidate? ReadBuildReport(string? resourceJson, ulong observedUnixNano) =>
        DuckDbStoreLogic.ReadBuildReport(resourceJson, observedUnixNano);

    internal static (IReadOnlyList<ObservedSdkCandidate> Sdks, bool Truncated) OrderAndCapSdks(
        IReadOnlyDictionary<ObservedSdkCandidate, ulong> sdks) =>
        DuckDbStoreLogic.OrderAndCapSdks(sdks);

    internal static int CompareOrdinalNullsLast(string? left, string? right) =>
        DuckDbStoreLogic.CompareOrdinalNullsLast(left, right);
}
