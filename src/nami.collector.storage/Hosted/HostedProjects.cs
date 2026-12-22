using System.Collections.Concurrent;

namespace Nami.Collector.Storage;

/// <summary>What a key opens: a hosted project, for reading or for sending.</summary>
internal readonly record struct ProjectKey(HostedProject Project, bool Reads);

/// <summary>
///     The projects of a hosted copy and every limit nami holds them to (docs/specs/hosted.md). Null on every other copy.
///     Above a limit nami refuses and says which one; nothing is stored beyond it and nothing is billed to anybody.
/// </summary>
internal sealed class HostedProjects
{
    private readonly Allowance _answers;
    private readonly TimeProvider _clock;
    private readonly Allowance _processor;
    private readonly Lock _processorGate = new();
    private readonly Lock _createdGate = new();
    private readonly List<ulong> _created;
    private readonly ConcurrentDictionary<string, ProjectKey> _keys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HostedProject> _projects = new(StringComparer.Ordinal);
    private readonly Func<TimeSpan> _processorTime;
    private TimeSpan _processorUsed;
    private volatile bool _full;

    internal HostedProjects(HostedOptions options, IEnumerable<HostedProject> stored, TimeProvider clock,
        Func<TimeSpan>? processorTime = null)
    {
        Options = options;
        _processorTime = processorTime ?? ProcessorTime.Now;
        _processorUsed = _processorTime();
        _clock = clock;
        var share = options.CpuPercent / 100.0 * 3600;
        _processor = new Allowance(share, share, clock);
        _answers = new Allowance(options.AnswerMegabytesPerDay, options.AnswerMegabytesPerDay / 24.0, clock);
        // One that is being deleted goes first, so that a project made anew with the same keys has them.
        foreach (var project in stored.OrderBy(static project => !project.IsDeleting)) Add(project);
        _created = [.. _projects.Values.Select(static project => project.Row.CreatedUnixNano)];
    }

    internal HostedOptions Options { get; }

    internal IReadOnlyCollection<HostedProject> All => [.. _projects.Values];

    /// <summary>
    ///     One question of all hosted projects is answered at a time, in turn from project to project: the largest take
    ///     hundreds of megabytes while they run, and the machine has to be paid for the most that run together.
    /// </summary>
    internal Turns Answering { get; } = new(int.MaxValue);

    /// <summary>Whether the store reached its ceiling when the writer last looked.</summary>
    internal bool IsFull
    {
        get => _full;
        set => _full = value;
    }

    internal ulong Now => NamiTimeConversions.ToUnixNanoUnsigned(_clock.GetUtcNow());

    /// <summary>The SHA-256 of a key in hex: what the store keeps of it.</summary>
    internal static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    internal HostedProject? Find(string projectId) => _projects.GetValueOrDefault(projectId);

    /// <summary>The project a key opens, by the key's hash; null for an unknown key and for a project that is being deleted.</summary>
    internal ProjectKey? Open(string keyHash) =>
        _keys.TryGetValue(keyHash, out var key) && !key.Project.IsDeleting ? key : null;

    internal void Add(HostedProject project)
    {
        var row = project.Row;
        _projects[row.ProjectId] = project;
        _keys[row.ReadKeyHash] = new ProjectKey(project, true);
        _keys[row.IngestKeyHash] = new ProjectKey(project, false);
    }

    internal void Remove(HostedProject project)
    {
        var row = project.Row;
        // The sample is made anew with the same keys while its deletion still runs; they are the new project's then.
        _keys.TryRemove(KeyValuePair.Create(row.ReadKeyHash, new ProjectKey(project, true)));
        _keys.TryRemove(KeyValuePair.Create(row.IngestKeyHash, new ProjectKey(project, false)));
        _projects.TryRemove(row.ProjectId, out _);
    }

    /// <summary>What stands in the way of one more project; counts it when nothing does.</summary>
    internal Refusal? RefusesCreation()
    {
        if (_full) return new Refusal("This nami is full and takes no new projects.", null);
        if (_projects.Count >= Options.Projects) return new Refusal("This nami holds as many projects as it takes.", null);
        var now = Now;
        lock (_createdGate)
        {
            const ulong Day = 24UL * 3600 * 1_000_000_000;
            _created.RemoveAll(at => at + Day <= now);
            if (_created.Count >= Options.ProjectsPerDay)
                return After("This nami has made as many projects as it does in a day.", (int)((_created.Min() + Day - now + 999_999_999) / 1_000_000_000));
            _created.Add(now);
            return null;
        }
    }

    /// <summary>What stands in the way of an export of this project before anything of it is read.</summary>
    internal Refusal? RefusesExport(HostedProject project)
    {
        if (project.IsDeleting) return new Refusal("This project was deleted.", null);
        if (_full) return Noted(project, Full());
        var row = project.Row;
        if (row.UsageMonth == Month() && Spent(row) is { } spent) return Noted(project, spent);
        if (Processor() is { } busy) return Noted(project, busy);
        return project.Exports.SecondsToWait() is var wait and > 0
            ? Noted(project, After("This project sends more exports than nami takes from one project.", wait))
            : null;
    }

    /// <summary>
    ///     On the writer, inside the write's transaction: the project's row after a write of so many records, or the
    ///     refusal that ends the write. Null for a project of the operator, which has no monthly limit.
    /// </summary>
    internal ProjectRow? Charge(string projectId, long records, long bytes, IEnumerable<string> services)
    {
        var project = Find(projectId);
        if (_full) throw Refused(project, Full());
        if (project is null) return null;
        if (project.IsDeleting) throw new ProjectLimitException(new Refusal("This project was deleted.", null));
        var known = project.Services.Count;
        foreach (var service in services)
        {
            if (service.Length > HostedLimits.ServiceNameLength)
                throw Refused(project, new Refusal(Text($"A service.name has at most {HostedLimits.ServiceNameLength} characters here."), null));
            if (!project.Services.Contains(service) && ++known > HostedLimits.Services)
                throw Refused(project, new Refusal(Text($"A project has at most {HostedLimits.Services} services here, and this export would add one more."), null));
        }

        var charged = project.Charged(Now, Month(), records, bytes);
        return Over(charged) is { } over ? throw Refused(project, over) : charged;
    }

    /// <summary>What stands in the way of a tool call of this project.</summary>
    internal Refusal? RefusesCall(HostedProject project)
    {
        if (Processor() is { } busy) return busy;
        if (_answers.SecondsToWait() is var full and > 0)
            return After("This nami has answered as much as it does in a day.", full);
        return project.Calls.SecondsToWait() is var wait and > 0
            ? After("This project has asked as much as nami answers for one project in this time.", wait)
            : null;
    }

    /// <summary>Counts a tool call. The host sends each answer twice, as text and as structured content.</summary>
    internal void CountCall(HostedProject project, TimeSpan took, long answerBytes)
    {
        var megabytes = answerBytes * 2 / 1e6;
        _answers.Take(megabytes);
        project.Calls.Take(HostedLimits.CallUnit + took.TotalSeconds * HostedLimits.CallUnitsASecond +
                           megabytes * HostedLimits.CallUnitsAMegabyte);
        project.Used(Now);
    }

    /// <summary>The projects nobody used for as long as nami keeps one, and those whose deletion a stop interrupted.</summary>
    internal List<HostedProject> Expired()
    {
        const ulong Day = 24UL * 3600 * 1_000_000_000;
        var now = Now;
        return
        [
            .. _projects.Values.Where(project =>
            {
                var row = project.Row;
                var days = row.LastUsedUnixNano == row.CreatedUnixNano
                    ? Math.Min(HostedLimits.UnusedDays, Options.IdleDays)
                    : Options.IdleDays;
                return row.Deleting is not 0 || row.LastUsedUnixNano + (ulong)days * Day <= now;
            })
        ];
    }

    private Refusal? Processor()
    {
        lock (_processorGate)
        {
            var used = _processorTime();
            _processor.Take((used - _processorUsed).TotalSeconds);
            _processorUsed = used;
        }

        return _processor.SecondsToWait() is var wait and > 0
            ? After("This nami has used the computing time it has for now.", wait)
            : null;
    }

    private static Refusal Full() => new("This nami is full and takes no telemetry until older records expire.", null);

    private Refusal? Spent(ProjectRow row) =>
        row.MonthRecords >= Options.ProjectRecords || row.MonthBytes >= Options.ProjectMegabytes * 1_000_000 ? Monthly() : null;

    private Refusal? Over(ProjectRow row) =>
        row.MonthRecords > Options.ProjectRecords || row.MonthBytes > Options.ProjectMegabytes * 1_000_000 ? Monthly() : null;

    private Refusal Monthly()
    {
        var now = _clock.GetUtcNow();
        var next = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
        return new Refusal(
            Text($"This project reached its limit for the month, {Options.ProjectRecords} records or {Options.ProjectMegabytes} MB. nami takes its telemetry again on {next:yyyy-MM-dd} (UTC)."),
            null);
    }

    private int Month()
    {
        var now = _clock.GetUtcNow();
        return now.Year * 12 + now.Month;
    }

    private ProjectLimitException Refused(HostedProject? project, Refusal refusal)
    {
        if (project is not null) Noted(project, refusal);
        return new ProjectLimitException(refusal);
    }

    private Refusal Noted(HostedProject project, Refusal refusal)
    {
        // The hourly sweep stores the gap, as it stores when a project was last used.
        if (refusal.Loses) project.NoteRefused(Now, refusal.Message);
        return refusal;
    }

    private static Refusal After(string message, int seconds) => new(message + " Try again in " + seconds switch
    {
        < 120 => Text($"{seconds} seconds."),
        < 7200 => Text($"{(seconds + 59) / 60} minutes."),
        _ => Text($"{(seconds + 3599) / 3600} hours.")
    }, seconds);

    private static string Text(FormattableString text) => FormattableString.Invariant(text);
}
