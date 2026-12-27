using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace Nami.Collector.Storage;

/// <summary>What a key opens: a hosted project, for reading or for sending.</summary>
internal readonly record struct ProjectKey(HostedProject Project, bool Reads);

/// <summary>
///     The projects of a hosted copy (docs/specs/hosted.md); null on every other copy. It holds their keys and counts, reads
///     the clock once for each decision and leaves the decision to <see cref="HostedRules" />. Above a limit nami refuses
///     and says which one; nothing is stored beyond it and nothing is billed to anybody.
/// </summary>
internal sealed class HostedProjects
{
    private static readonly TimeSpan s_deletedTtl = TimeSpan.FromHours(1);
    private const int MaxDeleted = 4096;

    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, TimeSpan> _deleted = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ProjectKey> _keys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HostedProject> _projects = new(StringComparer.Ordinal);
    private readonly Func<TimeSpan> _processorTime;
    private readonly TimeSpan _ran;
    private readonly long _started;
    private CopyCount _copy;
    private RefusedTimeRow[] _downtime;

    /// <param name="ran">How long the copy had been running before this start (<see cref="Moment.Running" />).</param>
    internal HostedProjects(HostedOptions options, IEnumerable<HostedProject> stored, TimeProvider clock,
        TimeSpan ran = default, Func<TimeSpan>? processorTime = null, IEnumerable<RefusedTimeRow>? downtime = null)
    {
        Options = options;
        _clock = clock;
        _ran = ran;
        _started = clock.GetTimestamp();
        _processorTime = processorTime ?? ProcessorTime.Now;
        _downtime = downtime is null
            ? []
            : [.. downtime.OrderBy(static gap => gap.FromUnixNano).ThenBy(static gap => gap.UntilUnixNano).ThenBy(static gap => gap.Reason, StringComparer.Ordinal)];
        // One that is being deleted goes first, so that a project made anew with the same keys has them.
        foreach (var project in stored.OrderBy(static project => !project.IsDeleting)) Add(project);
        _copy = CopyCount.Of(options, _projects.Values.Select(static project => project.Row.CreatedUnixNano), _processorTime(), Now);
    }

    internal HostedOptions Options { get; }

    internal IReadOnlyCollection<HostedProject> All => [.. _projects.Values];

    internal int DeletedCount => _deleted.Count;

    internal IReadOnlyList<RefusedTimeRow> Downtime => Volatile.Read(ref _downtime);

    /// <summary>
    ///     One question of all hosted projects is answered at a time, in turn from project to project: the largest take
    ///     hundreds of megabytes while they run, and the machine has to be paid for the most that run together.
    /// </summary>
    internal Turns Answering { get; } = new(int.MaxValue);

    /// <summary>Whether the store reached its ceiling when the writer last looked.</summary>
    internal bool IsFull
    {
        get => Copy.IsFull;
        set => ImmutableInterlocked.Update(ref _copy, static (copy, full) => copy with { IsFull = full }, value);
    }

    internal Moment Now => new(_clock.GetUtcNow(), _ran + _clock.GetElapsedTime(_started));

    private CopyCount Copy => Volatile.Read(ref _copy);

    /// <summary>The SHA-256 of a key in hex: what the store keeps of it.</summary>
    internal static string Hash(string key)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        var byteCount = Encoding.UTF8.GetByteCount(key);
        if (byteCount <= 256)
        {
            Span<byte> bytes = stackalloc byte[byteCount];
            _ = Encoding.UTF8.GetBytes(key, bytes);
            _ = SHA256.HashData(bytes, hash);
        }
        else
        {
            var rented = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                var written = Encoding.UTF8.GetBytes(key, rented);
                _ = SHA256.HashData(rented.AsSpan(0, written), hash);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }

        return Convert.ToHexStringLower(hash);
    }

    internal HostedProject? Find(string projectId) => _projects.GetValueOrDefault(projectId);

    /// <summary>
    ///     The project a key opens, by the key's hash; null for an unknown key and for a project that is being deleted. Whoever
    ///     comes with a key uses the project, and <see cref="Ends" /> decides on what this left.
    /// </summary>
    /// <param name="keyHash">The SHA-256 of the key in hex.</param>
    /// <param name="isNews">Whether the store does not know of this use yet: <see cref="DuckDbStore.OpenProjectAsync" /> tells it.</param>
    internal ProjectKey? Open(string keyHash, out bool isNews)
    {
        var now = Now;
        var used = _keys.TryGetValue(keyHash, out var key) ? key.Project.TryChange(count => HostedRules.Used(count, key.Reads, now)) : null;
        isNews = used is true;
        return used is null ? null : key;
    }

    /// <summary>The project of a read key that is there to be deleted, which is no use of it.</summary>
    internal HostedProject? FindByReadKey(string keyHash) =>
        _keys.TryGetValue(keyHash, out var key) && key is { Reads: true, Project.IsDeleting: false } ? key.Project : null;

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
        // First: an export of it may still wait for its place, and a project that is simply unknown here is the operator's own.
        var now = Now.Running;
        _deleted[row.ProjectId] = now;
        _projects.TryRemove(row.ProjectId, out _);
        PruneDeleted(now);
    }

    /// <summary>Removes expired or excess tombstones from <see cref="_deleted" /> so memory stays bounded over process lifetime.</summary>
    internal void PruneDeleted() => PruneDeleted(Now.Running);

    private void PruneDeleted(TimeSpan now)
    {
        foreach (var (id, removedAt) in _deleted)
        {
            if (now - removedAt >= s_deletedTtl)
                _deleted.TryRemove(KeyValuePair.Create(id, removedAt));
        }

        if (_deleted.Count <= MaxDeleted) return;
        foreach (var (id, removedAt) in _deleted.OrderBy(static pair => pair.Value).Take(_deleted.Count - MaxDeleted))
            _deleted.TryRemove(KeyValuePair.Create(id, removedAt));
    }

    /// <summary>Drops global downtime gaps whose end predates the retention cutoff.</summary>
    internal void ForgetDowntime(ulong beforeUnixNano) =>
        ImmutableInterlocked.Update(ref _downtime,
            static (gaps, cutoff) => [.. gaps.Where(gap => gap.UntilUnixNano is 0 || gap.UntilUnixNano >= cutoff)],
            beforeUnixNano);

    /// <summary>
    ///     All unrecorded stretches for <paramref name="projectId" />: the project's own refusal gaps merged with global
    ///     downtime gaps whose end is strictly after the project's creation time, sorted by start time.
    /// </summary>
    internal IReadOnlyList<RefusedTimeRow>? GapsFor(string projectId)
    {
        var downtime = Downtime;
        if (Find(projectId) is not { } project) return downtime.Count is 0 ? null : downtime;
        var own = project.Count.Gaps;
        if (downtime.Count is 0) return own;
        var created = project.Row.CreatedUnixNano;
        List<RefusedTimeRow>? merged = null;
        foreach (var gap in downtime)
        {
            if (gap.UntilUnixNano <= created) continue;
            merged ??= [.. own];
            merged.Add(gap);
        }

        if (merged is null) return own;
        merged.Sort(static (one, other) =>
        {
            var cmp = one.FromUnixNano.CompareTo(other.FromUnixNano);
            return cmp != 0 ? cmp : one.UntilUnixNano.CompareTo(other.UntilUnixNano);
        });
        return merged;
    }

    /// <summary>What stands in the way of one more project; counts it when nothing does and returns the timestamp used.</summary>
    internal Refusal? BeginCreation(out Moment now)
    {
        now = Now;
        while (true)
        {
            var copy = Copy;
            var (next, refusal) = HostedRules.Create(Options, copy, _projects.Count, now);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _copy, next, copy), copy)) return refusal;
        }
    }

    /// <summary>Commits a creation reserved by <see cref="BeginCreation" /> once stored, keeping total + in-flight monotonic.</summary>
    internal void CompleteCreation(HostedProject project)
    {
        Add(project);
        ImmutableInterlocked.Update(ref _copy, static copy => copy with { Creating = Math.Max(0, copy.Creating - 1) });
    }

    /// <summary>Releases a creation slot reserved by <see cref="BeginCreation" /> when storing the new project fails.</summary>
    internal void RollbackCreation(ulong createdUnixNano) =>
        ImmutableInterlocked.Update(ref _copy,
            static (copy, at) => copy with { Created = copy.Created.Remove(at), Creating = Math.Max(0, copy.Creating - 1) },
            createdUnixNano);

    /// <summary>What stands in the way of an export of this project before anything of it is read.</summary>
    /// <param name="project">The project the export is for.</param>
    /// <param name="isNews">Whether a gap begins that the store does not know of yet: <see cref="DuckDbStore.RefuseExportAsync" /> tells it.</param>
    internal Refusal? RefusesExport(HostedProject project, out bool isNews)
    {
        var now = Now;
        var refusal = HostedRules.Export(Options, Measure(now), project.Count, now);
        isNews = refusal is { } said && BeginsGap(project, said, now);
        return refusal;
    }

    /// <summary>
    ///     On the writer, inside the write's transaction: what is counted for a write of so many records, or the refusal
    ///     that ends the write. Null for a project of the operator, which has no monthly limit.
    /// </summary>
    internal Charged? Charge(string projectId, long records, long bytes, IEnumerable<string> services)
    {
        var now = Now;
        var project = Find(projectId);
        if (project is null && _deleted.ContainsKey(projectId)) throw new ProjectLimitException(HostedRules.Deleted);
        switch (HostedRules.Write(Options, Copy, project?.Count, records, bytes, services, now))
        {
            case Charged charged:
                return charged;
            case Refusal refusal:
                throw new ProjectLimitException(refusal, project is not null && BeginsGap(project, refusal, now) ? project : null);
            case null:
                return null;
        }
    }

    /// <summary>What stands in the way of a tool call of this project.</summary>
    internal Refusal? RefusesCall(HostedProject project)
    {
        var now = Now;
        var copy = Measure(now);
        Refusal? refusal = null;
        project.Change(count =>
        {
            (count, refusal) = HostedRules.Call(copy, count, now);
            return count;
        });
        return refusal;
    }

    /// <summary>Counts a tool call.</summary>
    internal void CountCall(HostedProject project, TimeSpan took, long answerBytes)
    {
        var now = Now;
        var megabytes = HostedRules.AnswerMegabytes(answerBytes);
        ImmutableInterlocked.Update(ref _copy, copy => copy with { Answers = copy.Answers.Take(megabytes, now) });
        project.Change(count => HostedRules.Called(count, took, megabytes, now));
    }

    /// <summary>Counts an export by what it came to once it was unpacked, stored or not.</summary>
    internal void CountExport(HostedProject project, long bytes)
    {
        var now = Now;
        project.Change(count => HostedRules.Exported(count, bytes, now));
    }

    /// <summary>
    ///     Begins the deletion of a project that nobody used for as long as nami keeps one, or whose deletion a stop
    ///     interrupted; false when it stays.
    /// </summary>
    internal bool Ends(HostedProject project)
    {
        var now = Now;
        return project.TryChange(count => HostedRules.Ended(Options, count, now)) is not null;
    }

    private static bool BeginsGap(HostedProject project, Refusal refusal, Moment now) =>
        project.TryChange(count => HostedRules.Refused(count, refusal, now)) is true;

    private CopyCount Measure(Moment now)
    {
        var used = _processorTime();
        ImmutableInterlocked.Update(ref _copy, copy => HostedRules.Worked(copy, used, now));
        return Copy;
    }
}
