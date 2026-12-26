namespace Nami.Collector.Ingestion;

/// <summary>
///     Tracks one OTLP record's stored-JSON byte budget, current attribute value's decoded byte cap, and deferred
///     telemetry counts so a rolled-back pass never double-counts dropped or replaced values.
/// </summary>
internal sealed class OtlpRecordBudget
{
    private readonly IngestLimits _limits;
    private int _remaining;
    private int _valueRemaining;
    private int _surrogates;
    private int _tooDeep;
    private int _dropped;

    internal OtlpRecordBudget(IngestLimits limits)
    {
        _limits = limits;
        _remaining = limits.MaxRecordAttributeBytes;
        _valueRemaining = limits.MaxValueUtf8Bytes;
    }

    private OtlpRecordBudget(IngestLimits limits, int remaining, int valueRemaining)
    {
        _limits = limits;
        _remaining = remaining;
        _valueRemaining = valueRemaining;
    }

    internal static OtlpRecordBudget Unbounded(IngestLimits limits) => new(limits, int.MaxValue, int.MaxValue);

    internal int RemainingBytes => _remaining;
    internal bool IsExhausted => _remaining < 0 || _valueRemaining < 0;

    /// <summary>Why the record is not kept. A key deep inside a value ends the reading with it, as a bound does.</summary>
    internal Rejection? Rejection { get; private set; }

    internal bool FitsAttribute(bool counted, int kept) =>
        !(counted && kept >= _limits.MaxAttributesPerRecord) && _remaining > 0;

    internal void BeginValue() => _valueRemaining = _limits.MaxValueUtf8Bytes;

    internal void ChargeStored(long bytes) =>
        _remaining = _remaining < 0 || bytes > _remaining ? -1 : _remaining - (int)bytes;

    internal void ChargeDecoded(long bytes) =>
        _valueRemaining = _valueRemaining < 0 || bytes > _valueRemaining ? -1 : _valueRemaining - (int)bytes;

    internal void DropValue() => _valueRemaining = -1;

    internal void Reject(Rejection rejection)
    {
        Rejection = rejection;
        DropValue();
    }

    internal void RecordDropped() => _dropped++;

    internal void RecordSurrogates(int count) => _surrogates += count;

    internal void RecordTooDeep() => _tooDeep++;

    internal Checkpoint Save() => new(_remaining, _surrogates, _tooDeep, _dropped);

    internal void Restore(Checkpoint checkpoint)
    {
        _remaining = checkpoint.Remaining;
        _surrogates = checkpoint.Surrogates;
        _tooDeep = checkpoint.TooDeep;
        _dropped = checkpoint.Dropped;
        _valueRemaining = _limits.MaxValueUtf8Bytes;
    }

    internal void CommitTo(ref IngestCounts counts)
    {
        if (_surrogates > 0) counts.Add(new ReplacedValue("invalid_utf16"), _surrogates);
        if (_tooDeep > 0) counts.Add(new ReplacedValue("depth"), _tooDeep);
        if (_dropped > 0) counts.Add(new DroppedAttribute(), _dropped);
        _surrogates = 0;
        _tooDeep = 0;
        _dropped = 0;
    }

    internal readonly record struct Checkpoint(int Remaining, int Surrogates, int TooDeep, int Dropped);
}
