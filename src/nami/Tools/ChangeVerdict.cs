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

    /// <param name="failedOtherwise">The operations since the change that failed with something else.</param>
    internal static SinceChange Of(OperationsAroundChange before, OperationsAroundChange after, long failedOtherwise = 0)
    {
        // An error outside of every span: how often the program came by without it nobody has counted.
        long? needed = after.Failed == 0 && before.Operations is { } ran ? OperationsNeeded(before.Failed, ran) : null;
        var unclear = after.Failed > 0 ? null
            : needed is null ? "no_operation"
            : after.Operations >= needed ? null
            : after.Operations > 0 ? "too_few"
            : failedOtherwise > 0 ? "failed_otherwise"
            : "not_run";
        return new SinceChange
        {
            Verdict = after.Failed > 0 ? "HOLDS" : unclear is null ? "GONE" : "UNCLEAR",
            UnclearBecause = unclear,
            Before = before,
            After = after,
            OperationsNeeded = needed,
            FailedOtherwise = failedOtherwise > 0 ? failedOtherwise : null
        };
    }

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
    ///     fails with the same unknown probability, every value of it as likely as any other beforehand (Laplace's rule of succession,
    ///     for <paramref name="next" /> operations). One failure of one is no proof that it always fails, and this does not take it for one.
    /// </summary>
    private static double ChanceOfNoFailure(long failed, long operations, long next)
    {
        var chance = 1d;
        // Every factor is below one, so the rest cannot bring it back above the bound.
        for (long i = 1; i <= failed + 1 && chance > ByLuck; i++)
        {
            double withoutFailure = operations - failed + i;
            chance *= withoutFailure / (withoutFailure + next);
        }

        return chance;
    }
}
