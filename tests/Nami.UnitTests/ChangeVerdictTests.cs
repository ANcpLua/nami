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
    [DataRow(6, 40, 21, ArgumentsDisplayName = "Six of forty")]
    [DataRow(1, 1000, 3474, ArgumentsDisplayName = "One of a thousand")]
    public void OperationsNeeded_TheRarerTheFailureWas_TheMoreItTakes(int failed, int operations, int expected) =>
        Assert.AreEqual(expected, ChangeVerdict.OperationsNeeded(failed, operations));

    /// <summary>
    ///     The product over the operations instead of over the failures: the chance that the next one does not fail is the share of those
    ///     that did not, with one more of each kind (Laplace), and that one is then among them. The number is the first at 5 percent.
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
                    chance *= (operations - failed + 1d + next) / (operations + 2d + next);
                    next++;
                }

                Assert.AreEqual(next, ChangeVerdict.OperationsNeeded(failed, operations), $"{failed} of {operations}");
            }
        }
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
