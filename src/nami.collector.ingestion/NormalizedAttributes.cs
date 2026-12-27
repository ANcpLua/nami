using System.Collections;
using Nami.Collector.Ingestion.Models;
using Attribute = Nami.Collector.Ingestion.Models.Attribute;

namespace Nami.Collector.Ingestion;

internal sealed partial record NormalizedAttributes : IReadOnlyDictionary<string, OtlpAttributeValue>
{
    public NormalizedAttributes()
    {
        Values = new Dictionary<string, OtlpAttributeValue>(StringComparer.Ordinal);
        Renames = [];
    }

    public OtlpAttributeValue this[string key] { get => Values[key]; set => Values[key] = value; }
    public IEnumerable<string> Keys => Values.Keys;
    IEnumerable<OtlpAttributeValue> IReadOnlyDictionary<string, OtlpAttributeValue>.Values => Values.Values;
    public int Count => Values.Count;
    public bool ContainsKey(string key) => Values.ContainsKey(key);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out OtlpAttributeValue value) =>
        Values.TryGetValue(key, out value);

    public IEnumerator<KeyValuePair<string, OtlpAttributeValue>> GetEnumerator() => Values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public static implicit operator NormalizedAttributes(Dictionary<string, OtlpAttributeValue> values) =>
        new() { Values = values };

    internal static IReadOnlyList<AttributeRename> Collect(NormalizedAttributes attributes)
    {
        if (attributes.Renames.Count is 0) return [];
        if (attributes.Renames.Count is 1) return [attributes.Renames[0]];
        return attributes.Renames.Distinct()
            .OrderBy(static rename => rename.OriginalKey, StringComparer.Ordinal)
            .ThenBy(static rename => rename.CanonicalKey, StringComparer.Ordinal).ToArray();
    }

    internal static IReadOnlyList<AttributeRename> Collect(IEnumerable<NormalizedAttributes> attributes)
    {
        List<AttributeRename>? collected = null;
        foreach (var values in attributes)
        {
            if (values.Renames.Count is 0) continue;
            collected ??= [];
            collected.AddRange(values.Renames);
        }

        if (collected is null) return [];
        if (collected.Count is 1) return [collected[0]];
        return collected.Distinct()
            .OrderBy(static rename => rename.OriginalKey, StringComparer.Ordinal)
            .ThenBy(static rename => rename.CanonicalKey, StringComparer.Ordinal).ToArray();
    }
}

internal sealed partial record NormalizedContractAttributes : IReadOnlyList<Attribute>
{
    public NormalizedContractAttributes(IReadOnlyList<AttributeRename>? renames = null, int capacity = 0)
    {
        Values = capacity > 0 ? new List<Attribute>(capacity) : [];
        Renames = renames is { Count: > 0 } ? [.. renames] : [];
    }

    public Attribute this[int index] => Values[index];
    public int Count => Values.Count;
    public IEnumerator<Attribute> GetEnumerator() => Values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Add(Attribute value) => Values.Add(value);
    public static implicit operator NormalizedContractAttributes(Attribute[] values) => new() { Values = [.. values] };
}

internal sealed partial record NormalizedMetricExemplars : IReadOnlyList<MetricExemplar>
{
    public NormalizedMetricExemplars()
    {
        Values = [];
        Renames = [];
    }

    public MetricExemplar this[int index] => Values[index];
    public int Count => Values.Count;
    public IEnumerator<MetricExemplar> GetEnumerator() => Values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Add(MetricExemplar value) => Values.Add(value);

    public static implicit operator NormalizedMetricExemplars(MetricExemplar[] values) =>
        new() { Values = [.. values] };
}
