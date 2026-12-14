using Nami.Api.Contracts.Common;
using ContractValue = Nami.Api.Contracts.Common.AttributeValue;

namespace Nami.Collector.Ingestion;

internal readonly partial struct OtlpAttributeValue
{
    /// <summary>
    ///     The contract's canonical text of this value, shared with TypeScript. Decoding orders and
    ///     deduplicates resource entity references by it; storage hashes its own canonical text.
    /// </summary>
    public string ToStableString() => ContractValue.StableString(ToContract());

    /// <summary>
    ///     The generated contract value. Storage maps it into its own persisted record at the ingestion
    ///     boundary; no contract serializer writes stored bytes.
    /// </summary>
    private ContractValue? ToContract() =>
        this switch
        {
            null => null,
            string text => new ContractValue.StringValue(text),
            bool flag => new ContractValue.BoolValue(flag),
            long integer => new ContractValue.ObjectValue(new AttributeIntValue { Value = integer }),
            double number => new ContractValue.ObjectValue(new AttributeDoubleValue { Value = number }),
            byte[] bytes => new ContractValue.ObjectValue(new AttributeBytesValue { Base64 = bytes }),
            IReadOnlyList<OtlpAttributeValue> items => new ContractValue.ArrayValue(
                items.Select(static item => item.ToContract()).ToArray()),
            IReadOnlyDictionary<string, OtlpAttributeValue> pairs => new ContractValue.ObjectValue(new AttributeKeyValueListValue
            {
                Values = pairs
                    .OrderBy(static item => item.Key, StringComparer.Ordinal)
                    .ToDictionary(static item => item.Key, static item => item.Value.ToContract(),
                        StringComparer.Ordinal)
            })
        };
}
