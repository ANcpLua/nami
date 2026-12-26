namespace Nami.Collector.Ingestion;

internal closed record Counted;

internal sealed record DroppedAttribute : Counted;

internal sealed record CoalescedAttribute(string Namespace) : Counted;

internal sealed record FailedRedaction(string RegistryKey, string Category) : Counted;

internal sealed record ReplacedValue(string Reason) : Counted;

internal sealed record RejectedRecord(string Reason) : Counted;

internal sealed record MissingServiceName : Counted;

internal struct IngestCounts
{
    private Dictionary<Counted, long>? _counts;

    internal readonly IEnumerable<KeyValuePair<Counted, long>> All => _counts ?? Enumerable.Empty<KeyValuePair<Counted, long>>();

    internal readonly long this[Counted counted] => _counts?.GetValueOrDefault(counted) ?? 0;

    internal void Add(Counted counted, long count = 1)
    {
        _counts ??= new Dictionary<Counted, long>();
        _counts[counted] = _counts.GetValueOrDefault(counted) + count;
    }
}

internal sealed partial record TraceIngestionBatch { public IngestCounts Counts { get; init; } }

internal sealed partial record LogIngestionBatch { public IngestCounts Counts { get; init; } }

internal sealed partial record MetricIngestionBatch { public IngestCounts Counts { get; init; } }
