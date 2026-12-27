namespace Nami.Collector.Storage;

/// <summary>
///     Pure SQL constants, query-planning, aggregation, ranking, schema-matching, and batch-folding logic extracted from
///     <see cref="DuckDbStore" />. Nothing in this class touches DuckDB connections, readers, clocks, files, or caller state.
/// </summary>
internal static partial class DuckDbStoreLogic
{
    /// <summary>Schema metadata read from DuckDB's <c>duckdb_columns()</c> table function for one column.</summary>
    internal sealed record ActualColumn(string Name, string Type, bool Nullable, string? Default);

    /// <summary>Schema metadata read from DuckDB's <c>duckdb_indexes()</c> table function for one index.</summary>
    internal readonly record struct ActualIndex(string Table, bool Unique, string[] Columns);

    /// <summary>
    ///     Checks the timestamp bounds and derived duration invariant for every span in a batch, returning the first
    ///     violation message or null when every span is valid.
    /// </summary>
    internal static string? ValidateSpanBounds(IReadOnlyList<SpanStorageRow> spans)
    {
        // The store is the last place that holds this rule for every writer; a reader subtracts the unsigned bounds.
        // The batch is refused whole, before it is queued, and the same way on every retry.
        for (var i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            if (span.EndTimeUnixNano < span.StartTimeUnixNano)
                return "Span end time must not precede its start.";
            // duration_ns is stored beside the bounds it is derived from; the tools compute from the bounds
            // (ToolValues.Elapsed). A row whose three numbers disagree would answer differently by column.
            if (span.DurationNs != span.EndTimeUnixNano - span.StartTimeUnixNano)
                return "Span duration must equal its end time minus its start time.";
        }

        return null;
    }

    internal static IReadOnlyList<LogStorageRow> NormalizeLogZeroTimestamps(IReadOnlyList<LogStorageRow> logs) =>
        logs.Any(static row => row.TimeUnixNano == 0 || row.ObservedTimeUnixNano == 0)
            ? logs.Select(static row => row with
            {
                TimeUnixNano = row.TimeUnixNano is > 0 ? row.TimeUnixNano : null,
                ObservedTimeUnixNano = row.ObservedTimeUnixNano is > 0 ? row.ObservedTimeUnixNano : null
            }).ToArray()
            : logs;

    internal static bool HasUniqueLogKeys(IReadOnlyList<LogStorageRow> rows)
    {
        if (rows.Count is 1) return rows[0].ProjectId is not null && rows[0].LogId is not null;
        var seen = new HashSet<(string ProjectId, string LogId)>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.ProjectId is null || row.LogId is null || !seen.Add((row.ProjectId, row.LogId)))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     One row a span: a batch that holds a span more than once is folded to what its occurrences store when they
    ///     are applied one after the other under the table's conflict rule. Every column takes the later occurrence's
    ///     value, and the service name that of the last occurrence that has one. The row keeps the first occurrence's
    ///     place in the batch. The stage moves one occurrence a statement, each over the whole batch: 80 s for the
    ///     3,000 occurrences of one span a request may hold, and the writer served nobody else in that time.
    /// </summary>
    internal static IReadOnlyList<SpanStorageRow> FoldRepeatedSpans(IReadOnlyList<SpanStorageRow> rows)
    {
        if (rows.Count < 2) return rows;
        var places = new Dictionary<(string ProjectId, string TraceId, string SpanId), int>(rows.Count);
        List<SpanStorageRow>? folded = null;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var key = (row.ProjectId, row.TraceId, row.SpanId);
            if (!places.TryGetValue(key, out var place))
            {
                places.Add(key, folded?.Count ?? i);
                folded?.Add(row);
                continue;
            }

            // Up to the first repeat the batch is its own folding, and a batch without one is never copied.
            folded ??= [.. rows.Take(i)];
            var earlier = folded[place];
            folded[place] = row.ServiceName is null && earlier.ServiceName is not null
                ? row with { ServiceName = earlier.ServiceName }
                : row;
        }

        return folded ?? rows;
    }

    internal static bool IsPrimaryKeyViolation(string message) =>
        message.Contains("Duplicate key", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("violates primary key constraint", StringComparison.OrdinalIgnoreCase);

    internal static ulong ComputeMaxFutureUnixNano(ulong nowUnixNano, TimeSpan maxFutureClockSkew)
    {
        var skewNanos = checked((ulong)maxFutureClockSkew.Ticks) * 100UL;
        return ulong.MaxValue - nowUnixNano <= skewNanos ? ulong.MaxValue : nowUnixNano + skewNanos;
    }

    // SET ... pragmas take no bound parameters, so operator-supplied values are interpolated.
    // The values are trusted config, but escape single quotes anyway so a stray quote can't break
    // the statement.
    internal static string EscapeSqlLiteral(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    internal static string QuoteIdentifier(string value) =>
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    internal static bool TableColumnsMatch(IReadOnlyList<ActualColumn> actual, DuckDbExpectedTable expected)
    {
        if (actual.Count != expected.Columns.Length)
            return false;
        for (var ordinal = 0; ordinal < actual.Count; ordinal++)
        {
            if (!ColumnMatches(actual[ordinal], expected.Columns[ordinal]))
                return false;
        }

        return true;
    }

    internal static bool ColumnMatches(ActualColumn actual, DuckDbExpectedColumn expected) =>
        string.Equals(actual.Name, expected.Name, StringComparison.Ordinal) &&
        string.Equals(
            NormalizeDuckDbType(actual.Type),
            NormalizeDuckDbType(expected.SqlType),
            StringComparison.Ordinal) &&
        actual.Nullable != expected.Required &&
        DefaultsMatch(actual.Default, expected.DefaultSql);

    internal static bool IndexesMatch(
        IReadOnlyDictionary<string, ActualIndex> actualIndexes,
        DuckDbExpectedTable table,
        bool allowMissingNonUniqueIndexes = false)
    {
        if (actualIndexes.Count > table.Indexes.Length ||
            (!allowMissingNonUniqueIndexes && actualIndexes.Count != table.Indexes.Length))
            return false;

        foreach (var name in actualIndexes.Keys)
        {
            var found = false;
            for (var i = 0; i < table.Indexes.Length; i++)
            {
                if (string.Equals(table.Indexes[i].Name, name, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
                return false;
        }

        foreach (var expected in table.Indexes)
        {
            if (!actualIndexes.TryGetValue(expected.Name, out var actual))
            {
                // Declared nonunique indexes contain no authoritative facts. Missing ones
                // are recreated by the normal generated DDL before exposing the store.
                if (allowMissingNonUniqueIndexes && !expected.Unique) continue;
                return false;
            }

            if (!string.Equals(actual.Table, table.Name, StringComparison.Ordinal) ||
                actual.Unique != expected.Unique ||
                !actual.Columns.SequenceEqual(expected.Columns, StringComparer.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    internal static string[] ParseDuckDbIndexExpressions(string expressions)
    {
        var value = expressions.Trim();
        if (value is ['[', _, ..] && value[^1] == ']')
            value = value[1..^1];
        if (value.Length is 0)
            return [];

        // DuckDB lists a keyword column (e.g. saved_queries.name) as a string literal of the
        // quoted identifier, '"name"', so both quote layers come off.
        return [.. value.Split(',')
            .Select(static column => column.Trim().Trim('\'').Trim('"'))];
    }

    internal static string NormalizeDuckDbType(string value)
    {
        var normalized = value.Trim().ToUpperInvariant();
        if (normalized.StartsWith("VARCHAR", StringComparison.Ordinal))
            return "VARCHAR";
        return normalized switch
        {
            "TIMESTAMP WITH TIME ZONE" => "TIMESTAMPTZ",
            "TIMESTAMP WITHOUT TIME ZONE" => "TIMESTAMP",
            _ => normalized
        };
    }

    internal static bool DefaultsMatch(string? actual, string? expected)
    {
        if (actual is null || expected is null)
            return actual is null && expected is null;

        return string.Equals(Normalize(actual), Normalize(expected), StringComparison.Ordinal);

        // The rewrite runs before the parentheses are trimmed: trimming first cut the closing
        // parenthesis off CAST(...) so the rewrite could never match.
        static string Normalize(string value) => string.Concat(
                value.Where(static character => !char.IsWhiteSpace(character)))
            .ToUpperInvariant()
            .Replace("\"", "", StringComparison.Ordinal)
            // DuckDB reports a uuid()::varchar default as CAST(uuid() AS VARCHAR).
            .Replace("CAST(UUID()ASVARCHAR)", "UUID()::VARCHAR", StringComparison.Ordinal)
            .Trim('(', ')');
    }
}
