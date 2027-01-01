using System.Text.Unicode;
using Google.Protobuf.Collections;
using ProtoAnyValue = OpenTelemetry.Proto.Common.V1.AnyValue;
using ProtoKeyValue = OpenTelemetry.Proto.Common.V1.KeyValue;
using ProtoStatus = OpenTelemetry.Proto.Trace.V1.Status;

namespace Nami.Collector.Ingestion;

// Attributes and values are stored as sent (key names, types, containers), passing only two receiver stages:
// credential redaction (CredentialRedaction) followed by size bounds (IngestLimits + OtlpRecordBudget).
// Reduction order is deterministic: priority keys first, then smallest wire size, then ordinal key.
internal static partial class OtlpConverter
{
    internal const int MaxValueUtf8Bytes = IngestLimits.DefaultMaxValueUtf8Bytes;
    internal const int MaxAttributesPerRecord = IngestLimits.DefaultMaxAttributesPerRecord;
    internal const int MaxRecordAttributeBytes = IngestLimits.DefaultMaxRecordAttributeBytes;
    internal const int MaxValueNesting = IngestLimits.DefaultMaxValueNesting;
    internal const string OversizedValueSentinel = OtlpValueBounds.OversizedValueSentinel;

    private const int MaxStatusMessageUtf8Bytes = 1024;
    private const string CredentialArgument = "password";

    private static readonly Rejection s_emptyKey = new("OTLP attributes require nonempty, unique keys.");
    private static readonly Rejection s_conflictingKeys = new("OTLP attributes require unique keys; duplicate values conflict.");

    private static readonly FrozenSet<string> s_priorityKeys = FrozenSet.Create(StringComparer.Ordinal,
        "anthropic.session.id", "session.id", "ccr.session.id", "input_tokens", "output_tokens", "cache_read_tokens",
        "cache_creation_tokens", "cache_creation_5m_tokens", "cache_creation_1h_tokens", "cost_usd", "cost_usd_micros");

    // Characters Utf8JsonWriter writes without escaping (1 UTF-8 byte each).
    private static readonly SearchValues<char> s_writtenAsIs = SearchValues.Create(
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 !#$%()*,-./:;=?@[]^_{|}~");

    internal static bool IsPriorityKey(string key) =>
        s_priorityKeys.Contains(key) || key.StartsWith("gen_ai.usage.", StringComparison.Ordinal);

    /// <summary>The bytes of stored JSON the converter charges for these attributes; tested against the writer.</summary>
    internal static long StoredBytesOf(RepeatedField<ProtoKeyValue> attributes)
    {
        var session = new Session(IngestLimits.Default, receivedTimeUnixNano: 0);
        var budget = OtlpRecordBudget.Unbounded(IngestLimits.Default);
        var before = budget.RemainingBytes;
        _ = session.TryConvertInOrder(attributes, attributes.Count, budget, false, new NormalizedAttributes(), null, out _);
        return before - budget.RemainingBytes;
    }

    private static long StoredString(string text) =>
        2 + (text.AsSpan().IndexOfAnyExcept(s_writtenAsIs) < 0
            ? text.Length
            : JsonEncodedText.Encode(text).EncodedUtf8Bytes.Length);

    private static int StoredDigits(long value)
    {
        Span<char> digits = stackalloc char[20];
        return value.TryFormat(digits, out var written, default, CultureInfo.InvariantCulture) ? written : 20;
    }

    private static int StoredDouble(double value)
    {
        if (!double.IsFinite(value)) return double.IsNaN(value) ? 5 : value > 0 ? 10 : 11;
        Span<char> text = stackalloc char[32];
        return value.TryFormat(text, out var written, default, CultureInfo.InvariantCulture) ? written : 32;
    }

    private static int Utf8Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    // OTLP 1.10+ profiling string-table keys carry no meaning in traces/logs/metrics and must be skipped.
    private static bool IsUnresolvedProfilingKey(ProtoKeyValue attribute) =>
        attribute.Key.Length is 0 && attribute.KeyStrindex is not 0;

    private sealed partial class Session(IngestLimits limits, ulong receivedTimeUnixNano)
    {
        private readonly long _now = (long)(receivedTimeUnixNano / 1_000_000_000);

        private IngestCounts _counts;

        private bool TryAcceptWireKey(Dictionary<string, ProtoAnyValue?> seen, ProtoKeyValue entry, OtlpRecordBudget budget)
        {
            if (IsUnresolvedProfilingKey(entry)) return false;
            if (string.IsNullOrWhiteSpace(entry.Key))
            {
                budget.Reject(s_emptyKey);
                return false;
            }

            if (seen.TryAdd(entry.Key, entry.Value)) return true;
            if (!Equals(seen[entry.Key], entry.Value))
            {
                budget.Reject(s_conflictingKeys);
                return false;
            }

            var dot = entry.Key.IndexOf('.');
            _counts.Add(new CoalescedAttribute(dot < 0 ? entry.Key : entry.Key[..dot]));
            return false;
        }

        private string WellFormed(string text, OtlpRecordBudget? budget = null)
        {
            if (Utf16.IsValid(text)) return text;
            var characters = text.ToCharArray();
            var replaced = 0;
            for (var rest = characters.AsSpan(); Utf16.IndexOfInvalidSubsequence(rest) is var lone and >= 0; rest = rest[(lone + 1)..])
            {
                rest[lone] = '\uFFFD';
                replaced++;
            }

            if (budget is null)
                _counts.Add(new ReplacedValue("invalid_utf16"), replaced);
            else
                budget.RecordSurrogates(replaced);
            return new string(characters);
        }

        private string? StatusMessageOf(ProtoStatus? status) =>
            string.IsNullOrEmpty(status?.Message)
                ? null
                : BoundedText.Truncate(
                    CredentialRedaction.Redact(WellFormed(status.Message), ref _counts, OtelAttributes.StatusDescription, _now),
                    MaxStatusMessageUtf8Bytes);

        private OtlpRecordBudget NewBudget() => new(limits);

        private bool IsOversizedStructure(ProtoAnyValue value) => OtlpValueBounds.IsOversizedStructure(value, limits);

        private string Bounded(string text) =>
            text.Length <= limits.MaxValueUtf8Bytes / 3 ? text : BoundedText.Truncate(text, limits.MaxValueUtf8Bytes);

        private string Kept(string value) => Bounded(CredentialRedaction.Redact(WellFormed(value), ref _counts, null, _now));

        private string? KeptOrNull(string? value) => string.IsNullOrEmpty(value) ? null : Kept(value);

        private Converted<NormalizedAttributes> ConvertAttributes(RepeatedField<ProtoKeyValue> source,
            OtlpRecordBudget budget, bool counted, out uint dropped, Dictionary<string, string>? keys = null,
            string? defaultServiceName = null)
        {
            var checkpoint = budget.Save();
            var countedBefore = _counts;
            var attributes = new NormalizedAttributes();
            if (!TryConvertInOrder(source, source.Count, budget, counted, attributes, keys, out dropped) &&
                budget.Rejection is null)
            {
                budget.Restore(checkpoint);
                _counts = countedBefore;
                attributes = new NormalizedAttributes();
                keys?.Clear();
                var reduced = source.Where(static attribute => !IsUnresolvedProfilingKey(attribute))
                    .Select(static attribute => (Attribute: attribute, Size: attribute.CalculateSize()))
                    .OrderBy(static item => IsPriorityKey(item.Attribute.Key) ? 0 : 1)
                    .ThenBy(static item => item.Size)
                    .ThenBy(static item => item.Attribute.Key, StringComparer.Ordinal)
                    .Select(static item => item.Attribute);
                _ = TryConvertInOrder(reduced, source.Count, budget, counted, attributes, keys, out dropped, reduce: true);
            }

            if (budget.Rejection is { } rejection) return rejection;
            budget.CommitTo(ref _counts);
            if (defaultServiceName is not null)
                attributes.Values.TryAdd(CollectorSemanticAttributeCatalog.ServiceName,
                    OtlpAttributeValue.FromString(defaultServiceName));
            return attributes;
        }

        internal bool TryConvertInOrder(IEnumerable<ProtoKeyValue> source, int count, OtlpRecordBudget budget,
            bool counted, NormalizedAttributes attributes, Dictionary<string, string>? keys, out uint dropped,
            bool reduce = false)
        {
            dropped = 0;
            budget.ChargeStored(1);
            var seen = new Dictionary<string, ProtoAnyValue?>(Math.Min(count, limits.MaxAttributesPerRecord),
                StringComparer.Ordinal);
            var kept = 0;
            foreach (var attribute in source)
            {
                if (!TryAcceptWireKey(seen, attribute, budget))
                {
                    if (budget.Rejection is not null) return false;
                    continue;
                }

                var entryCheckpoint = budget.Save();
                if (budget.FitsAttribute(counted, kept))
                {
                    var rawKey = WellFormed(attribute.Key, budget);
                    var key = Bounded(CredentialRedaction.Redact(rawKey, ref _counts, null, _now));
                    if (attributes.ContainsKey(key))
                    {
                        budget.Restore(entryCheckpoint);
                        dropped++;
                        budget.RecordDropped();
                        continue;
                    }

                    budget.ChargeStored(StoredString(key) + 2);
                    budget.BeginValue();
                    var value = ConvertValue(attribute.Value, rawKey, budget, 0);
                    if (!budget.IsExhausted)
                    {
                        kept++;
                        attributes[key] = value;
                        keys?.TryAdd(attribute.Key, key);
                        continue;
                    }

                    if (budget.Rejection is not null) return false;
                }

                budget.Restore(entryCheckpoint);
                if (!reduce) return false;
                if (IsPriorityKey(attribute.Key))
                {
                    budget.Reject(new Rejection(
                        "OTLP record does not fit nami's limits even with its session, usage and cost attributes alone " +
                        $"({limits.MaxAttributesPerRecord} attributes, {limits.MaxValueUtf8Bytes} bytes per value, {limits.MaxRecordAttributeBytes} bytes per record)."));
                    return false;
                }

                dropped++;
                budget.RecordDropped();
            }

            return true;
        }

        private bool TryConvertMembers(RepeatedField<ProtoKeyValue> source, OtlpRecordBudget budget, int nesting,
            NormalizedAttributes members, string? credentialKey)
        {
            var seen = new Dictionary<string, ProtoAnyValue?>(StringComparer.Ordinal);
            foreach (var member in source)
            {
                if (budget.IsExhausted) return false;
                if (!TryAcceptWireKey(seen, member, budget)) continue;

                var memberCheckpoint = budget.Save();
                var rawKey = WellFormed(member.Key, budget);
                var key = Bounded(CredentialRedaction.Redact(rawKey, ref _counts, null, _now));
                if (members.ContainsKey(key))
                {
                    budget.Restore(memberCheckpoint);
                    continue;
                }
                budget.ChargeDecoded(Utf8Bytes(key));
                budget.ChargeStored(StoredString(key) + (members.Count > 0 ? 2 : 1));
                members[key] = ConvertValue(member.Value, credentialKey ?? rawKey, budget, nesting);
            }

            return !budget.IsExhausted;
        }

        private OtlpAttributeValue ConvertValue(ProtoAnyValue? value, string? attributeKey, OtlpRecordBudget budget,
            int nesting)
        {
            if (budget.IsExhausted) return OtlpAttributeValue.Empty;
            switch (value?.ValueCase)
            {
                case ProtoAnyValue.ValueOneofCase.StringValue:
                    if (string.Equals(value.StringValue, OversizedValueSentinel, StringComparison.Ordinal))
                    {
                        budget.DropValue();
                        return OtlpAttributeValue.Empty;
                    }

                    var text = Bounded(
                        CredentialRedaction.RedactValue(attributeKey, WellFormed(value.StringValue, budget), ref _counts, _now));
                    budget.ChargeDecoded(Utf8Bytes(text));
                    budget.ChargeStored(StoredString(text));
                    return OtlpAttributeValue.FromString(text);
                case ProtoAnyValue.ValueOneofCase.IntValue or ProtoAnyValue.ValueOneofCase.DoubleValue
                    when attributeKey is not null && CredentialRedaction.NamesACredential(attributeKey):
                    budget.ChargeDecoded(CredentialRedaction.Replacement.Length);
                    budget.ChargeStored(StoredString(CredentialRedaction.Replacement));
                    return OtlpAttributeValue.FromString(CredentialRedaction.Replacement);
                case ProtoAnyValue.ValueOneofCase.IntValue or ProtoAnyValue.ValueOneofCase.DoubleValue
                    when (value.HasIntValue ? PersonalNumbers.KindOf(value.IntValue, attributeKey, _now) : PersonalNumbers.KindOf(value.DoubleValue, attributeKey, _now)) is { } kind:
                    var marker = PersonalNumbers.Marker(kind);
                    budget.ChargeDecoded(marker.Length);
                    budget.ChargeStored(StoredString(marker));
                    return OtlpAttributeValue.FromString(marker);
                case ProtoAnyValue.ValueOneofCase.IntValue:
                    budget.ChargeDecoded(8);
                    budget.ChargeStored(25 + StoredDigits(value.IntValue));
                    return OtlpAttributeValue.FromInt(value.IntValue);
                case ProtoAnyValue.ValueOneofCase.DoubleValue:
                    budget.ChargeDecoded(8);
                    budget.ChargeStored(26 + StoredDouble(value.DoubleValue));
                    return OtlpAttributeValue.FromDouble(value.DoubleValue);
                case ProtoAnyValue.ValueOneofCase.BoolValue:
                    budget.ChargeDecoded(1);
                    budget.ChargeStored(value.BoolValue ? 4 : 5);
                    return OtlpAttributeValue.FromBool(value.BoolValue);
                case ProtoAnyValue.ValueOneofCase.BytesValue:
                    if (value.BytesValue.Length > limits.MaxValueUtf8Bytes ||
                        (attributeKey is not null && value.BytesValue.Length > 0 &&
                         CredentialRedaction.NamesACredential(attributeKey)) ||
                        CredentialRedaction.HoldsACredential(value.BytesValue.Span, ref _counts, _now))
                    {
                        budget.DropValue();
                        return OtlpAttributeValue.Empty;
                    }

                    budget.ChargeDecoded(value.BytesValue.Length);
                    budget.ChargeStored(28 + 4L * ((value.BytesValue.Length + 2) / 3));
                    return OtlpAttributeValue.FromBytes(value.BytesValue.ToByteArray());
                case ProtoAnyValue.ValueOneofCase.ArrayValue:
                    return ConvertArray(value, attributeKey, budget, nesting);
                case ProtoAnyValue.ValueOneofCase.KvlistValue:
                    return ConvertKeyValueList(value, attributeKey, budget, nesting);
                case null:
                case ProtoAnyValue.ValueOneofCase.None:
                case ProtoAnyValue.ValueOneofCase.StringValueStrindex:
                    break;
                default:
                    budget.Reject(new Rejection("OTLP AnyValue contains an unknown value kind."));
                    return OtlpAttributeValue.Empty;
            }

            budget.ChargeStored(4);
            return OtlpAttributeValue.Empty;
        }

        private bool TryEnterContainer(ProtoAnyValue value, int nesting, long minimumStoredBytes,
            OtlpRecordBudget budget)
        {
            if (nesting >= limits.MaxValueNesting)
            {
                budget.RecordTooDeep();
                budget.ChargeStored(4);
                return false;
            }

            if (minimumStoredBytes > budget.RemainingBytes || (nesting == 0 && IsOversizedStructure(value)))
            {
                budget.DropValue();
                return false;
            }

            return true;
        }

        private OtlpAttributeValue ConvertArray(ProtoAnyValue value, string? attributeKey, OtlpRecordBudget budget,
            int nesting)
        {
            if (!TryEnterContainer(value, nesting, 1 + value.ArrayValue.Values.Count * 3L, budget))
                return OtlpAttributeValue.Empty;

            budget.ChargeStored(2);
            var ofACredential = attributeKey is not null && CredentialRedaction.NamesACredential(attributeKey);
            var items = new List<OtlpAttributeValue>(value.ArrayValue.Values.Count);
            var arguments = new CredentialRedaction.ArgumentList();
            foreach (var item in value.ArrayValue.Values)
            {
                if (items.Count > 0) budget.ChargeStored(1);
                var argument = arguments.IsCredential(
                    item?.ValueCase is ProtoAnyValue.ValueOneofCase.StringValue ? item.StringValue : null);
                items.Add(ConvertValue(item, argument && !ofACredential ? CredentialArgument : attributeKey,
                    budget, nesting + 1));
                if (budget.IsExhausted) return OtlpAttributeValue.Empty;
            }

            return OtlpAttributeValue.FromArray(items);
        }

        private OtlpAttributeValue ConvertKeyValueList(ProtoAnyValue value, string? attributeKey,
            OtlpRecordBudget budget, int nesting)
        {
            if (!TryEnterContainer(value, nesting, 28 + value.KvlistValue.Values.Count * 7L, budget))
                return OtlpAttributeValue.Empty;

            budget.ChargeStored(29);
            var members = new NormalizedAttributes();
            var inherited = attributeKey is not null && CredentialRedaction.NamesACredential(attributeKey)
                ? attributeKey
                : null;
            var whole = TryConvertMembers(value.KvlistValue.Values, budget, nesting + 1, members, inherited);
            if (!whole) budget.DropValue();
            return whole ? OtlpAttributeValue.FromKeyValueList(members) : OtlpAttributeValue.Empty;
        }
    }
}
