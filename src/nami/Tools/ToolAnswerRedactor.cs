using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nami.Tools;

/// <summary>
///     Prepares a single tool-answer item before byte-budget pagination: projects requested fields, redacts any
///     credential that predates ingest redaction, and shortens string values past <see cref="MaxAnswerValueUtf8Bytes" />.
/// </summary>
internal static partial class ToolAnswerRedactor
{
    // Ingest retains up to 256 KiB per value while an answer defaults to 32 KiB; longer values are shortened in the
    // answer only, with an inline marker reporting their stored length.
    internal const int MaxAnswerValueUtf8Bytes = 4096;

    internal static JsonObject Project(JsonObject item, string[] fields)
    {
        var projected = fields.Length == 0
            ? (item.Parent is null ? item : (JsonObject)item.DeepClone())
            : new JsonObject(item.Where(p => fields.Contains(p.Key, StringComparer.Ordinal))
                .Select(static p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
        RedactCredentials(projected);
        return projected;
    }

    // Mirrors ingest's CredentialRedaction stage over every value of an answer item so rows stored before a rule
    // existed never leak credentials. Replaces changed values in place; untouched strings incur zero allocation.
    private static void RedactCredentials(JsonNode node)
    {
        switch (node)
        {
            case JsonObject item:
                var named = item["key"] is JsonValue key && key.GetValueKind() == JsonValueKind.String &&
                            CredentialRedaction.NamesACredential(key.GetValue<string>());
                var isKvList = KindOf(item) == "kvlist";
                foreach (var (name, value) in item.ToArray())
                {
                    if (value is null) continue;
                    if (named && name == "value")
                    {
                        if (AsCredential(value) is var replaced && !ReferenceEquals(replaced, value))
                            item[name] = replaced;
                    }
                    else if (isKvList && name == "values" && value is JsonObject map)
                    {
                        RedactMembers(map, inheritCredential: false);
                    }
                    else if (Redacted(value) is { } text)
                    {
                        item[name] = text;
                    }
                    else if (!IsBytesValue(value))
                    {
                        RedactCredentials(value);
                    }
                }

                break;
            case JsonArray list:
                var arguments = new CredentialRedaction.ArgumentList();
                for (var index = 0; index < list.Count; index++)
                {
                    if (list[index] is not { } value) continue;
                    var isString = value is JsonValue candidate && candidate.GetValueKind() == JsonValueKind.String;
                    if (arguments.IsCredential(isString ? value.GetValue<string>() : null))
                    {
                        if (AsCredential(value) is var replaced && !ReferenceEquals(replaced, value))
                            list[index] = replaced;
                    }
                    else if (Redacted(value) is { } text)
                    {
                        list[index] = text;
                    }
                    else if (!IsBytesValue(value))
                    {
                        RedactCredentials(value);
                    }
                }

                break;
        }
    }

    private static string? KindOf(JsonObject item) =>
        item["kind"] is JsonValue kind && kind.GetValueKind() == JsonValueKind.String ? kind.GetValue<string>() : null;

    private static bool IsBytesValue(JsonNode node) => node is JsonObject item && KindOf(item) == "bytes";

    private static void RedactMembers(JsonObject map, bool inheritCredential)
    {
        foreach (var (name, value) in map.ToArray())
        {
            var kept = CredentialRedaction.Redact(name);
            JsonNode? redacted = null;
            if (value is not null)
            {
                if (inheritCredential || CredentialRedaction.NamesACredential(name)) redacted = AsCredential(value);
                else if (Redacted(value) is { } text) redacted = text;
                else if (!IsBytesValue(value)) RedactCredentials(value);
            }

            if (ReferenceEquals(kept, name))
            {
                if (redacted is not null && !ReferenceEquals(redacted, value)) map[name] = redacted;
                continue;
            }

            map.Remove(name);
            map[kept] = redacted ?? value;
        }
    }

    private static JsonNode AsCredential(JsonNode value)
    {
        switch (value)
        {
            case JsonValue leaf:
                return leaf.GetValueKind() switch
                {
                    JsonValueKind.String when leaf.GetValue<string>().Length > 0 =>
                        JsonValue.Create(CredentialRedaction.Replacement),
                    JsonValueKind.Number => JsonValue.Create(CredentialRedaction.Replacement),
                    _ => value
                };
            case JsonArray list:
                for (var index = 0; index < list.Count; index++)
                {
                    if (list[index] is not { } item) continue;
                    var kept = AsCredential(item);
                    if (!ReferenceEquals(kept, item)) list[index] = kept;
                }

                return value;
            case JsonObject item when KindOf(item) is "int" or "double" or "bytes":
                return JsonValue.Create(CredentialRedaction.Replacement);
            case JsonObject item when KindOf(item) == "kvlist" && item["values"] is JsonObject map:
                RedactMembers(map, inheritCredential: true);
                return value;
            case JsonObject item:
                foreach (var (name, member) in item.ToArray())
                {
                    if (member is null || name == "kind") continue;
                    var kept = AsCredential(member);
                    if (!ReferenceEquals(kept, member)) item[name] = kept;
                }

                return value;
            default:
                return value;
        }
    }

    private static JsonValue? Redacted(JsonNode node)
    {
        if (node is JsonObject bytes && KindOf(bytes) == "bytes" && bytes["base64"] is JsonValue encoded &&
            encoded.GetValueKind() == JsonValueKind.String)
        {
            var raw = encoded.GetValue<string>();
            var decoded = new byte[raw.Length];
            if (Convert.TryFromBase64String(raw, decoded, out var length))
            {
                if (CredentialRedaction.HoldsACredential(decoded.AsSpan(0, length)))
                    return JsonValue.Create(CredentialRedaction.Replacement);
                // Keep AttributeBytesValue atomic and schema-valid: never recurse into "base64" with string
                // shortening (which produces invalid base64 and breaks Common.AttributeObjectValue).
                if (raw.Length > MaxAnswerValueUtf8Bytes)
                    return OmittedBytes(length);
            }

            return null;
        }

        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String) return null;
        var text = value.GetValue<string>();
        var redacted = CredentialRedaction.Redact(text);
        var shortened = Shortened(redacted);
        return ReferenceEquals(shortened, text) ? null : JsonValue.Create(shortened);
    }

    private static string Shortened(string text, int limit = MaxAnswerValueUtf8Bytes)
    {
        if (text.Length <= limit / 3) return text;
        var stored = Encoding.UTF8.GetByteCount(text);
        if (stored <= limit) return text;
        // A text the first cut already shortened names its stored size: a second cut keeps it.
        if (stored is > MaxAnswerValueUtf8Bytes - 4 and <= MaxAnswerValueUtf8Bytes &&
            FirstCut().Match(text) is { Success: true } cut)
            stored = int.Parse(cut.Groups["stored"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
        var marker = string.Create(CultureInfo.InvariantCulture,
            $"...[shortened in this answer: {stored} bytes stored]");
        var budget = limit - marker.Length;
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > budget) break;
            budget -= rune.Utf8SequenceLength;
            length += rune.Utf16SequenceLength;
        }

        return string.Concat(text.AsSpan(0, length), marker);
    }

    [GeneratedRegex(@"\.\.\.\[shortened in this answer: (?<stored>\d{1,9}) bytes stored\]\z", RegexOptions.CultureInvariant)]
    private static partial Regex FirstCut();

    /// <summary>
    ///     How far an item that does not fit a page is shortened: the longest value it keeps, and how many entries of
    ///     each of its lists. Values go first, because each cut value says so itself; entries only when that is not enough.
    /// </summary>
    internal readonly record struct ShrinkStep(int ValueUtf8Bytes, int Entries = int.MaxValue);

    internal const int SmallestValueUtf8Bytes = 128;

    internal static readonly ShrinkStep[] ValueSteps = [new(1024), new(256), new(SmallestValueUtf8Bytes)];

    /// <summary>The least an item can be shortened to: short values, and none of the entries <see cref="Entries" /> names.</summary>
    internal static readonly ShrinkStep Smallest = new(SmallestValueUtf8Bytes, 0);

    private static readonly string[] s_spanLists = ["attributes", "events", "links"];

    /// <summary>A copy of an already projected item or row, shortened to <paramref name="step" />.</summary>
    [return: NotNullIfNotNull(nameof(node))]
    internal static T? Shrink<T>(T? node, ShrinkStep step) where T : JsonNode
    {
        if (node is null) return null;
        var copy = (T)node.DeepClone();
        foreach (var (list, owner, count) in Entries(copy))
        {
            var before = list.Count;
            Trim(list, step.Entries);
            if (list.Count < before) owner()[count] = before - list.Count;
        }

        ShortenValues(copy, step.ValueUtf8Bytes);
        return copy;
    }

    /// <summary>The length of the longest list <see cref="Shrink{T}" /> can take entries from; 0 without one.</summary>
    internal static int LongestList(JsonNode? node) =>
        node is null ? 0 : Entries(node).Select(static entry => entry.List.Count).DefaultIfEmpty(0).Max();

    // The lists a page can leave entries out of, with the object and the member that count them. A trace carries its root
    // span beside the paged spans; a row of a trace is a span itself.
    private static List<(JsonArray List, Func<JsonObject> Owner, string Count)> Entries(JsonNode node)
    {
        var entries = new List<(JsonArray, Func<JsonObject>, string)>();
        if (node is not JsonObject item) return entries;
        if (item["sent_by"] is JsonArray senders) entries.Add((senders, () => item, "sent_by_omitted"));
        foreach (var span in new[] { item, item["root_span"] as JsonObject })
        {
            if (span is null || !span.ContainsKey("span_id") || !span.ContainsKey("start_time_unix_nano")) continue;
            JsonObject Omitted()
            {
                if (span["omitted"] is JsonObject existing) return existing;
                var created = new JsonObject();
                span["omitted"] = created;
                return created;
            }

            foreach (var list in s_spanLists)
                if (span[list] is JsonArray own) entries.Add((own, Omitted, list));
            if (span["resource"]?["attributes"] is JsonArray resource) entries.Add((resource, Omitted, "resource_attributes"));
            if (span["instrumentation_scope"]?["attributes"] is JsonArray scope) entries.Add((scope, Omitted, "scope_attributes"));
        }

        return entries;
    }

    // The first entries stay, and exceptions before other events: a span usually ends with the exception that failed it.
    private static void Trim(JsonArray list, int kept)
    {
        for (var pass = 0; pass < 2 && list.Count > kept; pass++)
        {
            for (var index = list.Count - 1; index >= 0 && list.Count > kept; index--)
            {
                if (pass > 0 || list[index] is not JsonObject entry || entry["name"]?.ToString() != "exception")
                    list.RemoveAt(index);
            }
        }
    }

    // An attribute's key and an identifier stay whole: shortened, they would name something else.
    private static void ShortenValues(JsonNode node, int limit)
    {
        switch (node)
        {
            case JsonObject item:
                var attribute = item.ContainsKey("key") && item.ContainsKey("value");
                foreach (var (name, value) in item.ToArray())
                {
                    if (value is null || name == "key" || name.EndsWith("_id", StringComparison.Ordinal)) continue;
                    var shortened = attribute && name == "value" ? AttributeValue(value, limit) : ShortenedText(value, limit);
                    if (shortened is not null) item[name] = shortened;
                    else if (!attribute || name != "value") ShortenValues(value, limit);
                }

                break;
            case JsonArray list:
                for (var index = 0; index < list.Count; index++)
                {
                    if (list[index] is not { } value) continue;
                    if (ShortenedText(value, limit) is { } text) list[index] = text;
                    else ShortenValues(value, limit);
                }

                break;
        }
    }

    private static JsonValue? ShortenedText(JsonNode value, int limit)
    {
        if (value is not JsonValue leaf || leaf.GetValueKind() != JsonValueKind.String) return null;
        var text = leaf.GetValue<string>();
        var shortened = Shortened(text, limit);
        return ReferenceEquals(shortened, text) ? null : JsonValue.Create(shortened);
    }

    // The value of an attribute is the sender's: a list or map inside it is never taken apart by member names, which are
    // the sender's too. One that is too long is left out as a whole and says how long it was.
    private static JsonValue? AttributeValue(JsonNode value, int limit)
    {
        if (value is JsonValue) return ShortenedText(value, limit);
        var bytes = Encoding.UTF8.GetByteCount(value.ToJsonString());
        return bytes <= limit
            ? null
            : JsonValue.Create(string.Create(CultureInfo.InvariantCulture,
                $"[value left out of this answer: {bytes} bytes as JSON]"));
    }

    private static JsonValue OmittedBytes(int stored) => JsonValue.Create(string.Create(CultureInfo.InvariantCulture,
        $"[bytes omitted in this answer: {stored} bytes stored]"));
}
