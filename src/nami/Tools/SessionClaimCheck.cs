using System.Buffers;
using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Text;
using Nami.Api.Contracts.Tools;
using ObservedToolResult = Nami.Tools.ClaudeCodeSessionAnalyzer.ObservedToolResult;

namespace Nami.Tools;

/// <summary>
///     What the test runs of a session say about its commits. A run counts for a commit when the session did nothing
///     between the two that could have changed files, whichever came first: agents test, then commit, and a run after
///     a commit is as often one of the next change. Everything nami does not know counts as a change, and a commit
///     without a run has no claim, because nami not knowing a command is no finding about the commit.
/// </summary>
internal static class SessionClaimCheck
{
    private const string Passed = "passed";
    private const string Failed = "failed";
    private const int MostEvidence = 10;

    // With one of these the success of the call is no longer the exit status of one command that was read as written.
    private static readonly SearchValues<char> s_shellChars = SearchValues.Create("|&;<>`\r\n${}()#'\"*?[]~!\\");

    private static readonly string[] s_configuration = ["--configuration", "-c"];

    // The calls of a subagent are calls of the session as well, so the call that started it changes nothing itself.
    private static readonly FrozenSet<string> s_readingTools = FrozenSet.Create(StringComparer.Ordinal,
        ["Agent", "Read", "Grep", "Glob", "TodoWrite", "TaskCreate", "TaskUpdate", "TaskGet", "TaskList"]);

    private static readonly FrozenSet<string> s_readingCommands = FrozenSet.Create(StringComparer.Ordinal,
        ["cat", "echo", "grep", "head", "ls", "pwd", "rg", "tail", "wc"]);

    private static readonly FrozenSet<string> s_gitCommands = FrozenSet.Create(StringComparer.Ordinal,
        ["add", "commit", "diff", "fetch", "log", "push", "rev-parse", "show", "status"]);

    /// <summary>
    ///     The claims in the order of the commits, and one sentence that counts the commits without one; null when there
    ///     are none.
    /// </summary>
    /// <param name="calls">The tool calls of the session in the order in which they ended.</param>
    internal static (IReadOnlyList<TestClaim> Claims, string? Note) Evaluate(IReadOnlyList<ObservedToolResult> calls)
    {
        var claims = new OrderedDictionary<string, TestClaim?>(StringComparer.Ordinal);
        var runs = new List<ObservedToolResult>();
        ObservedToolResult? commit = null;
        var changedAt = 0UL;
        foreach (var call in calls)
        {
            if (call is { IsCommit: true, ExplicitRevision: { } revision }) claims.TryAdd(revision, null);
            // A change that ended while the tests or the commit ran leaves open which files they saw.
            var sawOneState = StartOf(call) >= changedAt;
            if (IsTestRun(call, out var decided))
            {
                // How this one ended nobody knows, so an earlier one no longer says how the last one did.
                if (!decided) runs.Clear();
                else if (sawOneState) runs.Add(call);
            }
            else if (!LeavesFilesAlone(call))
            {
                Settle(StartOf(call));
                changedAt = call.TimeUnixNano;
            }
            else if (call.IsCommit)
            {
                commit = sawOneState ? call : null;
            }
        }

        Settle(ulong.MaxValue);
        TestClaim[] settled = [.. claims.Values.OfType<TestClaim>()];
        var missing = claims.Count - settled.Length;
        return (settled, missing == 0
            ? null
            : string.Create(CultureInfo.InvariantCulture,
                $"nami recognized no test run for {missing} of {claims.Count} commits. That says nothing about the commits: tool_calls lists what ran."));

        // The files change from here on, or the session is over: what ended since the last change belongs to its last commit.
        void Settle(ulong changeStarted)
        {
            if (commit is { ExplicitRevision: { } revision } && commit.TimeUnixNano <= changeStarted && claims[revision] is null)
            {
                TestRun[] evidence =
                [
                    .. runs.Where(run => run.SubagentId == commit.SubagentId && run.TimeUnixNano <= changeStarted)
                        .TakeLast(MostEvidence).Select(Evidence)
                ];
                if (evidence is [.., var last])
                    claims[revision] = new TestClaim { Commit = revision, Status = last.Success ? Passed : Failed, Evidence = evidence };
            }

            commit = null;
            runs.Clear();
        }
    }

    /// <summary>
    ///     A command that runs the tests and nothing else, and all of them as far as its words say, so that its exit
    ///     status is their outcome.
    /// </summary>
    internal static bool IsTestCommand(string? command)
    {
        if (command is null || command.AsSpan().ContainsAny(s_shellChars)) return false;
        return command.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries) switch
        {
            ["dotnet", "test", .. var rest] => HasOnly(rest, s_configuration, "--no-restore", "--nologo"),
            ["cargo", "test", .. var rest] => HasOnly(rest, [], "--workspace", "--all-features", "--release", "--locked",
                "--no-fail-fast", "--quiet", "-q"),
            ["npm" or "bun", "test"] or ["npm" or "bun", "run", "test"] => true,
            ["pytest", .. var rest] => HasOnly(rest, [], "-q", "-v", "-x"),
            ["python" or "python3", "-m", "pytest" or "unittest", .. var rest] => HasOnly(rest, [], "-q", "-v"),
            ["go", "test", .. var rest] => rest.Contains("./...") && HasOnly(rest, [], "./...", "-race", "-v", "-count=1"),
            ["./eng/test.sh", .. var rest] => HasOnly(rest, ["--configuration"]),
            ["./eng/build.sh", "Check", .. var rest] => HasOnly(rest, ["--Configuration", .. s_configuration]),
            _ => false
        };
    }

    private static bool HasOnly(ReadOnlySpan<string> words, string[] configuration, params ReadOnlySpan<string> flags)
    {
        while (words is [var word, .. var rest])
        {
            if (flags.Contains(word)) words = rest;
            else if (configuration.Contains(word) && rest is ["Release" or "Debug", .. var after]) words = after;
            else return false;
        }

        return true;
    }

    // heavy waits for its turn on a shared machine and passes the status on, except for its own when no turn came.
    private static bool IsTestRun(ObservedToolResult call, out bool decided)
    {
        decided = false;
        if (call is not { ToolName: "Bash", Command: { } command }) return false;
        var queued = command.StartsWith("heavy ", StringComparison.Ordinal);
        if (!IsTestCommand(queued ? command[6..] : command)) return false;
        decided = Ended(call) && (call.Success || !queued);
        return true;
    }

    // A command in the background reports its launch: success, whatever becomes of it. So does one that Claude Code moves
    // there when its time is up, and only the time says so (measured with 2.1.354 on 2026-12-22). By its documentation that
    // is after two minutes unless the call names another time, ten at most, and three for a subagent in the background.
    private static bool Ended(ObservedToolResult call) =>
        !call.RunInBackground &&
        double.IsFinite(call.DurationMs) &&
        call.DurationMs < Math.Min(call.TimeoutMs ?? 120_000, call.SubagentId is null ? 600_000 : 180_000);

    // A git commit that recorded none may have been stopped by a hook that rewrote the files; behind a pipe it succeeds.
    private static bool LeavesFilesAlone(ObservedToolResult call) => call.ToolName == "Bash"
        ? call.Command is { } command && !call.RunInBackground && OnlyReadsOrCommits(command) &&
          (call.IsCommit || !ClaudeCodeSessionAnalyzer.IsGitCommitCommand(command))
        : s_readingTools.Contains(call.ToolName);

    internal static bool OnlyReadsOrCommits(string command)
    {
        // A substitution runs a command of its own. Only complete single-quoted `$(cat <<'TAG'\n...\nTAG\n)`
        // commit-message heredocs (as Claude Code writes them) hold literal text where backticks are harmless;
        // stripping each complete heredoc before checking `$(` and backticks prevents command substitutions
        // outside the heredoc from bypassing the check.
        var stripped = StripSingleQuotedCatHeredocs(command);
        if (stripped.Contains("$(", StringComparison.Ordinal) || stripped.Contains('`'))
            return false;

        return ClaudeCodeSessionAnalyzer.SplitShellSegments(stripped).TrueForAll(static words =>
            !words.Contains(ClaudeCodeSessionAnalyzer.OutsideTheWords) && CollectionsMarshal.AsSpan(words) switch
            {
                ["git", "checkout", "-b", _] or ["git", "switch", "-c", _] => true,
                ["git", var git, ..] => s_gitCommands.Contains(git),
                [var name, ..] => s_readingCommands.Contains(name),
                [] => true
            });
    }

    private static string StripSingleQuotedCatHeredocs(string command)
    {
        const string Prefix = "$(cat <<'";
        var start = command.IndexOf(Prefix, StringComparison.Ordinal);
        if (start < 0) return command;

        var builder = new StringBuilder(command.Length);
        var pos = 0;
        while (start >= 0)
        {
            if (TryMatchSingleQuotedCatHeredoc(command, start, out var end))
            {
                builder.Append(command, pos, start - pos);
                builder.Append("HEREDOC");
                pos = end;
                start = command.IndexOf(Prefix, pos, StringComparison.Ordinal);
            }
            else
            {
                var next = start + Prefix.Length;
                builder.Append(command, pos, next - pos);
                pos = next;
                start = command.IndexOf(Prefix, pos, StringComparison.Ordinal);
            }
        }

        builder.Append(command, pos, command.Length - pos);
        return builder.ToString();
    }

    private static bool TryMatchSingleQuotedCatHeredoc(string command, int start, out int end)
    {
        const string Prefix = "$(cat <<'";
        end = start;
        var tagStart = start + Prefix.Length;
        var tagEnd = command.IndexOf('\'', tagStart);
        if (tagEnd <= tagStart) return false;

        var tag = command.AsSpan(tagStart, tagEnd - tagStart);
        foreach (var ch in tag)
        {
            if (char.IsWhiteSpace(ch) || ch is '\r' or '\n') return false;
        }

        var i = tagEnd + 1;
        while (i < command.Length && command[i] is ' ' or '\t') i++;
        if (i < command.Length && command[i] == '\r') i++;
        if (i >= command.Length || command[i] != '\n') return false;
        i++;

        while (i < command.Length)
        {
            var lineStart = i;
            var nl = command.IndexOf('\n', lineStart);
            if (nl < 0) return false;
            var lineEnd = nl > lineStart && command[nl - 1] == '\r' ? nl - 1 : nl;
            i = nl + 1;
            if (command.AsSpan(lineStart, lineEnd - lineStart).SequenceEqual(tag))
            {
                while (i < command.Length && command[i] is ' ' or '\t') i++;
                if (i < command.Length && command[i] == ')')
                {
                    end = i + 1;
                    return true;
                }

                return false;
            }
        }

        return false;
    }

    internal static ulong StartOf(ObservedToolResult call)
    {
        if (!double.IsFinite(call.DurationMs)) return 0;
        if (call.DurationMs <= 0d) return call.TimeUnixNano;
        var duration = call.DurationMs * 1_000_000d;
        if (!double.IsFinite(duration) || duration >= call.TimeUnixNano) return 0;
        var durationNs = (ulong)duration;
        return durationNs < call.TimeUnixNano ? call.TimeUnixNano - durationNs : 0;
    }

    private static TestRun Evidence(ObservedToolResult run) => new()
    {
        ToolUseId = run.ToolUseId,
        TraceId = run.TraceId,
        SpanId = run.SpanId,
        Command = run.Command!,
        Success = run.Success,
        FinishedAt = ToolDispatcher.Timestamp(run.TimeUnixNano)
    };

    internal static int CompareIntraSessionOrder(
        ulong leftTime, bool leftHasSequence, long leftSequence, string leftLogId,
        ulong rightTime, bool rightHasSequence, long rightSequence, string rightLogId)
    {
        var cmp = leftTime.CompareTo(rightTime);
        if (cmp != 0) return cmp;
        cmp = rightHasSequence.CompareTo(leftHasSequence);
        if (cmp != 0) return cmp;
        if (leftHasSequence)
        {
            cmp = leftSequence.CompareTo(rightSequence);
            if (cmp != 0) return cmp;
        }

        return string.CompareOrdinal(leftLogId, rightLogId);
    }
}
