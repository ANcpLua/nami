namespace Nami.Collector.Storage;

/// <summary>
///     So much of something at once and so much an hour after that. What is used is taken afterwards, once it is known,
///     so the balance may fall below zero and has to grow back above it.
/// </summary>
internal sealed class Allowance
{
    private readonly double _anHour;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly double _most;
    private long _at;
    private double _left;

    internal Allowance(double most, double anHour, TimeProvider clock)
    {
        (_most, _anHour, _clock, _left, _at) = (most, anHour, clock, most, clock.GetTimestamp());
    }

    /// <summary>The whole seconds until something is left again; 0 when something is.</summary>
    internal int SecondsToWait()
    {
        lock (_gate)
        {
            Grow();
            return _left > 0 ? 0 : (int)Math.Ceiling(-_left / _anHour * 3600) + 1;
        }
    }

    internal void Take(double used)
    {
        lock (_gate)
        {
            Grow();
            _left -= used;
        }
    }

    private void Grow()
    {
        var now = _clock.GetTimestamp();
        _left = Math.Min(_most, _left + _clock.GetElapsedTime(_at, now).TotalHours * _anHour);
        _at = now;
    }
}
