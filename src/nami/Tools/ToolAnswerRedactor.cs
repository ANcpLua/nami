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

    // A time is told from a number of a person by how far it is from now.
    private static long Now => TimeProvider.System.GetUtcNow().ToUnixTimeSeconds();

    internal static string Redact(string text)
    {
        var counts = new IngestCounts();
        var redacted = CredentialRedaction.Redact(text, ref counts, null, Now);
        NamiCollectorMetrics.Add(counts);
        return redacted;
    }

    // Mirrors ingest's CredentialRedaction stage over every value of an answer item so rows stored before a rule
    // existed never leak credentials. Replaces changed values in place; untouched strings incur zero allocation.
    private static void RedactCredentials(JsonNode node)
    {
        switch (node)
        {
            case JsonObject item:
                var isKvList = KindOf(item) == "kvlist";
                foreach (var (name, value) in item.ToArray())
                {
                    if (value is null) continue;
                    if (value is JsonObject map && (isKvList ? name == "values" : IsAttributeMap(name)))
                    {
                        RedactMembers(map, inheritCredential: false);
                    }
                    else if (!isKvList && value is JsonValue && IsProtocolScalar(name))
                    {
                        continue;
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
            var kept = Shortened(Redact(name));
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

            // Two names can redact to the same text; both entries stay.
            map.Remove(name);
            var free = kept;
            for (var number = 2; map.ContainsKey(free); number++)
                free = string.Create(CultureInfo.InvariantCulture, $"{kept} ({number})");
            map[free] = redacted ?? value;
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
                var counts = new IngestCounts();
                var holdsOne = CredentialRedaction.HoldsACredential(decoded.AsSpan(0, length), ref counts, Now);
                NamiCollectorMetrics.Add(counts);
                if (holdsOne) return JsonValue.Create(CredentialRedaction.Replacement);
                // Keep AttributeBytesValue atomic and schema-valid: never recurse into "base64" with string
                // shortening (which produces invalid base64 and breaks Common.AttributeObjectValue).
                if (raw.Length > MaxAnswerValueUtf8Bytes)
                    return OmittedBytes(length);
            }

            return null;
        }

        // A whole number is an object with its digits in value: of a row stored before the rule all of it goes, or its kind would say that
        // the text is a number.
        if (node is JsonObject number && KindOf(number) is "int" or "double" && node["value"] is JsonValue digits)
        {
            var sent = digits.ToString();
            var kind = long.TryParse(sent, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole) ? PersonalNumbers.KindOf(whole, null, Now)
                : double.TryParse(sent, NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction) ? PersonalNumbers.KindOf(fraction, null, Now) : null;
            return kind is null ? null : JsonValue.Create(PersonalNumbers.Marker(kind));
        }

        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String) return null;
        var text = value.GetValue<string>();
        var shortened = Shortened(Redact(text));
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

    internal const string Attributes = "attributes";
    internal const string AttributesOnEverySpan = "attributes_on_every_span";

    // Maps from a sender's key to its value. These members stand on nami's own objects only: a sender's list or map is
    // never searched for them, because its member names are the sender's.
    private static bool IsAttributeMap(string member) => member is Attributes or AttributesOnEverySpan;

    // Nami's own schema-constrained identifiers and nanosecond counts on tool answer objects: a random 16-hex span_id
    // or a 1-10s duration_ns can satisfy a personal-number check digit, and rewriting it breaks schema validation.
    // Sender attributes under the same keys live inside attribute maps (RedactMembers) and are still redacted.
    private static bool IsProtocolScalar(string member) => member is
        "span_id" or "parent_span_id" or "trace_id" or "example_trace_id" or
        "duration_ns" or "self_time_ns" or
        "start_time_unix_nano" or "end_time_unix_nano" or "time_unix_nano" or
        "commit" or "revision";

    /// <summary>The attribute keys of a span with its events and links, of a resource, or of a scope.</summary>
    internal static IEnumerable<string> AttributeKeys(JsonNode? node)
    {
        if (node is not JsonObject item) return [];
        var maps = new[] { item[Attributes], item[AttributesOnEverySpan] }
            .Concat(new[] { item["events"], item["links"] }.OfType<JsonArray>()
                .SelectMany(static list => list.Select(static entry => entry?[Attributes])));
        return maps.OfType<JsonObject>().SelectMany(static map => map.Select(static attribute => attribute.Key));
    }

    /// <summary>A copy of an already projected item or row, shortened to <paramref name="step" />.</summary>
    [return: NotNullIfNotNull(nameof(node))]
    internal static T? Shrink<T>(T? node, ShrinkStep step) where T : JsonNode
    {
        if (node is null) return null;
        var copy = (T)node.DeepClone();
        foreach (var (list, owner, count) in Entries(copy))
        {
            var before = Length(list);
            Trim(list, step.Entries);
            if (Length(list) < before) owner()[count] = before - Length(list);
        }

        ShortenValues(copy, step.ValueUtf8Bytes);
        return copy;
    }

    /// <summary>The length of the longest list <see cref="Shrink{T}" /> can take entries from; 0 without one.</summary>
    internal static int LongestList(JsonNode? node) =>
        node is null ? 0 : Entries(node).Select(static entry => Length(entry.List)).DefaultIfEmpty(0).Max();

    private static int Length(JsonNode list) => list is JsonObject map ? map.Count : ((JsonArray)list).Count;

    // The lists and attribute maps a page can leave entries out of, with the object and the member that count them. A
    // row of a trace is a span; its resources and scopes stand beside the spans, or are the item itself.
    private static List<(JsonNode List, Func<JsonObject> Owner, string Count)> Entries(JsonNode node)
    {
        var entries = new List<(JsonNode, Func<JsonObject>, string)>();
        if (node is not JsonObject item) return entries;
        if (item["sent_by"] is JsonArray senders) entries.Add((senders, () => item, "sent_by_omitted"));
        var described = new[] { item[TraceTables.Resources], item[TraceTables.Scopes] }.OfType<JsonArray>()
            .SelectMany(static list => list.OfType<JsonObject>()).Prepend(item);
        foreach (var owner in described)
        {
            foreach (var member in new[] { Attributes, AttributesOnEverySpan })
                if (owner[member] is JsonObject map) entries.Add((map, () => Omitted(owner), member));
            foreach (var member in new[] { "events", "links" })
                if (owner[member] is JsonArray list) entries.Add((list, () => Omitted(owner), member));
        }

        if (item[TraceTables.ConventionStatus] is JsonObject status)
        {
            foreach (var (name, keys) in status)
                if (keys is JsonArray list) entries.Add((list, () => Omitted(status), name));
        }

        return entries;

        static JsonObject Omitted(JsonObject owner)
        {
            if (owner["omitted"] is JsonObject existing) return existing;
            var created = new JsonObject();
            owner["omitted"] = created;
            return created;
        }
    }

    // The first entries stay, and exceptions before other events: a span usually ends with the exception that failed it.
    private static void Trim(JsonNode entries, int kept)
    {
        if (entries is JsonObject map)
        {
            while (map.Count > kept) map.RemoveAt(map.Count - 1);
            return;
        }

        var list = (JsonArray)entries;
        for (var pass = 0; pass < 2 && list.Count > kept; pass++)
        {
            for (var index = list.Count - 1; index >= 0 && list.Count > kept; index--)
            {
                if (pass > 0 || list[index] is not JsonObject entry || entry["name"]?.ToString() != "exception")
                    list.RemoveAt(index);
            }
        }
    }

    // An attribute's key and an identifier stay whole: shortened, they would name something else. The omitted counts of a
    // span or resource bear the names of attribute maps and are numbers.
    private static void ShortenValues(JsonNode node, int limit)
    {
        switch (node)
        {
            case JsonObject item:
                foreach (var (name, value) in item.ToArray())
                {
                    if (value is null || name is TraceTables.ConventionStatus || name.EndsWith("_id", StringComparison.Ordinal)) continue;
                    if (IsAttributeMap(name) && value is JsonObject map)
                    {
                        foreach (var (key, sent) in map.ToArray())
                            if (sent is not null && AttributeValue(sent, limit) is { } cut) map[key] = cut;
                    }
                    else if (ShortenedText(value, limit) is { } shortened)
                    {
                        item[name] = shortened;
                    }
                    else
                    {
                        ShortenValues(value, limit);
                    }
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
