using System.Diagnostics;
using Nami.Api.Contracts.Common;

namespace Nami.Collector.Storage;

/// <summary>
///     Reads the attribute and log body columns that <see cref="PersistedAttributePolicy" /> and
///     <see cref="IngestionStorageMapper" /> write. Readers get contract values: the stored encoding, which tags
///     numbers, bytes and maps with <c>type</c>, stays inside storage.
/// </summary>
internal static class StoredAttributeJson
{
    /// <summary>A column that holds one stored value, such as a log body; null when the column is empty.</summary>
    internal static AttributeValue? Value(string? json) =>
        json is null
            ? null
            : StoredAttributeProjection.ToContract(
                JsonSerializer.Deserialize(json, StorageJsonSerializerContext.Default.StoredAttributeValue));

    /// <summary>A column of stored attributes, in ordinal key order; empty when the column is empty.</summary>
    internal static IReadOnlyList<KeyValuePair<string, AttributeValue?>> Attributes(string? json)
    {
        if (json is null) return [];
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return [];
        return
        [
            .. document.RootElement.EnumerateObject().OrderBy(static property => property.Name, StringComparer.Ordinal)
                .Select(static property => KeyValuePair.Create(property.Name, Decode(property.Value)))
        ];
    }

    /// <summary>One attribute of a column of stored attributes; null when the record does not carry it.</summary>
    internal static AttributeValue? Attribute(string? json, string key)
    {
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object &&
               document.RootElement.TryGetProperty(key, out var value)
            ? Decode(value)
            : null;
    }

    /// <summary>
    ///     The event name of a log record, derived at read time: the record's event-name column, or, for a sender
    ///     that names its events in the deprecated <c>event.name</c> attribute only, that attribute's text form.
    /// </summary>
    internal static string? EffectiveLogEventName(string? eventName, string? attributesJson)
    {
        if (eventName is not null) return eventName;
        return attributesJson is { } json && json.Contains("\"event.name\"", StringComparison.Ordinal)
            ? Text(Attribute(json, "event.name"))
            : null;
    }

    /// <summary>
    ///     Canonical text form of a contract attribute value: plain text for strings, booleans and numbers
    ///     (a double as the contract's canonical number); canonical JSON for bytes, arrays and key-value lists.
    /// </summary>
    internal static string? Text(AttributeValue? value)
    {
        return value switch
        {
            null => null,
            AttributeValue.StringValue text => text.Value,
            AttributeValue.BoolValue flag => flag.Value ? "true" : "false",
            AttributeValue.ObjectValue structured => structured.Value switch
            {
                AttributeIntValue number => number.Value.ToString(CultureInfo.InvariantCulture),
                AttributeDoubleValue => CanonicalNumber(structured),
                AttributeBytesValue or AttributeKeyValueListValue => structured.ToStableString(),
                null => throw new UnreachableException()
            },
            AttributeValue.ArrayValue array => array.ToStableString()
        };
    }

    internal static AttributeValue? Decode(JsonElement value) =>
        StoredAttributeProjection.ToContract(value.Deserialize(StorageJsonSerializerContext.Default.StoredAttributeValue));

    private static string CanonicalNumber(AttributeValue value)
    {
        using var document = JsonDocument.Parse(value.ToStableString());
        var number = document.RootElement.GetProperty("value");
        return number.ValueKind == JsonValueKind.String ? number.GetString()! : number.GetRawText();
    }
}
