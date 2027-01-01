using Nami.Tools;

namespace Nami.UnitTests;

/// <summary>How many operations have to run without a failure before nami says that it is gone (docs/specs/agent-tools.md, "Whether a fix helped").</summary>
[TestClass]
[TestCategory("Unit")]
public sealed class ChangeVerdictTests
{
    [TestMethod]
    [DataRow(1, 1, 5, ArgumentsDisplayName = "Once, and nobody knows whether it always does")]
    [DataRow(3, 3, 3, ArgumentsDisplayName = "Three of three")]
    [DataRow(200, 200, 1, ArgumentsDisplayName = "Two hundred of two hundred")]
    [DataRow(3, 4, 5, ArgumentsDisplayName = "Three of four")]
    [DataRow(1, 2, 38, ArgumentsDisplayName = "One of two, so it does not always")]
    [DataRow(6, 40, 25, ArgumentsDisplayName = "Six of forty")]
    [DataRow(1, 1000, 19000, ArgumentsDisplayName = "One of a thousand")]
    public void OperationsNeeded_TheRarerTheFailureWas_TheMoreItTakes(int failed, int operations, int expected) =>
        Assert.AreEqual(expected, ChangeVerdict.OperationsNeeded(failed, operations));

    /// <summary>
    ///     The product over the operations instead of over the failures: the chance that the next one does not fail is the share of those
    ///     that did not, with one more of them and, where all failed, one more failure; and that one is then among them. The number is the
    ///     first at 5 percent.
    /// </summary>
    [TestMethod]
    public void OperationsNeeded_ForEveryShareOfUpToSixty_IsTheFirstThatLuckDoesNotExplain()
    {
        for (var operations = 1; operations <= 60; operations++)
        {
            for (var failed = 1; failed <= operations; failed++)
            {
                var chance = 1d;
                var next = 0;
                while (chance > 0.05 + 1e-12)
                {
                    chance *= (operations - failed + 1d + next) / (operations + (failed == operations ? 2d : 1d) + next);
                    next++;
                }

                Assert.AreEqual(next, ChangeVerdict.OperationsNeeded(failed, operations), $"{failed} of {operations}");
            }
        }
    }

    /// <summary>
    ///     What the number is for: of the failures of now and then that came at least once in 40 operations and that nobody mended, how many
    ///     stay away through as many operations as nami asks for. Added up over every number of failures there can be.
    /// </summary>
    [TestMethod]
    [DataRow(0.02, ArgumentsDisplayName = "One in fifty")]
    [DataRow(0.1, ArgumentsDisplayName = "One in ten")]
    [DataRow(0.3, ArgumentsDisplayName = "Three in ten")]
    [DataRow(0.8, ArgumentsDisplayName = "Eight in ten")]
    public void OperationsNeeded_ForAFailureNobodyMended_IsPassedByLuckInAtMostOneOfTwentyCases(double rate)
    {
        const int Operations = 40;
        var (passed, seen, probability) = (0d, 0d, Math.Pow(1 - rate, Operations));
        for (var failed = 1; failed <= Operations; failed++)
        {
            probability *= (Operations - failed + 1d) / failed * rate / (1 - rate);
            seen += probability;
            passed += probability * Math.Pow(1 - rate, ChangeVerdict.OperationsNeeded(failed, Operations));
        }

        Assert.IsLessThanOrEqualTo(0.05, passed / seen);
    }

    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public void OperationsNeeded_OfTheLargestStore_IsThereAtOnce()
    {
        Assert.IsGreaterThan(1_000_000, ChangeVerdict.OperationsNeeded(1, 500_000));
        Assert.AreEqual(1, ChangeVerdict.OperationsNeeded(500_000, 500_000));
        Assert.IsGreaterThan(0, ChangeVerdict.OperationsNeeded(250_000, 500_000));
    }
}
