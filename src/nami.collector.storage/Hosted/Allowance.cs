namespace Nami.Collector.Storage;

/// <summary>
///     So much of something at once and so much an hour after that. What is used is taken afterwards, once it is known,
///     so the balance may fall below zero and has to grow back above it.
/// </summary>
/// <param name="Left">What was left at <paramref name="At" />, a <see cref="Moment.Running" />.</param>
internal readonly record struct Allowance(double Most, double AnHour, double Left, TimeSpan At)
{
    internal static Allowance Full(double most, double anHour, Moment now) => new(most, anHour, most, now.Running);

    internal Allowance Take(double used, Moment now) => this with { Left = LeftAt(now) - used, At = now.Running };

    /// <summary>The whole seconds until more than this share of the most is left again; 0 when it is.</summary>
    internal int SecondsToWait(Moment now, double kept = 0) =>
        LeftAt(now) - Most * kept is var left and <= 0 ? (int)Math.Ceiling(-left / AnHour * 3600) + 1 : 0;

    private double LeftAt(Moment now) => Math.Min(Most, Left + (now.Running - At).TotalHours * AnHour);
}
