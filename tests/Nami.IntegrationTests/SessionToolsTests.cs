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
///     strict exact gate-command grammar and shell-bypass refusal, git commit subcommand detection,
///     cross-session fail-closed contradiction with span/tool_use evidence, pre-stage credential &amp; schema safety,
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
    private const string SessionB = "00000000-0000-4000-8000-0000000000b2";
    private const string SpanIdA = "fade000000000001";
    private const string SpanIdB = "fade000000000002";
    private const string SyntheticToken = "gh" + "p_" + "SYNTHETICsyntheticSYNTHETIC0123456789";

    private string TempDir =>
        context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");

    [TestMethod]
    [DataRow("./eng/test.sh", true, DisplayName = "Exact test.sh")]
    [DataRow("./eng/test.sh --configuration Release", true, DisplayName = "Exact test.sh Release")]
    [DataRow("./eng/test.sh --configuration Debug", true, DisplayName = "Exact test.sh Debug")]
    [DataRow("./eng/build.sh Check --Configuration Release", true, DisplayName = "Exact build.sh Check Release")]
    [DataRow("./eng/build.sh Check --Configuration Debug", true, DisplayName = "Exact build.sh Check Debug")]
    [DataRow("heavy ./eng/build.sh Check --Configuration Release", true, DisplayName = "heavy-wrapped build.sh Check")]
    [DataRow("heavy ./eng/test.sh", true, DisplayName = "heavy-wrapped test.sh")]
    [DataRow("./eng/build.sh Publish --Configuration Release", true, DisplayName = "Exact build.sh Publish")]
    [DataRow("./eng/test.sh 2>&1 | tail -n 5", false, DisplayName = "Piped test.sh")]
    [DataRow("./eng/test.sh && echo done", false, DisplayName = "Chained with &&")]
    [DataRow("./eng/test.sh; echo done", false, DisplayName = "Chained with semicolon")]
    [DataRow("./eng/test.sh || true", false, DisplayName = "Masked with || true")]
    [DataRow("./eng/test.sh --suite Unit", false, DisplayName = "Narrowed --suite")]
    [DataRow("./eng/test.sh --filter Foo", false, DisplayName = "Narrowed --filter")]
    [DataRow("./eng/test.sh --lane m2-acceptance", false, DisplayName = "Single lane only")]
    [DataRow("./eng/test.sh -c Release", false, DisplayName = "Unsupported -c on test.sh")]
    [DataRow("./eng/test.sh --verbosity quiet", false, DisplayName = "Unsupported --verbosity on test.sh")]
    [DataRow("./eng/test.sh --configuration {Release,--status,current}", false, DisplayName = "Brace expansion bypass on test.sh")]
    [DataRow("./eng/test.sh --configuration Release${IFS}--suite${IFS}Unit", false, DisplayName = "IFS expansion bypass on test.sh")]
    [DataRow("./eng/build.sh Check --Configuration {Release,--skip}", false, DisplayName = "Brace expansion bypass on build.sh")]
    [DataRow("./eng/build.sh Check --Configuration --help", false, DisplayName = "Help flag smuggled as Configuration value")]
    [DataRow("./eng/test.sh --configuration $ARGS", false, DisplayName = "Variable expansion bypass on test.sh")]
    [DataRow("./eng/build.sh Compile --Configuration Release", false, DisplayName = "Compile target is not Check")]
    [DataRow("./eng/build.sh Check --skip Test", false, DisplayName = "Skipped target")]
    [DataRow("$(./eng/test.sh)", false, DisplayName = "Command substitution")]
    [DataRow("./eng/test.sh\necho ok", false, DisplayName = "Multiline script")]
    [DataRow("python3 -m unittest -q", false, DisplayName = "Non-gate command")]
    public void GateCommandGrammar_RecognizesOnlyExactFullGateInvocations(string command, bool expected)
    {
        Assert.AreEqual(expected, SessionClaimCheck.IsExactGateCommand(command), command);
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

    [TestMethod]
    public void ClaimCheck_MultiCommitPreCommitAndCrossSessionContradiction_EnforcesOrderingAndFailClosedTies()
    {
        SessionClaimCheck.ObservedCommit[] commits =
        [
            new(CommitA, 1_000_000_000UL, true, 10, "log-commit-a"),
            new(CommitB, 5_000_000_000UL, true, 20, "log-commit-b")
        ];
        SessionClaimCheck.ObservedGateRun[] ownRuns =
        [
            // Pre-commit run WITHOUT ExplicitRevision: excluded.
            new(SessionA, "toolu_pre", null, SpanIdA, "./eng/test.sh", true, 500_000_000UL, true, 5, "log-pre", null),
            // Pre-commit run WITH ExplicitRevision (5a): still excluded because it ran before CommitB.
            new(SessionA, "toolu_pre_b", null, SpanIdA, "./eng/test.sh", true, 4_000_000_000UL, true, 15, "log-pre-b", CommitB),
            // Passing run at CommitA.
            new(SessionA, "toolu_pass_a", null, SpanIdA, "./eng/build.sh Check --Configuration Release", true,
                2_000_000_000UL, true, 12, "log-pass-a", null),
        ];
        SessionClaimCheck.ObservedGateRun[] externalRuns =
        [
            // Another session later ran the gate at CommitA and failed: contradicts CommitA.
            new(SessionB, "toolu_fail_a", null, SpanIdB, "./eng/test.sh", false,
                3_000_000_000UL, true, 4, "log-fail-a", CommitA)
        ];

        var claims = SessionClaimCheck.Evaluate(SessionA, commits, ownRuns, externalRuns);
        Assert.HasCount(2, claims);

        Assert.AreEqual(CommitA, claims[0].Commit);
        Assert.AreEqual("contradicted", claims[0].Status);
        Assert.HasCount(2, claims[0].Evidence);
        Assert.AreEqual(SessionA, claims[0].Evidence[0].SessionId);
        Assert.AreEqual("toolu_pass_a", claims[0].Evidence[0].ToolUseId);
        Assert.AreEqual(SpanIdA, claims[0].Evidence[0].SpanId);
        Assert.IsTrue(claims[0].Evidence[0].Success);
        Assert.AreEqual(SessionB, claims[0].Evidence[1].SessionId);
        Assert.AreEqual("toolu_fail_a", claims[0].Evidence[1].ToolUseId);
        Assert.AreEqual(SpanIdB, claims[0].Evidence[1].SpanId);
        Assert.IsFalse(claims[0].Evidence[1].Success);

        Assert.AreEqual(CommitB, claims[1].Commit);
        Assert.AreEqual("unverified", claims[1].Status);
        Assert.IsEmpty(claims[1].Evidence);

        // 5c: Cross-session equal-timestamp tie must fail closed (contradicted) even if SessionA has higher sequence,
        // and evidence must sort Success == true before Success == false.
        SessionClaimCheck.ObservedCommit[] tieCommits = [new(CommitA, 1_000_000_000UL, true, 1, "log-c")];
        SessionClaimCheck.ObservedGateRun[] tieOwn =
        [
            new(SessionA, "toolu_tie_pass", null, SpanIdA, "./eng/test.sh", true, 2_000_000_000UL, true, 999, "log-z", CommitA)
        ];
        SessionClaimCheck.ObservedGateRun[] tieExt =
        [
            new(SessionB, "toolu_tie_fail", null, SpanIdB, "./eng/test.sh", false, 2_000_000_000UL, true, 1, "log-a", CommitA)
        ];
        var tieClaims = SessionClaimCheck.Evaluate(SessionA, tieCommits, tieOwn, tieExt);
        var tieClaim = Assert.ContainsSingle(tieClaims);
        Assert.AreEqual("contradicted", tieClaim.Status);
        Assert.HasCount(2, tieClaim.Evidence);
        Assert.IsTrue(tieClaim.Evidence[0].Success, "Passing run must sort before failing run on cross-session tie.");
        Assert.IsFalse(tieClaim.Evidence[1].Success);
    }

    [TestMethod]
    public async Task SessionTools_PreStageCredentialsLongToolUseIdsAndExtremeNumbers_StaySchemaValidAndDeterministic()
    {
        var path = Path.Combine(TempDir, "sessions-hardening.duckdb");
        var now = DateTimeOffset.Parse("2026-12-15T00:00:00Z", CultureInfo.InvariantCulture);
        var clock = new FakeTimeProvider(now);
        await using var store = new DuckDbStore(path, timeProvider: clock);

        var t0 = TestData.Nanos(now.AddMinutes(-10));
        var t1 = TestData.Nanos(now.AddMinutes(-9));
        var t2 = TestData.Nanos(now.AddMinutes(-8));
        var oversizedToolUseId = new string('x', 300);
        // 254 chars (<= 256 before redaction) that expands past 256 chars once "token=abc" becomes "token=[REDACTED]".
        var expandingToolUseId = new string('a', 245) + "token=abc";

        // Seed rows directly into DuckDB (mirroring pre-stage rows) covering:
        // - pre-stage credential in session_id (must sanitize to valid Common.SessionId "REDACTED" without crashing)
        // - equal-timestamp logs with different gen_ai.agent.name (deterministic LogId tie-break)
        // - extreme double (1e30) & negative double (-1e30) & huge int sums (clamped to MaxSafeJsonInteger)
        // - oversized and redaction-expanded tool_use_id (capped <= 256 chars)
        // - non-Bash tool with tool_parameters.full_command (must NOT appear in tool_calls[].command)
        // - commit revision in ResourceJson + cross-session failing gate run with credential session_id & ResourceJson revision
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
            },
            // External failing gate run from pre-stage credential session_id with revision in ResourceJson.
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, LogId = "log-ext-fail",
                SessionId = SyntheticToken, TimeUnixNano = t2, ObservedTimeUnixNano = t2, SeverityNumber = 9,
                EventName = "tool_result", Body = "\"claude_code.tool_result\"", ServiceName = "claude-code",
                AttributesJson = """{"tool_use_id":"toolu_ext_fail","tool_name":"Bash","success":false,"event.sequence":{"type":"int","value":"3"},"tool_parameters":"{\"full_command\":\"./eng/test.sh --configuration Release\"}"}""",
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

        var claim = Assert.ContainsSingle(detail.GetProperty("test_claims").EnumerateArray().ToArray());
        Assert.AreEqual(CommitA, claim.GetProperty("commit").GetString());
        Assert.AreEqual("contradicted", claim.GetProperty("status").GetString());
        var evidence = Assert.ContainsSingle(claim.GetProperty("evidence").EnumerateArray().ToArray());
        Assert.AreEqual("REDACTED", evidence.GetProperty("session_id").GetString());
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

        // Ingest the scrubbed signed-in capture plus a planted foreground passing gate run on s1.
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

        // Verify s1's claim check carries verified status and gate evidence.
        using (var getS1 = JsonDocument.Parse("""{"session_id":"00000000-0000-4000-8000-000000000009"}"""))
        {
            var s1 = await tools.InvokeAsync("sessions_get", getS1.RootElement, ProjectScope.DefaultProjectId,
                context.CancellationToken);
            Assert.IsFalse(s1.IsError, s1.Content.GetRawText());
            var claim = Assert.ContainsSingle(s1.Content.GetProperty("session").GetProperty("test_claims")
                .EnumerateArray().ToArray());
            Assert.AreEqual("c0ffee0000000000000000000000000000000001", claim.GetProperty("commit").GetString());
            Assert.AreEqual("verified", claim.GetProperty("status").GetString());
            var evidence = Assert.ContainsSingle(claim.GetProperty("evidence").EnumerateArray().ToArray());
            Assert.AreEqual("toolu_01PLANTED0000000000101", evidence.GetProperty("tool_use_id").GetString());
            Assert.IsTrue(evidence.GetProperty("success").GetBoolean());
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
