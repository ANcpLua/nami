using Nami.Api.Contracts.Tools;

namespace Nami.Tools;

/// <summary>
///     Whether what failed before a change still fails after it. The three words, what each asks for and where the number of operations
///     comes from are in docs/specs/agent-tools.md, "Whether a fix helped".
/// </summary>
internal static class ChangeVerdict
{
    /// <summary>What fails now and then fails once or twice in a row by chance, three times hardly ever.</summary>
    internal const int FailuresThatAreNoChance = 3;

    /// <summary>GONE is wrong at most this often about a failure that comes as often as it did and only stayed away by luck.</summary>
    private const double ByLuck = 0.05 + 1e-12; // One in twenty is enough, whatever the last digits of a product say.

    /// <param name="tooRecent">
    ///     The operations since the change that did not fail and began more recently than the longest failure before took: one that hangs for
    ///     100 seconds has not ended after 50, and nami has not heard of it.
    /// </param>
    /// <param name="call">Which call these are, where a group of errors holds several.</param>
    internal static SinceChange Of(OperationsAroundChange before, OperationsAroundChange after, long tooRecent = 0, string? call = null)
    {
        // An error outside of every span: how often the program came by without it nobody has counted.
        long? needed = after.Failed == 0 && before.Operations is { } ran ? OperationsNeeded(before.Failed, ran) : null;
        var notFailed = after.Operations - (after.FailedOtherwise ?? 0);
        var proven = notFailed - tooRecent;
        var unclear = after.Failed > 0 ? null
            : needed is null ? "no_operation"
            : after.Operations == 0 ? "not_run"
            : notFailed == 0 ? "failed_otherwise"
            : notFailed < needed ? "too_few"
            : proven < needed ? "too_early"
            : null;
        return new SinceChange
        {
            Verdict = after.Failed > 0 ? "HOLDS" : unclear is null ? "GONE" : "UNCLEAR",
            UnclearBecause = unclear,
            Before = before,
            After = after,
            OperationsNeeded = needed,
            TooRecent = unclear == "too_early" ? tooRecent : null,
            Call = call
        };
    }

    /// <summary>The verdict of a group is that of the call that speaks most against GONE: one that works proves nothing about another.</summary>
    internal static SinceChange WorstOf(IEnumerable<SinceChange> calls) => calls
        .OrderBy(static one => one.Verdict switch { "HOLDS" => 0, "UNCLEAR" => 1, _ => 2 })
        .ThenByDescending(static one => one.After.Failed)
        // Of several that nobody can judge, the one of which the smallest part of what it takes has run.
        .ThenBy(static one => one.OperationsNeeded is { } needed ? ((double)(one.After.Operations ?? 0) - (one.After.FailedOtherwise ?? 0)) / needed : 0)
        .ThenBy(static one => one.Call, StringComparer.Ordinal).First();

    /// <summary>The fewest operations of which at least one would have failed again, in 95 of 100 cases, had nothing changed.</summary>
    internal static long OperationsNeeded(long failed, long operations)
    {
        long enough = 1;
        while (ChanceOfNoFailure(failed, operations, enough) > ByLuck) enough *= 2;
        var tooFew = enough / 2;
        while (enough - tooFew > 1)
        {
            var middle = tooFew + ((enough - tooFew) / 2);
            if (ChanceOfNoFailure(failed, operations, middle) > ByLuck) tooFew = middle;
            else enough = middle;
        }

        return enough;
    }

    /// <summary>
    ///     How likely none of the next operations fails when <paramref name="failed" /> of <paramref name="operations" /> did and each
    ///     fails with the same unknown probability. What failed every time may well always fail, so every probability is as likely as any other
    ///     beforehand (Laplace's rule of succession). Once one did not fail in between, it is a failure of now and then, and most of those are
    ///     rare: beforehand a probability is the likelier the smaller it is. With the first rule for both, three of ten such failures that
    ///     nobody mended were called gone (docs/specs/agent-tools.md).
    /// </summary>
    private static double ChanceOfNoFailure(long failed, long operations, long next)
    {
        var chance = 1d;
        // Every factor is below one, so the rest cannot bring it back above the bound.
        var factors = failed == operations ? failed + 1 : failed;
        for (long i = 1; i <= factors && chance > ByLuck; i++)
        {
            double withoutFailure = operations - failed + i;
            chance *= withoutFailure / (withoutFailure + next);
        }

        return chance;
    }
}
