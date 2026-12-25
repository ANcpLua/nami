using System.Collections.Immutable;

namespace Nami.Collector.Storage;

/// <summary>One reading of the clock for a whole decision: the date, and how long this copy has been running.</summary>
/// <param name="Running">
///     All its runs together. It only grows, stands still while nami is off, and does not follow a date that jumps.
/// </param>
internal readonly record struct Moment(DateTimeOffset Utc, TimeSpan Running)
{
    internal ulong UnixNano => NamiTimeConversions.ToUnixNanoUnsigned(Utc);

    internal ulong RunningNano => (ulong)Running.Ticks * 100;

    /// <summary>The calendar month as one number; the next month is the next number.</summary>
    internal int Month => Utc.Year * 12 + Utc.Month;

    /// <summary>When the calendar month began.</summary>
    internal ulong MonthUnixNano => NamiTimeConversions.ToUnixNanoUnsigned(new DateTimeOffset(Utc.Year, Utc.Month, 1, 0, 0, 0, TimeSpan.Zero));

    /// <summary>The day of <see cref="Running" />, 24 hours each. The first is 1, because a row says 0 for never.</summary>
    internal int Day => Running.Days + 1;
}

/// <summary>A metric stream of a hosted project, as nami holds it or as an export brings it: its row and one value.</summary>
/// <param name="TimeUnixNano">The time of the value.</param>
internal readonly record struct StreamSize(ulong TimeUnixNano, long RowBytes, long ValueBytes);

/// <summary>What an export counts for one metric stream, and whether its value takes the place of the one nami holds.</summary>
internal readonly record struct StreamCharge(bool Stores, long Records, long Bytes);

/// <summary>What is counted for one project of a hosted copy: its stored row, and what memory alone knows.</summary>
/// <param name="Services">The services that sent telemetry.</param>
/// <param name="Gaps">The times in which nami refused its telemetry, the earliest first, each because of one limit.</param>
/// <param name="Calls">Its tool calls: a fifth of a unit each, one for a second of work, four for a megabyte answered. The sample has no limit of its own on them.</param>
/// <param name="Exports">Its exports, those without a record included: one unit each and one for each 64 KiB.</param>
internal sealed record ProjectCount(ProjectRow Row, ImmutableHashSet<string> Services, ImmutableArray<RefusedTimeRow> Gaps, Allowance Calls, Allowance Exports)
{
    /// <summary>What the id of the sample project begins with; every other project's begins with "p_".</summary>
    internal const string SampleIdPrefix = "sample_";

    /// <summary>Whether this is the sample project, which many people ask (docs/specs/hosted.md, "The sample project").</summary>
    internal bool IsSample => Row.ProjectId.StartsWith(SampleIdPrefix, StringComparison.Ordinal);

    /// <summary>Why its questions rest, and until when; the last time they did, or null.</summary>
    internal Rest? Rest { get; init; }

    internal static ProjectCount Of(ProjectRow row, IEnumerable<string> services, IEnumerable<RefusedTimeRow> gaps, Moment now) => new(row, [.. services], [.. gaps],
        Allowance.Full(HostedLimits.CallUnits, HostedLimits.CallUnitsAnHour, now),
        Allowance.Full(HostedLimits.ExportUnits, HostedLimits.ExportUnitsAnHour, now));

    public bool Equals(ProjectCount? other) => other is not null && (Row, Calls, Exports, Rest) == (other.Row, other.Calls, other.Exports, other.Rest) && Services.SetEquals(other.Services) && Gaps.AsSpan().SequenceEqual(other.Gaps.AsSpan());

    public override int GetHashCode() => HashCode.Combine(Row, Calls, Exports, Rest, Services.Count, Gaps.Length);
}

/// <summary>A time in which nami answers no question of a project.</summary>
/// <param name="Why">The allowance that was used up, as a sentence.</param>
/// <param name="Until">The end, a <see cref="Moment.Running" />.</param>
internal sealed record Rest(string Why, TimeSpan Until);

/// <summary>What is counted for a whole hosted copy, in memory alone.</summary>
/// <param name="ProcessorTime">The processor time the copy had used when it was last measured.</param>
/// <param name="Created">When the projects of the last day were created, deleted ones included.</param>
/// <param name="IsFull">Whether the store had reached its ceiling when the writer last looked.</param>
/// <param name="Creating">In-flight project creations reserved by <see cref="HostedProjects.BeginCreation" /> and not yet added.</param>
internal sealed record CopyCount(Allowance Answers, Allowance Processor, TimeSpan ProcessorTime, ImmutableArray<ulong> Created, bool IsFull, int Creating = 0)
{
    internal static CopyCount Of(HostedOptions options, IEnumerable<ulong> created, TimeSpan processorTime, Moment now)
    {
        var share = options.CpuPercent / 100.0 * 3600;
        return new CopyCount(Allowance.Full(options.AnswerMegabytesPerDay, options.AnswerMegabytesPerDay / 24.0, now),
            Allowance.Full(share, share, now), processorTime, [.. created], false);
    }

    public bool Equals(CopyCount? other) => other is not null &&
        (Answers, Processor, ProcessorTime, IsFull, Creating) == (other.Answers, other.Processor, other.ProcessorTime, other.IsFull, other.Creating) && Created.AsSpan().SequenceEqual(other.Created.AsSpan());

    public override int GetHashCode() => HashCode.Combine(Answers, Processor, ProcessorTime, IsFull, Creating, Created.Length);
}

/// <summary>A write that nami takes: the project's row after it, and the gaps that end with it.</summary>
internal sealed record Charged(ProjectRow Row, IReadOnlyList<RefusedTimeRow> Closed);

/// <summary>What a write comes to: what is counted for it, or the limit it would pass.</summary>
internal readonly union Charge(Charged, Refusal);
