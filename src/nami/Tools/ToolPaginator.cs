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
    private const string DifferentSnapshotMessage = "Cursor belongs to a different snapshot.";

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

        var queryHash = QueryHash(input);
        var pagedMember = result.PagedArrayMember;
        var maxOffset = result.Single && pagedMember is not null && result.Items[0][pagedMember] is JsonArray singleItems
            ? singleItems.Count
            : result.Items.Count;
        var offset = ParseCursorOffset(input, snapshotId, name, queryHash, maxOffset);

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

        if (result.Single)
        {
            var item = ToolAnswerRedactor.Project(result.Items[0], fields);
            envelope[result.Member] = item;
            freshness["returned"] = 1;
            if (pagedMember is not null && item[pagedMember] is JsonArray singleArray)
            {
                var source = singleArray.Select(static node => node?.DeepClone()).ToArray();
                singleArray.Clear();
                if (!TryFillBudgetedArray(envelope, freshness, singleArray, source.Length, offset, i => source[i],
                        initiallyTruncated: false, updateReturnedCount: false, maxBytes, scope))
                {
                    var itemNoun = pagedMember == "spans" ? "a span" : "one item";
                    return ToolDispatcher.Error("invalid_argument",
                        $"max_bytes cannot fit {itemNoun}; request fewer fields.", "fields", result.AllowedFields);
                }
            }

            var serialized = ContractJson.ValidateAndSerialize(schema, envelope);
            if (Encoding.UTF8.GetByteCount(serialized.GetRawText()) > maxBytes)
            {
                return ToolDispatcher.Error("invalid_argument",
                    $"Projected {result.Member} exceeds max_bytes; request fewer fields.", "fields",
                    result.AllowedFields);
            }

            return new ToolRunResult(serialized, false);
        }

        var page = new JsonArray();
        envelope[result.Member] = page;
        if (!TryFillBudgetedArray(envelope, freshness, page, result.Items.Count, offset,
                i => ToolAnswerRedactor.Project(result.Items[i], fields),
                initiallyTruncated: limited, updateReturnedCount: true, maxBytes, scope))
        {
            return ToolDispatcher.Error("invalid_argument",
                "max_bytes cannot fit one result item; increase it or project fewer fields.", "max_bytes");
        }

        var output = ContractJson.ValidateAndSerialize(schema, envelope);
        return Encoding.UTF8.GetByteCount(output.GetRawText()) > maxBytes
            ? ToolDispatcher.Error("invalid_argument", "max_bytes is smaller than the result envelope.", "max_bytes")
            : new ToolRunResult(output, false);
    }

    private static int ParseCursorOffset(JsonElement input, string snapshotId, string tool, string queryHash,
        int maxOffset)
    {
        if (ToolDispatcher.Text(input, "cursor") is not { } cursorText) return 0;

        var cursor = Cursor.Decode(cursorText);
        if (cursor.SnapshotId != snapshotId)
            throw new ToolInputException("cursor", DifferentSnapshotMessage);
        if (cursor.Tool != tool)
            throw new ToolInputException("cursor", $"Cursor does not match tool '{tool}'.");
        if (cursor.QueryHash != queryHash)
        {
            throw new ToolInputException("cursor",
                "Cursor does not match the current query arguments; keep all query arguments except max_bytes unchanged across pages.");
        }

        if (cursor.Offset is not { } offset)
            throw new ToolInputException("cursor", "Cursor offset is invalid.");
        if (offset > maxOffset)
            throw new ToolInputException("cursor", "Cursor offset is out of range for this result set.");

        return offset;
    }

    private static bool TryFillBudgetedArray(
        JsonObject envelope,
        JsonObject freshness,
        JsonArray target,
        int totalCount,
        int offset,
        Func<int, JsonNode?> itemAt,
        bool initiallyTruncated,
        bool updateReturnedCount,
        int maxBytes,
        CursorScope scope)
    {
        var baseBytes = Encoding.UTF8.GetByteCount(envelope.ToJsonString());
        var estimatedBytes = baseBytes + scope.MaxCursorOverhead(totalCount);

        for (var i = offset; i < totalCount; i++)
        {
            var node = itemAt(i);
            var itemBytes = node is null
                ? 4
                : Encoding.UTF8.GetByteCount(node.ToJsonString()) + (target.Count > 0 ? 1 : 0);
            target.Add(node);
            estimatedBytes += itemBytes;

            var hasMore = i + 1 < totalCount;
            if (updateReturnedCount) freshness["returned"] = target.Count;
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
            if (updateReturnedCount) freshness["returned"] = target.Count;
            freshness["truncated"] = true;
            envelope["next_cursor"] = scope.Encode(i);
            break;
        }

        return target.Count > 0 || offset >= totalCount;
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
            var parts = Encoding.UTF8
                .GetString(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='))).Split('|');
            if (parts.Length != 4) throw new FormatException("Malformed cursor.");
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
