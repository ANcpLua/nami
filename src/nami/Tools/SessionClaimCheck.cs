using System.Buffers;
using Nami.Api.Contracts.Tools;

namespace Nami.Tools;

/// <summary>
///     Evaluates test-gate claims for a session's commits. A claim is verified only when the session ran the full
///     gate command in the foreground strictly after that commit and it succeeded with no later or concurrent failing
///     gate run at that commit; contradicted when a later or concurrent foreground exact gate run at that commit
///     failed; unverified otherwise.
/// </summary>
internal static class SessionClaimCheck
{
    private const string VerifiedStatus = "verified";
    private const string ContradictedStatus = "contradicted";
    private const string UnverifiedStatus = "unverified";

    // Reject every shell metacharacter, quote, expansion, glob, comment, escape, or newline so bash cannot expand
    // braces, variables, IFS, subshells, globs, or command separators to bypass the full repository gate.
    private static readonly SearchValues<char> s_disallowedShellChars =
        SearchValues.Create("|&;<>`\r\n${}()#'\"*?[]~!\\");

    /// <summary>
    ///     Returns true only when <paramref name="command" /> executes the full repository gate
    ///     (<c>./eng/test.sh</c> or <c>./eng/build.sh Check|Publish ...</c>, optionally wrapped by <c>heavy</c>)
    ///     without shell metacharacters, quoting, expansions, or non-allowlisted flags/values.
    /// </summary>
    internal static bool IsExactGateCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var span = command.AsSpan();
        if (span.ContainsAny(s_disallowedShellChars))
            return false;

        if (!TrySplitAsciiSpaces(span, out var tokens))
            return false;

        var index = 0;
        if (string.Equals(tokens[index], "heavy", StringComparison.Ordinal))
        {
            index++;
            if (index >= tokens.Count) return false;
        }

        return tokens[index] switch
        {
            "./eng/test.sh" => HasOnlyAllowedTestFlags(tokens, index + 1),
            "./eng/build.sh" => IsFullBuildGate(tokens, index + 1),
            _ => false
        };
    }

    internal static IReadOnlyList<TestClaim> Evaluate(
        string targetSessionId,
        IReadOnlyList<ObservedCommit> commits,
        IReadOnlyList<ObservedGateRun> ownRuns,
        IReadOnlyList<ObservedGateRun> externalRuns)
    {
        if (commits.Count == 0) return [];

        var runsByCommit = new Dictionary<string, List<ObservedGateRun>>(StringComparer.Ordinal);
        var uniqueCommits = new List<ObservedCommit>(commits.Count);
        var commitEarliest = new Dictionary<string, ObservedCommit>(StringComparer.Ordinal);
        foreach (var commit in commits)
        {
            if (runsByCommit.TryAdd(commit.Revision, []))
            {
                uniqueCommits.Add(commit);
                commitEarliest[commit.Revision] = commit;
            }
            else if (CompareIntraSessionOrder(
                         commit.TimeUnixNano, commit.HasSequence, commit.Sequence, commit.LogId,
                         commitEarliest[commit.Revision].TimeUnixNano,
                         commitEarliest[commit.Revision].HasSequence,
                         commitEarliest[commit.Revision].Sequence,
                         commitEarliest[commit.Revision].LogId) < 0)
            {
                commitEarliest[commit.Revision] = commit;
            }
        }

        foreach (var run in ownRuns)
        {
            var revision = ResolveOwnRunCommit(run, commits, commitEarliest);
            if (revision is not null && runsByCommit.TryGetValue(revision, out var bucket))
                bucket.Add(run);
        }

        foreach (var run in externalRuns)
        {
            if (run.ExplicitRevision is { } revision &&
                commitEarliest.TryGetValue(revision, out var commit) &&
                run.TimeUnixNano >= commit.TimeUnixNano &&
                runsByCommit.TryGetValue(revision, out var bucket))
            {
                bucket.Add(run);
            }
        }

        var claims = new List<TestClaim>(uniqueCommits.Count);
        foreach (var commit in uniqueCommits)
        {
            var runs = runsByCommit[commit.Revision];
            SortRunsDeterministically(runs);
            var status = DecideStatus(targetSessionId, runs);
            var evidence = new GateRun[runs.Count];
            for (var i = 0; i < runs.Count; i++)
            {
                var r = runs[i];
                evidence[i] = new GateRun
                {
                    SessionId = ClaudeCodeSessionAnalyzer.SanitizeSessionIdForOutput(r.SessionId),
                    ToolUseId = r.ToolUseId,
                    TraceId = r.TraceId,
                    SpanId = r.SpanId,
                    Command = r.Command,
                    Success = r.Success,
                    FinishedAt = ToolDispatcher.Timestamp(r.TimeUnixNano)
                };
            }

            claims.Add(new TestClaim
            {
                Commit = commit.Revision,
                Status = status,
                Evidence = evidence
            });
        }

        return claims;
    }

    private static string? ResolveOwnRunCommit(
        ObservedGateRun run,
        IReadOnlyList<ObservedCommit> commits,
        Dictionary<string, ObservedCommit> commitEarliest)
    {
        if (run.ExplicitRevision is { } explicitRevision)
        {
            return commitEarliest.TryGetValue(explicitRevision, out var explicitCommit) &&
                   IsCommitStrictlyBeforeOwnRun(explicitCommit, run)
                ? explicitRevision
                : null;
        }

        // Without an explicit revision on the gate event, the run applies to the latest commit the session made
        // strictly before this gate run finished; pre-commit runs belong to no commit.
        string? latestRevision = null;
        for (var i = 0; i < commits.Count; i++)
        {
            var commit = commits[i];
            if (IsCommitStrictlyBeforeOwnRun(commit, run))
                latestRevision = commit.Revision;
        }

        return latestRevision;
    }

    private static bool IsCommitStrictlyBeforeOwnRun(ObservedCommit commit, ObservedGateRun run)
    {
        if (commit.TimeUnixNano != run.TimeUnixNano)
            return commit.TimeUnixNano < run.TimeUnixNano;
        return commit.HasSequence && run.HasSequence && commit.Sequence < run.Sequence;
    }

    private static string DecideStatus(string targetSessionId, List<ObservedGateRun> runs)
    {
        if (runs.Count == 0) return UnverifiedStatus;

        ObservedGateRun? bestOwnPass = null;
        var hasFailure = false;
        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            if (!run.Success)
                hasFailure = true;

            if (run.SessionId == targetSessionId && run.Success &&
                (bestOwnPass is null || IsLaterOwnRun(run, bestOwnPass.Value)))
            {
                bestOwnPass = run;
            }
        }

        if (bestOwnPass is not { } pass)
            return hasFailure ? ContradictedStatus : UnverifiedStatus;

        // Fail closed: any failing run that is NOT provably strictly earlier than the session's latest pass
        // (including equal-timestamp cross-session runs or equal-timestamp runs lacking sequence) contradicts it.
        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            if (!run.Success && !IsProvablyStrictlyBefore(run, pass))
                return ContradictedStatus;
        }

        return VerifiedStatus;
    }

    private static bool IsLaterOwnRun(ObservedGateRun candidate, ObservedGateRun current)
    {
        if (candidate.TimeUnixNano != current.TimeUnixNano)
            return candidate.TimeUnixNano > current.TimeUnixNano;
        if (candidate.HasSequence && current.HasSequence && candidate.Sequence != current.Sequence)
            return candidate.Sequence > current.Sequence;
        return candidate.HasSequence && !current.HasSequence;
    }

    private static bool IsProvablyStrictlyBefore(ObservedGateRun earlier, ObservedGateRun later)
    {
        if (earlier.TimeUnixNano != later.TimeUnixNano)
            return earlier.TimeUnixNano < later.TimeUnixNano;
        return string.Equals(earlier.SessionId, later.SessionId, StringComparison.Ordinal) &&
               earlier.HasSequence &&
               later.HasSequence &&
               earlier.Sequence < later.Sequence;
    }

    /// <summary>
    ///     Sorts runs chronologically into a strict total order. Within an equal-timestamp slice: single-session runs
    ///     with sequences preserve sequence order; cross-session or unsequenced ties place passing runs before failing
    ///     runs (fail-closed) with ordinal SessionId/LogId tie-breaking.
    /// </summary>
    private static void SortRunsDeterministically(List<ObservedGateRun> runs)
    {
        if (runs.Count <= 1) return;
        runs.Sort(static (left, right) => left.TimeUnixNano.CompareTo(right.TimeUnixNano));

        var start = 0;
        while (start < runs.Count)
        {
            var timestamp = runs[start].TimeUnixNano;
            var end = start + 1;
            var firstSession = runs[start].SessionId;
            var allSameSessionAndSequenced = runs[start].HasSequence;

            while (end < runs.Count && runs[end].TimeUnixNano == timestamp)
            {
                if (!runs[end].HasSequence ||
                    !string.Equals(runs[end].SessionId, firstSession, StringComparison.Ordinal))
                {
                    allSameSessionAndSequenced = false;
                }

                end++;
            }

            var sliceLength = end - start;
            if (sliceLength > 1)
            {
                runs.Sort(start, sliceLength, allSameSessionAndSequenced
                    ? Comparer<ObservedGateRun>.Create(CompareSingleSessionSequencedTie)
                    : Comparer<ObservedGateRun>.Create(CompareCrossSessionOrUnsequencedTie));
            }

            start = end;
        }
    }

    private static int CompareSingleSessionSequencedTie(ObservedGateRun left, ObservedGateRun right)
    {
        var cmp = left.Sequence.CompareTo(right.Sequence);
        if (cmp != 0) return cmp;
        cmp = right.Success.CompareTo(left.Success);
        return cmp != 0 ? cmp : string.CompareOrdinal(left.LogId, right.LogId);
    }

    private static int CompareCrossSessionOrUnsequencedTie(ObservedGateRun left, ObservedGateRun right)
    {
        // Fail closed on unordered equal-timestamp ties: Success == true before Success == false.
        var cmp = right.Success.CompareTo(left.Success);
        if (cmp != 0) return cmp;
        cmp = string.CompareOrdinal(left.SessionId, right.SessionId);
        if (cmp != 0) return cmp;
        cmp = right.HasSequence.CompareTo(left.HasSequence);
        if (cmp != 0) return cmp;
        cmp = left.Sequence.CompareTo(right.Sequence);
        return cmp != 0 ? cmp : string.CompareOrdinal(left.LogId, right.LogId);
    }

    // eng/scripts/run_tests.py only accepts --configuration (not -c/-v/--verbosity) as a non-narrowing gate option.
    private static bool HasOnlyAllowedTestFlags(List<string> tokens, int start)
    {
        var seenConfiguration = false;
        for (var i = start; i < tokens.Count; i++)
        {
            if (string.Equals(tokens[i], "--configuration", StringComparison.Ordinal) &&
                !seenConfiguration &&
                i + 1 < tokens.Count &&
                IsAllowedConfigurationValue(tokens[i + 1]))
            {
                seenConfiguration = true;
                i++;
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsFullBuildGate(List<string> tokens, int start)
    {
        if (start >= tokens.Count) return false;
        var target = tokens[start];
        if (!string.Equals(target, "Check", StringComparison.Ordinal) &&
            !string.Equals(target, "Publish", StringComparison.Ordinal))
        {
            return false;
        }

        var seenConfiguration = false;
        for (var i = start + 1; i < tokens.Count; i++)
        {
            var arg = tokens[i];
            if (arg is ("--Configuration" or "--configuration" or "-c") &&
                !seenConfiguration &&
                i + 1 < tokens.Count &&
                IsAllowedConfigurationValue(tokens[i + 1]))
            {
                seenConfiguration = true;
                i++;
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsAllowedConfigurationValue(string value) => value is "Release" or "Debug";

    private static bool TrySplitAsciiSpaces(ReadOnlySpan<char> text, out List<string> tokens)
    {
        tokens = [];
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && text[i] is ' ' or '\t') i++;
            if (i >= text.Length) break;
            var start = i;
            while (i < text.Length && text[i] is not (' ' or '\t'))
            {
                if (char.IsWhiteSpace(text[i]) || char.IsControl(text[i]))
                    return false;
                i++;
            }

            tokens.Add(text[start..i].ToString());
        }

        return tokens.Count > 0;
    }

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

    internal readonly record struct ObservedCommit(
        string Revision,
        ulong TimeUnixNano,
        bool HasSequence,
        long Sequence,
        string LogId);

    internal readonly record struct ObservedGateRun(
        string SessionId,
        string ToolUseId,
        string? TraceId,
        string? SpanId,
        string Command,
        bool Success,
        ulong TimeUnixNano,
        bool HasSequence,
        long Sequence,
        string LogId,
        string? ExplicitRevision);
}
