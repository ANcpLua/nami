using System.Security.Cryptography;
using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;

namespace Nami.Collector.Ingestion;

internal static partial class OtlpConverter
{
    // Identity precedes lossy persistence policy. Otherwise denied resource/scope/point
    // attributes merge unrelated streams. Only the digest reaches storage, never these values.
    // https://github.com/open-telemetry/opentelemetry-specification/blob/v1.61.0/specification/metrics/data-model.md#opentelemetry-protocol-data-model
    private static Converted<string> MetricAttributeIdentity(IEnumerable<KeyValue> attributes) =>
        CanonicalAttributes(attributes).IsKept(out var canonical, out var rejection)
            ? Convert.ToHexStringLower(SHA256.HashData(canonical.ToByteArray()))
            : rejection;

    private static Converted<KeyValueList> CanonicalAttributes(IEnumerable<KeyValue> attributes)
    {
        var values = new SortedDictionary<string, AnyValue>(StringComparer.Ordinal);
        foreach (var attribute in attributes)
        {
            if (IsUnresolvedProfilingKey(attribute)) continue;
            if (string.IsNullOrWhiteSpace(attribute.Key)) return s_emptyKey;
            if (!CanonicalIdentityValue(attribute.Value).IsKept(out var value, out var rejection)) return rejection;
            if (!values.TryAdd(attribute.Key, value) && !values[attribute.Key].Equals(value)) return s_conflictingKeys;
        }

        var result = new KeyValueList();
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
