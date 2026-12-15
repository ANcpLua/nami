using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests.Projects;

[TestClass]
public sealed class FixtureWorkspaceTests(TestContext context)
{
    [TestMethod]
    public async Task ArtifactPolicy_RegressionSuite_PassesThroughTheRepositoryGate()
    {
        var result = await ProcessRunner.RunAsync("python3",
            ["-m", "unittest", "discover", "-s", "eng/scripts/tests", "-p", "test_artifact_lifetime.py", "-v"],
            ProcessRunner.RepositoryRoot, context.CancellationToken);
        Assert.AreEqual(0, result.ExitCode, result.Output + result.Error);
        Assert.Contains("test_active_lease_cannot_override_hard_deadline", result.Error);
        Assert.Contains("test_old_implicit_retention_is_removed", result.Error);
        Assert.MatchesRegex(@"Ran [1-9][0-9]* tests? in ", result.Error);
    }
}
