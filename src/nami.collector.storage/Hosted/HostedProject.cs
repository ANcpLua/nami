using System.Collections.Immutable;

namespace Nami.Collector.Storage;

/// <summary>
///     One project of a hosted copy. Its count is one value that <see cref="HostedRules" /> computes anew: the writer changes
///     what is counted for the month, the threads of the requests the rest.
/// </summary>
internal sealed class HostedProject(ProjectCount count)
{
    private ProjectCount _count = count;

    internal string Id => Row.ProjectId;

    internal ProjectCount Count => Volatile.Read(ref _count);

    internal ProjectRow Row => Count.Row;

    internal bool IsDeleting => Row.Deleting is not 0;

    /// <summary>
    ///     What the store holds of it; null when it holds nothing, before the creation and after the deletion. The writer alone
    ///     reads and sets it, once a write is committed: what differs from <see cref="Count" /> is still to be stored.
    /// </summary>
    internal ProjectCount? Stored { get; set; }

    /// <summary>Its calls wait for each other, not in front of everybody else's.</summary>
    internal Turns Turns { get; } = new(HostedLimits.CallsAtOnce);

    /// <summary>Counts anew. When another thread was faster, <paramref name="next" /> runs again on what that one left.</summary>
    internal void Change(Func<ProjectCount, ProjectCount> next) => ImmutableInterlocked.Update(ref _count, next);

    /// <summary>
    ///     Counts anew unless <paramref name="next" /> says no with null. Of two threads that decide at the same time the
    ///     second decides on what the first left, so a use and a deletion never both hold.
    /// </summary>
    /// <returns>Null when it said no, otherwise whether anything changed.</returns>
    internal bool? TryChange(Func<ProjectCount, ProjectCount?> next)
    {
        while (true)
        {
            var count = Count;
            if (next(count) is not { } changed) return null;
            if (ReferenceEquals(Interlocked.CompareExchange(ref _count, changed, count), count)) return !ReferenceEquals(changed, count);
        }
    }

    internal void MarkDeleting() => Change(static count => count with { Row = count.Row with { Deleting = 1 } });
}
