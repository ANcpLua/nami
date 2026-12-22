using System.Text.Json;

namespace Nami.Tests.Infrastructure;

/// <summary>
///     Reads a page of <c>traces_get</c> the way an agent has to: a span points to its resource and its scope, and has
///     the attributes that stand on it and those that stand on its resource for every span.
/// </summary>
internal static class TraceAnswer
{
    internal static JsonElement Resource(JsonElement trace, JsonElement span) =>
        Entry(trace, "resources", "resource_id", span) ??
        throw new InvalidOperationException("The page lacks the resource of the span " + span.GetRawText());

    /// <summary>The scope the span names; null when it names none.</summary>
    internal static JsonElement? Scope(JsonElement trace, JsonElement span) => Entry(trace, "scopes", "scope_id", span);

    /// <summary>All attributes of the span, by key.</summary>
    internal static Dictionary<string, JsonElement> Attributes(JsonElement trace, JsonElement span)
    {
        var attributes = Map(span, "attributes");
        foreach (var (key, value) in Map(Resource(trace, span), "attributes_on_every_span")) attributes.Add(key, value);
        return attributes;
    }

    /// <summary>The entries of an attribute map; empty when the owner has none.</summary>
    internal static Dictionary<string, JsonElement> Map(JsonElement owner, string member) =>
        owner.TryGetProperty(member, out var map)
            ? map.EnumerateObject().ToDictionary(static entry => entry.Name, static entry => entry.Value, StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);

    private static JsonElement? Entry(JsonElement trace, string list, string id, JsonElement span) =>
        span.TryGetProperty(id, out var pointer)
            ? trace.GetProperty(list).EnumerateArray().Single(entry => entry.GetProperty(id).GetString() == pointer.GetString())
            : null;
}
