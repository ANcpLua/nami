using System.Diagnostics;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;

namespace Nami.Collector.Storage;

internal sealed partial class DuckDbStore
{
    internal const string TracesSlowestHasAmbiguousSql = DuckDbStoreLogic.TracesSlowestHasAmbiguousSql;
    internal const string TracesSlowestCandidatesSql = DuckDbStoreLogic.TracesSlowestCandidatesSql;
    internal const string TracesSlowestSql = DuckDbStoreLogic.TracesSlowestSql;

    private const string RecordDefiniteP3 = DuckDbStoreLogic.RecordDefiniteP3;
    private const string RecordMaybeP3 = DuckDbStoreLogic.RecordMaybeP3;
    private const string MetricDefiniteP3 = DuckDbStoreLogic.MetricDefiniteP3;
    private const string MetricMaybeP3 = DuckDbStoreLogic.MetricMaybeP3;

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

        try
        {
            return await ExecuteReadAsync(
                con => ExecuteAnalyticalInMvccTransaction(con, projectId, snapshotId, query, ct),
                ct).ConfigureAwait(false);
        }
        catch (DuckDBException full) when (full.Message.Contains("Out of Memory", StringComparison.OrdinalIgnoreCase))
        {
            throw new QuestionTooLargeException(full);
        }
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
        ulong sequence;
        using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = tx;
            lookup.CommandText =
                "SELECT captured_at_unix_nano, watermarks_json, visible_seq FROM read_snapshots WHERE project_id = $1 AND snapshot_id = $2 AND expires_unix_nano > $3";
            AddParameters(lookup, projectId, snapshotId, now);
            using var reader = lookup.ExecuteReader();
            if (!reader.Read())
                throw new SnapshotUnavailableException();
            capturedAtNano = DuckDbValueReader.Read<ulong>(reader, 0, 0);
            watermarksJson = DuckDbValueReader.ReadString(reader, 1) ?? "[]";
            sequence = DuckDbValueReader.Read<ulong>(reader, 2, 0);
        }

        // The statements of the tools read the versioned tables through their read macros, with the project and
        // this number (VersionedTable.ReadMacro); SnapshotVersionTests refuses one that names such a table itself.
        var capturedAt = NamiTimeConversions.NanosToDateTimeOffset(capturedAtNano);
        var signals = DeserializeSignals(watermarksJson);
        var windowSpec = DuckDbStoreLogic.SelectWindowSpec(query);

        if (windowSpec.IsAbsoluteAfter(capturedAt))
        {
            tx.Commit();
            return new InvalidSinceResult(WindowSpec.InvalidSinceMessage);
        }

        if (windowSpec.Service is { } requestedService)
        {
            if (FindUnknownService(connection, tx, projectId, requestedService, signals, sequence, ct) is { } unknown)
            {
                tx.Commit();
                return unknown;
            }
        }

        var start = windowSpec.ResolveStart(capturedAt);
        var startNano = NamiTimeConversions.ToUnixNanoUnsigned(start);
        var endNano = NamiTimeConversions.ToUnixNanoUnsigned(capturedAt);
        ulong? changedAtNano = null;
        if (DuckDbStoreLogic.SelectChangedAt(query) is { } change)
        {
            changedAtNano = NamiTimeConversions.ToUnixNanoUnsigned(change.ResolveStart(capturedAt));
            if (change.IsAbsoluteAfter(capturedAt) || changedAtNano <= startNano)
            {
                tx.Commit();
                return new InvalidSinceResult(WindowSpec.InvalidChangeMessage, "changed_at");
            }
        }

        var watermarks = DuckDbStoreLogic.ComputeWatermarks(signals, windowSpec.Service);
        var tracesEnd = DuckDbStoreLogic.SignalWindowEnd(endNano, watermarks, "traces");
        var logsEnd = DuckDbStoreLogic.SignalWindowEnd(endNano, watermarks, "logs");
        var handle = new SnapshotHandle(snapshotId, projectId, capturedAt, signals, sequence);
        var filters = AttributeFilterMatcher.Combine(windowSpec.Attributes, windowSpec.SessionIdFilter);

        AnalyticalResult result = query switch
        {
            SourcesStatusQuery => RunSourcesStatusSql(connection, tx, handle, windowSpec.Service, filters,
                startNano, tracesEnd, logsEnd, endNano, ct),
            ErrorsRecentQuery => RunErrorsRecentSql(connection, tx, handle, windowSpec.Service, filters,
                startNano, tracesEnd, logsEnd, changedAtNano, ct),
            TracesSlowestQuery q => RunTracesSlowestSql(connection, tx, handle, windowSpec.Service,
                filters, q.Operation, q.Limit, startNano, tracesEnd, ct),
            LogsSearchQuery q => RunLogsSearchSql(connection, tx, handle, windowSpec.Service, filters,
                q, startNano, logsEnd, ct),
            ChangesRecentQuery => RunChangesRecentSql(connection, tx, handle, windowSpec.Service, filters,
                endNano, ct),
            TracesGetQuery q => RunTracesGetSql(connection, tx, handle, q.TraceId, tracesEnd, ct),
            SessionsSearchQuery => RunSessionsSearchSql(connection, tx, handle, windowSpec.Service,
                filters, startNano, tracesEnd, logsEnd,
                windowSpec.Service is null ? tracesEnd : DuckDbStoreLogic.SignalWindowEnd(endNano, DuckDbStoreLogic.ComputeWatermarks(signals, null), "traces"),
                windowSpec.Service is null ? logsEnd : DuckDbStoreLogic.SignalWindowEnd(endNano, DuckDbStoreLogic.ComputeWatermarks(signals, null), "logs"),
                ct),
            SessionsGetQuery q => RunSessionsGetSql(connection, tx, handle, q.SessionId, tracesEnd, logsEnd, ct),
            NamesSentQuery => RunNamesSentSql(connection, tx, handle, windowSpec.Service, filters,
                startNano, tracesEnd, logsEnd, endNano, ct),
            InstrumentationStatusQuery q => RunInstrumentationStatusSql(connection, tx, handle,
                windowSpec.Service ?? throw new InvalidOperationException("instrumentation_status requires service."),
                q.Signal, q.ScopePrefix, filters, startNano, tracesEnd, logsEnd, endNano, ct),
            InterfacesStatusQuery q => RunInterfacesStatusSql(connection, tx, handle, windowSpec.Service, filters,
                q, startNano, tracesEnd, endNano, changedAtNano, ct),
            null => throw new UnreachableException()
        };

        tx.Commit();
        return result;
    }

    private static UnknownServiceResult? FindUnknownService(
        DuckDBConnection connection,
        DbTransaction tx,
        string projectId,
        string service,
        IReadOnlyList<SignalWatermarkRow> signals,
        ulong sequence,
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
                                     SELECT 1 FROM resource_observations_at($1, $3) WHERE service_name = $2
                                     UNION ALL
                                     SELECT 1 FROM spans_at($1, $3) WHERE service_name = $2
                                     UNION ALL
                                     SELECT 1 FROM logs_at($1, $3) WHERE service_name = $2
                                 )
                                 """;
            AddParameters(exists, projectId, service, sequence);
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
                                   SELECT service_name FROM resource_observations_at($1, $2)
                                   UNION ALL
                                   SELECT service_name FROM spans_at($1, $2) WHERE service_name IS NOT NULL
                                   UNION ALL
                                   SELECT service_name FROM logs_at($1, $2) WHERE service_name IS NOT NULL
                               )
                               """;
            AddParameters(list, projectId, sequence);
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
        IReadOnlyList<QueryAttributeFilter>? attributes,
        ulong startNano,
        ulong tracesEnd,
        ulong logsEnd,
        ulong endNano,
        CancellationToken ct)
    {
        var errorRecords = new Dictionary<(string Service, string Signal), long>();
        foreach (var (signal, definiteSql, ambiguousSql, end) in ((string, string, string, ulong)[])
                 [("traces", DuckDbStoreLogic.WindowSpansSql, DuckDbStoreLogic.WindowSpansAmbiguousSql, tracesEnd), ("logs", DuckDbStoreLogic.WindowLogsSql, DuckDbStoreLogic.WindowLogsAmbiguousSql, logsEnd)])
        {
            foreach (var (name, records) in ReadWindow(connection, tx, snapshot, service, attributes, definiteSql, ambiguousSql, startNano, end, ct))
                errorRecords[(name, signal)] = records.OfAnError;
        }

        if (attributes is null or { Count: 0 })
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
                    ? "SELECT DISTINCT service_name FROM resource_observations_at($1, $2)"
                    : "SELECT DISTINCT service_name FROM resource_observations_at($1, $3) WHERE service_name = $2";
                if (service is null)
                    AddParameters(cmd, snapshot.ProjectId, snapshot.VisibleSequence);
                else
                    AddParameters(cmd, snapshot.ProjectId, service, snapshot.VisibleSequence);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (DuckDbValueReader.ReadString(reader, 0) is { } svc)
                        services.Add(svc);
                }
            }

            // A service that was asked for is answered for; where nothing has arrived there is none to name.
            if (services.Count is 0 && service is not null) services.Add(service);
            return new SourcesStatusQueryResult(snapshot, [.. services], snapshot.Signals.Count, errorRecords,
                PersonalNumbers: ReadPersonalNumbers(connection, tx, snapshot, service, startNano, tracesEnd, logsEnd, ct));
        }

        var filtersJson = AttributeFilterMatcher.SerializeSqlFilters(attributes);
        var matchedServices = new SortedSet<string>(StringComparer.Ordinal);
        var signalMax = new Dictionary<(string Service, string Signal), ulong>();

        void RecordSignal(string svc, string signal, ulong lastSeen)
        {
            matchedServices.Add(svc);
            RecordMaxSignal(signalMax, svc, signal, lastSeen);
        }

        AggregateSignalQuery(connection, tx, snapshot, service, filtersJson, attributes,
            DuckDbStoreLogic.SourcesSpansDefiniteSql, DuckDbStoreLogic.SourcesSpansAmbiguousSql, "traces", tracesEnd, RecordSignal, ct);
        AggregateSignalQuery(connection, tx, snapshot, service, filtersJson, attributes,
            DuckDbStoreLogic.SourcesLogsDefiniteSql, DuckDbStoreLogic.SourcesLogsAmbiguousSql, "logs", logsEnd, RecordSignal, ct);
        AggregateSignalQuery(connection, tx, snapshot, service, filtersJson, attributes,
            DuckDbStoreLogic.SourcesMetricsDefiniteSql, DuckDbStoreLogic.SourcesMetricsAmbiguousSql, "metrics", endNano, RecordSignal, ct);
        AggregateResourceObservations(connection, tx, snapshot, service, filtersJson, attributes,
            matchedServices, ct);

        if (matchedServices.Count is 0 && service is not null)
            matchedServices.Add(service);

        long evidenceCount;
        using (var countCmd = connection.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText =
                "SELECT (SELECT count(*) FROM spans_at($1, $2))" +
                " + (SELECT count(*) FROM logs_at($1, $2))" +
                " + (SELECT count(*) FROM metric_series_at($1, $2))" +
                " + (SELECT count(*) FROM resource_observations_at($1, $2))";
            AddParameters(countCmd, snapshot.ProjectId, snapshot.VisibleSequence);
            evidenceCount = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var activities = new List<SignalActivity>(signalMax.Count);
        foreach (var ((svc, signal), lastSeen) in signalMax)
            activities.Add(new SignalActivity(svc, signal, lastSeen));

        return new SourcesStatusQueryResult(snapshot, [.. matchedServices], evidenceCount, errorRecords, activities);
    }

    /// <summary>What <see cref="DuckDbStoreLogic.WindowLogsSql" /> or <see cref="DuckDbStoreLogic.WindowSpansSql" /> says of one service.</summary>
    private readonly record struct WindowRecords(long All, long OfAnError, long ErrorLines);

    private static Dictionary<string, WindowRecords> ReadWindow(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        IReadOnlyList<QueryAttributeFilter>? attributes,
        string definiteSql,
        string ambiguousSql,
        ulong startNano,
        ulong endNano,
        CancellationToken ct)
    {
        var filters = attributes is { Count: > 0 } ? attributes : null;
        var found = new Dictionary<string, WindowRecords>(StringComparer.Ordinal);
        Read(definiteSql, isDecided: true);
        if (filters is not null) Read(ambiguousSql, isDecided: false);
        return found;

        void Read(string sql, bool isDecided)
        {
            using var command = connection.CreateCommand();
            command.Transaction = (DuckDBTransaction)tx;
            command.CommandText = sql;
            AddParameters(command, snapshot.ProjectId, (object?)service ?? DBNull.Value, startNano, endNano,
                filters is null ? "[]" : AttributeFilterMatcher.SerializeSqlFilters(filters), snapshot.VisibleSequence);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (!isDecided && !AttributeFilterMatcher.MatchesRecord(filters, DuckDbValueReader.ReadString(reader, 4),
                        DuckDbValueReader.ReadString(reader, 5), DuckDbValueReader.ReadString(reader, 6)))
                    continue;
                var name = reader.GetString(0);
                var before = found.GetValueOrDefault(name);
                found[name] = new WindowRecords(before.All + Count(1), before.OfAnError + Count(2), before.ErrorLines + Count(3));
            }

            long Count(int column) => Convert.ToInt64(reader.GetValue(column), CultureInfo.InvariantCulture);
        }
    }

    private static void AggregateSignalQuery(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        string filtersJson,
        IReadOnlyList<QueryAttributeFilter> attributes,
        string definiteSql,
        string ambiguousSql,
        string signalName,
        ulong upperBoundNano,
        Action<string, string, ulong> recordSignal,
        CancellationToken ct)
    {
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = definiteSql;
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            cmd.Parameters.Add(new DuckDBParameter { Value = filtersJson });
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.VisibleSequence });
            cmd.Parameters.Add(new DuckDBParameter { Value = upperBoundNano });
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                recordSignal(reader.GetString(0), signalName, DuckDbValueReader.Read<ulong>(reader, 1, 0));
            }
        }

        using (var ambigCmd = connection.CreateCommand())
        {
            ambigCmd.Transaction = tx;
            ambigCmd.CommandText = ambiguousSql;
            ambigCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            ambigCmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            ambigCmd.Parameters.Add(new DuckDBParameter { Value = filtersJson });
            ambigCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.VisibleSequence });
            ambigCmd.Parameters.Add(new DuckDBParameter { Value = upperBoundNano });
            using var reader = ambigCmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var attrsJson = DuckDbValueReader.ReadString(reader, 2);
                var resJson = DuckDbValueReader.ReadString(reader, 3);
                var sessId = DuckDbValueReader.ReadString(reader, 4);
                if (AttributeFilterMatcher.MatchesRecord(attributes, attrsJson, resJson, sessId))
                    recordSignal(reader.GetString(0), signalName, DuckDbValueReader.Read<ulong>(reader, 1, 0));
            }
        }
    }

    private static void AggregateResourceObservations(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        string filtersJson,
        IReadOnlyList<QueryAttributeFilter> attributes,
        SortedSet<string> matchedServices,
        CancellationToken ct)
    {
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = DuckDbStoreLogic.SourcesResourcesDefiniteSql;
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            cmd.Parameters.Add(new DuckDBParameter { Value = filtersJson });
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.VisibleSequence });
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (DuckDbValueReader.ReadString(reader, 0) is { } svc)
                    matchedServices.Add(svc);
            }
        }

        using (var ambigCmd = connection.CreateCommand())
        {
            ambigCmd.Transaction = tx;
            ambigCmd.CommandText = DuckDbStoreLogic.SourcesResourcesAmbiguousSql;
            ambigCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            ambigCmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            ambigCmd.Parameters.Add(new DuckDBParameter { Value = filtersJson });
            ambigCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.VisibleSequence });
            using var reader = ambigCmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var svc = DuckDbValueReader.ReadString(reader, 0);
                var attrsJson = DuckDbValueReader.ReadString(reader, 1);
                if (svc is not null && AttributeFilterMatcher.MatchesResource(attributes, attrsJson))
                    matchedServices.Add(svc);
            }
        }
    }

    private static List<PersonalNumbersAt> ReadPersonalNumbers(DuckDBConnection connection, DbTransaction tx, SnapshotHandle snapshot,
        string? service, ulong startNano, ulong tracesEnd, ulong logsEnd, CancellationToken ct)
    {
        var found = new List<PersonalNumbersAt>();
        foreach (var (signal, sql, end) in ((string, string, ulong)[])[("traces", PersonalNumbersSql.SpansSql, tracesEnd), ("logs", PersonalNumbersSql.LogsSql, logsEnd)])
        {
            using var command = connection.CreateCommand();
            command.Transaction = (DuckDBTransaction)tx;
            command.CommandText = sql;
            AddParameters(command, snapshot.ProjectId, (object?)service ?? DBNull.Value, startNano, end, snapshot.VisibleSequence);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                found.Add(new PersonalNumbersAt(reader.GetString(0), signal, reader.GetString(1), reader.GetString(2), reader.GetInt64(3)));
            }
        }

        return found;
    }

    private static ErrorsRecentQueryResult RunErrorsRecentSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        IReadOnlyList<QueryAttributeFilter>? attributes,
        ulong startNano,
        ulong tracesEnd,
        ulong logsEnd,
        ulong? changedAtNano,
        CancellationToken ct)
    {
        var hasFilter = attributes is { Count: > 0 };
        var filtersJson = hasFilter ? AttributeFilterMatcher.SerializeSqlFilters(attributes!) : null;

        var logs = new List<ErrorLogCandidate>();
        using (var logCmd = connection.CreateCommand())
        {
            logCmd.Transaction = tx;
            logCmd.CommandText = hasFilter ? DuckDbStoreLogic.ErrorsLogsFilteredSql : DuckDbStoreLogic.ErrorsLogsUnfilteredSql;
            logCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            logCmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            logCmd.Parameters.Add(new DuckDBParameter { Value = startNano });
            logCmd.Parameters.Add(new DuckDBParameter { Value = logsEnd });
            if (filtersJson is not null)
                logCmd.Parameters.Add(new DuckDBParameter { Value = filtersJson });
            logCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.VisibleSequence });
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
                    DuckDbValueReader.ReadString(reader, 7),
                    DuckDbValueReader.ReadString(reader, 8),
                    DuckDbValueReader.ReadString(reader, 9),
                    DuckDbValueReader.Read<byte>(reader, 10, 0),
                    DuckDbValueReader.Read<ulong>(reader, 11),
                    DuckDbValueReader.Read<ulong>(reader, 12),
                    DuckDbValueReader.Read<byte>(reader, 13),
                    DuckDbValueReader.ReadString(reader, 14),
                    hasFilter ? reader.GetBoolean(15) : true,
                    hasFilter ? DuckDbValueReader.ReadString(reader, 16) : null,
                    hasFilter ? DuckDbValueReader.ReadString(reader, 17) : null));
            }
        }

        var spans = new List<ErrorSpanCandidate>();
        using (var spanCmd = connection.CreateCommand())
        {
            spanCmd.Transaction = tx;
            spanCmd.CommandText = hasFilter ? DuckDbStoreLogic.ErrorsSpansFilteredSql : DuckDbStoreLogic.ErrorsSpansUnfilteredSql;
            spanCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            spanCmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            spanCmd.Parameters.Add(new DuckDBParameter { Value = startNano });
            spanCmd.Parameters.Add(new DuckDBParameter { Value = tracesEnd });
            if (filtersJson is not null)
                spanCmd.Parameters.Add(new DuckDBParameter { Value = filtersJson });
            spanCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.VisibleSequence });
            using var reader = spanCmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                spans.Add(new ErrorSpanCandidate(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    DuckDbValueReader.Read<ulong>(reader, 3, 0),
                    DuckDbValueReader.Read<ulong>(reader, 4, 0),
                    DuckDbValueReader.Read<byte>(reader, 5, 0),
                    DuckDbValueReader.ReadString(reader, 6),
                    DuckDbValueReader.ReadString(reader, 7),
                    DuckDbValueReader.ReadString(reader, 8),
                    DuckDbValueReader.ReadString(reader, 9),
                    hasFilter ? reader.GetBoolean(10) : true,
                    hasFilter ? DuckDbValueReader.ReadString(reader, 11) : null,
                    hasFilter ? DuckDbValueReader.ReadString(reader, 12) : null));
            }
        }

        var spansOfTheWindow = ReadWindow(connection, tx, snapshot, service, attributes, DuckDbStoreLogic.WindowSpansSql, DuckDbStoreLogic.WindowSpansAmbiguousSql, startNano, tracesEnd, ct);
        var logsOfTheWindow = ReadWindow(connection, tx, snapshot, service, attributes, DuckDbStoreLogic.WindowLogsSql, DuckDbStoreLogic.WindowLogsAmbiguousSql, startNano, logsEnd, ct);
        return new ErrorsRecentQueryResult(snapshot, logs, spans,
            spansOfTheWindow.Values.Concat(logsOfTheWindow.Values).Sum(static records => records.All),
            logsOfTheWindow.Values.Sum(static records => records.ErrorLines),
            changedAtNano is { } changedAt
                ? new ChangeInWindow(changedAt, ReadSpansAroundChange(connection, tx, snapshot, service, attributes, startNano, tracesEnd, changedAt,
                    CallsWithErrors(logs, spans, changedAt), ct))
                : null);

        List<CallWithErrors> CallsWithErrors(List<ErrorLogCandidate> logs, List<ErrorSpanCandidate> spans, ulong changedAt) =>
        [
            .. logs.Where(log => log.SpanName is not null && (log.VerifiedInSql || AttributeFilterMatcher.MatchesRecord(attributes, log.AttributesJson, log.ResourceJson, log.SessionId)))
                .Select(static log => (Service: log.ServiceName, Name: log.SpanName!, log.Call, Start: log.SpanStartUnixNano ?? 0, End: log.SpanEndUnixNano ?? 0))
                .Concat(spans.Where(span => span.VerifiedInSql || AttributeFilterMatcher.MatchesRecord(attributes, span.AttributesJson, span.ResourceJson, span.SessionId))
                    .Select(static span => (Service: span.ServiceName, span.Name, span.Call, Start: span.StartTimeUnixNano, End: span.EndTimeUnixNano)))
                .GroupBy(static one => (Service: one.Service ?? "unknown", one.Name, one.Call))
                .Select(same => new CallWithErrors(same.Key.Service, same.Key.Name, same.Key.Call,
                    same.Where(one => one.Start < changedAt && one.End > one.Start).Select(static one => one.End - one.Start).DefaultIfEmpty().Max()))
        ];
    }

    private static Dictionary<(string Service, string Name, string? Call), SpansAroundChange> ReadSpansAroundChange(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        IReadOnlyList<QueryAttributeFilter>? attributes,
        ulong startNano,
        ulong tracesEnd,
        ulong changedAtNano,
        IReadOnlyList<CallWithErrors> calls,
        CancellationToken ct)
    {
        var filters = attributes is { Count: > 0 } ? attributes : null;
        var found = new Dictionary<(string Service, string Name, string? Call), SpansAroundChange>();
        if (calls.Count == 0) return found;
        Read(DuckDbStoreLogic.SpansAroundChangeSql, isDecided: true);
        if (filters is not null) Read(DuckDbStoreLogic.SpansAroundChangeAmbiguousSql, isDecided: false);
        return found;

        void Read(string sql, bool isDecided)
        {
            using var command = connection.CreateCommand();
            command.Transaction = (DuckDBTransaction)tx;
            command.CommandText = sql;
            AddParameters(command, snapshot.ProjectId, (object?)service ?? DBNull.Value, startNano, tracesEnd,
                filters is null ? "[]" : AttributeFilterMatcher.SerializeSqlFilters(filters), snapshot.VisibleSequence, changedAtNano,
                new JsonArray([.. calls.Select(static call => new JsonObject
                {
                    ["service"] = call.Service, ["name"] = call.Name, ["call"] = call.Call, ["longest"] = call.Longest
                })]).ToJsonString());
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (!isDecided && !AttributeFilterMatcher.MatchesRecord(filters, DuckDbValueReader.ReadString(reader, 8),
                        DuckDbValueReader.ReadString(reader, 9), DuckDbValueReader.ReadString(reader, 10)))
                    continue;
                var key = (reader.GetString(0), reader.GetString(1), DuckDbValueReader.ReadString(reader, 2));
                found[key] = found.GetValueOrDefault(key) + new SpansAroundChange(reader.GetInt64(3), DuckDbValueReader.Read<ulong>(reader, 4),
                    reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7));
            }
        }
    }

    private static TracesSlowestQueryResult RunTracesSlowestSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        IReadOnlyList<QueryAttributeFilter>? attributes,
        string? operation,
        int limit,
        ulong startNano,
        ulong tracesEnd,
        CancellationToken ct)
    {
        var hasFilter = attributes is { Count: > 0 };
        var filtersJson = hasFilter ? AttributeFilterMatcher.SerializeSqlFilters(attributes!) : null;
        var hasAmbiguous = false;
        if (filtersJson is not null)
        {
            using var checkCmd = connection.CreateCommand();
            checkCmd.Transaction = tx;
            checkCmd.CommandText = TracesSlowestHasAmbiguousSql;
            checkCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            checkCmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            checkCmd.Parameters.Add(new DuckDBParameter { Value = filtersJson });
            checkCmd.Parameters.Add(new DuckDBParameter { Value = startNano });
            checkCmd.Parameters.Add(new DuckDBParameter { Value = tracesEnd });
            checkCmd.Parameters.Add(new DuckDBParameter { Value = snapshot.VisibleSequence });
            hasAmbiguous = checkCmd.ExecuteScalar() is true;
        }

        long spanCount;
        using (var countCmd = connection.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT count(*) FROM spans_at($1, $2)";
            AddParameters(countCmd, snapshot.ProjectId, snapshot.VisibleSequence);
            spanCount = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        if (hasAmbiguous)
        {
            return RunTracesSlowestWithCSharpFilter(connection, tx, snapshot, service, filtersJson!, attributes!,
                operation, limit, startNano, tracesEnd, spanCount, ct);
        }

        var traces = new List<SlowTraceCandidate>(Math.Min(limit, 100));
        var matched = 0;
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = hasFilter
                ? DuckDbStoreLogic.TracesSlowestFilteredSql
                : DuckDbStoreLogic.TracesSlowestSql;
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            cmd.Parameters.Add(new DuckDBParameter { Value = startNano });
            cmd.Parameters.Add(new DuckDBParameter { Value = tracesEnd });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)operation ?? DBNull.Value });
            cmd.Parameters.Add(new DuckDBParameter { Value = limit });
            if (filtersJson is not null)
                cmd.Parameters.Add(new DuckDBParameter { Value = filtersJson });
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.VisibleSequence });

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                traces.Add(new SlowTraceCandidate(
                    reader.GetString(0),
                    reader.GetString(1),
                    DuckDbValueReader.Read<ulong>(reader, 2, 0),
                    DuckDbValueReader.Read<ulong>(reader, 3, 0),
                    reader.GetString(4),
                    reader.GetBoolean(6),
                    reader.GetInt64(7)));
                matched = Convert.ToInt32(reader.GetInt64(5), CultureInfo.InvariantCulture);
            }
        }

        return new TracesSlowestQueryResult(snapshot, WithRepeatedCalls(connection, tx, snapshot, traces, startNano, tracesEnd, ct), matched, spanCount);
    }

    private static List<SlowTraceCandidate> WithRepeatedCalls(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        List<SlowTraceCandidate> traces,
        ulong startNano,
        ulong tracesEnd,
        CancellationToken ct)
    {
        if (traces.Count == 0) return traces;
        var repeated = new Dictionary<string, RepeatedCallCandidate>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.Transaction = (DuckDBTransaction)tx;
        command.CommandText = RepeatedCallsSql.RepeatedCallsOfTracesSql;
        AddParameters(command, snapshot.ProjectId,
            JsonSerializer.Serialize([.. traces.Select(static trace => trace.TraceId)], StorageJsonSerializerContext.Default.IReadOnlyListString),
            startNano, tracesEnd, snapshot.VisibleSequence);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            repeated[reader.GetString(0)] = new RepeatedCallCandidate(reader.GetString(1), reader.GetString(2), DuckDbValueReader.ReadString(reader, 3),
                DuckDbValueReader.ReadString(reader, 4), reader.GetInt64(5), DuckDbValueReader.Read<ulong>(reader, 6, 0), reader.GetInt64(7));
        }

        return [.. traces.Select(trace => trace with { Repeated = repeated.GetValueOrDefault(trace.TraceId) })];
    }

    private static TracesSlowestQueryResult RunTracesSlowestWithCSharpFilter(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        string filtersJson,
        IReadOnlyList<QueryAttributeFilter> attributes,
        string? operation,
        int limit,
        ulong startNano,
        ulong tracesEnd,
        long spanCount,
        CancellationToken ct)
    {
        var candidates = new List<DuckDbStoreLogic.SlowTraceSpanCandidate>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = DuckDbStoreLogic.TracesSlowestCandidatesSql;
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            cmd.Parameters.Add(new DuckDBParameter { Value = startNano });
            cmd.Parameters.Add(new DuckDBParameter { Value = tracesEnd });
            cmd.Parameters.Add(new DuckDBParameter { Value = filtersJson });
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.VisibleSequence });
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                candidates.Add(new DuckDbStoreLogic.SlowTraceSpanCandidate(
                    reader.GetString(0),
                    reader.GetString(1),
                    DuckDbValueReader.ReadString(reader, 2),
                    reader.GetString(3),
                    DuckDbValueReader.Read<ulong>(reader, 4, 0),
                    DuckDbValueReader.Read<ulong>(reader, 5, 0),
                    DuckDbValueReader.Read<byte>(reader, 6, 0),
                    DuckDbValueReader.ReadString(reader, 7),
                    DuckDbValueReader.ReadString(reader, 8),
                    DuckDbValueReader.ReadString(reader, 9),
                    DuckDbValueReader.ReadString(reader, 10)));
            }
        }

        var (ranked, matchedCount) = DuckDbStoreLogic.RankSlowTraceCandidates(
            candidates, service, attributes, operation, limit, startNano, tracesEnd);
        return new TracesSlowestQueryResult(snapshot, WithRepeatedCalls(connection, tx, snapshot, ranked, startNano, tracesEnd, ct), matchedCount, spanCount);
    }

    private static LogsSearchQueryResult RunLogsSearchSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        IReadOnlyList<QueryAttributeFilter>? attributes,
        LogsSearchQuery search,
        ulong startNano,
        ulong logsEnd,
        CancellationToken ct)
    {
        const int MaxServiceCacheEntries = 256;
        var hasFilter = attributes is { Count: > 0 };
        var selectServiceFromSql = search.WithService && service is null;
        // Every hit is counted, in the answer's order, and only those of the requested page are kept.
        var logs = new List<LogSearchCandidate>();
        var matched = 0;
        string? lastServiceName = null;
        HashSet<string>? seenServiceNames = null;
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = DuckDbStoreLogic.SelectLogsSearchSql(hasFilter, selectServiceFromSql);
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            cmd.Parameters.Add(new DuckDBParameter { Value = startNano });
            cmd.Parameters.Add(new DuckDBParameter { Value = logsEnd });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)search.Query ?? DBNull.Value });
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.VisibleSequence });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)search.MinSeverityNumber ?? DBNull.Value });
            cmd.Parameters.Add(new DuckDBParameter { Value = search.WithStackTraces });
            if (hasFilter)
            {
                cmd.Parameters.Add(new DuckDBParameter { Value = AttributeFilterMatcher.SerializeSqlFilters(attributes!) });
                cmd.Parameters.Add(new DuckDBParameter { Value = search.WithAttributes });
            }
            else
            {
                cmd.Parameters.Add(new DuckDBParameter { Value = search.WithAttributes });
            }

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                string? rawAttributes = null;
                var readRawAttributes = false;
                if (hasFilter && !reader.GetBoolean(14))
                {
                    rawAttributes = DuckDbValueReader.ReadString(reader, 16);
                    readRawAttributes = true;
                    if (!AttributeFilterMatcher.MatchesRecord(attributes, rawAttributes,
                            DuckDbValueReader.ReadString(reader, 17), DuckDbValueReader.ReadString(reader, 15)))
                        continue;
                }
                var exceptionJson = DuckDbValueReader.ReadString(reader, 10);
                if (search.Query is { } query && !reader.GetBoolean(12) &&
                    !DuckDbStoreLogic.LogMatchesQuery(query, DuckDbValueReader.ReadString(reader, 8), exceptionJson is not null,
                        DuckDbValueReader.ReadString(reader, 13)))
                    continue;
                if (matched++ < search.Offset || logs.Count == search.Capacity)
                    continue;
                var attributesJson = search.WithAttributes
                    ? (readRawAttributes ? rawAttributes : DuckDbValueReader.ReadString(reader, hasFilter ? 16 : 14))
                    : null;
                string? serviceName;
                if (!search.WithService)
                {
                    serviceName = null;
                }
                else if (service is not null)
                {
                    serviceName = service;
                }
                else
                {
                    var rawService = DuckDbValueReader.ReadString(reader, 9);
                    if (rawService is null)
                    {
                        serviceName = null;
                    }
                    else if (string.Equals(rawService, lastServiceName, StringComparison.Ordinal))
                    {
                        serviceName = lastServiceName;
                    }
                    else
                    {
                        seenServiceNames ??= new HashSet<string>(StringComparer.Ordinal);
                        if (seenServiceNames.TryGetValue(rawService, out var cached))
                        {
                            serviceName = cached;
                        }
                        else
                        {
                            if (seenServiceNames.Count < MaxServiceCacheEntries)
                                seenServiceNames.Add(rawService);
                            serviceName = rawService;
                        }

                        lastServiceName = serviceName;
                    }
                }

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
                    serviceName,
                    exceptionJson,
                    DuckDbValueReader.ReadString(reader, 11),
                    attributesJson));
            }
        }

        long logCount;
        using (var countCmd = connection.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT count(*) FROM logs_at($1, $2)";
            AddParameters(countCmd, snapshot.ProjectId, snapshot.VisibleSequence);
            logCount = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return new LogsSearchQueryResult(snapshot, logs, search.Offset, matched, logCount);
    }

    private static ChangesRecentQueryResult RunChangesRecentSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        IReadOnlyList<QueryAttributeFilter>? attributes,
        ulong endNano,
        CancellationToken ct)
    {
        var hasFilter = attributes is { Count: > 0 };
        var filtersJson = hasFilter ? AttributeFilterMatcher.SerializeSqlFilters(attributes!) : null;
        var resources = new List<ResourceObservationRow>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = hasFilter ? DuckDbStoreLogic.ChangesRecentFilteredSql : DuckDbStoreLogic.ChangesRecentUnfilteredSql;
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.ProjectId });
            cmd.Parameters.Add(new DuckDBParameter { Value = endNano });
            cmd.Parameters.Add(new DuckDBParameter { Value = (object?)service ?? DBNull.Value });
            if (filtersJson is not null)
                cmd.Parameters.Add(new DuckDBParameter { Value = filtersJson });
            cmd.Parameters.Add(new DuckDBParameter { Value = snapshot.VisibleSequence });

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
            countCmd.CommandText = "SELECT count(*) FROM resource_observations_at($1, $2)";
            AddParameters(countCmd, snapshot.ProjectId, snapshot.VisibleSequence);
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
        cmd.CommandText = DuckDbStoreLogic.TracesGetSql;
        AddParameters(cmd, snapshot.ProjectId, traceId, tracesEnd, snapshot.VisibleSequence);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            spans.Add(SpanStorageRow.MapFromReader(reader));
        }

        return new TracesGetQueryResult(snapshot, spans);
    }
}
