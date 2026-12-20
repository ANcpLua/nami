using System.Text;
using System.Text.Json.Nodes;

namespace Nami.Tools;

/// <summary>
///     Prepares a single tool-answer item before byte-budget pagination: projects requested fields, redacts any
///     credential that predates ingest redaction, and shortens string values past <see cref="MaxAnswerValueUtf8Bytes" />.
/// </summary>
internal static class ToolAnswerRedactor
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
                    return JsonValue.Create(string.Create(CultureInfo.InvariantCulture,
                        $"[bytes omitted in this answer: {length} bytes stored]"));
            }

            return null;
        }

        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String) return null;
        var text = value.GetValue<string>();
        var redacted = CredentialRedaction.Redact(text);
        var shortened = Shortened(redacted);
        return ReferenceEquals(shortened, text) ? null : JsonValue.Create(shortened);
    }

    private static string Shortened(string text)
    {
        if (text.Length <= MaxAnswerValueUtf8Bytes / 3) return text;
        var stored = Encoding.UTF8.GetByteCount(text);
        if (stored <= MaxAnswerValueUtf8Bytes) return text;
        var marker = string.Create(CultureInfo.InvariantCulture,
            $"...[shortened in this answer: {stored} bytes stored]");
        var budget = MaxAnswerValueUtf8Bytes - marker.Length;
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > budget) break;
            budget -= rune.Utf8SequenceLength;
            length += rune.Utf16SequenceLength;
        }

        return string.Concat(text.AsSpan(0, length), marker);
    }
}
