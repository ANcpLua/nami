namespace Nami.Collector.Ingestion;

/// <summary>
///     The bytes the rows of one export hold, counted as each row is made. The mapper stops with the refusal of an export
///     that is too large as soon as they pass <see cref="IngestLimits.MaxRequestStoredBytes" />, so what it has built by
///     then is at most the bound and one row.
/// </summary>
internal sealed class StoredRowBudget(int most)
{
    private long _bytes;

    internal void Add(long rowBytes)
    {
        _bytes += rowBytes;
        if (_bytes > most) throw OtlpPayloadTooLargeException.TooMuchToStore(most);
    }
}
