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

    /// <summary>Its calls wait for each other, not in front of everybody else's.</summary>
    internal Turns Turns { get; } = new(HostedLimits.CallsAtOnce);

    /// <summary>Counts anew. When another thread was faster, <paramref name="next" /> runs again on what that one left.</summary>
    internal void Change(Func<ProjectCount, ProjectCount> next) => ImmutableInterlocked.Update(ref _count, next);

    internal void MarkDeleting() => Change(static count => count with { Row = count.Row with { Deleting = 1 } });
}
