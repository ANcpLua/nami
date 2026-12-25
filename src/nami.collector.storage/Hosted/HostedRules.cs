namespace Nami.Collector.Storage;

/// <summary>
///     Every limit nami holds hosted projects to (docs/specs/hosted.md, "Limits"), decided from values alone: the settings,
///     the counts and one <see cref="Moment" />. Nothing here reads a clock, takes a lock or changes what it is given;
///     <see cref="HostedProjects" /> holds the counts and does the rest.
/// </summary>
internal static class HostedRules
{
    private const ulong Day = 24UL * 3600 * 1_000_000_000;

    private const string Computed = "This nami has used the computing time it has for now.";

    internal static readonly Refusal Deleted = new("This project was deleted.", null);
    private static readonly Refusal s_full = new("This nami is full and takes no telemetry until older records expire.", null);

    /// <summary>What stands in the way of one more project. The copy counts the project when nothing does.</summary>
    internal static (CopyCount Copy, Refusal? Refusal) Create(HostedOptions options, CopyCount copy, int projects, Moment now)
    {
        if (copy.IsFull) return (copy, new Refusal("This nami is full and takes no new projects.", null));
        if (projects + copy.Creating >= options.Projects) return (copy, new Refusal("This nami holds as many projects as it takes.", null));
        var today = copy.Created.RemoveAll(at => at + Day <= now.UnixNano);
        return today.Length >= options.ProjectsPerDay
            ? (copy with { Created = today }, After("This nami has made as many projects as it does in a day.",
                (int)((today.Min() + Day - now.UnixNano + 999_999_999) / 1_000_000_000)))
            : (copy with { Created = today.Add(now.UnixNano), Creating = copy.Creating + 1 }, null);
    }

    /// <summary>What stands in the way of an export of this project before anything of it is read.</summary>
    internal static Refusal? Export(HostedOptions options, CopyCount copy, ProjectCount project, Moment now)
    {
        var row = project.Row;
        if (row.Deleting is not 0) return Deleted;
        if (copy.IsFull) return s_full;
        if (row.UsageMonth == now.Month && (row.MonthRecords >= options.ProjectRecords || row.MonthBytes >= MonthBytes(options)))
            return MonthIsSpent(options, now);
        return Busy(copy, now) ?? (project.Exports.SecondsToWait(now) is var wait and > 0
            ? After("This project sends more exports than nami takes from one project.", wait)
            : null);
    }

    /// <summary>What a write of so many records comes to; null for a project of the operator, which has no limit but the store's.</summary>
    internal static Charge? Write(HostedOptions options, CopyCount copy, ProjectCount? project, long records, long bytes,
        IEnumerable<string> services, Moment now)
    {
        if (copy.IsFull) return s_full;
        if (project is null) return null;
        var row = project.Row;
        if (row.Deleting is not 0) return Deleted;
        var known = project.Services.Count;
        foreach (var service in services)
        {
            if (service.Length > HostedLimits.ServiceNameLength)
                return new Refusal(Text($"A service.name has at most {HostedLimits.ServiceNameLength} characters here."), null);
            if (!project.Services.Contains(service) && ++known > HostedLimits.Services)
                return new Refusal(Text($"A project has at most {HostedLimits.Services} services here, and this export would add one more."), null);
        }

        var sameMonth = row.UsageMonth == now.Month;
        var charged = row with
        {
            LastSentDay = Math.Max(now.Day, row.LastSentDay),
            UsageMonth = now.Month,
            MonthRecords = (sameMonth ? row.MonthRecords : 0) + records,
            MonthBytes = (sameMonth ? row.MonthBytes : 0) + bytes
        };
        if (charged.MonthRecords > options.ProjectRecords || charged.MonthBytes > MonthBytes(options)) return MonthIsSpent(options, now);
        return new Charged(charged,
            [.. project.Gaps.Where(static gap => gap.UntilUnixNano is 0).Select(gap => gap with { UntilUnixNano = Math.Max(now.UnixNano, gap.FromUnixNano) })]);
    }

    /// <summary>
    ///     What an export counts for one metric stream of a project. Of each stream nami keeps the newest value alone, because no
    ///     tool returns one, so a stream is one record a month, however many values it sends: when it is new, or when what
    ///     nami holds of it is from an earlier month. Within the month it counts by what it grows, because otherwise
    ///     streams could begin small and fill the store later. A value that comes late, or a second time, changes nothing.
    /// </summary>
    internal static StreamCharge Stream(StreamSize? held, StreamSize arriving, Moment now)
    {
        var whole = arriving.RowBytes + arriving.ValueBytes;
        if (held is not { } before) return new StreamCharge(true, 1, whole);
        var row = Math.Max(0, arriving.RowBytes - before.RowBytes);
        if (arriving.TimeUnixNano <= before.TimeUnixNano) return new StreamCharge(false, 0, row);
        return before.TimeUnixNano < now.MonthUnixNano
            ? new StreamCharge(true, 1, whole)
            : new StreamCharge(true, 0, row + Math.Max(0, arriving.ValueBytes - before.ValueBytes));
    }

    /// <summary>
    ///     The project once a write of it is stored. A gap that began meanwhile stands: only the counts and the ends of
    ///     the gaps that were open before are the write's.
    /// </summary>
    internal static ProjectCount Stored(ProjectCount project, Charged charged, IEnumerable<string> services)
    {
        var row = project.Row;
        return project with
        {
            Services = project.Services.Union(services),
            Gaps = [.. project.Gaps.Select(gap => charged.Closed.FirstOrDefault(closed => gap == closed with { UntilUnixNano = 0 }) ?? gap)],
            Row = row with
            {
                LastSentDay = Math.Max(charged.Row.LastSentDay, row.LastSentDay),
                UsageMonth = charged.Row.UsageMonth,
                MonthRecords = charged.Row.MonthRecords,
                MonthBytes = charged.Row.MonthBytes
            }
        };
    }

    /// <summary>
    ///     The project after a refusal. When what was refused is lost, a gap begins, one for each limit, and an answer over
    ///     that time says so.
    /// </summary>
    internal static ProjectCount Refused(ProjectCount project, Refusal refusal, Moment now)
    {
        if (!refusal.Loses || project.Row.Deleting is not 0) return project;
        foreach (var gap in project.Gaps)
        {
            // One that begins later than now is from before the clock was set back, and no answer of today would show it.
            if (gap.Reason != refusal.Limit || gap.FromUnixNano > now.UnixNano) continue;
            if (gap.UntilUnixNano is 0) return project;
            // A sender that is taken and refused in turns has one gap, not many, while the turns come this close.
            if (now.UnixNano < gap.UntilUnixNano + Day) return project with { Gaps = project.Gaps.Replace(gap, gap with { UntilUnixNano = 0 }) };
        }

        return project with
        {
            Gaps = project.Gaps.Add(new RefusedTimeRow
            {
                ProjectId = project.Row.ProjectId, FromUnixNano = now.UnixNano, Reason = refusal.Limit, UntilUnixNano = 0
            }).Sort(static (one, other) => one.FromUnixNano.CompareTo(other.FromUnixNano))
        };
    }

    /// <summary>The project without the gaps that ended before this time, once no telemetry from before it is kept.</summary>
    internal static ProjectCount Forgotten(ProjectCount project, ulong beforeUnixNano) =>
        project with { Gaps = project.Gaps.RemoveAll(gap => gap.UntilUnixNano is not 0 && gap.UntilUnixNano < beforeUnixNano) };

    /// <summary>
    ///     What stands in the way of a tool call of this project, and the project after it. Once an allowance is used up the project's
    ///     questions rest for a while (<see cref="HostedLimits.Rest" />), and each call until then is refused with the same end. Only calls that
    ///     were let in before move it: they take what they cost when they are over.
    /// </summary>
    internal static (ProjectCount Project, Refusal? Refusal) Call(CopyCount copy, ProjectCount project, Moment now)
    {
        // Once resting, keep the existing end instead of sliding Rest.Until forward on each rejected call.
        var rest = project.Rest is { } last && last.Until > now.Running ? last : UsedUp(copy, project, now);
        if (rest is null) return (project, null);
        // Never in seconds: a model takes those for no wait and calls again at once. Without a wait to retry after, for the same reason.
        var wait = Math.Max(120, (int)Math.Ceiling((rest.Until - now.Running).TotalSeconds));
        return (ReferenceEquals(rest, project.Rest) ? project : project with { Rest = rest },
            new Refusal(rest.Why + " nami answers this project again in " + Time(wait) + " and refuses every call until then.", null));
    }

    /// <summary>
    ///     The rest that begins when what a call needs is used up: of several, what takes longest to come back. For the sample it is used
    ///     up sooner, because a share is kept for the projects.
    /// </summary>
    private static Rest? UsedUp(CopyCount copy, ProjectCount project, Moment now)
    {
        var kept = project.IsSample ? HostedLimits.KeptFromTheSample : 0;
        (string Why, int Wait)[] needed =
        [
            (Computed, copy.Processor.SecondsToWait(now, kept)),
            ("This nami has answered as much as it does in a day.", copy.Answers.SecondsToWait(now, kept)),
            ("This project has asked as much as nami answers for one project in this time.", project.IsSample ? 0 : project.Calls.SecondsToWait(now))
        ];
        var (why, wait) = needed.MaxBy(static need => need.Wait);
        if (wait is 0) return null;
        return new Rest(project.IsSample ? "Everybody who tries nami shares the sample project, and nami has answered as much for it as it can for now." : why,
            now.Running + TimeSpan.FromSeconds(wait) + HostedLimits.Rest);
    }

    /// <summary>The megabytes an answer sends: the host sends each twice, as text and as structured content.</summary>
    internal static double AnswerMegabytes(long bytes) => bytes * 2 / 1e6;

    /// <summary>The project after a tool call that took so long and sent so much.</summary>
    internal static ProjectCount Called(ProjectCount project, TimeSpan took, double megabytes, Moment now)
    {
        var calls = project.Calls.Take(HostedLimits.CallUnit + took.TotalSeconds * HostedLimits.CallUnitsASecond +
                                       megabytes * HostedLimits.CallUnitsAMegabyte, now);
        var rest = project.Rest;
        if (rest is not null && !project.IsSample && calls.SecondsToWait(now) is var wait and > 0)
        {
            var until = now.Running + TimeSpan.FromSeconds(wait) + HostedLimits.Rest;
            if (until > rest.Until)
                rest = new Rest("This project has asked as much as nami answers for one project in this time.", until);
        }

        return project with { Calls = calls, Rest = rest };
    }

    /// <summary>The project after an export that came to so many bytes, whether it was stored or not.</summary>
    internal static ProjectCount Exported(ProjectCount project, long bytes, Moment now) =>
        project with { Exports = project.Exports.Take(1 + bytes / HostedLimits.ExportUnitBytes, now) };

    /// <summary>
    ///     The project once somebody came with one of its keys, whatever nami then answers; null when it is being deleted.
    ///     Only the day counts, so whoever comes again on the same day changes nothing.
    /// </summary>
    internal static ProjectCount? Used(ProjectCount project, bool asks, Moment now)
    {
        var row = project.Row;
        if (row.Deleting is not 0) return null;
        if ((asks ? row.LastAskedDay : row.LastSentDay) >= now.Day) return project;
        return project with { Row = asks ? row with { LastAskedDay = now.Day } : row with { LastSentDay = now.Day } };
    }

    /// <summary>The project with its deletion begun, or null while it stays.</summary>
    internal static ProjectCount? Ended(HostedOptions options, ProjectCount project, Moment now) =>
        IsExpired(options, project.Row, now) ? project with { Row = project.Row with { Deleting = 1 } } : null;

    /// <summary>The copy once its processor time is known. Of two measures that cross, the later one counts.</summary>
    internal static CopyCount Worked(CopyCount copy, TimeSpan processorTime, Moment now) => processorTime <= copy.ProcessorTime
        ? copy
        : copy with { Processor = copy.Processor.Take((processorTime - copy.ProcessorTime).TotalSeconds, now), ProcessorTime = processorTime };

    /// <summary>Whether nobody used a project for as long as nami keeps one, or a stop interrupted its deletion.</summary>
    internal static bool IsExpired(HostedOptions options, ProjectRow row, Moment now) => row.Deleting is not 0 || KeptUntil(options, row) <= now.RunningNano;

    /// <summary>The days nami keeps a project that nobody ever used.</summary>
    internal static int UnusedDays(HostedOptions options) => Math.Min(HostedLimits.UnusedDays, options.IdleDays);

    /// <summary>The days that sending alone keeps a project after somebody last asked; never fewer than asking does.</summary>
    internal static int SendingDays(HostedOptions options) => Math.Max(HostedLimits.SendingDays, options.IdleDays);

    /// <summary>Whether a store of so many bytes takes nothing more, or its volume has too little left.</summary>
    internal static bool IsFull(HostedOptions options, long usedBytes, long freeBytes) =>
        usedBytes >= options.StoreMegabytes * 1_000_000 || freeBytes < HostedLimits.FreeBytes;

    /// <summary>
    ///     When a project goes if nobody comes any more, in the time the copy has been running: what nami could not see is not
    ///     held against the project. The days count from the end of the day of a use, so none is cut short; without a
    ///     question the days of sending count from the creation.
    /// </summary>
    private static ulong KeptUntil(HostedOptions options, ProjectRow row)
    {
        var idle = (ulong)options.IdleDays * Day;
        var asked = row.LastAskedDay is 0 ? row.CreatedRunningNano : EndOf(row.LastAskedDay);
        var bySending = Math.Min(EndOf(row.LastSentDay) + idle, asked + (ulong)SendingDays(options) * Day);
        return row switch
        {
            { LastAskedDay: 0, LastSentDay: 0 } => row.CreatedRunningNano + (ulong)UnusedDays(options) * Day,
            { LastAskedDay: 0 } => bySending,
            _ => Math.Max(asked + idle, bySending)
        };
    }

    private static ulong EndOf(int day) => (ulong)day * Day;

    private static long MonthBytes(HostedOptions options) => options.ProjectMegabytes * 1_000_000;

    private static Refusal MonthIsSpent(HostedOptions options, Moment now)
    {
        var next = new DateTime(now.Utc.Year, now.Utc.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
        return new Refusal(
            Text($"This project reached its limit for the month, {options.ProjectRecords} records or {options.ProjectMegabytes} MB. nami takes its telemetry again on {next:yyyy-MM-dd} (UTC)."),
            null);
    }

    private static Refusal? Busy(CopyCount copy, Moment now) => copy.Processor.SecondsToWait(now) is var wait and > 0 ? After(Computed, wait) : null;

    private static Refusal After(string message, int seconds) => new(message + " Try again in " + Time(seconds) + ".", seconds) { Limit = message };

    /// <summary>So many seconds in words, rounded up: whoever waits as long as it says has waited long enough.</summary>
    private static string Time(int seconds) => seconds switch
    {
        < 120 => Text($"{seconds} seconds"),
        < 7200 => Text($"{(seconds + 59) / 60} minutes"),
        _ => Text($"{(seconds + 3599) / 3600} hours")
    };

    private static string Text(FormattableString text) => FormattableString.Invariant(text);
}
