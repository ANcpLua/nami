using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Json.Nodes;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Common;
using Nami.Collector.Storage;

namespace Nami.Tools;

/// <summary>
///     Cursor validation, freshness assembly, and UTF-8 byte-budget pagination for all read-only MCP tool responses.
/// </summary>
internal static class ToolPaginator
{
    private const string DifferentSnapshotMessage = "Cursor belongs to a different snapshot; omit snapshot_id, which the cursor carries.";

    internal static string? SnapshotId(JsonElement input)
    {
        var explicitId = ToolDispatcher.Text(input, "snapshot_id");
        if (ToolDispatcher.Text(input, "cursor") is not { } cursorText) return explicitId;
        var cursor = Cursor.Decode(cursorText);
        if (explicitId is not null && explicitId != cursor.SnapshotId)
            throw new ToolInputException("cursor", DifferentSnapshotMessage);
        return cursor.SnapshotId;
    }

    /// <summary>The position among all items where the cursor's page starts; 0 without a cursor. Page checks the rest.</summary>
    internal static int CursorOffset(JsonElement input) =>
        ToolDispatcher.Text(input, "cursor") is { } cursorText ? Cursor.Decode(cursorText).Offset ?? 0 : 0;

    internal static ToolRunResult Page(
        string name,
        string schema,
        string snapshotId,
        IReadOnlyList<SignalWatermarkRow> snapshotSignals,
        JsonElement input,
        ToolRows result,
        string[] fields,
        int maxBytes,
        ToolWindow window,
        int? matched = null,
        IReadOnlyList<RefusedTimeRow>? gaps = null)
    {
        // A tool with a row limit reports how many items matched before the limit; omitted matches mean every page is
        // truncated.
        var matches = matched ?? result.Items.Count;
        var limited = matches > result.Items.Count;
        foreach (var field in fields)
        {
            if (!result.AllowedFields.Contains(field, StringComparer.Ordinal))
                throw new ToolInputException("fields", "Unknown projected field: " + field, result.AllowedFields);
        }

        if (result.Noted is { } noted && fields.Contains(noted, StringComparer.Ordinal)) fields = [.. fields, noted + "_note"];

        // The rows a cursor counts: the items, or the entries of a single item's paged lists, one list after the other.
        var entity = result.Single ? ToolAnswerRedactor.Project(result.Items[0], fields) : null;
        var lists = (entity is null ? [result.Member] : result.PagedLists ?? [])
            .Where(list => entity is null || entity[list] is JsonArray).ToArray();
        var rows = entity is null
            ? []
            : lists.SelectMany(list => TakeRows((JsonArray)entity[list]!).Select(row => new PageRow(list, row))).ToArray();
        var rowCount = entity is null ? result.Items.Count : rows.Length;
        Func<int, PageRow> rowAt = entity is null
            ? i => new PageRow(result.Member, ToolAnswerRedactor.Project(result.Items[i], fields))
            : i => rows[i];

        // What the spans of a trace point to comes with the spans, asked for or not; without them, for the whole trace when
        // asked for.
        TraceTables.Page? tables = null;
        if (result.Tables is { } traceTables)
        {
            var paged = lists.Length > 0;
            string[] members =
            [
                .. new[] { TraceTables.ConventionStatus, TraceTables.Resources, TraceTables.Scopes }.Where(member =>
                    fields.Length == 0 || fields.Contains(member, StringComparer.Ordinal) ||
                    (paged && member != TraceTables.ConventionStatus))
            ];
            tables = new TraceTables.Page(traceTables, members);
            if (!paged)
            {
                tables.Start(entity!);
                if (members.Length > 0)
                    foreach (var span in (JsonArray)result.Items[0][TraceTables.Spans]!) tables.Add(span);
                tables.End();
                tables = null;
            }
        }

        var queryHash = QueryHash(input);
        var offset = ParseCursorOffset(input, snapshotId, name, queryHash, rowCount);

        var windowEnd = NamiTimeConversions.ToUnixNanoUnsigned(window.End);
        ulong? observedWatermark = null;
        List<string>? unobserved = null;
        List<string>? lagging = null;
        foreach (var signal in result.Signals)
        {
            var observed = false;
            ulong signalWatermark = 0;
            foreach (var row in snapshotSignals)
            {
                if (row.Signal != signal || !window.Matches(row.ServiceName)) continue;
                if (row.WatermarkUnixNano > signalWatermark) signalWatermark = row.WatermarkUnixNano;
                observed = true;
            }

            if (!observed)
            {
                (unobserved ??= []).Add(signal);
                continue;
            }

            observedWatermark = observedWatermark is { } current
                ? Math.Min(current, signalWatermark)
                : signalWatermark;
            if (signalWatermark < windowEnd)
                (lagging ??= []).Add(signal);
        }

        var notRecorded = NotRecordedIn(name, result, window, gaps);
        var freshness = ToolValues.Json(new Freshness
        {
            Watermark = observedWatermark is { } wm ? ToolDispatcher.Timestamp(wm) : null,
            Complete = result.Signals.Count > 0 && unobserved is null && lagging is null && notRecorded is null,
            UnobservedSignals = unobserved,
            LaggingSignals = lagging,
            NotRecorded = notRecorded,
            Examined = result.Examined,
            Matched = matches,
            Returned = 0,
            Truncated = limited
        });
        var envelope = new JsonObject { ["snapshot_id"] = snapshotId, ["freshness"] = freshness };
        foreach (var (member, value) in result.Context ?? [])
            envelope[member] = value?.DeepClone();
        var scope = new CursorScope(snapshotId, name, queryHash);

        // A page holds the rows that fit. When not even its first row does, the page is shortened until it does, so that no
        // row blocks the ones after it. The item around the rows goes first, then what the row points to, then the row.
        if (TryPage(entity) is { } whole) return whole;
        if (entity is not null)
        {
            ToolRunResult? TryAround(ToolAnswerRedactor.ShrinkStep step) => TryPage(ToolAnswerRedactor.Shrink(entity, step));
            if (Shortened(TryAround, ToolAnswerRedactor.LongestList(entity)) is { } around) return around;
        }

        if (offset < rowCount)
        {
            var (list, node) = rowAt(offset);
            var smallest = ToolAnswerRedactor.Shrink(entity, ToolAnswerRedactor.Smallest);
            if (tables is not null)
            {
                var entries = result.Tables!.LongestList(node);
                if (Shortened(step => TryPage(smallest, null, step), entries) is { } described) return described;
            }

            ToolRunResult? TryRow(ToolAnswerRedactor.ShrinkStep step) =>
                TryPage(smallest, new PageRow(list, ToolAnswerRedactor.Shrink(node, step)), step);
            if (Shortened(TryRow, Math.Max(ToolAnswerRedactor.LongestList(node), result.Tables?.LongestList(node) ?? 0)) is { } row)
                return row;
        }

        var repair = maxBytes < ToolReadInput.MaxBytesMaximum
            ? string.Create(CultureInfo.InvariantCulture,
                $"raise max_bytes (at most {ToolReadInput.MaxBytesMaximum}) or request fewer fields")
            : "request fewer fields";
        return ToolDispatcher.Error("invalid_argument",
            string.Create(CultureInfo.InvariantCulture,
                $"One result does not fit in max_bytes {maxBytes}, even shortened; {repair}."),
            maxBytes < ToolReadInput.MaxBytesMaximum ? "max_bytes" : "fields",
            maxBytes < ToolReadInput.MaxBytesMaximum ? null : result.AllowedFields);

        // The least shortening that fits: long values first, and when short values are not enough, as many entries of each
        // list as fit, found by halving.
        static ToolRunResult? Shortened(Func<ToolAnswerRedactor.ShrinkStep, ToolRunResult?> attempt, int longestList)
        {
            foreach (var step in ToolAnswerRedactor.ValueSteps)
                if (attempt(step) is { } shortened) return shortened;
            if (attempt(ToolAnswerRedactor.Smallest) is not { } best) return null;
            var (fits, tooMany) = (0, longestList);
            while (tooMany - fits > 1)
            {
                var middle = fits + (tooMany - fits) / 2;
                if (attempt(new(ToolAnswerRedactor.SmallestValueUtf8Bytes, middle)) is { } more) (best, fits) = (more, middle);
                else tooMany = middle;
            }

            return best;
        }

        ToolRunResult? TryPage(JsonObject? single, PageRow? firstRow = null, ToolAnswerRedactor.ShrinkStep? firstEntries = null)
        {
            // The row lists start empty; for a single item they stand inside it, after what their rows point to.
            var container = single ?? envelope;
            tables?.Start(container);
            foreach (var list in lists)
            {
                container.Remove(list);
                container[list] = new JsonArray();
            }

            if (single is not null) envelope[result.Member] = single;
            envelope.Remove("next_cursor");
            freshness["returned"] = result.Single ? 1 : 0;
            freshness["truncated"] = limited;
            JsonElement? output = null;
            if (TryFillBudgetedArrays(envelope, freshness, container, rowCount, offset,
                    i => firstRow is { } replaced && i == offset ? replaced : rowAt(i),
                    initiallyTruncated: limited, updateReturnedCount: !result.Single, maxBytes, scope, tables, firstEntries))
            {
                tables?.End();
                // Of several lists, one whose rows are all on other pages is left out: an empty list would say that
                // there are none.
                if (lists.Length > 1)
                {
                    foreach (var list in lists)
                    {
                        if (container[list] is JsonArray { Count: 0 } && rows.Any(row => row.List == list))
                            container.Remove(list);
                    }
                }

                output = ContractJson.ValidateAndSerialize(schema, envelope);
            }

            // The next try puts the same rows into new lists, and a node stands in one list at a time.
            foreach (var list in lists) (container[list] as JsonArray)?.Clear();
            tables?.Clear();
            return output is { } page && Encoding.UTF8.GetByteCount(page.GetRawText()) <= maxBytes
                ? new ToolRunResult(page, false)
                : null;
        }
    }

    /// <summary>One entry of a page and the list it belongs to.</summary>
    private readonly record struct PageRow(string List, JsonNode? Node);

    private static JsonNode?[] TakeRows(JsonArray list)
    {
        var rows = list.ToArray();
        list.Clear();
        return rows;
    }

    /// <summary>
    ///     The times in which a hosted copy refused the project's telemetry, those that overlap the window (or, for
    ///     single-entity reads that ignore <c>since</c>, the entity's own time span): an answer that finds nothing there
    ///     would otherwise read as if nothing had happened. As the snapshot saw them, so that the same snapshot goes on
    ///     answering the same.
    /// </summary>
    private static List<NotRecorded>? NotRecordedIn(string tool, ToolRows result, ToolWindow window,
        IReadOnlyList<RefusedTimeRow>? gaps)
    {
        List<NotRecorded>? found = null;
        var windowEnd = NamiTimeConversions.ToUnixNanoUnsigned(window.End);
        var (start, end) = EntityGapBounds(tool, result) ?? (NamiTimeConversions.ToUnixNanoUnsigned(window.Start), windowEnd);
        foreach (var gap in gaps ?? [])
        {
            var ended = gap.UntilUnixNano is not 0 && gap.UntilUnixNano <= windowEnd;
            if (gap.FromUnixNano >= end || (ended && gap.UntilUnixNano <= start)) continue;
            (found ??= []).Add(new NotRecorded
            {
                Since = ToolDispatcher.Timestamp(gap.FromUnixNano),
                Until = ended ? ToolDispatcher.Timestamp(gap.UntilUnixNano) : null,
                Reason = gap.Reason
            });
        }

        return found;
    }

    private static (ulong Start, ulong End)? EntityGapBounds(string tool, ToolRows result)
    {
        if (!result.Single || result.Items.Count == 0) return null;
        var (startKey, endKey) = tool switch
        {
            "traces_get" => ("start_time", "end_time"),
            "sessions_get" => ("first_seen", "last_seen"),
            _ => (null, null)
        };
        if (startKey is null || endKey is null || !TryParseTimestamp(result.Items[0][startKey], out var start) ||
            !TryParseTimestamp(result.Items[0][endKey], out var end))
            return null;
        return (start, end > start ? end : start == ulong.MaxValue ? start : start + 1);
    }

    private static bool TryParseTimestamp(JsonNode? node, out ulong nanos)
    {
        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String &&
            DateTimeOffset.TryParse(value.GetValue<string>(), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var dto))
        {
            nanos = NamiTimeConversions.ToUnixNanoUnsigned(dto);
            return true;
        }

        nanos = 0;
        return false;
    }

    private static int ParseCursorOffset(JsonElement input, string snapshotId, string tool, string queryHash,
        int maxOffset)
    {
        if (ToolDispatcher.Text(input, "cursor") is not { } cursorText) return 0;

        var cursor = Cursor.Decode(cursorText);
        if (cursor.SnapshotId != snapshotId)
            throw new ToolInputException("cursor", DifferentSnapshotMessage);
        if (cursor.Tool != tool)
            throw new ToolInputException("cursor", $"Cursor belongs to another tool than {tool}; omit cursor for the first page.");
        if (cursor.QueryHash != queryHash)
        {
            throw new ToolInputException("cursor",
                "Cursor does not match the current query arguments; keep all query arguments except max_bytes unchanged across pages.");
        }

        if (cursor.Offset is not { } offset)
            throw new ToolInputException("cursor", "Cursor offset is invalid; omit cursor for the first page.");
        if (offset > maxOffset)
            throw new ToolInputException("cursor", "Cursor offset is out of range for this result set; omit cursor for the first page.");

        return offset;
    }

    private static bool TryFillBudgetedArrays(
        JsonObject envelope,
        JsonObject freshness,
        JsonObject container,
        int totalCount,
        int offset,
        Func<int, PageRow> rowAt,
        bool initiallyTruncated,
        bool updateReturnedCount,
        int maxBytes,
        CursorScope scope,
        TraceTables.Page? tables,
        ToolAnswerRedactor.ShrinkStep? firstEntries)
    {
        var baseBytes = Encoding.UTF8.GetByteCount(envelope.ToJsonString());
        var estimatedBytes = baseBytes + scope.MaxCursorOverhead(totalCount);

        var added = 0;
        for (var i = offset; i < totalCount; i++)
        {
            var (list, node) = rowAt(i);
            var target = (JsonArray)container[list]!;
            var itemBytes = node is null
                ? 4
                : Encoding.UTF8.GetByteCount(node.ToJsonString()) + (target.Count > 0 ? 1 : 0);
            target.Add(node);
            added++;
            estimatedBytes += itemBytes + (tables?.Add(node, i == offset ? firstEntries : null) ?? 0);

            var hasMore = i + 1 < totalCount;
            if (updateReturnedCount) freshness["returned"] = added;
            freshness["truncated"] = initiallyTruncated || hasMore;
            if (hasMore) envelope["next_cursor"] = scope.Encode(i + 1);
            else envelope.Remove("next_cursor");

            if (estimatedBytes <= maxBytes) continue;
            var actualBytes = Encoding.UTF8.GetByteCount(envelope.ToJsonString()) - (tables?.EmptyBytes() ?? 0);
            if (actualBytes <= maxBytes)
            {
                estimatedBytes = actualBytes + 8;
                continue;
            }

            target.RemoveAt(target.Count - 1);
            added--;
            if (tables is not null)
            {
                // The entries only the removed row needs go with it.
                tables.Start(container);
                for (var kept = 0; kept < target.Count; kept++) tables.Add(target[kept], kept == 0 ? firstEntries : null);
            }

            if (updateReturnedCount) freshness["returned"] = added;
            freshness["truncated"] = true;
            envelope["next_cursor"] = scope.Encode(i);
            break;
        }

        return added > 0 || offset >= totalCount;
    }

    private static string QueryHash(JsonElement input)
    {
        var normalized = new JsonObject();
        foreach (var p in input.EnumerateObject()
                     .Where(static p => p.Name is not ("cursor" or "snapshot_id" or "max_bytes"))
                     .OrderBy(static p => p.Name, StringComparer.Ordinal))
            normalized[p.Name] = JsonNode.Parse(p.Value.GetRawText());
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized.ToJsonString())));
    }

    private readonly record struct CursorScope(string SnapshotId, string Tool, string QueryHash)
    {
        internal string Encode(int offset) => Cursor.Encode(SnapshotId, Tool, offset, QueryHash);

        internal int MaxCursorOverhead(int totalCount) => Encoding.UTF8.GetByteCount(Encode(totalCount)) + 24;
    }

    internal readonly record struct Cursor(string SnapshotId, string Tool, int? Offset, string QueryHash)
    {
        internal static Cursor Decode(string cursor)
        {
            var maxDecoded = Base64Url.GetMaxDecodedLength(cursor.Length);
            byte[]? rented = null;
            Span<byte> decoded = maxDecoded <= 256
                ? stackalloc byte[maxDecoded]
                : (rented = ArrayPool<byte>.Shared.Rent(maxDecoded));
            string[] parts;
            try
            {
                parts = Base64Url.DecodeFromChars(cursor, decoded, out _, out var length) == OperationStatus.Done
                    ? Encoding.UTF8.GetString(decoded[..length]).Split('|')
                    : [];
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
            }

            if (parts.Length != 4)
            {
                throw new ToolInputException("cursor",
                    "This is no next_cursor of nami; pass one unchanged, or omit cursor for the first page.");
            }

            int? offset = int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
            return new Cursor(parts[0], parts[1], offset, parts[3]);
        }

        internal static string Encode(string snapshotId, string tool, int offset, string queryHash)
        {
            var payload = string.Create(CultureInfo.InvariantCulture, $"{snapshotId}|{tool}|{offset}|{queryHash}");
            var byteCount = Encoding.UTF8.GetByteCount(payload);
            if (byteCount <= 256)
            {
                Span<byte> utf8 = stackalloc byte[byteCount];
                _ = Encoding.UTF8.GetBytes(payload, utf8);
                return Base64Url.EncodeToString(utf8);
            }

            return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload));
        }
    }
}
