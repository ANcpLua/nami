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
        int? matched = null)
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

        var freshness = ToolValues.Json(new Freshness
        {
            Watermark = observedWatermark is { } wm ? ToolDispatcher.Timestamp(wm) : null,
            Complete = result.Signals.Count > 0 && unobserved is null && lagging is null,
            UnobservedSignals = unobserved,
            LaggingSignals = lagging,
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
        // row blocks the ones after it. The item around the rows goes first: a trace repeats its root span there.
        if (TryPage(entity, null) is { } whole) return whole;
        if (entity is not null)
        {
            foreach (var step in ToolAnswerRedactor.ValueSteps.Append(ToolAnswerRedactor.Smallest))
                if (TryPage(ToolAnswerRedactor.Shrink(entity, step), null) is { } around) return around;
        }

        if (offset < rowCount)
        {
            var (list, node) = rowAt(offset);
            ToolRunResult? TryRow(ToolAnswerRedactor.ShrinkStep step) => TryPage(
                ToolAnswerRedactor.Shrink(entity, ToolAnswerRedactor.Smallest),
                new PageRow(list, ToolAnswerRedactor.Shrink(node, step)));
            foreach (var step in ToolAnswerRedactor.ValueSteps)
                if (TryRow(step) is { } shortened) return shortened;

            // Short values are not enough: as many entries of the row's lists as fit, found by halving.
            if (TryRow(ToolAnswerRedactor.Smallest) is { } best)
            {
                var (fits, tooMany) = (0, ToolAnswerRedactor.LongestList(node));
                while (tooMany - fits > 1)
                {
                    var middle = fits + (tooMany - fits) / 2;
                    if (TryRow(new(ToolAnswerRedactor.SmallestValueUtf8Bytes, middle)) is { } more) (best, fits) = (more, middle);
                    else tooMany = middle;
                }

                return best;
            }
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

        ToolRunResult? TryPage(JsonObject? single, PageRow? firstRow)
        {
            // The row lists start empty; for a single item they stand inside it.
            var container = single ?? envelope;
            foreach (var list in lists) container[list] = new JsonArray();
            if (single is not null) envelope[result.Member] = single;
            envelope.Remove("next_cursor");
            freshness["returned"] = result.Single ? 1 : 0;
            freshness["truncated"] = limited;
            JsonElement? output = null;
            if (TryFillBudgetedArrays(envelope, freshness, container, rowCount, offset,
                    i => firstRow is { } replaced && i == offset ? replaced : rowAt(i),
                    initiallyTruncated: limited, updateReturnedCount: !result.Single, maxBytes, scope))
            {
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
        CursorScope scope)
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
            estimatedBytes += itemBytes;

            var hasMore = i + 1 < totalCount;
            if (updateReturnedCount) freshness["returned"] = added;
            freshness["truncated"] = initiallyTruncated || hasMore;
            if (hasMore) envelope["next_cursor"] = scope.Encode(i + 1);
            else envelope.Remove("next_cursor");

            if (estimatedBytes <= maxBytes) continue;
            var actualBytes = Encoding.UTF8.GetByteCount(envelope.ToJsonString());
            if (actualBytes <= maxBytes)
            {
                estimatedBytes = actualBytes + 8;
                continue;
            }

            target.RemoveAt(target.Count - 1);
            added--;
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

    private readonly record struct Cursor(string SnapshotId, string Tool, int? Offset, string QueryHash)
    {
        internal static Cursor Decode(string cursor)
        {
            var encoded = cursor.Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
            var decoded = new byte[encoded.Length];
            var parts = Convert.TryFromBase64String(encoded, decoded, out var length)
                ? Encoding.UTF8.GetString(decoded, 0, length).Split('|')
                : [];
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

        internal static string Encode(string snapshotId, string tool, int offset, string queryHash) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(
                    string.Join('|', snapshotId, tool, offset.ToString(CultureInfo.InvariantCulture), queryHash)))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
