namespace Nami.Collector.Storage;

/// <summary>
///     Why nami does not do what a hosted project asks. <paramref name="RetryAfterSeconds" /> is null when asking again
///     does not help before somebody or the calendar changes something, or not for so long that the caller is not to wait for it. The
///     message is written for the person who reads it in their exporter's log or in Claude's answer; it names the limit, never
///     anything of another project.
/// </summary>
internal readonly record struct Refusal(string Message, int? RetryAfterSeconds)
{
    /// <summary>The message without the wait it names, which is over by the time somebody reads of the refusal.</summary>
    internal string Limit { get => field ?? Message; init; }

    /// <summary>Whether what was refused is lost: an exporter keeps an export for about a minute at most.</summary>
    internal bool Loses => RetryAfterSeconds is null or > 60;
}

/// <summary>A write of a hosted project that a limit refused; nothing of it was stored.</summary>
/// <param name="refusal">Why nami refused it.</param>
/// <param name="gapOf">The project when a gap in its telemetry begins with this refusal, which is stored before anybody hears of it.</param>
internal sealed class ProjectLimitException(Refusal refusal, HostedProject? gapOf = null) : InvalidOperationException(refusal.Message)
{
    internal Refusal Refusal => refusal;

    internal HostedProject? GapOf => gapOf;
}
