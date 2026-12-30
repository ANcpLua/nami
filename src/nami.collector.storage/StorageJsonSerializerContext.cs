namespace Nami.Collector.Storage;

/// <summary>
///     The only serializer of persisted JSON and of every encoding an identifier hashes. It registers
///     storage's own records and no API contract type, so contract serialization cannot change stored
///     bytes or identifiers.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowOutOfOrderMetadataProperties = true,
    WriteIndented = false)]
[JsonSerializable(typeof(List<SpanEventJson>), TypeInfoPropertyName = "SpanEventJsonList")]
[JsonSerializable(typeof(List<SpanLinkJson>), TypeInfoPropertyName = "SpanLinkJsonList")]
[JsonSerializable(typeof(List<StoredResourceEntityRef>),
    TypeInfoPropertyName = "StoredResourceEntityRefList")]
[JsonSerializable(typeof(IReadOnlyList<StoredResourceEntityRef>),
    TypeInfoPropertyName = "StoredResourceEntityRefReadOnlyList")]
[JsonSerializable(typeof(IReadOnlyList<StoredExemplar>), TypeInfoPropertyName = "StoredExemplars")]
[JsonSerializable(typeof(IReadOnlyList<StoredAttribute>), TypeInfoPropertyName = "StoredAttributes")]
[JsonSerializable(typeof(IReadOnlyList<string>), TypeInfoPropertyName = "IReadOnlyListString")]
[JsonSerializable(typeof(IReadOnlyList<ulong>), TypeInfoPropertyName = "Counts")]
[JsonSerializable(typeof(List<SignalWatermarkRow>), TypeInfoPropertyName = "SignalWatermarkRowList")]
[JsonSerializable(typeof(IReadOnlyList<InterfaceOtherEnd>), TypeInfoPropertyName = "InterfaceOtherEnds")]
internal partial class StorageJsonSerializerContext
{
    internal static string? SerializeResourceEntityRefs(IReadOnlyList<ResourceEntityRefIngestionRecord> values) =>
        values.Count is 0
            ? null
            : JsonSerializer.Serialize(values.Select(IngestionMappings.ToStored).ToArray(),
                Default.StoredResourceEntityRefReadOnlyList);
}
