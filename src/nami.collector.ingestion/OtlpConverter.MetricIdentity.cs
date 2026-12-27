using System.Security.Cryptography;
using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;

namespace Nami.Collector.Ingestion;

internal static partial class OtlpConverter
{
    // SHA-256 of an empty proto3 KeyValueList (0 bytes).
    private const string EmptyAttributesDigest = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    // Identity precedes lossy persistence policy. Otherwise denied resource/scope/point
    // attributes merge unrelated streams. Only the digest reaches storage, never these values.
    // https://github.com/open-telemetry/opentelemetry-specification/blob/v1.61.0/specification/metrics/data-model.md#opentelemetry-protocol-data-model
    private static Converted<string> MetricAttributeIdentity(IEnumerable<KeyValue> attributes)
    {
        if (attributes is ICollection<KeyValue> { Count: 0 }) return EmptyAttributesDigest;
        if (!CanonicalAttributes(attributes).IsKept(out var canonical, out var rejection)) return rejection;
        var size = canonical.CalculateSize();
        if (size is 0) return EmptyAttributesDigest;

        Span<byte> payload = size <= 512 ? stackalloc byte[size] : new byte[size];
        canonical.WriteTo(payload);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        _ = SHA256.HashData(payload, hash);
        return Convert.ToHexStringLower(hash);
    }

    private static Converted<KeyValueList> CanonicalAttributes(IEnumerable<KeyValue> attributes)
    {
        var result = new KeyValueList();
        if (attributes is ICollection<KeyValue> { Count: 0 }) return result;

        var values = new SortedDictionary<string, AnyValue>(StringComparer.Ordinal);
        foreach (var attribute in attributes)
        {
            if (IsUnresolvedProfilingKey(attribute)) continue;
            if (string.IsNullOrWhiteSpace(attribute.Key)) return s_emptyKey;
            if (!CanonicalIdentityValue(attribute.Value).IsKept(out var value, out var rejection)) return rejection;
            if (!values.TryAdd(attribute.Key, value) && !values[attribute.Key].Equals(value)) return s_conflictingKeys;
        }

        foreach (var (key, value) in values)
            result.Values.Add(new KeyValue { Key = key, Value = value });
        return result;
    }

    private static Converted<AnyValue> CanonicalIdentityValue(AnyValue? value)
    {
        if (value is null) return new AnyValue();
        switch (value.ValueCase)
        {
            case AnyValue.ValueOneofCase.StringValue: return new AnyValue { StringValue = value.StringValue };
            case AnyValue.ValueOneofCase.BoolValue: return new AnyValue { BoolValue = value.BoolValue };
            case AnyValue.ValueOneofCase.IntValue: return new AnyValue { IntValue = value.IntValue };
            case AnyValue.ValueOneofCase.DoubleValue: return new AnyValue { DoubleValue = value.DoubleValue };
            case AnyValue.ValueOneofCase.BytesValue: return new AnyValue { BytesValue = value.BytesValue };
            case AnyValue.ValueOneofCase.KvlistValue:
                return CanonicalAttributes(value.KvlistValue.Values).IsKept(out var members, out var rejectedMember)
                    ? new AnyValue { KvlistValue = members }
                    : rejectedMember;
            case AnyValue.ValueOneofCase.ArrayValue:
                var array = new ArrayValue();
                foreach (var item in value.ArrayValue.Values)
                {
                    if (!CanonicalIdentityValue(item).IsKept(out var canonical, out var rejectedItem)) return rejectedItem;
                    array.Values.Add(canonical);
                }

                return new AnyValue { ArrayValue = array };
            case AnyValue.ValueOneofCase.None:
            case AnyValue.ValueOneofCase.StringValueStrindex:
            default:
                return new AnyValue();
        }
    }
}
