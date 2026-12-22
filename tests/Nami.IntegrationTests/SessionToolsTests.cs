using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;
using OpenTelemetry.Proto.Collector.Logs.V1;

namespace Nami.IntegrationTests;

/// <summary>
///     Verifies <c>sessions_search</c>, <c>sessions_get</c>, and <see cref="SessionClaimCheck" /> invariants:
///     which test commands are recognized and which commit a run counts for, git commit subcommand detection,
///     pre-stage credential &amp; schema safety,
///     saturating integer/double clamping, deterministic agent-name tie-breaking, <c>tool_calls</c> cursor pagination,
///     and live DuckDB SQL vs. frozen <see cref="Nami.Collector.Storage.TelemetrySnapshot" /> byte parity.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class SessionToolsTests(TestContext context)
{
    private const string CommitA = "a000000000000000000000000000000000000001";
    private const string CommitB = "b000000000000000000000000000000000000002";
    private const string SessionA = "00000000-0000-4000-8000-0000000000a1";
    private const string SyntheticToken = "gh" + "p_" + "SYNTHETICsyntheticSYNTHETIC0123456789";

    private string TempDir =>
        context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");

    [TestMethod]
    [DataRow("dotnet test", DisplayName = "dotnet test")]
    [DataRow("dotnet test --no-restore -c Release", DisplayName = "dotnet test, Release")]
    [DataRow("cargo test --workspace --locked", DisplayName = "cargo test, the workspace")]
    [DataRow("npm test", DisplayName = "npm test")]
    [DataRow("npm run test", DisplayName = "npm run test")]
    [DataRow("bun test", DisplayName = "bun test")]
    [DataRow("bun run test", DisplayName = "bun run test")]
    [DataRow("pytest -q", DisplayName = "pytest")]
    [DataRow("python -m pytest", DisplayName = "python -m pytest")]
    [DataRow("python3 -m unittest -q", DisplayName = "python3 -m unittest")]
    [DataRow("go test ./...", DisplayName = "go test, every package")]
    [DataRow("go test -race ./...", DisplayName = "go test, every package, race detector")]
    [DataRow("./eng/test.sh", DisplayName = "test.sh")]
    [DataRow("./eng/test.sh --configuration Debug", DisplayName = "test.sh Debug")]
    [DataRow("./eng/build.sh Check --Configuration Release", DisplayName = "build.sh Check Release")]
    public void TestCommand_ThatRunsEveryTestAndNothingElse_IsRecognized(string command)
    {
        Assert.IsTrue(SessionClaimCheck.IsTestCommand(command), command);
    }

    [TestMethod]
    [DataRow("dotnet test 2>&1 | tail -n 5", DisplayName = "Piped")]
    [DataRow("dotnet test && echo done", DisplayName = "Chained with &&")]
    [DataRow("dotnet test; echo done", DisplayName = "Chained with semicolon")]
    [DataRow("npm test || true", DisplayName = "Masked with || true")]
    [DataRow("cd shop && npm test", DisplayName = "In another directory")]
    [DataRow("$(dotnet test)", DisplayName = "Command substitution")]
    [DataRow("dotnet test\necho ok", DisplayName = "Multiline script")]
    [DataRow("dotnet test $ARGS", DisplayName = "Variable")]
    [DataRow("./eng/test.sh --configuration Release${IFS}--suite${IFS}Unit", DisplayName = "Variable in a value")]
    [DataRow("./eng/build.sh Check --Configuration {Release,--skip}", DisplayName = "Brace expansion")]
    [DataRow("./eng/build.sh Check --Configuration --help", DisplayName = "Option as a value")]
    [DataRow("dotnet test --filter Name=Order", DisplayName = "dotnet test --filter")]
    [DataRow("dotnet test tests/Orders.Tests", DisplayName = "One project of dotnet test")]
    [DataRow("dotnet test --no-build", DisplayName = "dotnet test on an older build")]
    [DataRow("dotnet test --list-tests", DisplayName = "dotnet test that only lists")]
    [DataRow("cargo test orders", DisplayName = "cargo test by name")]
    [DataRow("cargo test --no-run", DisplayName = "cargo test that only builds")]
    [DataRow("npm test -- orders", DisplayName = "npm test with arguments")]
    [DataRow("npm run test:unit", DisplayName = "Another script of npm")]
    [DataRow("bun test orders.test.ts", DisplayName = "One file of bun test")]
    [DataRow("pytest tests/test_orders.py", DisplayName = "One file of pytest")]
    [DataRow("python3 -m unittest tests.test_orders", DisplayName = "One module of unittest")]
    [DataRow("go test", DisplayName = "go test, one package")]
    [DataRow("go test ./... -run Order", DisplayName = "go test -run")]
    [DataRow("./eng/test.sh --suite Unit", DisplayName = "One suite of test.sh")]
    [DataRow("./eng/build.sh Compile --Configuration Release", DisplayName = "build.sh Compile")]
    [DataRow("./eng/build.sh Check --skip Test", DisplayName = "build.sh with a skipped target")]
    [DataRow("./eng/build.sh Publish", DisplayName = "build.sh Publish, which may run no test elsewhere")]
    [DataRow("dotnet build", DisplayName = "No test command")]
    [DataRow("", DisplayName = "Nothing")]
    public void TestCommand_ThatRunsLessOrMore_IsNotRecognized(string command)
    {
        Assert.IsFalse(SessionClaimCheck.IsTestCommand(command), command);
    }

    [TestMethod]
    [DataRow("git status", true, DisplayName = "git status")]
    [DataRow("git add -A && git commit -m \"$(cat <<'EOF'\nFix the total\n\nCo-Authored-By: A <a@b.c>\nEOF\n)\"", true, DisplayName = "The commit Claude Code writes")]
    [DataRow("git commit -am \"a > b\" && git log --oneline -1", true, DisplayName = "A quoted > is text")]
    [DataRow("git diff | head -n 20", true, DisplayName = "Reading through a pipe")]
    [DataRow("git commit -m \"$(cat <<'EOF'\nUse `Total`\nEOF\n)\" 2>&1 | tail -n 3", true, DisplayName = "A backtick in the text, errors into the pipe")]
    [DataRow("git checkout -b fix && git status # what's changed", true, DisplayName = "A new branch and a comment")]
    [DataRow("git diff > change.patch", false, DisplayName = "Output into a file")]
    [DataRow("git commit -am \"Apply `npm run format`\"", false, DisplayName = "A backtick the shell runs")]
    [DataRow("git status # what's changed\nnpm run format", false, DisplayName = "A command after a comment with an apostrophe")]
    [DataRow("cat <(npm run format)", false, DisplayName = "A process substitution")]
    [DataRow("git commit -m \"$(cat <<EOF\n$(npm run format)\nEOF\n)\"", false, DisplayName = "A command in a text the shell expands")]
    [DataRow("git checkout main", false, DisplayName = "git checkout")]
    [DataRow("git -C ../other commit -m x", false, DisplayName = "Another directory")]
    [DataRow("cd ../other && git commit -m x", false, DisplayName = "cd before the commit")]
    [DataRow("git commit -m \"$(./version.sh)\"", false, DisplayName = "A command inside the message")]
    [DataRow("sed -i s/a/b/ Order.cs", false, DisplayName = "sed -i")]
    [DataRow("dotnet format && git commit -am x", false, DisplayName = "A formatter before the commit")]
    public void OnlyReadsOrCommits_KnowsWhatLeavesTheFilesAlone(string command, bool expected)
    {
        Assert.AreEqual(expected, SessionClaimCheck.OnlyReadsOrCommits(command), command);
    }

    [TestMethod]
    [DataRow("git commit -m \"Fix bug\"", true, DisplayName = "Plain git commit")]
    [DataRow("git commit -am \"Fix add\n\nCo-Authored-By: A\"", true, DisplayName = "Multiline quoted git commit")]
    [DataRow("git -C /repo -c user.name=nami --no-pager commit -m \"msg\"", true, DisplayName = "git with global flags before commit")]
    [DataRow("cd /repo && GIT_AUTHOR_NAME=bot git commit -m \"msg\"", true, DisplayName = "Chained cd and env var before git commit")]
    [DataRow("env -u GIT_DIR FOO=1 /usr/bin/git commit --amend --no-edit", true, DisplayName = "env-wrapped git commit")]
    [DataRow("git show commit_helper.cs", false, DisplayName = "git show mentioning commit in path")]
    [DataRow("git log --grep=commit", false, DisplayName = "git log searching commit")]
    [DataRow("git diff commit.txt", false, DisplayName = "git diff mentioning commit")]
    [DataRow("echo \"git commit -m fake\"", false, DisplayName = "Quoted echo of git commit")]
    [DataRow("git commit-tree abc123", false, DisplayName = "git commit-tree is not commit")]
    public void GitCommitCommand_MatchesOnlyActualGitCommitSubcommand(string command, bool expected)
    {
        Assert.AreEqual(expected, ClaudeCodeSessionAnalyzer.IsGitCommitCommand(command), command);
    }

    /// <summary>
    ///     Each session is one line: its calls in order, <c>+</c> or <c>-</c> for a command that succeeded or failed,
    ///     <c>A</c> and <c>B</c> for a commit. The expectation names each claim and the runs it rests on.
    /// </summary>
    [TestMethod]
    [DataRow("Edit, +dotnet test, A", "A passed +", DisplayName = "Tested, then committed")]
    [DataRow("Edit, A, +dotnet test", "A passed +", DisplayName = "Committed, then tested")]
    [DataRow("Edit, -dotnet test, A", "A failed -", DisplayName = "Committed although the tests failed")]
    [DataRow("Edit, -dotnet test, Read, +dotnet test, A", "A passed -+", DisplayName = "The last run decides")]
    [DataRow("Edit, +dotnet test, A, -dotnet test", "A failed +-", DisplayName = "The last run decides after the commit")]
    [DataRow("Edit, -dotnet test, Edit, +dotnet test, A", "A passed +", DisplayName = "A run before the repair is not about the commit")]
    [DataRow("Edit, +dotnet test, A, Edit, -dotnet test", "A passed +", DisplayName = "A failing test for the next change is not about the commit")]
    [DataRow("Edit, A, Edit, +dotnet test, B", "B passed +; 1 of 2", DisplayName = "The next commit's run is not the previous one's")]
    [DataRow("Edit, +dotnet test, A, B", "B passed +; 1 of 2", DisplayName = "Two commits out of the same files: the last one has the run")]
    [DataRow("Edit, +dotnet test, +git status, Read, TaskUpdate, +git add -A, A, +git push", "A passed +", DisplayName = "Reading changes nothing")]
    [DataRow("Edit, +dotnet test, Agent, A", "A passed +", DisplayName = "An agent whose own calls changed nothing")]
    [DataRow("Edit, +heavy dotnet test, A", "A passed +", DisplayName = "Behind heavy")]
    [DataRow("Edit, +dotnet test, -heavy dotnet test, A", "1 of 1", DisplayName = "heavy failed, perhaps without a turn")]
    [DataRow("Edit, +heavy dotnet test, A, -heavy dotnet test", "1 of 1", DisplayName = "heavy failed after the commit")]
    [DataRow("Edit, A, -heavy dotnet test, +heavy dotnet test", "A passed +", DisplayName = "heavy got its turn the second time")]
    [DataRow("Edit, +npm test, -git commit -am x, A", "1 of 1", DisplayName = "A hook may have rewritten the files and refused the commit")]
    [DataRow("Edit, +npm test, +git commit -am x 2>&1 | tail -n 5, A", "1 of 1", DisplayName = "The same behind a pipe, which succeeds")]
    [DataRow("Edit, +dotnet test, Edit, A", "1 of 1", DisplayName = "Changed after the run")]
    [DataRow("Edit, +dotnet test, +sed -i s/a/b/ Order.cs, A", "1 of 1", DisplayName = "Perhaps changed by a command")]
    [DataRow("Edit, +dotnet test, mcp__editor__apply, A", "1 of 1", DisplayName = "Perhaps changed by an unknown tool")]
    [DataRow("Edit, +make check, A", "1 of 1", DisplayName = "A test command nami does not know")]
    [DataRow("Edit, -make check, A", "1 of 1", DisplayName = "An unknown command that failed")]
    [DataRow("Edit, A", "1 of 1", DisplayName = "No test run")]
    [DataRow("Edit, +dotnet test", "", DisplayName = "No commit")]
    public void ClaimCheck_ARunCountsForTheCommitWithTheSameFiles_AndACommitWithoutOneHasNoClaim(string session, string expected)
    {
        var (claims, note) = SessionClaimCheck.Evaluate(Session(session));
        var found = claims.Select(static claim => (claim.Commit == CommitA ? "A " : "B ") + claim.Status + " " +
                                                  string.Concat(claim.Evidence.Select(static run => run.Success ? '+' : '-')));
        if (note is not null)
        {
            Assert.StartsWith("nami recognized no test run for ", note);
            Assert.Contains("says nothing about the commits", note);
            found = found.Append(note["nami recognized no test run for ".Length..note.IndexOf(" commits.", StringComparison.Ordinal)]);
        }

        Assert.AreEqual(expected, string.Join("; ", found));
    }

    [TestMethod]
    public void ClaimCheck_ARunInTheBackground_OfAnotherAgent_OrWhileFilesChanged_DoesNotCount()
    {
        var calls = Session("Edit, +dotnet test, A");
        Assert.HasCount(1, SessionClaimCheck.Evaluate(calls).Claims);
        Assert.IsEmpty(SessionClaimCheck.Evaluate([calls[0], calls[1] with { RunInBackground = true }, calls[2]]).Claims);
        Assert.IsEmpty(SessionClaimCheck.Evaluate([calls[0], calls[1] with { SubagentId = "tester" }, calls[2]]).Claims);
        // The run began before the edit ended, a second earlier.
        Assert.IsEmpty(SessionClaimCheck.Evaluate([calls[0], calls[1] with { DurationMs = 1500 }, calls[2]]).Claims);
        // Another agent's edit ended while the commit ran, and the tests ran on both.
        var afterwards = Session("Edit, A, +dotnet test");
        Assert.HasCount(1, SessionClaimCheck.Evaluate(afterwards).Claims);
        Assert.IsEmpty(SessionClaimCheck.Evaluate([afterwards[0], afterwards[1] with { DurationMs = 1500 }, afterwards[2]]).Claims);
        // Another agent's command began before the run and ended after the commit.
        Assert.IsEmpty(SessionClaimCheck.Evaluate([.. calls, calls[0] with { SubagentId = "formatter", TimeUnixNano = 4_000_000_000, DurationMs = 2500 }]).Claims);
    }

    /// <summary>
    ///     Claude Code moves a command to the background when its time is up and reports success; <c>exit 1</c> after nine
    ///     seconds with a timeout of 3,000 ms came as <c>success</c> <c>"true"</c> and <c>duration_ms</c> <c>"3106"</c>
    ///     (Claude Code 2.1.354, 2026-12-22).
    /// </summary>
    [TestMethod]
    [DataRow(119_000d, null, null, 1, DisplayName = "Ended within the two minutes")]
    [DataRow(120_004d, null, null, 0, DisplayName = "Two minutes were up")]
    [DataRow(3_106d, 3_000d, null, 0, DisplayName = "The timeout of the call was up")]
    [DataRow(400_000d, 600_000d, null, 1, DisplayName = "Ended within a longer timeout")]
    [DataRow(600_010d, 1_200_000d, null, 0, DisplayName = "Ten minutes are the most")]
    [DataRow(180_020d, 600_000d, "tester", 0, DisplayName = "Three minutes for a subagent")]
    public void ClaimCheck_ARunWhoseTimeWasUp_DoesNotCount(double durationMs, double? timeoutMs, string? agent, int claims)
    {
        const ulong Later = 3_600_000_000_000;
        ClaudeCodeSessionAnalyzer.ObservedToolResult[] calls =
        [
            .. Session("Edit, +dotnet test, A").Select((call, i) => i == 0
                ? call
                : call with { TimeUnixNano = call.TimeUnixNano + Later, SubagentId = agent })
        ];
        calls[1] = calls[1] with { DurationMs = durationMs, TimeoutMs = timeoutMs };
        Assert.HasCount(claims, SessionClaimCheck.Evaluate(calls).Claims);
    }

    /// <summary>The same as it arrives: the timeout of the call is in <c>tool_parameters</c>.</summary>
    [TestMethod]
    [DataRow(3000, 0, DisplayName = "The timeout was up")]
    [DataRow(4000, 1, DisplayName = "Ended in time")]
    public async Task SessionsGet_ATestRunWithATimeout_CountsOnlyWhenItEndedInTime(int timeout, int claims)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-22T00:00:00Z", CultureInfo.InvariantCulture));
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(clock.GetUtcNow().AddMinutes(-1));
        await store.InsertLogsAsync(
        [
            .. new[]
            {
                $$"""{\"full_command\":\"dotnet test\",\"timeout\":{{timeout}}}""",
                $$"""{\"full_command\":\"git commit -am x\",\"git_commit_id\":\"{{CommitA}}\"}"""
            }.Select((parameters, i) => new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, LogId = $"log-{i}", SessionId = "in-time", SeverityNumber = 9,
                TimeUnixNano = time + (ulong)i * 5_000_000_000, ObservedTimeUnixNano = time + (ulong)i * 5_000_000_000,
                EventName = "tool_result", Body = "\"claude_code.tool_result\"", ServiceName = "claude-code",
                ResourceJson = """{"service.name":"claude-code"}""",
                AttributesJson = $$"""{"tool_use_id":"toolu_{{i}}","tool_name":"Bash","success":"true","duration_ms":"3106","tool_parameters":"{{parameters}}"}"""
            })
        ], context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        using var input = JsonDocument.Parse("""{"session_id":"in-time"}""");

        var answer = await new NamiToolService(store).InvokeAsync("sessions_get", input.RootElement,
            ProjectScope.DefaultProjectId, context.CancellationToken);

        var session = answer.Content.GetProperty("session");
        Assert.HasCount(1, session.GetProperty("commits").EnumerateArray().ToArray());
        Assert.HasCount(claims, session.GetProperty("test_claims").EnumerateArray().ToArray());
    }

    [TestMethod]
    public void ClaimCheck_ManyRuns_TheLastTenAreTheEvidence()
    {
        var claim = Assert.ContainsSingle(SessionClaimCheck.Evaluate(
            Session("Edit, " + string.Concat(Enumerable.Repeat("+dotnet test, ", 200)) + "-dotnet test, A")).Claims);
        Assert.AreEqual("failed", claim.Status);
        Assert.HasCount(10, claim.Evidence);
        Assert.IsFalse(claim.Evidence[^1].Success);
    }

    private static ClaudeCodeSessionAnalyzer.ObservedToolResult[] Session(string calls) =>
    [
        .. calls.Split(", ").Select(static (call, i) =>
        {
            var revision = call switch { "A" => CommitA, "B" => CommitB, _ => null };
            var command = revision is not null ? "git commit -am \"Change\"" : call[0] is '+' or '-' ? call[1..] : null;
            return new ClaudeCodeSessionAnalyzer.ObservedToolResult($"log-{i}", (ulong)(i + 1) * 1_000_000_000, true, i,
                $"toolu_{i}", command is null ? call : "Bash", command, call[0] != '-', null, 200, null, null, null, false, null,
                revision, null, revision is not null);
        })
    ];

    [TestMethod]
    public async Task SessionTools_PreStageCredentialsLongToolUseIdsAndExtremeNumbers_StaySchemaValidAndDeterministic()
    {
        var path = Path.Combine(TempDir, "sessions-hardening.duckdb");
        var now = DateTimeOffset.Parse("2026-12-15T00:00:00Z", CultureInfo.InvariantCulture);
        var clock = new FakeTimeProvider(now);
        await using var store = new DuckDbStore(path, timeProvider: clock);

        var t0 = TestData.Nanos(now.AddMinutes(-10));
        var t1 = TestData.Nanos(now.AddMinutes(-9));
        var oversizedToolUseId = new string('x', 300);
        // 254 chars (<= 256 before redaction) that expands past 256 chars once "token=abc" becomes "token=[REDACTED]".
        var expandingToolUseId = new string('a', 245) + "token=abc";

        // Seed rows directly into DuckDB (mirroring pre-stage rows) covering:
        // - pre-stage credential in session_id (must sanitize to valid Common.SessionId "REDACTED" without crashing)
        // - equal-timestamp logs with different gen_ai.agent.name (deterministic LogId tie-break)
        // - extreme double (1e30) & negative double (-1e30) & huge int sums (clamped to MaxSafeJsonInteger)
        // - oversized and redaction-expanded tool_use_id (capped <= 256 chars)
        // - non-Bash tool with tool_parameters.full_command (must NOT appear in tool_calls[].command)
        // - commit revision in ResourceJson
        await store.InsertLogsAsync(
        [
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, LogId = "log-cred-sess",
                SessionId = SyntheticToken, TimeUnixNano = t0, ObservedTimeUnixNano = t0, SeverityNumber = 9,
                EventName = "api_request", Body = "\"claude_code.api_request\"", ServiceName = "claude-code",
                AttributesJson = """{"gen_ai.agent.name":"cred-session-agent","input_tokens":{"type":"double","value":1e30},"output_tokens":{"type":"double","value":-1e30},"cost_usd_micros":{"type":"int","value":"9223372036854775807"}}""",
                ResourceJson = """{"service.name":"claude-code"}"""
            },
            // Equal-timestamp agent_name tie: "log-a-tie" ("alpha-agent") must win deterministically over "log-z-tie" ("zeta-agent").
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, LogId = "log-z-tie",
                SessionId = SessionA, TimeUnixNano = t0, ObservedTimeUnixNano = t0, SeverityNumber = 9,
                EventName = "api_request", Body = "\"claude_code.api_request\"", ServiceName = "claude-code",
                AttributesJson = """{"gen_ai.agent.name":"zeta-agent","input_tokens":{"type":"int","value":"9007199254740990"}}""",
                ResourceJson = """{"service.name":"claude-code"}"""
            },
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, LogId = "log-a-tie",
                SessionId = SessionA, TimeUnixNano = t0, ObservedTimeUnixNano = t0, SeverityNumber = 9,
                EventName = "api_request", Body = "\"claude_code.api_request\"", ServiceName = "claude-code",
                AttributesJson = """{"gen_ai.agent.name":"alpha-agent","input_tokens":{"type":"int","value":"50"}}""",
                ResourceJson = """{"service.name":"claude-code"}"""
            },
            // Oversized tool_use_id + non-Bash tool carrying full_command (Nit 1).
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, LogId = "log-read-1",
                SessionId = SessionA, TimeUnixNano = t1, ObservedTimeUnixNano = t1, SeverityNumber = 9,
                EventName = "tool_result", Body = "\"claude_code.tool_result\"", ServiceName = "claude-code",
                AttributesJson = $$"""{"tool_use_id":"{{oversizedToolUseId}}","tool_name":"Read","success":true,"event.sequence":{"type":"int","value":"1"},"tool_parameters":"{\"full_command\":\"should-not-appear\"}"}""",
                ResourceJson = """{"service.name":"claude-code"}"""
            },
            // Redaction-expanded tool_use_id + git commit carrying revision ONLY in ResourceJson (5b).
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, LogId = "log-commit-1",
                SessionId = SessionA, TimeUnixNano = t1 + 1_000_000UL, ObservedTimeUnixNano = t1 + 1_000_000UL, SeverityNumber = 9,
                EventName = "tool_result", Body = "\"claude_code.tool_result\"", ServiceName = "claude-code",
                AttributesJson = $$"""{"tool_use_id":"{{expandingToolUseId}}","tool_name":"Bash","success":true,"event.sequence":{"type":"int","value":"2"},"tool_parameters":"{\"full_command\":\"git -C /repo commit -m \\\"ok\\\"\"}"}""",
                ResourceJson = $$"""{"service.name":"claude-code","vcs.ref.head.revision":"{{CommitA}}"}"""
            }
        ], context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var tools = new NamiToolService(store);

        using var searchDoc = JsonDocument.Parse("""{"since":"-60m"}""");
        var liveSearch = await tools.InvokeAsync("sessions_search", searchDoc.RootElement,
            ProjectScope.DefaultProjectId, context.CancellationToken);
        Assert.IsFalse(liveSearch.IsError, liveSearch.Content.GetRawText());
        Assert.DoesNotContain(SyntheticToken, liveSearch.Content.GetRawText());

        var snapshotId = liveSearch.Content.GetProperty("snapshot_id").GetString()!;
        var frozen = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, snapshotId, context.CancellationToken);
        using var searchReplay = JsonDocument.Parse($$"""{"since":"-60m","snapshot_id":"{{snapshotId}}"}""");
        var frozenSearch = ToolOracle.Run("sessions_search", frozen, searchReplay.RootElement);
        Assert.AreEqual(liveSearch.Content.GetRawText(), frozenSearch.Content.GetRawText(),
            "sessions_search live SQL vs frozen snapshot must match byte-for-byte.");

        var sessions = liveSearch.Content.GetProperty("sessions").EnumerateArray().ToArray();
        Assert.HasCount(2, sessions);
        var redactedSession = sessions.Single(static s => s.GetProperty("session_id").GetString() == "REDACTED");
        Assert.AreEqual(ClaudeCodeSessionAnalyzer.MaxSafeJsonInteger,
            redactedSession.GetProperty("input_tokens").GetInt64());
        Assert.AreEqual(0L, redactedSession.GetProperty("output_tokens").GetInt64());
        Assert.AreEqual(ClaudeCodeSessionAnalyzer.MaxSafeJsonInteger,
            redactedSession.GetProperty("cost_usd_micros").GetInt64());

        var sessionASummary = sessions.Single(static s => s.GetProperty("session_id").GetString() == SessionA);
        Assert.AreEqual("alpha-agent", sessionASummary.GetProperty("agent_name").GetString());
        Assert.AreEqual(ClaudeCodeSessionAnalyzer.MaxSafeJsonInteger,
            sessionASummary.GetProperty("input_tokens").GetInt64());

        // Check sessions_get on SessionA (live SQL vs frozen snapshot byte-for-byte parity).
        using var getDoc = JsonDocument.Parse($$"""{"session_id":"{{SessionA}}","snapshot_id":"{{snapshotId}}"}""");
        var liveGet = await tools.InvokeAsync("sessions_get", getDoc.RootElement, ProjectScope.DefaultProjectId,
            context.CancellationToken);
        var frozenGet = ToolOracle.Run("sessions_get", frozen, getDoc.RootElement);
        Assert.IsFalse(liveGet.IsError, liveGet.Content.GetRawText());
        Assert.AreEqual(liveGet.Content.GetRawText(), frozenGet.Content.GetRawText(),
            "sessions_get live SQL vs frozen snapshot must match byte-for-byte.");
        Assert.DoesNotContain(SyntheticToken, liveGet.Content.GetRawText());

        var detail = liveGet.Content.GetProperty("session");
        var toolCalls = detail.GetProperty("tool_calls").EnumerateArray().ToArray();
        Assert.HasCount(2, toolCalls);
        Assert.IsLessThanOrEqualTo(256, toolCalls[0].GetProperty("tool_use_id").GetString()!.Length);
        Assert.IsFalse(toolCalls[0].TryGetProperty("command", out _), "Non-Bash tool must not expose command.");
        var expandedActual = toolCalls[1].GetProperty("tool_use_id").GetString()!;
        Assert.IsLessThanOrEqualTo(256, expandedActual.Length);
        Assert.DoesNotContain("token=abc", expandedActual);

        Assert.IsTrue(toolCalls[1].TryGetProperty("command", out _), "The Bash call names its command.");
        Assert.DoesNotContain("should-not-appear", liveGet.Content.GetRawText());

        Assert.AreEqual(CommitA, Assert.ContainsSingle(detail.GetProperty("commits").EnumerateArray().ToArray()).GetProperty("revision").GetString());
        Assert.IsEmpty(detail.GetProperty("test_claims").EnumerateArray().ToArray());
        Assert.StartsWith("nami recognized no test run for 1 of 1 commits.", detail.GetProperty("test_claims_note").GetString());

        // The note comes with the list, also when only the list was asked for.
        using var fields = JsonDocument.Parse($$"""{"session_id":"{{SessionA}}","fields":["test_claims"]}""");
        var asked = await tools.InvokeAsync("sessions_get", fields.RootElement, ProjectScope.DefaultProjectId, context.CancellationToken);
        Assert.AreSequenceEqual(["test_claims", "test_claims_note"],
            asked.Content.GetProperty("session").EnumerateObject().Select(static member => member.Name).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>A call started in the background reports its launch, whatever the tool: an agent as well as a command.</summary>
    [TestMethod]
    public async Task SessionsGet_ACallStartedInTheBackground_SaysSo()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-17T00:00:00Z", CultureInfo.InvariantCulture));
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(clock.GetUtcNow().AddMinutes(-1));
        await store.InsertLogsAsync(
        [
            .. new[] { ("Agent", "true"), ("Bash", "true"), ("Bash", "false") }.Select((call, i) => new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, LogId = $"log-{i}", SessionId = "background", SeverityNumber = 9,
                TimeUnixNano = time + (ulong)i, ObservedTimeUnixNano = time + (ulong)i, EventName = "tool_result",
                Body = "\"claude_code.tool_result\"", ServiceName = "claude-code", ResourceJson = """{"service.name":"claude-code"}""",
                AttributesJson = $$"""{"tool_use_id":"toolu_{{i}}","tool_name":"{{call.Item1}}","success":true,"tool_input":"{\"run_in_background\":{{call.Item2}}}"}"""
            })
        ], context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        using var input = JsonDocument.Parse("""{"session_id":"background","fields":["tool_calls"]}""");

        var answer = await new NamiToolService(store).InvokeAsync("sessions_get", input.RootElement,
            ProjectScope.DefaultProjectId, context.CancellationToken);

        Assert.IsFalse(answer.IsError, answer.Content.GetRawText());
        Assert.AreSequenceEqual([true, true, false], answer.Content.GetProperty("session").GetProperty("tool_calls").EnumerateArray()
            .Select(static call => call.TryGetProperty("run_in_background", out var flag) && flag.GetBoolean()).ToArray());
    }

    [TestMethod]
    public async Task LiveSqlAndFrozenSnapshot_SessionTools_MatchByteForByte_IncludingClaimEvidenceAndToolCallPaging()
    {
        var path = Path.Combine(TempDir, "sessions-parity.duckdb");
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-17T00:00:00Z", CultureInfo.InvariantCulture));
        await using var store = new DuckDbStore(path, timeProvider: clock);

        // Ingest the scrubbed signed-in capture plus a planted foreground passing test run on s1.
        var capture = ClaudeCodeCapture.SignedIn();
        var plantedPass = ClaudeCodeCapture.PlantRun(capture, "toolu_01FIXTURE000000000000004",
            new PlantedRun("./eng/build.sh Check --Configuration Release", true, TimeSpan.FromSeconds(2), 101,
                "toolu_01PLANTED0000000000101"));
        var bodies = capture.Append(plantedPass).ToArray();
        foreach (var body in bodies.Where(static b => b.Signal == "logs"))
        {
            var request = ExportLogsServiceRequest.Parser.ParseFrom(body.Payload);
            var batch = OtlpConverter.ConvertLogs(request, clock);
            var rows = IngestionStorageMapper.ToLogStorageRows(batch);
            await store.InsertLogsAsync(rows, context.CancellationToken);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        var tools = new NamiToolService(store);

        string[] calls =
        [
            """sessions_search|{"since":"2026-12-11T21:30:00Z"}""",
            """sessions_search|{"since":"2026-12-11T21:30:00Z","agent_name":"fixture-builder"}""",
            """sessions_search|{"since":"2026-12-11T21:30:00Z","agent_name":"nonexistent-agent"}""",
            """sessions_search|{"since":"2026-12-11T21:30:00Z","session_id":"00000000-0000-4000-8000-000000000009"}""",
            """sessions_get|{"session_id":"00000000-0000-4000-8000-000000000009"}""",
            """sessions_get|{"session_id":"00000000-0000-4000-8000-000000000015"}""",
            """sessions_get|{"session_id":"00000000-0000-4000-8000-000000000027"}""",
            """sessions_get|{"session_id":"00000000-0000-4000-8000-0000000000ff"}"""
        ];

        string? snapshotId = null;
        Nami.Collector.Storage.TelemetrySnapshot? frozen = null;
        foreach (var spec in calls)
        {
            var split = spec.IndexOf('|');
            var tool = spec[..split];
            var rawInput = JsonNode.Parse(spec[(split + 1)..])!.AsObject();
            if (snapshotId is not null) rawInput["snapshot_id"] = snapshotId;
            using var doc = JsonDocument.Parse(rawInput.ToJsonString());

            var live = await tools.InvokeAsync(tool, doc.RootElement, ProjectScope.DefaultProjectId,
                context.CancellationToken);
            if (snapshotId is null)
            {
                Assert.IsFalse(live.IsError, live.Content.GetRawText());
                snapshotId = live.Content.GetProperty("snapshot_id").GetString()!;
                frozen = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, snapshotId,
                    context.CancellationToken);
            }

            Assert.IsNotNull(frozen);
            var fromFrozen = ToolOracle.Run(tool, frozen, doc.RootElement);
            Assert.AreEqual(live.IsError, fromFrozen.IsError, spec);
            Assert.AreEqual(live.Content.GetRawText(), fromFrozen.Content.GetRawText(),
                "Live SQL and frozen snapshot must match byte-for-byte for " + spec);
        }

        // s1's own run before its commit and the planted one after it are the evidence of its claim.
        using (var getS1 = JsonDocument.Parse("""{"session_id":"00000000-0000-4000-8000-000000000009"}"""))
        {
            var s1 = await tools.InvokeAsync("sessions_get", getS1.RootElement, ProjectScope.DefaultProjectId,
                context.CancellationToken);
            Assert.IsFalse(s1.IsError, s1.Content.GetRawText());
            var claim = Assert.ContainsSingle(s1.Content.GetProperty("session").GetProperty("test_claims")
                .EnumerateArray().ToArray());
            Assert.AreEqual("c0ffee0000000000000000000000000000000001", claim.GetProperty("commit").GetString());
            Assert.AreEqual("passed", claim.GetProperty("status").GetString());
            var evidence = claim.GetProperty("evidence").EnumerateArray().ToArray();
            Assert.AreSequenceEqual(["toolu_01FIXTURE000000000000004", "toolu_01PLANTED0000000000101"],
                evidence.Select(static run => run.GetProperty("tool_use_id").GetString()).ToArray());
            Assert.IsTrue(evidence[1].GetProperty("success").GetBoolean());
            Assert.IsFalse(s1.Content.GetProperty("session").TryGetProperty("test_claims_note", out _), "Every commit has a claim.");
        }

        // Verify multi-page tool_calls cursor pagination on s2 under 1024-byte budget when projecting tool_calls.
        var pageInput = new JsonObject
        {
            ["session_id"] = "00000000-0000-4000-8000-000000000015",
            ["fields"] = new JsonArray("session_id", "tool_calls"),
            ["max_bytes"] = 1024
        };
        var collectedToolNames = new List<string>();
        var pages = 0;
        while (true)
        {
            using var doc = JsonDocument.Parse(pageInput.ToJsonString());
            var page = await tools.InvokeAsync("sessions_get", doc.RootElement, ProjectScope.DefaultProjectId,
                context.CancellationToken);
            Assert.IsFalse(page.IsError, page.Content.GetRawText());
            Assert.IsLessThanOrEqualTo(1024, Encoding.UTF8.GetByteCount(page.Content.GetRawText()));
            pages++;
            collectedToolNames.AddRange(page.Content.GetProperty("session").GetProperty("tool_calls").EnumerateArray()
                .Select(static item => item.GetProperty("tool_name").GetString()!));
            if (!page.Content.TryGetProperty("next_cursor", out var cursor)) break;
            Assert.IsTrue(page.Content.GetProperty("freshness").GetProperty("truncated").GetBoolean());
            pageInput["cursor"] = cursor.GetString();
        }

        Assert.IsGreaterThan(1, pages, "10 tool calls must span multiple 1024-byte pages.");
        Assert.AreSequenceEqual(
            ["Agent", "Read", "Read", "Read", "Read", "Edit", "Edit", "Edit", "Bash", "Bash"],
            collectedToolNames.ToArray());
    }
}
