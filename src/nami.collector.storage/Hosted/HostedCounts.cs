using System.Collections.Immutable;

namespace Nami.Collector.Storage;

/// <summary>One reading of the clock for a whole decision: the date, and a time that only ever grows.</summary>
internal readonly record struct Moment(DateTimeOffset Utc, TimeSpan Steady)
{
    internal ulong UnixNano => NamiTimeConversions.ToUnixNanoUnsigned(Utc);

    /// <summary>The calendar month as one number; the next month is the next number.</summary>
    internal int Month => Utc.Year * 12 + Utc.Month;

    /// <summary>The day (UTC), counted from 1970-01-01.</summary>
    internal int Day => (Utc - DateTimeOffset.UnixEpoch).Days;

    internal static Moment Of(TimeProvider clock) => new(clock.GetUtcNow(), clock.GetElapsedTime(0));
}

/// <summary>What is counted for one project of a hosted copy: its stored row, and what memory alone knows.</summary>
/// <param name="Services">The services that sent telemetry.</param>
/// <param name="Calls">Its tool calls: a fifth of a unit each, one for a second of work, four for a megabyte answered.</param>
/// <param name="Exports">Its exports, those without a record included: one unit each and one for each 64 KiB.</param>
internal sealed record ProjectCount(ProjectRow Row, ImmutableHashSet<string> Services, Allowance Calls, Allowance Exports)
{
    internal static ProjectCount Of(ProjectRow row, IEnumerable<string> services, Moment now) => new(row, [.. services],
        Allowance.Full(HostedLimits.CallUnits, HostedLimits.CallUnitsAnHour, now),
        Allowance.Full(HostedLimits.ExportUnits, HostedLimits.ExportUnitsAnHour, now));

    public bool Equals(ProjectCount? other) => other is not null && (Row, Calls, Exports) == (other.Row, other.Calls, other.Exports) && Services.SetEquals(other.Services);

    public override int GetHashCode() => HashCode.Combine(Row, Calls, Exports, Services.Count);
}

/// <summary>What is counted for a whole hosted copy, in memory alone.</summary>
/// <param name="ProcessorTime">The processor time the copy had used when it was last measured.</param>
/// <param name="Created">When the projects of the last day were created, deleted ones included.</param>
/// <param name="IsFull">Whether the store had reached its ceiling when the writer last looked.</param>
internal sealed record CopyCount(Allowance Answers, Allowance Processor, TimeSpan ProcessorTime, ImmutableArray<ulong> Created, bool IsFull)
{
    internal static CopyCount Of(HostedOptions options, IEnumerable<ulong> created, TimeSpan processorTime, Moment now)
    {
        var share = options.CpuPercent / 100.0 * 3600;
        return new CopyCount(Allowance.Full(options.AnswerMegabytesPerDay, options.AnswerMegabytesPerDay / 24.0, now),
            Allowance.Full(share, share, now), processorTime, [.. created], false);
    }

    public bool Equals(CopyCount? other) => other is not null &&
        (Answers, Processor, ProcessorTime, IsFull) == (other.Answers, other.Processor, other.ProcessorTime, other.IsFull) && Created.AsSpan().SequenceEqual(other.Created.AsSpan());

    public override int GetHashCode() => HashCode.Combine(Answers, Processor, ProcessorTime, IsFull, Created.Length);
}

/// <summary>What a write comes to: the project's row after it, or the limit it would pass.</summary>
internal readonly union Charge(ProjectRow, Refusal);
