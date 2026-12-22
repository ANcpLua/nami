namespace Nami.Collector.Storage;

/// <summary>
///     Every limit nami holds hosted projects to (docs/specs/hosted.md, "Limits"), decided from values alone: the settings,
///     the counts and one <see cref="Moment" />. Nothing here reads a clock, takes a lock or changes what it is given;
///     <see cref="HostedProjects" /> holds the counts and does the rest.
/// </summary>
internal static class HostedRules
{
    private const ulong Day = 24UL * 3600 * 1_000_000_000;

    private static readonly Refusal s_deleted = new("This project was deleted.", null);
    private static readonly Refusal s_full = new("This nami is full and takes no telemetry until older records expire.", null);

    /// <summary>What stands in the way of one more project. The copy counts the project when nothing does.</summary>
    internal static (CopyCount Copy, Refusal? Refusal) Create(HostedOptions options, CopyCount copy, int projects, Moment now)
    {
        if (copy.IsFull) return (copy, new Refusal("This nami is full and takes no new projects.", null));
        if (projects >= options.Projects) return (copy, new Refusal("This nami holds as many projects as it takes.", null));
        var today = copy.Created.RemoveAll(at => at + Day <= now.UnixNano);
        return today.Length >= options.ProjectsPerDay
            ? (copy with { Created = today }, After("This nami has made as many projects as it does in a day.",
                (int)((today.Min() + Day - now.UnixNano + 999_999_999) / 1_000_000_000)))
            : (copy with { Created = today.Add(now.UnixNano) }, null);
    }

    /// <summary>What stands in the way of an export of this project before anything of it is read.</summary>
    internal static Refusal? Export(HostedOptions options, CopyCount copy, ProjectCount project, Moment now)
    {
        var row = project.Row;
        if (row.Deleting is not 0) return s_deleted;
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
        if (row.Deleting is not 0) return s_deleted;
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
            MonthBytes = (sameMonth ? row.MonthBytes : 0) + bytes,
            RefusedUntilUnixNano = IsRefusing(row) ? now.UnixNano : row.RefusedUntilUnixNano
        };
        return charged.MonthRecords > options.ProjectRecords || charged.MonthBytes > MonthBytes(options) ? MonthIsSpent(options, now) : charged;
    }

    /// <summary>
    ///     The project once a write of it is stored. A refusal that arrived meanwhile stands: only the counts and the end of
    ///     the earlier gap are the write's.
    /// </summary>
    internal static ProjectCount Stored(ProjectCount project, ProjectRow charged, IEnumerable<string> services)
    {
        var row = project.Row;
        return project with
        {
            Services = project.Services.Union(services),
            Row = row with
            {
                LastSentDay = Math.Max(charged.LastSentDay, row.LastSentDay),
                UsageMonth = charged.UsageMonth,
                MonthRecords = charged.MonthRecords,
                MonthBytes = charged.MonthBytes,
                RefusedUntilUnixNano = row.RefusedFromUnixNano == charged.RefusedFromUnixNano ? charged.RefusedUntilUnixNano : row.RefusedUntilUnixNano
            }
        };
    }

    /// <summary>The project after a refusal, which begins a gap when what was refused is lost: an answer over that time says so.</summary>
    internal static ProjectCount Refused(ProjectCount project, Refusal refusal, Moment now)
    {
        var row = project.Row;
        if (!refusal.Loses || row.Deleting is not 0 || IsRefusing(row)) return project;
        // A sender that is taken and refused in turns has one gap, not many, while the turns come this close.
        var goesOn = row.RefusedFromUnixNano is not 0 && now.UnixNano - row.RefusedUntilUnixNano < Day;
        return project with
        {
            Row = row with
            {
                RefusedFromUnixNano = goesOn ? row.RefusedFromUnixNano : now.UnixNano,
                RefusedUntilUnixNano = 0,
                RefusedReason = refusal.Message
            }
        };
    }

    /// <summary>What stands in the way of a tool call of this project.</summary>
    internal static Refusal? Call(CopyCount copy, ProjectCount project, Moment now)
    {
        if (Busy(copy, now) is { } busy) return busy;
        if (copy.Answers.SecondsToWait(now) is var full and > 0)
            return After("This nami has answered as much as it does in a day.", full);
        return project.Calls.SecondsToWait(now) is var wait and > 0
            ? After("This project has asked as much as nami answers for one project in this time.", wait)
            : null;
    }

    /// <summary>The megabytes an answer sends: the host sends each twice, as text and as structured content.</summary>
    internal static double AnswerMegabytes(long bytes) => bytes * 2 / 1e6;

    /// <summary>The project after a tool call that took so long and sent so much.</summary>
    internal static ProjectCount Called(ProjectCount project, TimeSpan took, double megabytes, Moment now) => project with
    {
        Calls = project.Calls.Take(HostedLimits.CallUnit + took.TotalSeconds * HostedLimits.CallUnitsASecond +
                                   megabytes * HostedLimits.CallUnitsAMegabyte, now)
    };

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
    internal static bool IsExpired(HostedOptions options, ProjectRow row, Moment now) => row.Deleting is not 0 || KeptUntil(options, row) <= now.UnixNano;

    /// <summary>The days nami keeps a project that nobody ever used.</summary>
    internal static int UnusedDays(HostedOptions options) => Math.Min(HostedLimits.UnusedDays, options.IdleDays);

    /// <summary>The days that sending alone keeps a project after somebody last asked; never fewer than asking does.</summary>
    internal static int SendingDays(HostedOptions options) => Math.Max(HostedLimits.SendingDays, options.IdleDays);

    /// <summary>Whether a store of so many bytes takes nothing more, or its volume has too little left.</summary>
    internal static bool IsFull(HostedOptions options, long usedBytes, long freeBytes) =>
        usedBytes >= options.StoreMegabytes * 1_000_000 || freeBytes < HostedLimits.FreeBytes;

    /// <summary>
    ///     When a project goes if nobody comes any more. The days count from the end of the day of a use, so none is cut
    ///     short; without a question the days of sending count from the creation.
    /// </summary>
    private static ulong KeptUntil(HostedOptions options, ProjectRow row)
    {
        var idle = (ulong)options.IdleDays * Day;
        var asked = row.LastAskedDay is 0 ? row.CreatedUnixNano : EndOf(row.LastAskedDay);
        var bySending = Math.Min(EndOf(row.LastSentDay) + idle, asked + (ulong)SendingDays(options) * Day);
        return row switch
        {
            { LastAskedDay: 0, LastSentDay: 0 } => row.CreatedUnixNano + (ulong)UnusedDays(options) * Day,
            { LastAskedDay: 0 } => bySending,
            _ => Math.Max(asked + idle, bySending)
        };
    }

    private static ulong EndOf(int day) => (ulong)(day + 1) * Day;

    private static bool IsRefusing(ProjectRow row) => row is { RefusedFromUnixNano: not 0, RefusedUntilUnixNano: 0 };

    private static long MonthBytes(HostedOptions options) => options.ProjectMegabytes * 1_000_000;

    private static Refusal MonthIsSpent(HostedOptions options, Moment now)
    {
        var next = new DateTime(now.Utc.Year, now.Utc.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
        return new Refusal(
            Text($"This project reached its limit for the month, {options.ProjectRecords} records or {options.ProjectMegabytes} MB. nami takes its telemetry again on {next:yyyy-MM-dd} (UTC)."),
            null);
    }

    private static Refusal? Busy(CopyCount copy, Moment now) => copy.Processor.SecondsToWait(now) is var wait and > 0
        ? After("This nami has used the computing time it has for now.", wait)
        : null;

    private static Refusal After(string message, int seconds) => new(message + " Try again in " + seconds switch
    {
        < 120 => Text($"{seconds} seconds."),
        < 7200 => Text($"{(seconds + 59) / 60} minutes."),
        _ => Text($"{(seconds + 3599) / 3600} hours.")
    }, seconds);

    private static string Text(FormattableString text) => FormattableString.Invariant(text);
}
