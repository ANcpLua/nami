using System.Diagnostics;
using DuckDB.NET.Data;

namespace Nami.Collector.Storage;

internal sealed partial class DuckDbStore
{
    public async Task<AnalyticalResult> QueryAnalyticsAsync(
        string projectId,
        string? snapshotId,
        AnalyticalQuery query,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (snapshotId is null)
        {
            var created = await CreateLiveSnapshotAsync(projectId, ct).ConfigureAwait(false);
            snapshotId = created.Id;
        }

        return await ExecuteReadAsync(
            con => ExecuteAnalyticalInMvccTransaction(con, projectId, snapshotId, query, ct),
            ct).ConfigureAwait(false);
    }

    private AnalyticalResult ExecuteAnalyticalInMvccTransaction(
        DuckDBConnection connection,
        string projectId,
        string snapshotId,
        AnalyticalQuery query,
        CancellationToken ct)
    {
        var now = NamiTimeConversions.ToUnixNanoUnsigned(_timeProvider.GetUtcNow());
        using var tx = connection.BeginTransaction();

        ulong capturedAtNano;
        string watermarksJson;
        byte[]? payload;
        using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = tx;
            lookup.CommandText =
                "SELECT captured_at_unix_nano, watermarks_json, payload FROM read_snapshots WHERE project_id = $1 AND snapshot_id = $2 AND expires_unix_nano > $3";
            AddParameters(lookup, projectId, snapshotId, now);
            using var reader = lookup.ExecuteReader();
            if (!reader.Read())
                throw new SnapshotUnavailableException();
            capturedAtNano = DuckDbValueReader.Read<ulong>(reader, 0, 0);
            watermarksJson = DuckDbValueReader.ReadString(reader, 1) ?? "[]";
            payload = reader.IsDBNull(2) ? null : DuckDbValueReader.ReadBytes(reader, 2);
        }

        // If a later write triggered Copy-on-Write before this MVCC transaction began, replay the frozen snapshot.
        if (payload is not null)
        {
            tx.Commit();
            return new FrozenSnapshotResult(DecompressSnapshot(payload));
        }

        // Live MVCC path: no mutation has committed for this project in this transaction's MVCC snapshot since
        // `snapshotId` was created, so querying DuckDB directly sees the exact pre-mutation telemetry state.
        var capturedAt = NamiTimeConversions.NanosToDateTimeOffset(capturedAtNano);
        var signals = DeserializeSignals(watermarksJson);
        var windowSpec = query switch
        {
            SourcesStatusQuery q => q.Window,
            ErrorsRecentQuery q => q.Window,
            TracesSlowestQuery q => q.Window,
            LogsSearchQuery q => q.Window,
            ChangesRecentQuery q => q.Window,
            TracesGetQuery q => q.Window,
            null => throw new UnreachableException()
        };

        if (windowSpec.IsAbsoluteAfter(capturedAt))
        {
            tx.Commit();
            return new InvalidSinceResult("Expected a past RFC 3339 timestamp or relative time such as -15m.");
        }

        if (windowSpec.Service is { } requestedService)
        {
            if (FindUnknownService(connection, tx, projectId, requestedService, signals, ct) is { } unknown)
            {
                tx.Commit();
                return unknown;
            }
        }

        var start = windowSpec.ResolveStart(capturedAt);
        var startNano = NamiTimeConversions.ToUnixNanoUnsigned(start);
        var endNano = NamiTimeConversions.ToUnixNanoUnsigned(capturedAt);
        var watermarks = ComputeWatermarks(signals, windowSpec.Service);
        var tracesEnd = SignalWindowEnd(endNano, watermarks, "traces");
        var logsEnd = SignalWindowEnd(endNano, watermarks, "logs");
        var handle = new SnapshotHandle(snapshotId, projectId, capturedAt, signals);

        AnalyticalResult result = query switch
        {
            SourcesStatusQuery => RunSourcesStatusSql(connection, tx, handle, windowSpec.Service, ct),
            ErrorsRecentQuery => RunErrorsRecentSql(connection, tx, handle, windowSpec.Service, startNano, tracesEnd,
                logsEnd, ct),
            TracesSlowestQuery q => RunTracesSlowestSql(connection, tx, handle, windowSpec.Service, q.Operation,
                q.Limit, startNano, tracesEnd, ct),
            LogsSearchQuery q => RunLogsSearchSql(connection, tx, handle, windowSpec.Service, q.Query, startNano,
                logsEnd, ct),
            ChangesRecentQuery => RunChangesRecentSql(connection, tx, handle, windowSpec.Service, endNano, ct),
            TracesGetQuery q => RunTracesGetSql(connection, tx, handle, q.TraceId, tracesEnd, ct),
            null => throw new UnreachableException()
        };

        tx.Commit();
        return result;
    }

    private static Dictionary<string, ulong> ComputeWatermarks(
        IReadOnlyList<SignalWatermarkRow> signals, string? service)
    {
        var result = new Dictionary<string, ulong>(StringComparer.Ordinal);
        for (var i = 0; i < signals.Count; i++)
        {
            var row = signals[i];
            if (service is not null && row.ServiceName != service)
                continue;
            if (!result.TryGetValue(row.Signal, out var current) || row.WatermarkUnixNano > current)
                result[row.Signal] = row.WatermarkUnixNano;
        }

        return result;
    }

    private static ulong SignalWindowEnd(ulong endNano, Dictionary<string, ulong> watermarks, string signal) =>
        watermarks.TryGetValue(signal, out var wm) ? Math.Min(endNano, wm) : endNano;

    private static UnknownServiceResult? FindUnknownService(
        DuckDBConnection connection,
        DbTransaction tx,
        string projectId,
        string service,
        IReadOnlyList<SignalWatermarkRow> signals,
        CancellationToken ct)
    {
        // Fast in-memory check on frozen signal_watermarks first.
        for (var i = 0; i < signals.Count; i++)
        {
            if (signals[i].ServiceName == service)
                return null;
        }

        // Check resource_observations, spans, and logs in one short-circuiting EXISTS query.
        using (var exists = connection.CreateCommand())
        {
            exists.Transaction = tx;
            exists.CommandText = """
                                 SELECT EXISTS (
                                     SELECT 1 FROM resource_observations WHERE project_id = $1 AND service_name = $2
                                     UNION ALL
                                     SELECT 1 FROM spans WHERE project_id = $1 AND service_name = $2
                                     UNION ALL
                                     SELECT 1 FROM logs WHERE project_id = $1 AND service_name = $2
                                 )
                                 """;
            AddParameters(exists, projectId, service);
            if (exists.ExecuteScalar() is true)
                return null;
        }

        // Service is genuinely unknown — collect the sorted distinct known service names for the refusal hint.
        var known = new SortedSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < signals.Count; i++)
            known.Add(signals[i].ServiceName);

        using (var list = connection.CreateCommand())
        {
            list.Transaction = tx;
            list.CommandText = """
                               SELECT DISTINCT service_name FROM (
                                   SELECT service_name FROM resource_observations WHERE project_id = $1
                                   UNION ALL
                                   SELECT service_name FROM spans WHERE project_id = $1 AND service_name IS NOT NULL
                                   UNION ALL
                                   SELECT service_name FROM logs WHERE project_id = $1 AND service_name IS NOT NULL
                               )
                               """;
            AddParameters(list, projectId);
            using var reader = list.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (DuckDbValueReader.ReadString(reader, 0) is { } name)
                    known.Add(name);
            }
        }

        return new UnknownServiceResult(service, [.. known]);
    }

    private static SourcesStatusQueryResult RunSourcesStatusSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        CancellationToken ct)
    {
        var services = new SortedSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < snapshot.Signals.Count; i++)
        {
            var svc = snapshot.Signals[i].ServiceName;
            if (service is null || svc == service)
                services.Add(svc);
        }

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = service is null
                ? "SELECT DISTINCT service_name FROM resource_observations WHERE project_id = $1"
                : "SELECT DISTINCT service_name FROM resource_observations WHERE project_id = $1 AND service_name = $2";
            if (service is null)
                AddParameters(cmd, snapshot.ProjectId);
            else
                AddParameters(cmd, snapshot.ProjectId, service);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (DuckDbValueReader.ReadString(reader, 0) is { } svc)
                    services.Add(svc);
            }
        }

        var ordered = services.Count is 0 ? [service ?? "unknown"] : services.ToArray();
        return new SourcesStatusQueryResult(snapshot, ordered, snapshot.Signals.Count);
    }

    private static ErrorsRecentQueryResult RunErrorsRecentSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        ulong startNano,
        ulong tracesEnd,
        ulong logsEnd,
        CancellationToken ct)
    {
        var logs = new List<ErrorLogCandidate>();
        using (var logCmd = connection.CreateCommand())
        {
            logCmd.Transaction = tx;
            logCmd.CommandText = """
                                 SELECT
                                     l.trace_id,
                                     l.span_id,
                                     l.time_unix_nano,
                                     l.observed_time_unix_nano,
                                     l.received_time_unix_nano,
                                     l.event_name,
                                     l.attributes_json,
                                     s.name
                                 FROM logs l
                                 LEFT JOIN spans s
                                   ON s.project_id = l.project_id
                                  AND s.trace_id = l.trace_id
                                  AND s.span_id = l.span_id
                                 WHERE l.project_id = $1
                                   AND ($2 IS NULL OR l.service_name = $2)
                                   AND coalesce(nullif(l.time_unix_nano, 0), nullif(l.observed_time_unix_nano, 0), l.received_time_unix_nano, 0) >= $3
                                   AND coalesce(nullif(l.time_unix_nano, 0), nullif(l.observed_time_unix_nano, 0), l.received_time_unix_nano, 0) < $4
                                   AND (
                                       l.event_name = 'exception'
                                       OR (l.event_name IS NULL AND l.attributes_json IS NOT NULL AND strpos(l.attributes_json, '"event.name"') > 0)
                                   )
                                 """;
            logCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            logCmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            logCmd.Parameters.Add(new DuckDBParameter { Value = startNano });
            logCmd.Parameters.Add(new DuckDBParameter { Value = logsEnd });
            using var reader = logCmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                logs.Add(new ErrorLogCandidate(
                    DuckDbValueReader.ReadString(reader, 0),
                    DuckDbValueReader.ReadString(reader, 1),
                    DuckDbValueReader.Read<ulong>(reader, 2),
                    DuckDbValueReader.Read<ulong>(reader, 3),
                    DuckDbValueReader.Read<ulong>(reader, 4),
                    DuckDbValueReader.ReadString(reader, 5),
                    DuckDbValueReader.ReadString(reader, 6),
                    DuckDbValueReader.ReadString(reader, 7)));
            }
        }

        var spans = new List<ErrorSpanCandidate>();
        using (var spanCmd = connection.CreateCommand())
        {
            spanCmd.Transaction = tx;
            spanCmd.CommandText = """
                                  SELECT
                                      trace_id,
                                      span_id,
                                      name,
                                      start_time_unix_nano,
                                      status_code,
                                      attributes_json,
                                      events_json
                                  FROM spans
                                  WHERE project_id = $1
                                    AND ($2 IS NULL OR service_name = $2)
                                    AND (
                                        (status_code = 2 AND start_time_unix_nano >= $3 AND start_time_unix_nano < $4)
                                        OR (events_json IS NOT NULL AND strpos(events_json, '"exception"') > 0)
                                    )
                                  """;
            spanCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            spanCmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            spanCmd.Parameters.Add(new DuckDBParameter { Value = startNano });
            spanCmd.Parameters.Add(new DuckDBParameter { Value = tracesEnd });
            using var reader = spanCmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                spans.Add(new ErrorSpanCandidate(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    DuckDbValueReader.Read<ulong>(reader, 3, 0),
                    DuckDbValueReader.Read<byte>(reader, 4, 0),
                    DuckDbValueReader.ReadString(reader, 5),
                    DuckDbValueReader.ReadString(reader, 6)));
            }
        }

        long evidenceCount;
        using (var countCmd = connection.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText =
                "SELECT (SELECT count(*) FROM spans WHERE project_id = $1) + (SELECT count(*) FROM logs WHERE project_id = $1)";
            AddParameters(countCmd, snapshot.ProjectId);
            evidenceCount = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return new ErrorsRecentQueryResult(snapshot, logs, spans, evidenceCount);
    }

    private static TracesSlowestQueryResult RunTracesSlowestSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        string? operation,
        int limit,
        ulong startNano,
        ulong tracesEnd,
        CancellationToken ct)
    {
        var traces = new List<SlowTraceCandidate>(Math.Min(limit, 100));
        var matched = 0;
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                              WITH trace_spans AS (
                                  SELECT trace_id, span_id, parent_span_id, name, start_time_unix_nano, end_time_unix_nano, status_code, service_name
                                  FROM spans
                                  WHERE project_id = $1
                              ),
                              roots AS (
                                  SELECT
                                      s.trace_id,
                                      s.span_id,
                                      s.name,
                                      s.start_time_unix_nano,
                                      s.end_time_unix_nano,
                                      s.status_code,
                                      s.service_name,
                                      CASE
                                          WHEN s.parent_span_id IS NULL THEN 0
                                          WHEN NOT EXISTS (
                                              SELECT 1 FROM trace_spans p
                                              WHERE p.trace_id = s.trace_id AND p.span_id = s.parent_span_id
                                          ) THEN 0
                                          ELSE 1
                                      END AS root_rank
                                  FROM trace_spans s
                              ),
                              per_trace AS (
                                  SELECT
                                      trace_id,
                                      arg_min(name, (root_rank, start_time_unix_nano, span_id)) AS root_name,
                                      min(start_time_unix_nano) AS trace_start,
                                      CASE WHEN max(end_time_unix_nano) > min(start_time_unix_nano)
                                           THEN max(end_time_unix_nano) - min(start_time_unix_nano)
                                           ELSE 0::UBIGINT END AS elapsed_ns,
                                      CASE WHEN bool_or(status_code = 2) THEN 'error'
                                           WHEN bool_or(status_code = 1) THEN 'ok'
                                           ELSE 'unset' END AS status,
                                      coalesce(bool_or($2 IS NULL OR service_name = $2), false) AS matches_service
                                  FROM roots
                                  GROUP BY trace_id
                              ),
                              filtered AS (
                                  SELECT trace_id, root_name, elapsed_ns, trace_start, status
                                  FROM per_trace
                                  WHERE trace_start >= $3 AND trace_start < $4
                                    AND matches_service
                                    AND ($5 IS NULL OR root_name = $5)
                              )
                              SELECT
                                  trace_id,
                                  root_name,
                                  elapsed_ns,
                                  trace_start,
                                  status,
                                  count(*) OVER () AS matched_count
                              FROM filtered
                              ORDER BY elapsed_ns DESC, trace_id ASC
                              LIMIT $6
                              """;
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            cmd.Parameters.Add(new DuckDBParameter { Value = startNano });
            cmd.Parameters.Add(new DuckDBParameter { Value = tracesEnd });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)operation ?? DBNull.Value });
            cmd.Parameters.Add(new DuckDBParameter { Value = limit });

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                traces.Add(new SlowTraceCandidate(
                    reader.GetString(0),
                    reader.GetString(1),
                    DuckDbValueReader.Read<ulong>(reader, 2, 0),
                    DuckDbValueReader.Read<ulong>(reader, 3, 0),
                    reader.GetString(4)));
                matched = Convert.ToInt32(reader.GetInt64(5), CultureInfo.InvariantCulture);
            }
        }

        long spanCount;
        using (var countCmd = connection.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT count(*) FROM spans WHERE project_id = $1";
            AddParameters(countCmd, snapshot.ProjectId);
            spanCount = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return new TracesSlowestQueryResult(snapshot, traces, matched, spanCount);
    }

    private static LogsSearchQueryResult RunLogsSearchSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        string query,
        ulong startNano,
        ulong logsEnd,
        CancellationToken ct)
    {
        var logs = new List<LogSearchCandidate>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                              SELECT
                                  log_id,
                                  trace_id,
                                  span_id,
                                  time_unix_nano,
                                  observed_time_unix_nano,
                                  received_time_unix_nano,
                                  severity_number,
                                  severity_text,
                                  body,
                                  service_name
                              FROM logs
                              WHERE project_id = $1
                                AND ($2 IS NULL OR service_name = $2)
                                AND coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0) >= $3
                                AND coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0) < $4
                                AND body IS NOT NULL
                                AND (
                                    NOT json_valid(body)
                                    OR json_type(body) != 'VARCHAR'
                                    OR strpos(json_extract_string(body, '$'), $5) > 0
                                )
                              ORDER BY coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0)) DESC NULLS LAST,
                                       log_id ASC
                              """;
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            cmd.Parameters.Add(new DuckDBParameter { Value = startNano });
            cmd.Parameters.Add(new DuckDBParameter { Value = logsEnd });
            cmd.Parameters.Add(new DuckDBParameter { Value = query });

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                logs.Add(new LogSearchCandidate(
                    reader.GetString(0),
                    DuckDbValueReader.ReadString(reader, 1),
                    DuckDbValueReader.ReadString(reader, 2),
                    DuckDbValueReader.Read<ulong>(reader, 3),
                    DuckDbValueReader.Read<ulong>(reader, 4),
                    DuckDbValueReader.Read<ulong>(reader, 5),
                    DuckDbValueReader.Read<byte>(reader, 6, 0),
                    DuckDbValueReader.ReadString(reader, 7),
                    DuckDbValueReader.ReadString(reader, 8),
                    DuckDbValueReader.ReadString(reader, 9)));
            }
        }

        long logCount;
        using (var countCmd = connection.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT count(*) FROM logs WHERE project_id = $1";
            AddParameters(countCmd, snapshot.ProjectId);
            logCount = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return new LogsSearchQueryResult(snapshot, logs, logCount);
    }

    private static ChangesRecentQueryResult RunChangesRecentSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        ulong endNano,
        CancellationToken ct)
    {
        var resources = new List<ResourceObservationRow>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT " + ResourceObservationRow.SelectColumnList +
                              " FROM resource_observations WHERE project_id = $1 AND observed_unix_nano < $2" +
                              " AND ($3 IS NULL OR service_name = $3)" +
                              " ORDER BY service_name ASC, observed_unix_nano ASC, sequence_number ASC";
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            cmd.Parameters.Add(new DuckDBParameter { Value = endNano });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                resources.Add(ResourceObservationRow.MapFromReader(reader));
            }
        }

        long totalResources;
        using (var countCmd = connection.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT count(*) FROM resource_observations WHERE project_id = $1";
            AddParameters(countCmd, snapshot.ProjectId);
            totalResources = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return new ChangesRecentQueryResult(snapshot, resources, totalResources);
    }

    private static TracesGetQueryResult RunTracesGetSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string traceId,
        ulong tracesEnd,
        CancellationToken ct)
    {
        var spans = new List<SpanStorageRow>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        // Uses single-column ART index idx_spans_trace_id for sub-millisecond point lookup.
        cmd.CommandText = "SELECT " + SpanStorageRow.SelectColumnList +
                          " FROM spans WHERE project_id = $1 AND trace_id = $2 AND start_time_unix_nano < $3" +
                          " ORDER BY start_time_unix_nano ASC, span_id ASC";
        AddParameters(cmd, snapshot.ProjectId, traceId, tracesEnd);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            spans.Add(SpanStorageRow.MapFromReader(reader));
        }

        return new TracesGetQueryResult(snapshot, spans);
    }
}
