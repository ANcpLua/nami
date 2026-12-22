using Nami.Tests.Infrastructure;
using static Nami.EndToEndTests.Sessions.SessionsContract;

namespace Nami.EndToEndTests.Sessions;

/// <summary>
///     Finish-line item 4 as of 2026-12-22. A commit has a test claim only when nami recognized a test run on its files:
///     a foreground Bash <c>tool_result</c> whose <c>full_command</c> is a plain test command, with no call between the
///     run and the commit that could have changed files. The last such run decides: passed or failed. Any other commit has
///     no claim, and one sentence of the answer counts them. A run is in the background when its <c>tool_input</c> says
///     <c>"run_in_background":true</c>; nothing else on its events tells.
///     Every case is the signed-in capture: s1's passing test run before its commit <c>c0ffee…01</c> with another
///     command, or runs planted after the commit, which are copies of it with another command and outcome.
/// </summary>
[TestClass]
[TestCategory("EndToEnd")]
public sealed class ClaimCheckAcceptanceTests(TestContext context)
{
    private const string UnknownCommand = "make check";
    private static readonly TimeSpan s_first = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_second = TimeSpan.FromSeconds(4);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    [DataRow("dotnet test", ArgumentsDisplayName = "dotnet test")]
    [DataRow("npm test", ArgumentsDisplayName = "npm test")]
    [DataRow("./eng/build.sh Check --Configuration Release", ArgumentsDisplayName = "./eng/build.sh Check --Configuration Release")]
    public async Task ClaimCheck_TestsPassedBeforeTheCommit_TheClaimIsPassed(string command)
    {
        await AssertClaimAsync(Passed, command);
    }

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task ClaimCheck_TestsPassedAfterTheCommit_TheClaimIsPassed()
    {
        await AssertClaimAsync(Passed, UnknownCommand, Run("./eng/test.sh", true, s_first, 101));
    }

    /// <summary>The planted failing run: s1 passes its tests, commits, and fails them on the same files.</summary>
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task ClaimCheck_PlantedLaterFailingRunOnTheSameFiles_TheClaimIsFailed()
    {
        await AssertClaimAsync(Failed, "dotnet test", Run("dotnet test", false, s_first, 101));
    }

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task ClaimCheck_FailingRunFollowedByAPassingRunOnTheSameFiles_TheClaimIsPassed()
    {
        await AssertClaimAsync(Passed, UnknownCommand, Run("dotnet test", false, s_first, 101),
            Run("dotnet test", true, s_second, 103));
    }

    /// <summary>nami does not know what these say about the tests, so it says nothing about the commit.</summary>
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    [DataRow("dotnet test 2>&1 | tail -n 5", ArgumentsDisplayName = "Piped into tail")]
    [DataRow("npm test && echo done", ArgumentsDisplayName = "Chained with &&")]
    // A row's name is part of the test's temp directory, and nami's DuckDB connection string breaks on a ';' in it.
    [DataRow("./eng/test.sh; echo done", ArgumentsDisplayName = "Chained with a semicolon")]
    [DataRow("./eng/test.sh || true", ArgumentsDisplayName = "Failure masked with || true")]
    [DataRow("dotnet test --filter Name=Order", ArgumentsDisplayName = "A part of the tests")]
    [DataRow(UnknownCommand, ArgumentsDisplayName = "A command nami does not know")]
    public async Task ClaimCheck_NoRecognizedTestRun_TheCommitHasNoClaimAndTheAnswerSaysSoOnce(string command)
    {
        await AssertClaimAsync(null, command);
    }

    /// <summary>
    ///     A background run's <c>tool_result</c> reports success as soon as the command has started, and no later
    ///     event says how the tests ended (the fixture's README, s5), so it proves nothing about the commit.
    /// </summary>
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task ClaimCheck_TestRunStartedInTheBackground_TheCommitHasNoClaim()
    {
        await AssertClaimAsync(null, UnknownCommand, Run("dotnet test", true, s_first, 101) with { InBackground = true });
    }

    private static PlantedRun Run(string command, bool success, TimeSpan after, long sequence) =>
        new(command, success, after, sequence, "toolu_01PLANTED" + sequence.ToString("D13", System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>The claim of s1's one commit when its test run before the commit was this command; null for no claim.</summary>
    private async Task AssertClaimAsync(string? status, string beforeTheCommit, params PlantedRun[] runs)
    {
        var capture = ClaudeCodeCapture.WithCommand(ClaudeCodeCapture.SignedIn(), SignedInSessions.PassingTestRunOfS1, beforeTheCommit);
        var bodies = capture.Concat(runs.Select(run =>
            ClaudeCodeCapture.PlantRun(capture, SignedInSessions.PassingTestRunOfS1, run))).ToArray();
        ExpectedCall[] commands = [.. SignedInSessions.S1.Commands, .. runs.Select(static run => new ExpectedCall(run.Command, run.Success))];
        commands[1] = new ExpectedCall(beforeTheCommit, true);

        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host = await SessionTools.IngestAsync(directory, bodies, context.CancellationToken);
        await SessionTools.RequireSessionToolsAsync(host, context.CancellationToken);
        var result = await SessionTools.CallAsync(host, GetTool, SessionTools.Get(SignedInSessions.S1.Id),
            context.CancellationToken);
        var where = $"{GetTool} s1";
        var session = SessionTools.Member(result, SessionMember, where);
        // The runs reached nami as commands of s1, so the claim below is judged on them.
        SessionsGetAcceptanceTests.AssertCommands(commands, session, where);
        Assert.AreSequenceEqual(status is null ? [] : new[] { (SignedInSessions.FirstCommit, status) },
            SessionsGetAcceptanceTests.Claims(session, where), where + " test claim of " + SignedInSessions.FirstCommit);
        Assert.AreEqual(
            status is null
                ? "nami recognized no test run for 1 of 1 commits. That says nothing about the commits: tool_calls lists what ran."
                : null,
            SessionTools.Text(session, TestClaimsNote), where);
        Assert.DoesNotContain("unverified", result.GetRawText(), where);
    }
}
