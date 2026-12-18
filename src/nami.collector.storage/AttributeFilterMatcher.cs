using Nami.Api.Contracts.Common;
using Nami.SemanticConventions;

namespace Nami.Collector.Storage;

/// <summary>
///     Evaluates <see cref="AttributeFilter" /> predicates consistently across both frozen in-memory snapshots and
///     live DuckDB 2.0 MVCC SQL pushdown.
/// </summary>
internal static class AttributeFilterMatcher
{
    private const string GenAiConversationIdKey = "gen_ai.conversation.id";

    /// <summary>
    ///     Returns true when every filter in <paramref name="filters" /> matches the record's own attributes, its
    ///     resource attributes, or (for <c>session.id</c>) its typed <paramref name="sessionId" /> column or
    ///     <c>gen_ai.conversation.id</c> attribute.
    /// </summary>
    internal static bool MatchesRecord(
        IReadOnlyList<AttributeFilter>? filters,
        string? attributesJson,
        string? resourceJson,
        string? sessionId = null)
    {
        if (filters is null or { Count: 0 })
            return true;

        if (filters.Count == 1 &&
            filters[0].Key == CollectorSemanticAttributeCatalog.SessionId &&
            sessionId is not null &&
            string.Equals(sessionId, filters[0].Value, StringComparison.Ordinal))
            return true;

        using var attributesDoc = TryParseObject(attributesJson);
        using var resourceDoc = TryParseObject(resourceJson);

        for (var i = 0; i < filters.Count; i++)
        {
            var filter = filters[i];
            if (filter.Key == CollectorSemanticAttributeCatalog.SessionId)
            {
                if ((sessionId is not null && string.Equals(sessionId, filter.Value, StringComparison.Ordinal)) ||
                    MatchesProperty(attributesDoc, filter.Key, filter.Value) ||
                    MatchesProperty(resourceDoc, filter.Key, filter.Value) ||
                    MatchesProperty(attributesDoc, GenAiConversationIdKey, filter.Value) ||
                    MatchesProperty(resourceDoc, GenAiConversationIdKey, filter.Value))
                    continue;
                return false;
            }

            if (!MatchesProperty(attributesDoc, filter.Key, filter.Value) &&
                !MatchesProperty(resourceDoc, filter.Key, filter.Value))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Returns true when every filter in <paramref name="filters" /> matches the resource observation's
    ///     <paramref name="resourceJson" /> attributes.
    /// </summary>
    internal static bool MatchesResource(
        IReadOnlyList<AttributeFilter>? filters,
        string? resourceJson)
    {
        if (filters is null or { Count: 0 })
            return true;

        using var resourceDoc = TryParseObject(resourceJson);
        if (resourceDoc is null)
            return false;

        for (var i = 0; i < filters.Count; i++)
        {
            var filter = filters[i];
            if (filter.Key == CollectorSemanticAttributeCatalog.SessionId)
            {
                if (MatchesProperty(resourceDoc, filter.Key, filter.Value) ||
                    MatchesProperty(resourceDoc, GenAiConversationIdKey, filter.Value))
                    continue;
                return false;
            }

            if (!MatchesProperty(resourceDoc, filter.Key, filter.Value))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Serializes <paramref name="filters" /> as a JSON array parameter for DuckDB's
    ///     <c>from_json(..., '[{"p":"VARCHAR","v":"VARCHAR","s":"BOOLEAN","e":"BOOLEAN"}]')</c> so every SQL
    ///     statement in <see cref="DuckDbStore" /> stays a compile-time constant string.
    /// </summary>
    internal static string SerializeSqlFilters(IReadOnlyList<AttributeFilter> filters)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            for (var i = 0; i < filters.Count; i++)
            {
                var filter = filters[i];
                var canEval = CanEvaluateKeyInSql(filter.Key);
                writer.WriteStartObject();
                writer.WriteString("p", canEval ? ToDuckDbJsonPath(filter.Key) : "$");
                writer.WriteString("v", filter.Value);
                writer.WriteBoolean("s", filter.Key == CollectorSemanticAttributeCatalog.SessionId);
                writer.WriteBoolean("e", canEval);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static JsonDocument? TryParseObject(string? json)
    {
        if (json is null or "{}")
            return null;
        var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
            return doc;
        doc.Dispose();
        return null;
    }

    private static bool MatchesProperty(JsonDocument? document, string key, string expectedValue)
    {
        if (document is null || !document.RootElement.TryGetProperty(key, out var element))
            return false;

        return element.ValueKind switch
        {
            JsonValueKind.String => string.Equals(element.GetString(), expectedValue, StringComparison.Ordinal),
            JsonValueKind.True => string.Equals(expectedValue, "true", StringComparison.Ordinal),
            JsonValueKind.False => string.Equals(expectedValue, "false", StringComparison.Ordinal),
            JsonValueKind.Null => false,
            _ => string.Equals(StoredAttributeJson.Text(StoredAttributeJson.Decode(element)), expectedValue,
                StringComparison.Ordinal)
        };
    }

    private static bool CanEvaluateKeyInSql(string key)
    {
        for (var i = 0; i < key.Length; i++)
        {
            var c = key[i];
            if (c is '"' or '\\' || c < 0x20)
                return false;
        }

        return true;
    }

    private static string ToDuckDbJsonPath(string key) => "$.\"" + key + "\"";
}
