namespace Nami.Collector.Storage;

/// <summary>
///     Why nami does not do what a hosted project asks. <paramref name="RetryAfterSeconds" /> is null when asking again
///     does not help before somebody or the calendar changes something. The message is written for the person who reads
///     it in their exporter's log or in Claude's answer; it names the limit, never anything of another project.
/// </summary>
internal readonly record struct Refusal(string Message, int? RetryAfterSeconds)
{
    /// <summary>Whether what was refused is lost: an exporter keeps an export for about a minute at most.</summary>
    internal bool Loses => RetryAfterSeconds is null or > 60;
}

/// <summary>A write of a hosted project that a limit refused; nothing of it was stored.</summary>
internal sealed class ProjectLimitException(Refusal refusal) : InvalidOperationException(refusal.Message)
{
    internal Refusal Refusal => refusal;
}
