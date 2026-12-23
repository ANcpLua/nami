using System.Text.Json;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     The sample project of a hosted copy (docs/specs/hosted.md, "The sample project") over weeks: that it stays below
///     what a project may send, that the last 24 hours hold the whole story whenever somebody asks, and that a piece of it
///     is told once. A Bun fixture runs nami's own classes.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class SampleShopTests(TestContext context)
{
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Sample_OnAnyDay_HoldsTheWholeStory_AndTellsItOnce()
    {
        var result = await ProcessRunner.RunAsync("bun",
            [Path.Combine(ProcessRunner.RepositoryRoot, "tests/Nami.IntegrationTests/Fixtures/sample-shop.ts")],
            ProcessRunner.RepositoryRoot, context.CancellationToken);
        Assert.AreEqual(0, result.ExitCode, result.Output + result.Error);
        using var document = JsonDocument.Parse(result.Output);
        var seen = document.RootElement;
        int Number(string name) => seen.GetProperty(name).GetInt32();

        Assert.IsLessThan(40_000, Number("recordsOfTheFullestMonth"), "NAMI_HOSTED_PROJECT_RECORDS, with the past a new sample begins with.");
        foreach (var none in (string[])["emptyPieces", "idsTwice", "outsideTheirPiece", "slowOutsideTheMorning", "failedOutsideTheAfternoon", "lastHoursWithoutAnError", "toldWithinTheSamePiece", "toldTwice"])
            Assert.AreEqual(0, Number(none), none);
        Assert.IsTrue(seen.GetProperty("sameTwice").GetBoolean(), "What happens at a moment follows from the moment.");

        // In any 24 hours: the slow morning and its repair, the failing checkouts, the session.
        Assert.AreEqual(20, Number("slow"));
        Assert.IsGreaterThanOrEqualTo(4, Number("failed"));
        Assert.IsGreaterThanOrEqualTo(2, Number("versions"));
        Assert.AreEqual(1, Number("sessions"));
        Assert.AreEqual(12, Number("queriesOfASlowOrder"));
        Assert.IsTrue(seen.GetProperty("commitIsDeployed").GetBoolean(), "The commit of the session is the one of the version that is fast again.");

        // It begins with three days and is never more than a piece behind, also after nami refused it.
        Assert.AreEqual(72, Number("hoursOfPast"));
        Assert.IsLessThan(15, Number("minutesBehind"));
        Assert.IsLessThan(15, Number("minutesBehindAfterTheRefusal"));
        Assert.Contains("answered 403", Assert.ContainsSingle(seen.GetProperty("reports").EnumerateArray()).GetString()!, "Said once, not every minute.");
        Assert.AreEqual(2, Number("created"), "A sample that is gone is made again, and nami is told that it is the sample.");
        Assert.AreEqual(72, Number("hoursOfPastAfterARefusedStart"), "And begins with its past, also when nami refused it at first.");
    }
}
