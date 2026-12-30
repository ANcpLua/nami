using Nami.Api.Contracts.Common;
using Nami.SemanticConventions;

namespace Nami.Collector.Storage;

/// <summary>
///     Normalized attribute filter evaluated across frozen snapshots and DuckDB SQL pushdown.
///     <paramref name="MatchConversationId" /> is true only for the top-level <c>session_id</c> shorthand, keeping
///     explicit <c>attributes</c> entries strictly exact-key.
/// </summary>
internal readonly record struct QueryAttributeFilter(string Key, string Value, bool MatchConversationId = false);

/// <summary>
///     Evaluates attribute filter predicates consistently across both frozen in-memory snapshots and
///     live DuckDB 2.0 MVCC SQL pushdown.
/// </summary>
internal static class AttributeFilterMatcher
{
    private const string GenAiConversationIdKey = "gen_ai.conversation.id";

    internal static IReadOnlyList<QueryAttributeFilter>? Combine(
        IReadOnlyList<AttributeFilter>? attributes,
        string? sessionIdFilter)
    {
        var count = (sessionIdFilter is not null ? 1 : 0) + (attributes?.Count ?? 0);
        if (count == 0)
            return null;

        var combined = new List<QueryAttributeFilter>(count);
        if (sessionIdFilter is not null)
            combined.Add(new QueryAttributeFilter(CollectorSemanticAttributeCatalog.SessionId, sessionIdFilter,
                MatchConversationId: true));

        if (attributes is not null)
        {
            for (var i = 0; i < attributes.Count; i++)
                combined.Add(new QueryAttributeFilter(attributes[i].Key, attributes[i].Value));
        }

        return combined;
    }

    /// <summary>
    ///     Returns true when every filter in <paramref name="filters" /> matches the record's own attributes, its
    ///     resource attributes, its typed <paramref name="sessionId" /> column (for <c>session.id</c>), or its
    ///     string <c>gen_ai.conversation.id</c> attribute (only when <see cref="QueryAttributeFilter.MatchConversationId" />
    ///     is set by the top-level <c>session_id</c> shorthand).
    /// </summary>
    internal static bool MatchesRecord(
        IReadOnlyList<QueryAttributeFilter>? filters,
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
            if (!MatchesRecordFilter(attributesDoc, resourceDoc, sessionId, filter.Key, filter.Value,
                    filter.MatchConversationId))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Zero-allocation overload used by <c>ToolWindow</c> over explicit <paramref name="attributes" /> and an
    ///     optional top-level <paramref name="sessionIdFilter" /> shorthand.
    /// </summary>
    internal static bool MatchesRecord(
        IReadOnlyList<AttributeFilter>? attributes,
        string? sessionIdFilter,
        string? attributesJson,
        string? resourceJson,
        string? sessionId = null)
    {
        var hasAttributes = attributes is { Count: > 0 };
        if (sessionIdFilter is null && !hasAttributes)
            return true;

        if (!hasAttributes &&
            sessionIdFilter is not null &&
            sessionId is not null &&
            string.Equals(sessionId, sessionIdFilter, StringComparison.Ordinal))
            return true;

        using var attributesDoc = TryParseObject(attributesJson);
        using var resourceDoc = TryParseObject(resourceJson);

        if (sessionIdFilter is not null &&
            !MatchesRecordFilter(attributesDoc, resourceDoc, sessionId, CollectorSemanticAttributeCatalog.SessionId,
                sessionIdFilter, matchConversationId: true))
            return false;

        if (hasAttributes)
        {
            for (var i = 0; i < attributes!.Count; i++)
            {
                var filter = attributes[i];
                if (!MatchesRecordFilter(attributesDoc, resourceDoc, sessionId, filter.Key, filter.Value,
                        matchConversationId: false))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Returns true when every filter in <paramref name="filters" /> matches the resource observation's
    ///     <paramref name="resourceJson" /> attributes.
    /// </summary>
    internal static bool MatchesResource(
        IReadOnlyList<QueryAttributeFilter>? filters,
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
            if (!MatchesResourceFilter(resourceDoc, filter.Key, filter.Value, filter.MatchConversationId))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Zero-allocation overload used by <c>ToolWindow</c> over explicit <paramref name="attributes" /> and an
    ///     optional top-level <paramref name="sessionIdFilter" /> shorthand.
    /// </summary>
    internal static bool MatchesResource(
        IReadOnlyList<AttributeFilter>? attributes,
        string? sessionIdFilter,
        string? resourceJson)
    {
        var hasAttributes = attributes is { Count: > 0 };
        if (sessionIdFilter is null && !hasAttributes)
            return true;

        using var resourceDoc = TryParseObject(resourceJson);
        if (resourceDoc is null)
            return false;

        if (sessionIdFilter is not null &&
            !MatchesResourceFilter(resourceDoc, CollectorSemanticAttributeCatalog.SessionId, sessionIdFilter,
                matchConversationId: true))
            return false;

        if (hasAttributes)
        {
            for (var i = 0; i < attributes!.Count; i++)
            {
                var filter = attributes[i];
                if (!MatchesResourceFilter(resourceDoc, filter.Key, filter.Value, matchConversationId: false))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Serializes <paramref name="filters" /> as a JSON array parameter for DuckDB's
    ///     <c>from_json(..., '[{"p":"VARCHAR","v":"VARCHAR","s":"BOOLEAN","c":"BOOLEAN","e":"BOOLEAN"}]')</c> so every SQL
    ///     statement in <see cref="DuckDbStore" /> stays a compile-time constant string.
    /// </summary>
    internal static string SerializeSqlFilters(IReadOnlyList<QueryAttributeFilter> filters)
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
                writer.WriteBoolean("c", filter.MatchConversationId);
                writer.WriteBoolean("e", canEval);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static bool MatchesRecordFilter(
        JsonDocument? attributesDoc,
        JsonDocument? resourceDoc,
        string? sessionId,
        string key,
        string expectedValue,
        bool matchConversationId)
    {
        if (key == CollectorSemanticAttributeCatalog.SessionId &&
            sessionId is not null &&
            string.Equals(sessionId, expectedValue, StringComparison.Ordinal))
            return true;

        if (MatchesProperty(attributesDoc, key, expectedValue) ||
            MatchesProperty(resourceDoc, key, expectedValue))
            return true;

        return matchConversationId &&
               (MatchesStringProperty(attributesDoc, GenAiConversationIdKey, expectedValue) ||
                MatchesStringProperty(resourceDoc, GenAiConversationIdKey, expectedValue));
    }

    private static bool MatchesResourceFilter(
        JsonDocument resourceDoc,
        string key,
        string expectedValue,
        bool matchConversationId) =>
        MatchesProperty(resourceDoc, key, expectedValue) ||
        (matchConversationId && MatchesStringProperty(resourceDoc, GenAiConversationIdKey, expectedValue));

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

    private static bool MatchesStringProperty(JsonDocument? document, string key, string expectedValue) =>
        document is not null &&
        document.RootElement.TryGetProperty(key, out var element) &&
        element.ValueKind == JsonValueKind.String &&
        string.Equals(element.GetString(), expectedValue, StringComparison.Ordinal);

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

    internal static string ToDuckDbJsonPath(string key) => "$.\"" + key + "\"";
}
