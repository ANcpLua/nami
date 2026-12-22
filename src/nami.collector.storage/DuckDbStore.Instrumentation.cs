using DuckDB.NET.Data;
using Nami.Api.Contracts.Common;
using Nami.SemanticConventions;

namespace Nami.Collector.Storage;

/// <summary>Observed OTLP instrumentation scopes, telemetry SDKs, and signal activity for one service (<c>instrumentation_status</c>).</summary>
internal sealed partial class DuckDbStore
{
    internal const int MaxObservedResourceSdks = 16;

    private const string InstrSpansWindow =
        "FROM spans_at($1, $4) WHERE coalesce(service_name, 'unknown') = $2 " +
        "AND start_time_unix_nano >= $5 AND start_time_unix_nano < $6 ";

    private const string InstrLogsWindow =
        "FROM logs_at($1, $4) WHERE coalesce(service_name, 'unknown') = $2 " +
        "AND " + LogTimeSql + " >= $5 AND " + LogTimeSql + " < $6 ";

    private const string InstrMetricsWindow =
        "FROM metric_series_at($1, $4) WHERE coalesce(service_name, 'unknown') = $2 " +
        "AND last_seen_unix_nano >= $5 AND last_seen_unix_nano < $6 ";

    private const string InstrSpansCountSql =
        "SELECT count(*) FROM spans_at($1, $3) WHERE coalesce(service_name, 'unknown') = $2 " +
        "AND start_time_unix_nano >= $4 AND start_time_unix_nano < $5";

    private const string InstrLogsCountSql =
        "SELECT count(*) FROM logs_at($1, $3) WHERE coalesce(service_name, 'unknown') = $2 " +
        "AND " + LogTimeSql + " >= $4 AND " + LogTimeSql + " < $5";

    private const string InstrMetricsCountSql =
        "SELECT count(*) FROM metric_series_at($1, $3) WHERE coalesce(service_name, 'unknown') = $2 " +
        "AND last_seen_unix_nano >= $4 AND last_seen_unix_nano < $5";

    private const string LogEventNameTypeExpr = "json_type(json_extract(attributes_json, '$.\"event.name\"'))";

    private const string LogHasExoticEventName =
        "(event_name IS NULL AND attributes_json IS NOT NULL AND " + LogEventNameTypeExpr + " IS NOT NULL " +
        "AND " + LogEventNameTypeExpr + " NOT IN ('VARCHAR', 'BOOLEAN', 'NULL') " +
        "AND NOT (" + LogEventNameTypeExpr +
        " = 'OBJECT' AND coalesce(json_extract_string(json_extract(attributes_json, '$.\"event.name\"'), '$.type'), '') = 'int'))";

    private const string EffectiveLogEventNameSql =
        "CASE WHEN event_name IS NOT NULL THEN event_name " +
        "WHEN attributes_json IS NOT NULL THEN " +
        "  CASE " + LogEventNameTypeExpr +
        "    WHEN 'VARCHAR' THEN json_extract_string(attributes_json, '$.\"event.name\"') " +
        "    WHEN 'BOOLEAN' THEN CASE WHEN TRY_CAST(json_extract(attributes_json, '$.\"event.name\"') AS BOOLEAN) THEN 'true' ELSE 'false' END " +
        "    WHEN 'OBJECT' THEN CASE WHEN json_extract_string(json_extract(attributes_json, '$.\"event.name\"'), '$.type') = 'int' " +
        "      THEN json_extract_string(json_extract(attributes_json, '$.\"event.name\"'), '$.value') ELSE NULL END " +
        "    ELSE NULL END " +
        "ELSE NULL END";

    private const string InstrSpansHasAmbiguousSql =
        "SELECT EXISTS (SELECT 1 " + InstrSpansWindow + "AND " + RecordMaybeP3 + " AND NOT " + RecordDefiniteP3 + ")";

    private const string InstrMetricsHasAmbiguousSql =
        "SELECT EXISTS (SELECT 1 " + InstrMetricsWindow + "AND " + MetricMaybeP3 + " AND NOT " + MetricDefiniteP3 + ")";

    private const string InstrLogsHasAmbiguousSql =
        "SELECT EXISTS (SELECT 1 " + InstrLogsWindow +
        "AND (($3 != '[]' AND " + RecordMaybeP3 + " AND NOT " + RecordDefiniteP3 + ") OR " + LogHasExoticEventName + "))";

    private const string ScopePrefixPredicateP7 =
        "($7 IS NULL OR (scope_name IS NOT NULL AND starts_with(scope_name, $7)))";

    private const string TopThreeSampleNamesCte =
        ", name_counts AS (" +
        "  SELECT scope_name, scope_version, scope_schema_url, sample_name, count(*) AS cnt " +
        "  FROM matched WHERE sample_name IS NOT NULL " +
        "  GROUP BY scope_name, scope_version, scope_schema_url, sample_name" +
        "), ranked_names AS (" +
        "  SELECT scope_name, scope_version, scope_schema_url, sample_name, cnt " +
        "  FROM name_counts " +
        "  QUALIFY row_number() OVER (PARTITION BY scope_name, scope_version, scope_schema_url ORDER BY cnt DESC, sample_name ASC) <= 3" +
        "), top_names AS (" +
        "  SELECT scope_name, scope_version, scope_schema_url, " +
        "    CAST(to_json(list(sample_name ORDER BY cnt DESC, sample_name ASC)) AS VARCHAR) AS sample_names_json " +
        "  FROM ranked_names GROUP BY scope_name, scope_version, scope_schema_url" +
        ") ";

    private const string ScopeJoinOn =
        " ON a.scope_name IS NOT DISTINCT FROM t.scope_name " +
        "AND a.scope_version IS NOT DISTINCT FROM t.scope_version " +
        "AND a.scope_schema_url IS NOT DISTINCT FROM t.scope_schema_url";

    private const string InstrSpansScopesSql =
        "WITH matched AS (" +
        "  SELECT scope_name, scope_version, scope_schema_url, start_time_unix_nano AS seen, " +
        "    NULLIF(name, '') AS sample_name " +
        InstrSpansWindow + "AND ($3 = '[]' OR " + RecordDefiniteP3 + ") AND " + ScopePrefixPredicateP7 +
        "), scope_agg AS (" +
        "  SELECT scope_name, scope_version, scope_schema_url, count(*) AS record_count, max(seen) AS last_seen " +
        "  FROM matched GROUP BY scope_name, scope_version, scope_schema_url" +
        ")" + TopThreeSampleNamesCte +
        "SELECT a.scope_name, a.scope_version, a.scope_schema_url, a.record_count, a.last_seen, t.sample_names_json " +
        "FROM scope_agg a LEFT JOIN top_names t" + ScopeJoinOn;

    private const string InstrLogsScopesSql =
        "WITH matched AS (" +
        "  SELECT scope_name, scope_version, scope_schema_url, " + LogTimeSql + " AS seen, " +
        "    NULLIF(" + EffectiveLogEventNameSql + ", '') AS sample_name " +
        InstrLogsWindow + "AND ($3 = '[]' OR " + RecordDefiniteP3 + ") AND " + ScopePrefixPredicateP7 +
        "), scope_agg AS (" +
        "  SELECT scope_name, scope_version, scope_schema_url, count(*) AS record_count, max(seen) AS last_seen " +
        "  FROM matched GROUP BY scope_name, scope_version, scope_schema_url" +
        ")" + TopThreeSampleNamesCte +
        "SELECT a.scope_name, a.scope_version, a.scope_schema_url, a.record_count, a.last_seen, t.sample_names_json " +
        "FROM scope_agg a LEFT JOIN top_names t" + ScopeJoinOn;

    private const string InstrMetricsScopesSql =
        "WITH matched AS (" +
        "  SELECT scope_name, scope_version, scope_schema_url, last_seen_unix_nano AS seen, " +
        "    instrument_id, NULLIF(metric_name, '') AS sample_name " +
        InstrMetricsWindow + "AND ($3 = '[]' OR " + MetricDefiniteP3 + ") AND " + ScopePrefixPredicateP7 +
        "), scope_agg AS (" +
        "  SELECT scope_name, scope_version, scope_schema_url, count(*) AS record_count, " +
        "    count(DISTINCT instrument_id) AS instrument_count, max(seen) AS last_seen " +
        "  FROM matched GROUP BY scope_name, scope_version, scope_schema_url" +
        ")" + TopThreeSampleNamesCte +
        "SELECT a.scope_name, a.scope_version, a.scope_schema_url, a.record_count, a.instrument_count, a.last_seen, t.sample_names_json " +
        "FROM scope_agg a LEFT JOIN top_names t" + ScopeJoinOn;

    private const string ResourceSdkSelect =
        "SELECT " +
        "CAST(json_extract(resource_json, '$.\"telemetry.sdk.name\"') AS VARCHAR), " +
        "CAST(json_extract(resource_json, '$.\"telemetry.sdk.version\"') AS VARCHAR), " +
        "CAST(json_extract(resource_json, '$.\"telemetry.sdk.language\"') AS VARCHAR), " +
        "CAST(json_extract(resource_json, '$.\"service.version\"') AS VARCHAR), ";

    private const string InstrSpansSdksSql =
        ResourceSdkSelect + "max(start_time_unix_nano) " + InstrSpansWindow + "AND ($3 = '[]' OR " + RecordDefiniteP3 + ") AND resource_json IS NOT NULL GROUP BY 1, 2, 3, 4";

    private const string InstrLogsSdksSql =
        ResourceSdkSelect + "max(" + LogTimeSql + ") " + InstrLogsWindow + "AND ($3 = '[]' OR " + RecordDefiniteP3 + ") AND resource_json IS NOT NULL GROUP BY 1, 2, 3, 4";

    private const string InstrMetricsSdksSql =
        ResourceSdkSelect + "max(last_seen_unix_nano) " + InstrMetricsWindow + "AND ($3 = '[]' OR " + MetricDefiniteP3 + ") AND resource_json IS NOT NULL GROUP BY 1, 2, 3, 4";

    // Uniform 9-column candidate layout for C# fallback streaming:
    // (0 scope_name, 1 scope_version, 2 scope_schema_url, 3 seen, 4 raw_sample_name, 5 instrument_id,
    //  6 attributes_json, 7 resource_json, 8 session_id).
    private const string InstrSpansCandidatesSql =
        "SELECT scope_name, scope_version, scope_schema_url, start_time_unix_nano, name, CAST(NULL AS VARCHAR), " +
        "attributes_json, resource_json, session_id " + InstrSpansWindow + "AND " + RecordMaybeP3;

    private const string InstrLogsCandidatesSql =
        "SELECT scope_name, scope_version, scope_schema_url, " + LogTimeSql + ", event_name, CAST(NULL AS VARCHAR), " +
        "attributes_json, resource_json, session_id " + InstrLogsWindow + "AND ($3 = '[]' OR " + RecordMaybeP3 + ")";

    private const string InstrMetricsCandidatesSql =
        "SELECT scope_name, scope_version, scope_schema_url, last_seen_unix_nano, metric_name, instrument_id, " +
        "attributes_json, resource_json, CAST(NULL AS VARCHAR) " + InstrMetricsWindow + "AND " + MetricMaybeP3;

    private const string InstrLatestResourceObservationSql =
        "SELECT attributes_json, observed_unix_nano FROM resource_observations_at($1, $4) " +
        "WHERE service_name = $2 AND observed_unix_nano < $3 " +
        "ORDER BY observed_unix_nano DESC, sequence_number DESC LIMIT 1";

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
            examined += ExecuteCount(connection, tx, InstrSpansCountSql, snapshot.ProjectId, service,
                snapshot.VisibleSequence, startNano, tracesEnd);
            var hasAmbiguous = filters is not null && ExecuteExists(connection, tx, InstrSpansHasAmbiguousSql,
                snapshot.ProjectId, service, filtersJson, snapshot.VisibleSequence, startNano, tracesEnd);
            if (hasAmbiguous)
                ReadCandidatesWithCSharpFilter(connection, tx, snapshot, service, filtersJson, filters, scopePrefix,
                    "traces", InstrSpansCandidatesSql, includeInstruments: false, resolveLogEventName: false, startNano,
                    tracesEnd, scopes, sdks, ct);
            else
                ReadSignalPureSql(connection, tx, snapshot, service, filtersJson, scopePrefix, "traces",
                    InstrSpansScopesSql, InstrSpansSdksSql, hasInstrumentCount: false, startNano, tracesEnd, scopes,
                    sdks, ct);
        }

        if (includeMetrics)
        {
            examined += ExecuteCount(connection, tx, InstrMetricsCountSql, snapshot.ProjectId, service,
                snapshot.VisibleSequence, startNano, endNano);
            var hasAmbiguous = filters is not null && ExecuteExists(connection, tx, InstrMetricsHasAmbiguousSql,
                snapshot.ProjectId, service, filtersJson, snapshot.VisibleSequence, startNano, endNano);
            if (hasAmbiguous)
                ReadCandidatesWithCSharpFilter(connection, tx, snapshot, service, filtersJson, filters, scopePrefix,
                    "metrics", InstrMetricsCandidatesSql, includeInstruments: true, resolveLogEventName: false,
                    startNano, endNano, scopes, sdks, ct);
            else
                ReadSignalPureSql(connection, tx, snapshot, service, filtersJson, scopePrefix, "metrics",
                    InstrMetricsScopesSql, InstrMetricsSdksSql, hasInstrumentCount: true, startNano, endNano, scopes,
                    sdks, ct);
        }

        if (includeLogs)
        {
            examined += ExecuteCount(connection, tx, InstrLogsCountSql, snapshot.ProjectId, service,
                snapshot.VisibleSequence, startNano, logsEnd);
            var hasAmbiguous = ExecuteExists(connection, tx, InstrLogsHasAmbiguousSql, snapshot.ProjectId, service,
                filtersJson, snapshot.VisibleSequence, startNano, logsEnd);
            if (hasAmbiguous)
                ReadCandidatesWithCSharpFilter(connection, tx, snapshot, service, filtersJson, filters, scopePrefix,
                    "logs", InstrLogsCandidatesSql, includeInstruments: false, resolveLogEventName: true, startNano,
                    logsEnd, scopes, sdks, ct);
            else
                ReadSignalPureSql(connection, tx, snapshot, service, filtersJson, scopePrefix, "logs",
                    InstrLogsScopesSql, InstrLogsSdksSql, hasInstrumentCount: false, startNano, logsEnd, scopes, sdks,
                    ct);
        }

        // The latest resource_observations_at row (< endNano): the build report of the service as it runs now, whatever
        // the window and filters, and the unfiltered SDK fallback only when zero records matched in the window (when
        // unfiltered, every window record matches, so examined == 0).
        BuildReportCandidate? buildReport = null;
        using (var latestCmd = connection.CreateCommand())
        {
            latestCmd.Transaction = (DuckDBTransaction)tx;
            latestCmd.CommandText = InstrLatestResourceObservationSql;
            AddParameters(latestCmd, snapshot.ProjectId, service, endNano, snapshot.VisibleSequence);
            using var reader = latestCmd.ExecuteReader();
            if (reader.Read())
            {
                var latestResource = DuckDbValueReader.ReadString(reader, 0);
                buildReport = ReadBuildReport(latestResource, DuckDbValueReader.Read<ulong>(reader, 1, 0));
                if (signal is null && filters is null && examined == 0 &&
                    TryExtractSdkFromResourceJson(latestResource) is { } sdk)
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
                    SourcesSpansDefiniteSql, SourcesSpansAmbiguousSql, "traces", tracesEnd, RecordSignal, ct);
            if (includeLogs)
                AggregateSignalQuery(connection, tx, snapshot, service, filtersJson, filters,
                    SourcesLogsDefiniteSql, SourcesLogsAmbiguousSql, "logs", logsEnd, RecordSignal, ct);
            if (includeMetrics)
                AggregateSignalQuery(connection, tx, snapshot, service, filtersJson, filters,
                    SourcesMetricsDefiniteSql, SourcesMetricsAmbiguousSql, "metrics", endNano, RecordSignal, ct);

            filteredSignals = new List<SignalActivity>(signalMax.Count);
            foreach (var ((svc, sig), lastSeen) in signalMax)
                filteredSignals.Add(new SignalActivity(svc, sig, lastSeen));
        }

        var (orderedSdks, sdksTruncated) = OrderAndCapSdks(sdks);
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
                var sampleNames = ParseSampleNamesJson(DuckDbValueReader.ReadString(reader, sampleCol));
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
                var sdk = CreateObservedSdk(
                    DecodeRawJsonField(DuckDbValueReader.ReadString(reader, 0)),
                    DecodeRawJsonField(DuckDbValueReader.ReadString(reader, 1)),
                    DecodeRawJsonField(DuckDbValueReader.ReadString(reader, 2)),
                    DecodeRawJsonField(DuckDbValueReader.ReadString(reader, 3)));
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
        var groups = new Dictionary<ScopeKey, ScopeAccumulator>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = (DuckDBTransaction)tx;
        cmd.CommandText = candidatesSql;
        AddParameters(cmd, snapshot.ProjectId, service, filtersJson, snapshot.VisibleSequence, startNano, signalEnd);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var attrsJson = DuckDbValueReader.ReadString(reader, 6);
            var resourceJson = DuckDbValueReader.ReadString(reader, 7);
            var sessionId = DuckDbValueReader.ReadString(reader, 8);
            if (filters is not null && !AttributeFilterMatcher.MatchesRecord(filters, attrsJson, resourceJson, sessionId))
                continue;
            var seen = DuckDbValueReader.Read<ulong>(reader, 3, 0);
            if (TryExtractSdkFromResourceJson(resourceJson) is { } sdk)
                sdks.Observe(sdk, seen);

            var scopeName = DuckDbValueReader.ReadString(reader, 0);
            if (scopePrefix is not null && (scopeName is null || !scopeName.StartsWith(scopePrefix, StringComparison.Ordinal)))
                continue;
            var key = new ScopeKey(scopeName, DuckDbValueReader.ReadString(reader, 1),
                DuckDbValueReader.ReadString(reader, 2));
            var rawName = DuckDbValueReader.ReadString(reader, 4);
            var sampleName = resolveLogEventName ? StoredAttributeJson.EffectiveLogEventName(rawName, attrsJson) : rawName;
            var instrumentId = includeInstruments ? DuckDbValueReader.ReadString(reader, 5) : null;
            Accumulate(groups, key, seen, sampleName, instrumentId);
        }

        AppendAccumulatedScopes(signal, groups, includeInstruments, scopes);
    }

    private static void Accumulate(
        Dictionary<ScopeKey, ScopeAccumulator> groups,
        ScopeKey key,
        ulong seen,
        string? sampleName,
        string? instrumentId)
    {
        if (!groups.TryGetValue(key, out var acc))
        {
            acc = new ScopeAccumulator();
            groups[key] = acc;
        }

        acc.RecordCount++;
        if (seen > acc.LastSeen) acc.LastSeen = seen;
        if (!string.IsNullOrEmpty(sampleName))
            acc.SampleCounts[sampleName] = acc.SampleCounts.GetValueOrDefault(sampleName) + 1;
        if (instrumentId is not null)
            (acc.Instruments ??= new HashSet<string>(StringComparer.Ordinal)).Add(instrumentId);
    }

    private static void AppendAccumulatedScopes(
        string signal,
        Dictionary<ScopeKey, ScopeAccumulator> groups,
        bool includeInstruments,
        List<ObservedScopeCandidate> output)
    {
        foreach (var (key, acc) in groups)
        {
            string[]? topNames = acc.SampleCounts.Count == 0
                ? null
                :
                [
                    .. acc.SampleCounts
                        .OrderByDescending(static kv => kv.Value)
                        .ThenBy(static kv => kv.Key, StringComparer.Ordinal)
                        .Take(3)
                        .Select(static kv => kv.Key)
                ];
            output.Add(new ObservedScopeCandidate(
                signal,
                key.ScopeName,
                key.ScopeVersion,
                key.ScopeSchemaUrl,
                acc.RecordCount,
                includeInstruments ? acc.Instruments?.Count ?? 0L : null,
                acc.LastSeen,
                topNames));
        }
    }

    private static string[]? ParseSampleNamesJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
            return null;
        var list = new List<string>(3);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                list.Add(text);
        }

        return list.Count == 0 ? null : [.. list];
    }

    internal static ObservedSdkCandidate? TryExtractSdkFromResourceJson(string? resourceJson)
    {
        if (resourceJson is null or "{}")
            return null;
        using var doc = JsonDocument.Parse(resourceJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return null;
        return CreateObservedSdk(
            ReadResourceField(doc.RootElement, "telemetry.sdk.name"),
            ReadResourceField(doc.RootElement, "telemetry.sdk.version"),
            ReadResourceField(doc.RootElement, "telemetry.sdk.language"),
            ReadResourceField(doc.RootElement, "service.version"));
    }

    /// <summary>
    ///     <c>telemetry.distro.*</c> and the build report of one stored resource (registry/source/nami). A count may arrive
    ///     as an integer or as its text; one that is neither, negative or above the contract's bound is none, and without the
    ///     count of diagnostics there is no report. A single string where a list belongs is one entry.
    /// </summary>
    internal static BuildReportCandidate? ReadBuildReport(string? resourceJson, ulong observedUnixNano)
    {
        if (resourceJson is null or "{}") return null;
        using var document = JsonDocument.Parse(resourceJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
        var root = document.RootElement;
        AttributeValue? Attribute(string key) => root.TryGetProperty(key, out var value) ? StoredAttributeJson.Decode(value) : null;
        var distroName = StoredAttributeJson.Text(Attribute("telemetry.distro.name"));
        var distroVersion = StoredAttributeJson.Text(Attribute("telemetry.distro.version"));
        // A count the contract cannot carry (above 2^53 - 1) is none.
        long? Count(string key) => long.TryParse(StoredAttributeJson.Text(Attribute(key)),
            NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed <= Nami.Api.Contracts.Tools.BuildDiagnostics.CountMaximum
            ? parsed
            : null;
        IReadOnlyList<string> List(string key) => Attribute(key) switch
        {
            AttributeValue.ArrayValue array => [.. array.Value.OfType<AttributeValue.StringValue>().Select(static item => item.Value)],
            AttributeValue.StringValue single => [single.Value],
            AttributeValue.BoolValue or AttributeValue.ObjectValue or null => []
        };
        if (Count(NamiAttributes.BuildDiagnosticCount) is { } count)
            return new BuildReportCandidate(observedUnixNano, distroName, distroVersion, count, List(NamiAttributes.BuildDiagnostics),
                Count(NamiAttributes.BuildProjectCount), List(NamiAttributes.BuildProjects));
        return distroName is null && distroVersion is null
            ? null
            : new BuildReportCandidate(observedUnixNano, distroName, distroVersion, null, [], null, []);
    }

    internal static (IReadOnlyList<ObservedSdkCandidate> Sdks, bool Truncated) OrderAndCapSdks(
        IReadOnlyDictionary<ObservedSdkCandidate, ulong> sdks)
    {
        // Most recently seen first, so the cap drops retired versions and not the one that runs now.
        List<ObservedSdkCandidate> list = [.. sdks.Keys];
        list.Sort((left, right) =>
        {
            var cmp = sdks[right].CompareTo(sdks[left]);
            if (cmp != 0) return cmp;
            cmp = CompareOrdinalNullsLast(left.TelemetrySdkName, right.TelemetrySdkName);
            if (cmp != 0) return cmp;
            cmp = CompareOrdinalNullsLast(left.TelemetrySdkVersion, right.TelemetrySdkVersion);
            if (cmp != 0) return cmp;
            cmp = CompareOrdinalNullsLast(left.TelemetrySdkLanguage, right.TelemetrySdkLanguage);
            return cmp != 0 ? cmp : CompareOrdinalNullsLast(left.ServiceVersion, right.ServiceVersion);
        });
        if (list.Count <= MaxObservedResourceSdks)
            return (list, false);
        return (list.GetRange(0, MaxObservedResourceSdks), true);
    }

    internal static int CompareOrdinalNullsLast(string? left, string? right)
    {
        if (left is null) return right is null ? 0 : 1;
        if (right is null) return -1;
        return string.CompareOrdinal(left, right);
    }

    private static string? ReadResourceField(JsonElement root, string key) =>
        root.TryGetProperty(key, out var element)
            ? StoredAttributeJson.Text(StoredAttributeJson.Decode(element))
            : null;

    private static string? DecodeRawJsonField(string? rawJson) =>
        rawJson is null ? null : StoredAttributeJson.Text(StoredAttributeJson.Value(rawJson));

    private static ObservedSdkCandidate? CreateObservedSdk(
        string? sdkName, string? sdkVersion, string? sdkLanguage, string? serviceVersion)
    {
        sdkName = string.IsNullOrEmpty(sdkName) ? null : sdkName;
        sdkVersion = string.IsNullOrEmpty(sdkVersion) ? null : sdkVersion;
        sdkLanguage = string.IsNullOrEmpty(sdkLanguage) ? null : sdkLanguage;
        serviceVersion = string.IsNullOrEmpty(serviceVersion) ? null : serviceVersion;
        return sdkName is null && sdkVersion is null && sdkLanguage is null && serviceVersion is null
            ? null
            : new ObservedSdkCandidate(sdkName, sdkVersion, sdkLanguage, serviceVersion);
    }

    private readonly record struct ScopeKey(string? ScopeName, string? ScopeVersion, string? ScopeSchemaUrl);

    private sealed class ScopeAccumulator
    {
        public long RecordCount { get; set; }
        public ulong LastSeen { get; set; }
        public Dictionary<string, long> SampleCounts { get; } = new(StringComparer.Ordinal);
        public HashSet<string>? Instruments { get; set; }
    }
}
