using System.Collections;
using Nami.Collector.Ingestion.Models;
using Attribute = Nami.Collector.Ingestion.Models.Attribute;

namespace Nami.Collector.Ingestion;

internal sealed partial record NormalizedAttributes : IReadOnlyDictionary<string, OtlpAttributeValue>
{
    public NormalizedAttributes()
    {
        Values = new Dictionary<string, OtlpAttributeValue>(StringComparer.Ordinal);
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
}

internal sealed partial record NormalizedContractAttributes : IReadOnlyList<Attribute>
{
    public NormalizedContractAttributes(int capacity = 0)
    {
        Values = capacity > 0 ? new List<Attribute>(capacity) : [];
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
    }

    public MetricExemplar this[int index] => Values[index];
    public int Count => Values.Count;
    public IEnumerator<MetricExemplar> GetEnumerator() => Values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Add(MetricExemplar value) => Values.Add(value);

    public static implicit operator NormalizedMetricExemplars(MetricExemplar[] values) =>
        new() { Values = [.. values] };
}
