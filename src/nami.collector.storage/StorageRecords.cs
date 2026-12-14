namespace Nami.Collector.Storage;

internal sealed partial record LogStorageRow
{
    internal ulong? EffectiveTimeUnixNano() => TimeUnixNano is > 0 ? TimeUnixNano :
        ObservedTimeUnixNano is > 0 ? ObservedTimeUnixNano : null;

    /// <summary>The number of the write that stores the row. Only the writer knows it, inside its transaction.</summary>
    internal void StampIngest(ulong sequence) => IngestSeq = sequence;
}

internal sealed partial record SpanStorageRow
{
    /// <inheritdoc cref="LogStorageRow.StampIngest" />
    internal void StampIngest(ulong sequence) => IngestSeq = sequence;
}

internal sealed partial record MetricSeriesRow
{
    /// <inheritdoc cref="LogStorageRow.StampIngest" />
    internal void StampIngest(ulong sequence) => IngestSeq = sequence;
}

internal sealed class SnapshotUnavailableException(string? message, Exception? innerException)
    : InvalidOperationException(message, innerException)
{
    public SnapshotUnavailableException()
        : this("Snapshot is unknown, expired, or belongs to another project.", null) { }
}
