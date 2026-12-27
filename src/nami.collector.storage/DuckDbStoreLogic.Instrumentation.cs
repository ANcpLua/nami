using Nami.Api.Contracts.Common;
using Nami.SemanticConventions;

namespace Nami.Collector.Storage;

internal static partial class DuckDbStoreLogic
{
    internal const int MaxObservedResourceSdks = 16;

    internal const string InstrSpansWindow =
        "FROM spans_at($1, $4) WHERE coalesce(service_name, 'unknown') = $2 " +
        "AND start_time_unix_nano >= $5 AND start_time_unix_nano < $6 ";

    internal const string InstrLogsWindow =
        "FROM logs_at($1, $4) WHERE coalesce(service_name, 'unknown') = $2 " +
        "AND " + LogTimeSql + " >= $5 AND " + LogTimeSql + " < $6 ";

    internal const string InstrMetricsWindow =
        "FROM metric_series_at($1, $4) WHERE coalesce(service_name, 'unknown') = $2 " +
        "AND last_seen_unix_nano >= $5 AND last_seen_unix_nano < $6 ";

    internal const string InstrSpansCountSql =
        "SELECT count(*) FROM spans_at($1, $3) WHERE coalesce(service_name, 'unknown') = $2 " +
        "AND start_time_unix_nano >= $4 AND start_time_unix_nano < $5";

    internal const string InstrLogsCountSql =
        "SELECT count(*) FROM logs_at($1, $3) WHERE coalesce(service_name, 'unknown') = $2 " +
        "AND " + LogTimeSql + " >= $4 AND " + LogTimeSql + " < $5";

    internal const string InstrMetricsCountSql =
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

    internal const string InstrSpansHasAmbiguousSql =
        "SELECT EXISTS (SELECT 1 " + InstrSpansWindow + "AND " + RecordMaybeP3 + " AND NOT " + RecordDefiniteP3 + ")";

    internal const string InstrMetricsHasAmbiguousSql =
        "SELECT EXISTS (SELECT 1 " + InstrMetricsWindow + "AND " + MetricMaybeP3 + " AND NOT " + MetricDefiniteP3 + ")";

    internal const string InstrLogsHasAmbiguousSql =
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

    internal const string InstrSpansScopesSql =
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

    internal const string InstrLogsScopesSql =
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

    internal const string InstrMetricsScopesSql =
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

    internal const string InstrSpansSdksSql =
        ResourceSdkSelect + "max(start_time_unix_nano) " + InstrSpansWindow + "AND ($3 = '[]' OR " + RecordDefiniteP3 + ") AND resource_json IS NOT NULL GROUP BY 1, 2, 3, 4";

    internal const string InstrLogsSdksSql =
        ResourceSdkSelect + "max(" + LogTimeSql + ") " + InstrLogsWindow + "AND ($3 = '[]' OR " + RecordDefiniteP3 + ") AND resource_json IS NOT NULL GROUP BY 1, 2, 3, 4";

    internal const string InstrMetricsSdksSql =
        ResourceSdkSelect + "max(last_seen_unix_nano) " + InstrMetricsWindow + "AND ($3 = '[]' OR " + MetricDefiniteP3 + ") AND resource_json IS NOT NULL GROUP BY 1, 2, 3, 4";

    // Uniform 9-column candidate layout for C# fallback streaming:
    // (0 scope_name, 1 scope_version, 2 scope_schema_url, 3 seen, 4 raw_sample_name, 5 instrument_id,
    //  6 attributes_json, 7 resource_json, 8 session_id).
    internal const string InstrSpansCandidatesSql =
        "SELECT scope_name, scope_version, scope_schema_url, start_time_unix_nano, name, CAST(NULL AS VARCHAR), " +
        "attributes_json, resource_json, session_id " + InstrSpansWindow + "AND " + RecordMaybeP3;

    internal const string InstrLogsCandidatesSql =
        "SELECT scope_name, scope_version, scope_schema_url, " + LogTimeSql + ", event_name, CAST(NULL AS VARCHAR), " +
        "attributes_json, resource_json, session_id " + InstrLogsWindow + "AND ($3 = '[]' OR " + RecordMaybeP3 + ")";

    internal const string InstrMetricsCandidatesSql =
        "SELECT scope_name, scope_version, scope_schema_url, last_seen_unix_nano, metric_name, instrument_id, " +
        "attributes_json, resource_json, CAST(NULL AS VARCHAR) " + InstrMetricsWindow + "AND " + MetricMaybeP3;

    internal const string InstrLatestResourceObservationSql =
        "SELECT attributes_json, observed_unix_nano FROM resource_observations_at($1, $4) " +
        "WHERE service_name = $2 AND observed_unix_nano < $3 " +
        "ORDER BY observed_unix_nano DESC, sequence_number DESC LIMIT 1";

    internal sealed record InstrumentationRecordCandidate(
        string? ScopeName,
        string? ScopeVersion,
        string? ScopeSchemaUrl,
        ulong SeenUnixNano,
        string? RawSampleName,
        string? InstrumentId,
        string? AttributesJson,
        string? ResourceJson,
        string? SessionId);

    internal static (List<ObservedScopeCandidate> Scopes, Dictionary<ObservedSdkCandidate, ulong> Sdks)
        AggregateInstrumentationCandidates(
            string signal,
            IReadOnlyList<InstrumentationRecordCandidate> candidates,
            IReadOnlyList<QueryAttributeFilter>? filters,
            string? scopePrefix,
            bool includeInstruments,
            bool resolveLogEventName)
    {
        var groups = new Dictionary<ScopeKey, (long RecordCount, ulong LastSeen, Dictionary<string, long> SampleCounts, HashSet<string>? Instruments)>();
        var sdks = new Dictionary<ObservedSdkCandidate, ulong>();

        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (filters is not null &&
                !AttributeFilterMatcher.MatchesRecord(filters, candidate.AttributesJson, candidate.ResourceJson, candidate.SessionId))
                continue;

            var seen = candidate.SeenUnixNano;
            if (TryExtractSdkFromResourceJson(candidate.ResourceJson) is { } sdk &&
                (!sdks.TryGetValue(sdk, out var latest) || seen > latest))
                sdks[sdk] = seen;

            var scopeName = candidate.ScopeName;
            if (scopePrefix is not null && (scopeName is null || !scopeName.StartsWith(scopePrefix, StringComparison.Ordinal)))
                continue;

            var key = new ScopeKey(scopeName, candidate.ScopeVersion, candidate.ScopeSchemaUrl);
            var sampleName = resolveLogEventName
                ? StoredAttributeJson.EffectiveLogEventName(candidate.RawSampleName, candidate.AttributesJson)
                : candidate.RawSampleName;
            var instrumentId = includeInstruments ? candidate.InstrumentId : null;

            if (!groups.TryGetValue(key, out var acc))
                acc = (0, 0, new Dictionary<string, long>(StringComparer.Ordinal), null);

            acc.RecordCount++;
            if (seen > acc.LastSeen)
                acc.LastSeen = seen;
            if (!string.IsNullOrEmpty(sampleName))
                acc.SampleCounts[sampleName] = acc.SampleCounts.GetValueOrDefault(sampleName) + 1;
            if (instrumentId is not null)
                (acc.Instruments ??= new HashSet<string>(StringComparer.Ordinal)).Add(instrumentId);

            groups[key] = acc;
        }

        var output = new List<ObservedScopeCandidate>(groups.Count);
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

        return (output, sdks);
    }

    internal static string[]? ParseSampleNamesJson(string? json)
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
        var distroName = StoredAttributeJson.Text(ReadAttribute(root, "telemetry.distro.name"));
        var distroVersion = StoredAttributeJson.Text(ReadAttribute(root, "telemetry.distro.version"));
        if (ReadCount(root, NamiAttributes.BuildDiagnosticCount) is { } count)
            return new BuildReportCandidate(observedUnixNano, distroName, distroVersion, count,
                ReadStringList(root, NamiAttributes.BuildDiagnostics),
                ReadCount(root, NamiAttributes.BuildProjectCount),
                ReadStringList(root, NamiAttributes.BuildProjects));
        return distroName is null && distroVersion is null
            ? null
            : new BuildReportCandidate(observedUnixNano, distroName, distroVersion, null, [], null, []);

        static AttributeValue? ReadAttribute(JsonElement element, string key) =>
            element.TryGetProperty(key, out var value) ? StoredAttributeJson.Decode(value) : null;

        // A count the contract cannot carry (above 2^53 - 1) is none.
        static long? ReadCount(JsonElement element, string key) =>
            long.TryParse(StoredAttributeJson.Text(ReadAttribute(element, key)),
                NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
            parsed <= Nami.Api.Contracts.Tools.BuildDiagnostics.CountMaximum
                ? parsed
                : null;

        static IReadOnlyList<string> ReadStringList(JsonElement element, string key) => ReadAttribute(element, key) switch
        {
            AttributeValue.ArrayValue array => [.. array.Value.OfType<AttributeValue.StringValue>().Select(static item => item.Value)],
            AttributeValue.StringValue single => [single.Value],
            AttributeValue.BoolValue or AttributeValue.ObjectValue or null => []
        };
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

    internal static ObservedSdkCandidate? CreateObservedSdkFromRawJson(
        string? sdkNameRawJson, string? sdkVersionRawJson, string? sdkLanguageRawJson, string? serviceVersionRawJson) =>
        CreateObservedSdk(
            DecodeRawJsonField(sdkNameRawJson),
            DecodeRawJsonField(sdkVersionRawJson),
            DecodeRawJsonField(sdkLanguageRawJson),
            DecodeRawJsonField(serviceVersionRawJson));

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
}
