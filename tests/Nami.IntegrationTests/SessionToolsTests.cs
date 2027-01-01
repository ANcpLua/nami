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
    [DataRow("dotnet test", ArgumentsDisplayName = "dotnet test")]
    [DataRow("dotnet test --no-restore -c Release", ArgumentsDisplayName = "dotnet test, Release")]
    [DataRow("cargo test --workspace --locked", ArgumentsDisplayName = "cargo test, the workspace")]
    [DataRow("npm test", ArgumentsDisplayName = "npm test")]
    [DataRow("npm run test", ArgumentsDisplayName = "npm run test")]
    [DataRow("bun test", ArgumentsDisplayName = "bun test")]
    [DataRow("bun run test", ArgumentsDisplayName = "bun run test")]
    [DataRow("pytest -q", ArgumentsDisplayName = "pytest")]
    [DataRow("python -m pytest", ArgumentsDisplayName = "python -m pytest")]
    [DataRow("python3 -m unittest -q", ArgumentsDisplayName = "python3 -m unittest")]
    [DataRow("go test ./...", ArgumentsDisplayName = "go test, every package")]
    [DataRow("go test -race ./...", ArgumentsDisplayName = "go test, every package, race detector")]
    [DataRow("./eng/test.sh", ArgumentsDisplayName = "test.sh")]
    [DataRow("./eng/test.sh --configuration Debug", ArgumentsDisplayName = "test.sh Debug")]
    [DataRow("./eng/build.sh Check --Configuration Release", ArgumentsDisplayName = "build.sh Check Release")]
    public void TestCommand_ThatRunsEveryTestAndNothingElse_IsRecognized(string command)
    {
        Assert.IsTrue(SessionClaimCheck.IsTestCommand(command), command);
    }

    [TestMethod]
    [DataRow("dotnet test 2>&1 | tail -n 5", ArgumentsDisplayName = "Piped")]
    [DataRow("dotnet test && echo done", ArgumentsDisplayName = "Chained with &&")]
    [DataRow("dotnet test; echo done", ArgumentsDisplayName = "Chained with semicolon")]
    [DataRow("npm test || true", ArgumentsDisplayName = "Masked with || true")]
    [DataRow("cd shop && npm test", ArgumentsDisplayName = "In another directory")]
    [DataRow("$(dotnet test)", ArgumentsDisplayName = "Command substitution")]
    [DataRow("dotnet test\necho ok", ArgumentsDisplayName = "Multiline script")]
    [DataRow("dotnet test $ARGS", ArgumentsDisplayName = "Variable")]
    [DataRow("./eng/test.sh --configuration Release${IFS}--suite${IFS}Unit", ArgumentsDisplayName = "Variable in a value")]
    [DataRow("./eng/build.sh Check --Configuration {Release,--skip}", ArgumentsDisplayName = "Brace expansion")]
    [DataRow("./eng/build.sh Check --Configuration --help", ArgumentsDisplayName = "Option as a value")]
    [DataRow("dotnet test --filter Name=Order", ArgumentsDisplayName = "dotnet test --filter")]
    [DataRow("dotnet test tests/Orders.Tests", ArgumentsDisplayName = "One project of dotnet test")]
    [DataRow("dotnet test --no-build", ArgumentsDisplayName = "dotnet test on an older build")]
    [DataRow("dotnet test --list-tests", ArgumentsDisplayName = "dotnet test that only lists")]
    [DataRow("cargo test orders", ArgumentsDisplayName = "cargo test by name")]
    [DataRow("cargo test --no-run", ArgumentsDisplayName = "cargo test that only builds")]
    [DataRow("npm test -- orders", ArgumentsDisplayName = "npm test with arguments")]
    [DataRow("npm run test:unit", ArgumentsDisplayName = "Another script of npm")]
    [DataRow("bun test orders.test.ts", ArgumentsDisplayName = "One file of bun test")]
    [DataRow("pytest tests/test_orders.py", ArgumentsDisplayName = "One file of pytest")]
    [DataRow("python3 -m unittest tests.test_orders", ArgumentsDisplayName = "One module of unittest")]
    [DataRow("go test", ArgumentsDisplayName = "go test, one package")]
    [DataRow("go test ./... -run Order", ArgumentsDisplayName = "go test -run")]
    [DataRow("./eng/test.sh --suite Unit", ArgumentsDisplayName = "One suite of test.sh")]
    [DataRow("./eng/build.sh Compile --Configuration Release", ArgumentsDisplayName = "build.sh Compile")]
    [DataRow("./eng/build.sh Check --skip Test", ArgumentsDisplayName = "build.sh with a skipped target")]
    [DataRow("./eng/build.sh Publish", ArgumentsDisplayName = "build.sh Publish, which may run no test elsewhere")]
    [DataRow("dotnet build", ArgumentsDisplayName = "No test command")]
    [DataRow("", ArgumentsDisplayName = "Nothing")]
    public void TestCommand_ThatRunsLessOrMore_IsNotRecognized(string command)
    {
        Assert.IsFalse(SessionClaimCheck.IsTestCommand(command), command);
    }

    [TestMethod]
    [DataRow("git status", true, ArgumentsDisplayName = "git status: only reads or commits")]
    [DataRow("git add -A && git commit -m \"$(cat <<'EOF'\nFix the total\n\nCo-Authored-By: A <a@b.c>\nEOF\n)\"", true, ArgumentsDisplayName = "The commit Claude Code writes: only reads or commits")]
    [DataRow("git commit -am \"a > b\" && git log --oneline -1", true, ArgumentsDisplayName = "A quoted > is text: only reads or commits")]
    [DataRow("git diff | head -n 20", true, ArgumentsDisplayName = "Reading through a pipe: only reads or commits")]
    [DataRow("git commit -m \"$(cat <<'EOF'\nUse `Total`\nEOF\n)\" 2>&1 | tail -n 3", true, ArgumentsDisplayName = "A backtick in the text, errors into the pipe: only reads or commits")]
    [DataRow("git commit -m \"$(cat <<'EOF'\nSay \"hello\" and `code`\nEOF\n)\"", true, ArgumentsDisplayName = "Double quotes and backticks inside single-quoted heredoc: only reads or commits")]
    [DataRow("git commit -m \"$(cat <<'EOF'\nmsg\nEOF\n)\" && echo `touch dirty.txt`", false, ArgumentsDisplayName = "Backtick command substitution outside single-quoted heredoc: changes files")]
    [DataRow("git commit -m \"$(cat <<'EOF' && `touch dirty.txt`\nmsg\nEOF\n)\"", false, ArgumentsDisplayName = "Extra shell command on heredoc opener line: changes files")]
    [DataRow("git commit -m \"$(cat <<'EOF'\nmsg\nEOF\n; touch dirty.txt)\"", false, ArgumentsDisplayName = "Trailing command after heredoc delimiter inside $(): changes files")]
    [DataRow("git commit -m \"$(cat <<'EOF'\nunterminated `touch dirty.txt`", false, ArgumentsDisplayName = "Unterminated single-quoted heredoc with backticks: changes files")]
    [DataRow("$(cat <<'EOF'\nrm\nEOF\n) git status", false, ArgumentsDisplayName = "Heredoc in command-name position before git status: changes files")]
    [DataRow("git checkout -b fix && git status # what's changed", true, ArgumentsDisplayName = "A new branch and a comment: only reads or commits")]
    [DataRow("git diff > change.patch", false, ArgumentsDisplayName = "Output into a file: changes files")]
    [DataRow("git commit -am \"Apply `npm run format`\"", false, ArgumentsDisplayName = "A backtick the shell runs: changes files")]
    [DataRow("git status # what's changed\nnpm run format", false, ArgumentsDisplayName = "A command after a comment with an apostrophe: changes files")]
    [DataRow("cat <(npm run format)", false, ArgumentsDisplayName = "A process substitution: changes files")]
    [DataRow("git commit -m \"$(cat <<EOF\n$(npm run format)\nEOF\n)\"", false, ArgumentsDisplayName = "A command in a text the shell expands: changes files")]
    [DataRow("git checkout main", false, ArgumentsDisplayName = "git checkout: changes files")]
    [DataRow("git -C ../other commit -m x", false, ArgumentsDisplayName = "Another directory: changes files")]
    [DataRow("cd ../other && git commit -m x", false, ArgumentsDisplayName = "cd before the commit: changes files")]
    [DataRow("git commit -m \"$(./version.sh)\"", false, ArgumentsDisplayName = "A command inside the message: changes files")]
    [DataRow("sed -i s/a/b/ Order.cs", false, ArgumentsDisplayName = "sed -i: changes files")]
    [DataRow("dotnet format && git commit -am x", false, ArgumentsDisplayName = "A formatter before the commit: changes files")]
    public void OnlyReadsOrCommits_KnowsWhatLeavesTheFilesAlone(string command, bool expected)
    {
        Assert.AreEqual(expected, SessionClaimCheck.OnlyReadsOrCommits(command), command);
    }

    [TestMethod]
    [DataRow("git commit -m \"Fix bug\"", true, ArgumentsDisplayName = "Plain git commit: is a commit")]
    [DataRow("git commit -am \"Fix add\n\nCo-Authored-By: A\"", true, ArgumentsDisplayName = "Multiline quoted git commit: is a commit")]
    [DataRow("git -C /repo -c user.name=nami --no-pager commit -m \"msg\"", true, ArgumentsDisplayName = "git with global flags before commit: is a commit")]
    [DataRow("cd /repo && GIT_AUTHOR_NAME=bot git commit -m \"msg\"", true, ArgumentsDisplayName = "Chained cd and env var before git commit: is a commit")]
    [DataRow("env -u GIT_DIR FOO=1 /usr/bin/git commit --amend --no-edit", true, ArgumentsDisplayName = "env-wrapped git commit: is a commit")]
    [DataRow("git show commit_helper.cs", false, ArgumentsDisplayName = "git show mentioning commit in path: not a commit")]
    [DataRow("git log --grep=commit", false, ArgumentsDisplayName = "git log searching commit: not a commit")]
    [DataRow("git diff commit.txt", false, ArgumentsDisplayName = "git diff mentioning commit: not a commit")]
    [DataRow("echo \"git commit -m fake\"", false, ArgumentsDisplayName = "Quoted echo of git commit: not a commit")]
    [DataRow("git commit-tree abc123", false, ArgumentsDisplayName = "git commit-tree: not a commit")]
    public void GitCommitCommand_MatchesOnlyActualGitCommitSubcommand(string command, bool expected)
    {
        Assert.AreEqual(expected, ClaudeCodeSessionAnalyzer.IsGitCommitCommand(command), command);
    }

    /// <summary>
    ///     Each session is one line: its calls in order, <c>+</c> or <c>-</c> for a command that succeeded or failed,
    ///     <c>A</c> and <c>B</c> for a commit. The expectation names each claim and the runs it rests on.
    /// </summary>
    [TestMethod]
    [DataRow("Edit, +dotnet test, A", "A passed +", ArgumentsDisplayName = "Tested, then committed: A passed +")]
    [DataRow("Edit, A, +dotnet test", "A passed +", ArgumentsDisplayName = "Committed, then tested: A passed +")]
    [DataRow("Edit, -dotnet test, A", "A failed -", ArgumentsDisplayName = "Committed although the tests failed: A failed -")]
    [DataRow("Edit, -dotnet test, Read, +dotnet test, A", "A passed -+", ArgumentsDisplayName = "The last run decides: A passed -+")]
    [DataRow("Edit, +dotnet test, A, -dotnet test", "A failed +-", ArgumentsDisplayName = "The last run decides after the commit: A failed +-")]
    [DataRow("Edit, -dotnet test, Edit, +dotnet test, A", "A passed +", ArgumentsDisplayName = "A run before the repair is not about the commit: A passed +")]
    [DataRow("Edit, +dotnet test, A, Edit, -dotnet test", "A passed +", ArgumentsDisplayName = "A failing test for the next change is not about the commit: A passed +")]
    [DataRow("Edit, A, Edit, +dotnet test, B", "B passed +; 1 of 2", ArgumentsDisplayName = "The next commit's run is not the previous one's: B passed +, 1 of 2")]
    [DataRow("Edit, +dotnet test, A, B", "B passed +; 1 of 2", ArgumentsDisplayName = "Two commits out of the same files: the last one has the run: B passed +, 1 of 2")]
    [DataRow("Edit, +dotnet test, +git status, Read, TaskUpdate, +git add -A, A, +git push", "A passed +", ArgumentsDisplayName = "Reading changes nothing: A passed +")]
    [DataRow("Edit, +dotnet test, Agent, A", "A passed +", ArgumentsDisplayName = "An agent whose own calls changed nothing: A passed +")]
    [DataRow("Edit, +heavy dotnet test, A", "A passed +", ArgumentsDisplayName = "A heavy-prefixed run counts: A passed +")]
    [DataRow("Edit, +dotnet test, -heavy dotnet test, A", "1 of 1", ArgumentsDisplayName = "heavy failed, perhaps without a turn: 1 of 1")]
    [DataRow("Edit, +heavy dotnet test, A, -heavy dotnet test", "1 of 1", ArgumentsDisplayName = "heavy failed after the commit: 1 of 1")]
    [DataRow("Edit, A, -heavy dotnet test, +heavy dotnet test", "A passed +", ArgumentsDisplayName = "heavy got its turn the second time: A passed +")]
    [DataRow("Edit, +npm test, -git commit -am x, A", "1 of 1", ArgumentsDisplayName = "A hook may have rewritten the files and refused the commit: 1 of 1")]
    [DataRow("Edit, +npm test, +git commit -am x 2>&1 | tail -n 5, A", "1 of 1", ArgumentsDisplayName = "The same behind a pipe, which succeeds: 1 of 1")]
    [DataRow("Edit, +dotnet test, Edit, A", "1 of 1", ArgumentsDisplayName = "Changed after the run: 1 of 1")]
    [DataRow("Edit, +dotnet test, +sed -i s/a/b/ Order.cs, A", "1 of 1", ArgumentsDisplayName = "Perhaps changed by a command: 1 of 1")]
    [DataRow("Edit, +dotnet test, mcp__editor__apply, A", "1 of 1", ArgumentsDisplayName = "Perhaps changed by an unknown tool: 1 of 1")]
    [DataRow("Edit, +make check, A", "1 of 1", ArgumentsDisplayName = "A test command nami does not know: 1 of 1")]
    [DataRow("Edit, -make check, A", "1 of 1", ArgumentsDisplayName = "An unknown command that failed: 1 of 1")]
    [DataRow("Edit, A", "1 of 1", ArgumentsDisplayName = "No test run: 1 of 1")]
    [DataRow("Edit, +dotnet test", "", ArgumentsDisplayName = "No commit: no claim")]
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
    [DataRow(119_000d, null, null, 1, ArgumentsDisplayName = "119 s, no timeout, ended within two minutes: counts")]
    [DataRow(120_004d, null, null, 0, ArgumentsDisplayName = "120.004 s, no timeout, two minutes were up: does not count")]
    [DataRow(3_106d, 3_000d, null, 0, ArgumentsDisplayName = "3.106 s, timeout 3 s, the timeout was up: does not count")]
    [DataRow(400_000d, 600_000d, null, 1, ArgumentsDisplayName = "400 s, timeout 600 s, ended within it: counts")]
    [DataRow(600_010d, 1_200_000d, null, 0, ArgumentsDisplayName = "600.01 s, timeout 1200 s, ten minutes are the most: does not count")]
    [DataRow(180_020d, 600_000d, "tester", 0, ArgumentsDisplayName = "180.02 s, subagent, three minutes are the most: does not count")]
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
    [DataRow(3000, 0, ArgumentsDisplayName = "timeout 3000 ms, run of 3106 ms, the timeout was up: does not count")]
    [DataRow(4000, 1, ArgumentsDisplayName = "timeout 4000 ms, run of 3106 ms, ended in time: counts")]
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
            var batch = OtlpConverter.ConvertLogs(request, TestData.Nanos(clock.GetUtcNow()));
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

    /// <summary>An empty project has neither logs nor traces observed, so sessions_search reports both as unobserved.</summary>
    [TestMethod]
    public async Task SessionsSearch_EmptyProject_ReportsBothLogsAndTracesUnobserved()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        var result = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot, "{}", context.CancellationToken);

        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        var unobserved = result.Content.GetProperty("freshness").GetProperty("unobserved_signals")
            .EnumerateArray().Select(static s => s.GetString()).ToArray();
        Assert.AreSequenceEqual(["logs", "traces"], unobserved);
    }

    /// <summary>A per-call git_commit_id in tool_parameters wins over a static startup vcs.ref.head.revision resource attribute.</summary>
    [TestMethod]
    public async Task SessionsGet_PrefersPerCallGitCommitIdOverStaticResourceRevision()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var t0 = TestData.Nanos(TestData.s_now.AddMinutes(-2));
        await store.InsertLogsAsync(
        [
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                LogId = "log-commit-override",
                SessionId = SessionA,
                TimeUnixNano = t0,
                ObservedTimeUnixNano = t0,
                ReceivedTimeUnixNano = t0,
                SeverityNumber = 9,
                EventName = "tool_result",
                Body = "\"claude_code.tool_result\"",
                ServiceName = "claude-code",
                AttributesJson = $$"""{"tool_use_id":"toolu_commit_override","tool_name":"Bash","success":true,"event.sequence":{"type":"int","value":"1"},"tool_parameters":"{\"full_command\":\"git commit -m \\\"fix\\\"\",\"git_commit_id\":\"{{CommitB}}\"}"}""",
                ResourceJson = $$"""{"service.name":"claude-code","vcs.ref.head.revision":"{{CommitA}}"}"""
            }
        ], context.CancellationToken);

        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);
        var result = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot, $$"""{"session_id":"{{SessionA}}"}""", context.CancellationToken);

        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        var commit = Assert.ContainsSingle(result.Content.GetProperty("session").GetProperty("commits").EnumerateArray().ToArray());
        Assert.AreEqual(CommitB, commit.GetProperty("revision").GetString());
    }
}
