using System.Text.Json;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     eng/scripts/fly.ts, which puts nami.otel.cc online and deletes it again (docs/deploy-fly.md), against a Fly.io that a Bun
///     fixture plays: nothing happens without being asked for, a run after a failure repeats no step, who runs the copy is
///     never printed, and a copy that takes all visitors for one is not called well.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class FlyCopyTests(TestContext context)
{
    private const string Create = "apps create nami-otel --org personal";
    private const string Volume = "volumes create nami_data -a nami-otel --region fra --size 3 --scheduled-snapshots=false --yes --json";
    private const string Secrets = "secrets import --stage -a nami-otel";
    private const string Certificate = "certs add nami.otel.cc -a nami-otel --json";

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Copy_GoesOnlineAndAway_AsOftenAsTheCommandIsGiven()
    {
        var result = await ProcessRunner.RunAsync("bun",
            [Path.Combine(ProcessRunner.RepositoryRoot, "tests/Nami.IntegrationTests/Fixtures/fly-copy.ts")], ProcessRunner.RepositoryRoot, context.CancellationToken);
        Assert.AreEqual(0, result.ExitCode, result.Output + result.Error);
        using var document = JsonDocument.Parse(result.Output);
        var seen = document.RootElement;
        string newest = seen.GetProperty("newest").GetString()!, other = seen.GetProperty("other").GetString()!;

        foreach (var run in (string[])["plan", "upWithoutYes", "downWithoutYes"])
        {
            Assert.AreEqual(0, seen.GetProperty(run).GetProperty("asked").GetInt32(), run + " asks Fly.io nothing.");
            Assert.Contains("Nothing was done.", Printed(run));
        }

        Assert.Contains("4.93 USD in a month of 31", Printed("plan"));
        Assert.Contains("CNAME nami -> nami-otel.fly.dev", Printed("plan"));

        // What is missing stops it before anything exists.
        AssertRun("withoutContact", 1, []);
        Assert.Contains("NAMI_HOSTED_CONTACT is missing", Printed("withoutContact"));
        AssertRun("imageBeforeFly", 1, []);
        Assert.Contains("would take all visitors for one", Printed("imageBeforeFly"));

        AssertRun("failed", 1, [Create, Volume, Secrets, Deploy(newest)]);
        AssertRun("again", 0, [Deploy(newest), Certificate]);
        Assert.Contains("NEEDED NOW: the DNS record", Printed("again"));
        Assert.Contains("ok     nami tells two visitors apart", Printed("again"));
        AssertRun("onceMore", 0, []);
        Assert.Contains("not asked: whether nami tells two visitors apart", Printed("onceMore"), "Wrong keys count for a quarter of an hour, so a run with nothing to do types none.");

        // The privacy page promises that there is no backup.
        AssertRun("snapshotsOn", 1, []);
        AssertRun("snapshotsOff", 0, ["volumes update vol_1 -a nami-otel --scheduled-snapshots=false --json"]);
        foreach (var run in (string[])["visitors", "visitorsAtOnceAgain"]) AssertRun(run, 0, []);
        foreach (var run in (string[])["allAreOne", "allAreOneAtOnceAgain"])
        {
            AssertRun(run, 1, []);
            Assert.Contains("NOT OK nami tells two visitors apart", Printed(run));
        }

        Assert.AreEqual(2, seen.GetProperty("nonsense").GetProperty("code").GetInt32());

        // Another image, and nami would not start on the store of the one that runs.
        AssertRun("otherTables", 1, []);
        AssertRun("otherTablesChecked", 0, [Deploy(other)]);

        AssertRun("down", 0, ["apps destroy nami-otel --yes"]);
        AssertRun("downAgain", 0, []);

        var inputs = Assert.ContainsSingle(seen.GetProperty("inputs").EnumerateArray()).GetString()!;
        foreach (var secret in (string[])["Test Operator", "somebody@nami.example"])
        {
            Assert.Contains(secret, inputs);
            foreach (var run in seen.EnumerateObject().Where(static run => run.Value.ValueKind is JsonValueKind.Object))
                Assert.DoesNotContain(secret, run.Value.GetRawText(), run.Name);
        }

        string Printed(string run) => seen.GetProperty(run).GetProperty("printed").GetString()!;

        void AssertRun(string run, int code, string[] changes)
        {
            Assert.AreSequenceEqual(changes, seen.GetProperty(run).GetProperty("changes").EnumerateArray().Select(static change => change.GetString()!), run + ": " + Printed(run));
            Assert.AreEqual(code, seen.GetProperty(run).GetProperty("code").GetInt32(), run + ": " + Printed(run));
        }

        static string Deploy(string tag) =>
            $"deploy --config {Path.Combine(ProcessRunner.RepositoryRoot, "fly.toml")} -a nami-otel --ha=false --yes --image ghcr.io/ancplua/nami:{tag}";
    }
}
