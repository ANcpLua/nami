using DuckDB.NET.Data;

namespace Nami.Collector.Storage;

/// <summary>What the programs recorded of their interfaces (<c>interfaces_status</c>).</summary>
internal sealed partial class DuckDbStore
{
    private static InterfacesStatusQueryResult RunInterfacesStatusSql(
        DuckDBConnection connection,
        DbTransaction tx,
        SnapshotHandle snapshot,
        string? service,
        IReadOnlyList<QueryAttributeFilter>? attributes,
        InterfacesStatusQuery query,
        ulong startNano,
        ulong tracesEnd,
        ulong endNano,
        ulong? changedAtNano,
        CancellationToken ct)
    {
        var filters = attributes is { Count: > 0 } ? attributes : null;
        var filtersJson = filters is null ? "[]" : AttributeFilterMatcher.SerializeSqlFilters(filters);
        var undecided = JsonOf(filters is null ? [] : ReadUndecidedMatches(connection, tx, snapshot, service, filters, filtersJson, tracesEnd, ct));
        var interfaces = new List<InterfaceCandidate>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = (DuckDBTransaction)tx;
            command.CommandText = InterfacesSql.InterfacesStatusSql;
            AddParameters(command, snapshot.ProjectId, (object?)service ?? DBNull.Value, startNano, tracesEnd, filtersJson,
                snapshot.VisibleSequence, endNano, JsonOf([.. query.SplitBy.Select(AttributeFilterMatcher.ToDuckDbJsonPath)]), undecided,
                (object?)changedAtNano ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                interfaces.Add(ReadInterface(reader, changedAtNano is not null));
            }
        }

        var keysOfNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (query.Names is { } names)
        {
            using var command = connection.CreateCommand();
            command.Transaction = (DuckDBTransaction)tx;
            command.CommandText = InterfacesSql.KeysOfNamesSql;
            AddParameters(command, snapshot.ProjectId, (object?)service ?? DBNull.Value, snapshot.VisibleSequence, tracesEnd, filtersJson,
                undecided, JsonOf(names));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var name = reader.GetString(0);
                keysOfNames[name] = [.. keysOfNames.GetValueOrDefault(name, []), reader.GetString(1)];
            }
        }

        using var oldest = connection.CreateCommand();
        oldest.Transaction = (DuckDBTransaction)tx;
        oldest.CommandText = InterfacesSql.KeptSinceSql;
        AddParameters(oldest, snapshot.ProjectId, (object?)service ?? DBNull.Value, snapshot.VisibleSequence);
        using var keptSince = oldest.ExecuteReader();
        return new InterfacesStatusQueryResult(snapshot, interfaces, query,
            keptSince.Read() ? DuckDbValueReader.Read<ulong>(keptSince, 0) : null, keysOfNames, changedAtNano);

        static string JsonOf(IReadOnlyList<string> texts) =>
            JsonSerializer.Serialize(texts, StorageJsonSerializerContext.Default.IReadOnlyListString);
    }

    /// <summary>The spans that match filters only C# can decide, as the trace and span id in one text.</summary>
    private static List<string> ReadUndecidedMatches(DuckDBConnection connection, DbTransaction tx, SnapshotHandle snapshot,
        string? service, IReadOnlyList<QueryAttributeFilter> filters, string filtersJson, ulong tracesEnd, CancellationToken ct)
    {
        var matches = new List<string>();
        using var command = connection.CreateCommand();
        command.Transaction = (DuckDBTransaction)tx;
        command.CommandText = InterfacesSql.UndecidedSql;
        AddParameters(command, snapshot.ProjectId, (object?)service ?? DBNull.Value, snapshot.VisibleSequence, tracesEnd, filtersJson);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (AttributeFilterMatcher.MatchesRecord(filters, DuckDbValueReader.ReadString(reader, 2),
                    DuckDbValueReader.ReadString(reader, 3), DuckDbValueReader.ReadString(reader, 4)))
                matches.Add(reader.GetString(0) + reader.GetString(1));
        }

        return matches;
    }

    private static InterfaceCandidate ReadInterface(DuckDBDataReader reader, bool isAroundChange)
    {
        return new InterfaceCandidate(
            Service: reader.GetString(0),
            Kind: reader.GetByte(1),
            Protocol: reader.GetInt32(2),
            Names: Texts(3),
            Split: Texts(4),
            Operation: reader.GetString(5),
            RecentFrom: Time(6),
            First: Time(7),
            Latest: Time(8),
            LatestEnd: Time(9),
            Recent: reader.GetInt64(10),
            RecentFailed: reader.GetInt64(11),
            Operations: reader.GetInt64(12),
            Failed: reader.GetInt64(13),
            WindowSuccesses: reader.GetInt64(14),
            LastSuccess: DuckDbValueReader.Read<ulong>(reader, 15),
            LastFailure: DuckDbValueReader.Read<ulong>(reader, 16),
            FailingSince: DuckDbValueReader.Read<ulong>(reader, 17),
            FailuresInARow: reader.GetInt64(18),
            RecentDurations: Numbers(19),
            DurationsBefore: Numbers(20),
            LongestPauses: Numbers(21) ?? [],
            WeekBefore: reader.GetInt64(22),
            WeekBeforeHours: reader.GetInt64(23),
            LatestFailure: DuckDbValueReader.ReadString(reader, 24) is { } trace
                ? new InterfaceFailure(trace, reader.GetBoolean(25), DuckDbValueReader.ReadString(reader, 26), reader.GetString(27),
                    reader.GetString(28), DuckDbValueReader.ReadString(reader, 29), DuckDbValueReader.ReadString(reader, 30))
                : null,
            OtherEnds: OtherEnds(DuckDbValueReader.ReadString(reader, 31)),
            LatestTraceId: reader.GetString(32),
            VariesBy: DuckDbValueReader.ReadString(reader, 33) is { } keys
                ? JsonSerializer.Deserialize(keys, StorageJsonSerializerContext.Default.IReadOnlyListString) ?? []
                : [],
            Change: isAroundChange
                ? new InterfaceAroundChange(reader.GetInt64(34), reader.GetInt64(35), reader.GetInt64(36), DuckDbValueReader.Read<ulong>(reader, 37),
                    reader.GetInt64(38), reader.GetInt64(39), reader.GetInt64(40))
                : null);

        ulong Time(int column) => DuckDbValueReader.Read<ulong>(reader, column, 0);

        static IReadOnlyList<InterfaceOtherEnd> OtherEnds(string? json)
        {
            if (json is null) return [];
            using var sides = JsonDocument.Parse(json);
            return
            [
                .. sides.RootElement.EnumerateArray().Select(static side => new InterfaceOtherEnd(side.GetProperty("service").GetString() ?? "unknown",
                    side.GetProperty("operations").GetInt64(), side.GetProperty("failed").GetInt64(), side.GetProperty("failedHere").GetInt64(),
                    side.GetProperty("medianNano") is { ValueKind: JsonValueKind.Number } median ? median.GetUInt64() : null))
            ];
        }

        // Lists come as JSON: DuckDB.NET's reader of a list fails under NativeAOT.
        IReadOnlyList<string?> Texts(int column) =>
            JsonSerializer.Deserialize(reader.GetString(column), StorageJsonSerializerContext.Default.IReadOnlyListString) ?? [];

        IReadOnlyList<ulong>? Numbers(int column) => DuckDbValueReader.ReadString(reader, column) is { } json
            ? JsonSerializer.Deserialize(json, StorageJsonSerializerContext.Default.Counts)
            : null;
    }
}
