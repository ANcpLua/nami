using System.Collections.Immutable;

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
    private ImmutableDictionary<Counted, long>? _counts;

    internal readonly ImmutableDictionary<Counted, long> All => _counts ?? ImmutableDictionary<Counted, long>.Empty;

    internal readonly long this[Counted counted] => All.GetValueOrDefault(counted);

    internal void Add(Counted counted, long count = 1) => _counts = All.SetItem(counted, this[counted] + count);
}

internal sealed partial record TraceIngestionBatch { public IngestCounts Counts { get; init; } }

internal sealed partial record LogIngestionBatch { public IngestCounts Counts { get; init; } }

internal sealed partial record MetricIngestionBatch { public IngestCounts Counts { get; init; } }
