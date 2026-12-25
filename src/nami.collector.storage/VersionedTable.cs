namespace Nami.Collector.Storage;

/// <summary>
///     A table whose rows a snapshot reads, and every statement that keeps a snapshot's answer the same while the
///     table changes. A snapshot answers the same for as long as it lives, and a tool call takes one.
///     <para>
///         Every write takes the next number of one counter and stores it with the rows it writes
///         (<c>ingest_seq</c>). A snapshot keeps the number of the last write before it (<c>visible_seq</c>) and
///         reads the rows whose number is at most its own, so what is written later does not reach it. A row that
///         a later write replaces, or that retention removes, is first copied into the table's history with that
///         write's number as <c>ended_seq</c>, but only while a live snapshot can still read it; the snapshot reads
///         that version there. History goes when no live snapshot can read it.
///     </para>
///     <para>
///         So a tool call costs one row in <c>read_snapshots</c>, and a write what it replaces or removes. Until
///         14 Dec 2026 the first write after a tool call stored a compressed copy of every row of the project in
///         each open snapshot: 435 ms and 10.7 MB a tool call at 120,000 spans that day, growing with the rows
///         stored and with the calls.
///     </para>
///     <para>
///         What a tool pays for it is planning, not reading: a statement plans about 1.5 ms longer for each
///         <see cref="ReadMacro" /> it names than for the table itself, 1.2 ms of that for the history, whether or
///         not the history holds a row. Measured on 15 Dec 2026 with DuckDB 2.0.1 on a store of 120,000 spans
///         and a machine that ran other builds: <c>count(*)</c> took 0.3 ms on <c>spans</c> and 1.9 ms through
///         <c>spans_at</c>, and traces_slowest planned for 18 of its 76 ms. A macro of named columns and plain
///         UNION ALL planned no faster, and a statement prepared once ran no faster than one planned at every
///         call (2.2 and 1.8 ms for the count, 80 and 76 ms for traces_slowest), so neither saves it. Leaving
///         the history out while it is empty would: at the price of two texts of every tool statement, of which
///         the tests of an ordinary day would run one. eng/scripts/tool_latency.py measures a tool end to end.
///     </para>
///     <para>
///         A table takes part by three things: a column <c>ingest_seq</c> and a history table (the row with
///         <c>ended_seq</c>) in <c>contracts/models/storage-rows.tsp</c>, and a line here. The store derives the
///         rest from <see cref="All" />, and SnapshotVersionTests fails when the three disagree or when a statement
///         reads such a table without its <see cref="ReadMacro" />.
///     </para>
/// </summary>
internal sealed class VersionedTable
{
    public static readonly VersionedTable Spans = new(SpanStorageRow.TableName, SpanHistoryRow.TableName,
        SpanStorageRow.SelectColumnList, SpanStorageRow.KeyColumns, SpanStorageRow.StageTableName,
        hasTraceIdIndex: true);

    public static readonly VersionedTable Logs = new(LogStorageRow.TableName, LogHistoryRow.TableName,
        LogStorageRow.SelectColumnList, LogStorageRow.KeyColumns, LogStorageRow.StageTableName,
        hasTraceIdIndex: true);

    /// <summary>sources_status with a filter reads the series; no tool reads a metric value through a snapshot.</summary>
    public static readonly VersionedTable MetricSeries = new(MetricSeriesRow.TableName,
        MetricSeriesHistoryRow.TableName, MetricSeriesRow.SelectColumnList, MetricSeriesRow.KeyColumns,
        MetricSeriesRow.StageTableName);

    public static readonly VersionedTable ResourceObservations = new(ResourceObservationRow.TableName,
        ResourceObservationHistoryRow.TableName, ResourceObservationRow.SelectColumnList,
        ResourceObservationRow.KeyColumns, ResourceObservationRow.StageTableName);

    public static readonly IReadOnlyList<VersionedTable> All = [Spans, Logs, MetricSeries, ResourceObservations];

    /// <summary>
    ///     The largest number a row, a history row or a snapshot holds, 0 for none: the counter goes on above it
    ///     after a restart, so a write of the restarted engine is later than each of them.
    /// </summary>
    public static readonly string NewestNumberSql = "SELECT coalesce(max(number), 0) FROM (" +
        string.Join(" UNION ALL ", All.SelectMany(static table => new[]
        {
            $"SELECT max(ingest_seq) AS number FROM {table.Table}",
            $"SELECT max(ended_seq) AS number FROM {table.History}"
        })) + " UNION ALL SELECT max(visible_seq) AS number FROM read_snapshots)";

    /// <summary>The smallest <c>ended_seq</c> of any history row, 0 while the histories are empty.</summary>
    public static readonly string OldestHistorySql = "SELECT coalesce(min(number), 0) FROM (" +
        string.Join(" UNION ALL ", All.Select(static table => $"SELECT min(ended_seq) AS number FROM {table.History}")) +
        ")";

    private readonly string _columns;

    private VersionedTable(string table, string history, string columns, string[] key, string stage,
        bool hasTraceIdIndex = false)
    {
        Table = table;
        History = history;
        _columns = columns;
        KeyColumnCount = key.Length;
        ReadMacro = table + "_at";
        ReadMacroDdl =
            $"CREATE OR REPLACE MACRO {ReadMacro}(project, sequence) AS TABLE " +
            $"SELECT * FROM {table} WHERE project_id = project AND ingest_seq <= sequence UNION ALL BY NAME " +
            $"SELECT * EXCLUDE (ended_seq) FROM {history} WHERE project_id = project AND ingest_seq <= sequence " +
            "AND ended_seq > sequence";
        var keys = string.Join(", ", key.Select(static column => "\"" + column + "\""));
        KeepStagedSql = KeepWhereSql($"({keys}) IN (SELECT {keys} FROM temp.main.\"{stage}\")", 1, 2);
        KeepStagedByTraceIdSql = hasTraceIdIndex
            ? KeepWhereSql($"\"trace_id\" = $3 AND ({keys}) IN (SELECT {keys} FROM temp.main.\"{stage}\")", 1, 2)
            : null;
        ReturningKeyVersionSql = $" RETURNING {keys}, \"ingest_seq\"";
        UnkeepKeySql = BuildUnkeep(history, key);
        PurgeSql = BuildPurge(history);
    }

    public string Table { get; }

    public string History { get; }

    public int KeyColumnCount { get; }

    /// <summary>
    ///     What a statement of a tool names where it would name the table: <c>spans_at($1, $n)</c>, with the project
    ///     and the snapshot's number as parameters. It yields the stored rows of the project written up to that
    ///     number, and from the history the versions that were replaced or removed after it.
    /// </summary>
    public string ReadMacro { get; }

    /// <summary>Defines <see cref="ReadMacro" />. A macro is no part of the storage schema: the store writes it at every start.</summary>
    public string ReadMacroDdl { get; }

    /// <summary>
    ///     Keeps the stored rows of a staged batch's keys that a live snapshot can read, before the batch replaces
    ///     them: <c>$1</c> is the write's number and <c>$2</c> the newest live snapshot's.
    /// </summary>
    public string KeepStagedSql { get; }

    /// <summary>
    ///     Narrowed form of <see cref="KeepStagedSql" /> for tables with a single-column <c>trace_id</c> ART index:
    ///     <c>$3</c> pins one <c>trace_id</c> so DuckDB performs an index scan instead of scanning the whole table.
    /// </summary>
    public string? KeepStagedByTraceIdSql { get; }

    /// <summary>
    ///     RETURNING clause appended to a conflict merge when history rows were kept, returning each affected row's
    ///     primary key columns followed by its resulting <c>ingest_seq</c> so unchanged rows can be removed from
    ///     history without re-scanning the main table.
    /// </summary>
    public string ReturningKeyVersionSql { get; }

    /// <summary>
    ///     Takes back one row <see cref="KeepStagedSql" /> kept for a record that came again and changed nothing:
    ///     touches only the history table (never scans the main table). <c>$1</c> is the write's number and
    ///     <c>$2..$N</c> are the row's primary key columns.
    /// </summary>
    public string UnkeepKeySql { get; }

    /// <summary>
    ///     Removes the history no live snapshot can read: what ended at or before <c>$1</c>, the number of the
    ///     oldest live snapshot. A history row is no recorded telemetry: a write replaced it or retention removed
    ///     it, and it was kept for the snapshots that had read it.
    /// </summary>
    public string PurgeSql { get; }

    /// <summary>
    ///     Keeps the rows a DELETE with the same <paramref name="where" /> is about to remove, those a live snapshot
    ///     can read. The two parameters are the write's number and the newest live snapshot's.
    /// </summary>
    public string KeepWhereSql(string where, int writeParameter, int snapshotParameter) =>
        $"INSERT INTO {History} ({_columns}, ended_seq) SELECT {_columns}, CAST(${writeParameter} AS UBIGINT) " +
        $"FROM {Table} WHERE ingest_seq <= ${snapshotParameter} AND {where}";

    private static string BuildPurge(string history) => $"DELETE FROM {history} WHERE ended_seq <= $1";

    private static string BuildUnkeep(string history, string[] key) =>
        $"DELETE FROM {history} WHERE ended_seq = $1 AND " +
        string.Join(" AND ", key.Select(static (column, index) => $"\"{column}\" = ${index + 2}"));
}
