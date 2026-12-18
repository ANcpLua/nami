using System.Text;
using System.Text.Json.Nodes;
using Nami.Api.Contracts.Common;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;

namespace Nami.Tools;

/// <summary>
///     Derives <see cref="SessionSummary" /> and <see cref="SessionDetail" /> models from stored OTLP log rows
///     and OpenTelemetry GenAI conversation spans. Shared identically by live DuckDB pushdown and frozen
///     <see cref="TelemetrySnapshot" /> replay so both produce byte-identical results without reading prompt,
///     response, or arbitrary <c>tool_input</c> text.
/// </summary>
internal static class ClaudeCodeSessionAnalyzer
{
    private const string AgentNameKey = "gen_ai.agent.name";
    private const string ApiRequestEvent = "api_request";
    private const string ToolResultEvent = "tool_result";
    private const string ApiRequestBody = "claude_code.api_request";
    private const string ToolResultBody = "claude_code.tool_result";

    // Contract Common.JsonInteger exact upper bound (2^53 - 1).
    internal const long MaxSafeJsonInteger = 9_007_199_254_740_991L;
    private const int MaxToolUseIdChars = 256;
    private const string RedactedSessionIdPlaceholder = "REDACTED";

    internal static IReadOnlyList<JsonObject> BuildSummaries(
        IEnumerable<SessionLogCandidate> logs,
        IEnumerable<SessionSpanCandidate> spans,
        IReadOnlySet<string> claudeCodeSessionIds,
        IReadOnlySet<string> genAiSessionIds,
        ToolWindow window,
        string? agentNameFilter)
    {
        var bySession = new Dictionary<string, SessionAccumulator>(StringComparer.Ordinal);
        foreach (var log in logs)
        {
            if (!IsValidSessionId(log.SessionId) ||
                !window.Matches(log.ServiceName) ||
                !window.Contains(log.EffectiveTimeUnixNano, "logs") ||
                !window.MatchesAttributes(log.AttributesJson, log.ResourceJson, log.SessionId))
            {
                continue;
            }

            if (!bySession.TryGetValue(log.SessionId, out var accumulator))
            {
                accumulator = new SessionAccumulator(log.SessionId);
                bySession[log.SessionId] = accumulator;
            }

            accumulator.Observe(log, collectDetails: false);
        }

        foreach (var span in spans)
        {
            if (!IsValidSessionId(span.SessionId) ||
                claudeCodeSessionIds.Contains(span.SessionId) ||
                !window.Matches(span.ServiceName) ||
                !window.Contains(span.StartTimeUnixNano, "traces") ||
                !window.MatchesAttributes(span.AttributesJson, span.ResourceJson, span.SessionId))
            {
                continue;
            }

            if (!bySession.TryGetValue(span.SessionId, out var accumulator))
            {
                accumulator = new SessionAccumulator(span.SessionId);
                bySession[span.SessionId] = accumulator;
            }

            accumulator.ObserveSpan(span, collectDetails: false);
        }

        // The source is a property of the whole session, as sessions_get reads it: Claude Code events or GenAI spans
        // outside the window or behind a service or attribute filter still decide what the session's sender exports.
        foreach (var accumulator in bySession.Values)
        {
            accumulator.MarkSessionSources(
                claudeCodeSessionIds.Contains(accumulator.SessionId),
                genAiSessionIds.Contains(accumulator.SessionId));
        }

        var summaries = new List<(ulong LastSeen, string OutputSessionId, string RawSessionId, SessionSummary Summary)>(
            bySession.Count);
        foreach (var accumulator in bySession.Values)
        {
            if (agentNameFilter is not null &&
                !string.Equals(accumulator.AgentName, agentNameFilter, StringComparison.Ordinal))
            {
                continue;
            }

            var summary = accumulator.ToSummary();
            summaries.Add((accumulator.LastSeenUnixNano, summary.SessionId, accumulator.SessionId, summary));
        }

        summaries.Sort(static (left, right) =>
        {
            var cmp = right.LastSeen.CompareTo(left.LastSeen);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(left.OutputSessionId, right.OutputSessionId);
            return cmp != 0 ? cmp : string.CompareOrdinal(left.RawSessionId, right.RawSessionId);
        });

        var rows = new JsonObject[summaries.Count];
        for (var i = 0; i < summaries.Count; i++)
            rows[i] = ToolValues.Json(summaries[i].Summary);
        return rows;
    }

    /// <summary>
    ///     The whole session, or a null detail when no record of it is retained (<c>Examined</c> 0) or when records
    ///     are retained but none matches the service or attributes filter.
    /// </summary>
    internal static (JsonObject? Detail, long Examined) BuildDetail(
        string sessionId,
        IEnumerable<SessionLogCandidate> sessionLogs,
        IEnumerable<SessionLogCandidate> externalGateLogs,
        IEnumerable<SessionSpanCandidate> sessionSpans,
        ToolWindow window)
    {
        var whole = window with { Start = DateTimeOffset.UnixEpoch };
        var accumulator = new SessionAccumulator(sessionId);
        var matchedAnyFilter = false;
        long count = 0;

        foreach (var log in sessionLogs)
        {
            if (!string.Equals(log.SessionId, sessionId, StringComparison.Ordinal) ||
                !whole.Contains(log.EffectiveTimeUnixNano, "logs"))
            {
                continue;
            }

            count++;
            if (window.Matches(log.ServiceName) &&
                window.MatchesAttributes(log.AttributesJson, log.ResourceJson, log.SessionId))
            {
                matchedAnyFilter = true;
            }

            accumulator.Observe(log, collectDetails: true);
        }

        if (!accumulator.HasClaudeCodeEvents)
        {
            foreach (var span in sessionSpans)
            {
                if (!string.Equals(span.SessionId, sessionId, StringComparison.Ordinal) ||
                    !whole.Contains(span.StartTimeUnixNano, "traces"))
                {
                    continue;
                }

                count++;
                if (window.Matches(span.ServiceName) &&
                    window.MatchesAttributes(span.AttributesJson, span.ResourceJson, span.SessionId))
                {
                    matchedAnyFilter = true;
                }

                accumulator.ObserveSpan(span, collectDetails: true);
            }
        }

        if (count == 0 || !matchedAnyFilter)
            return (null, count);

        var externalRuns = new List<SessionClaimCheck.ObservedGateRun>();
        foreach (var log in externalGateLogs)
        {
            if (string.Equals(log.SessionId, sessionId, StringComparison.Ordinal) ||
                !IsValidSessionId(log.SessionId) ||
                !whole.Contains(log.EffectiveTimeUnixNano, "logs"))
            {
                continue;
            }

            if (TryExtractExternalGateRun(log) is { } externalRun)
                externalRuns.Add(externalRun);
        }

        return (ToolValues.Json(accumulator.ToDetail(externalRuns)), count);
    }

    /// <summary>Matches the wire <c>Common.SessionId</c> grammar: 1..128 URL-safe chars, not solely dots.</summary>
    internal static bool IsValidSessionId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128) return false;
        var hasNonDot = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '~' or '-')
            {
                hasNonDot = true;
            }
            else if (c != '.')
            {
                return false;
            }
        }

        return hasNonDot;
    }

    /// <summary>
    ///     Replaces a pre-stage credential-shaped <c>session_id</c> with a schema-valid <c>Common.SessionId</c>
    ///     placeholder so <see cref="ToolAnswerRedactor" /> never rewrites it into bracketed <c>[REDACTED]</c> and
    ///     breaks output schema validation.
    /// </summary>
    internal static string SanitizeSessionIdForOutput(string sessionId) =>
        ReferenceEquals(CredentialRedaction.Redact(sessionId), sessionId)
            ? sessionId
            : RedactedSessionIdPlaceholder;

    /// <summary>
    ///     Redacts credentials and bounds <c>tool_use_id</c> to a fixed point of <see cref="CredentialRedaction" />
    ///     within the contract's 1..256 character ceiling without splitting UTF-16 surrogate pairs, so downstream
    ///     answer redaction never expands past 256 characters.
    /// </summary>
    internal static string SanitizeToolUseId(string? candidate, string fallbackLogId)
    {
        var raw = string.IsNullOrEmpty(candidate) ? fallbackLogId : candidate;
        var redacted = CredentialRedaction.Redact(raw);
        if (redacted.Length <= MaxToolUseIdChars)
            return redacted.Length > 0 ? redacted : "unknown";

        var truncated = TruncateUtf16Safe(redacted, MaxToolUseIdChars);
        if (ReferenceEquals(CredentialRedaction.Redact(truncated), truncated))
            return truncated.Length > 0 ? truncated : "unknown";

        // Truncating at 256 sliced across a redacted placeholder (e.g. "token=[REDA"), causing redaction to
        // re-trigger and expand past 256. Trim back past the cut marker or use a schema-safe fixed-point placeholder.
        var lastBracket = truncated.LastIndexOf('[');
        if (lastBracket > 0)
        {
            var marker = CredentialRedaction.Replacement;
            var candidateSafe = TruncateUtf16Safe(truncated[..lastBracket], MaxToolUseIdChars - marker.Length) + marker;
            if (candidateSafe.Length <= MaxToolUseIdChars &&
                ReferenceEquals(CredentialRedaction.Redact(candidateSafe), candidateSafe))
            {
                return candidateSafe;
            }
        }

        return RedactedSessionIdPlaceholder;
    }

    private static string TruncateUtf16Safe(string value, int maxChars)
    {
        if (value.Length <= maxChars) return value;
        var end = maxChars;
        if (end > 0 && char.IsHighSurrogate(value[end - 1]))
            end--;
        return value[..end];
    }

    private static SessionClaimCheck.ObservedGateRun? TryExtractExternalGateRun(SessionLogCandidate log)
    {
        if (!IsEventKind(log, ToolResultEvent, ToolResultBody)) return null;
        var attrs = ParseAttributes(log.AttributesJson);
        if (!string.Equals(GetString(attrs, "tool_name"), "Bash", StringComparison.Ordinal)) return null;

        var parameters = ParseToolParameters(GetString(attrs, "tool_parameters"));
        if (parameters.FullCommand is not { } command || !SessionClaimCheck.IsExactGateCommand(command)) return null;
        if (IsBackgroundToolInput(GetString(attrs, "tool_input"))) return null;

        var revision = NormalizeCommitSha(GetString(attrs, "vcs.ref.head.revision"))
                       ?? NormalizeCommitSha(GetResourceAttribute(log.ResourceJson, "vcs.ref.head.revision"));
        if (revision is null) return null;

        var toolUseId = SanitizeToolUseId(GetString(attrs, "tool_use_id"), log.LogId);
        var success = GetBool(attrs, "success") ?? false;
        var sequenceValue = GetInt64(attrs, "event.sequence");
        return new SessionClaimCheck.ObservedGateRun(
            log.SessionId,
            toolUseId,
            ValidHex(log.TraceId, 32),
            ValidHex(log.SpanId, 16),
            command,
            success,
            log.EffectiveTimeUnixNano,
            sequenceValue.HasValue,
            sequenceValue ?? 0L,
            log.LogId,
            revision);
    }

    internal static bool IsClaudeCodeEvent(SessionLogCandidate log) =>
        IsEventKind(log, ApiRequestEvent, ApiRequestBody) ||
        IsEventKind(log, ToolResultEvent, ToolResultBody);

    private static bool IsEventKind(SessionLogCandidate log, string eventName, string bodyName)
    {
        if (string.Equals(log.EventName, eventName, StringComparison.Ordinal)) return true;
        if (log.Body is { Length: > 0 } rawBody &&
            string.Equals(ToolValues.Body(rawBody), bodyName, StringComparison.Ordinal))
        {
            return true;
        }

        return log.EventName is null &&
               log.AttributesJson is { Length: > 0 } json &&
               string.Equals(ToolValues.EventName(null, json), eventName, StringComparison.Ordinal);
    }

    private static Dictionary<string, AttributeValue?> ParseAttributes(string? json)
    {
        var map = new Dictionary<string, AttributeValue?>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(json)) return map;
        foreach (var pair in StoredAttributeJson.Attributes(json))
            map[pair.Key] = pair.Value;
        return map;
    }

    private static string? GetResourceAttribute(string? resourceJson, string key) =>
        string.IsNullOrEmpty(resourceJson) ? null : StoredAttributeJson.Text(StoredAttributeJson.Attribute(resourceJson, key));

    private static string? GetString(Dictionary<string, AttributeValue?> attrs, string key) =>
        attrs.TryGetValue(key, out var value) ? StoredAttributeJson.Text(value) : null;

    private static long? GetInt64(Dictionary<string, AttributeValue?> attrs, string key)
    {
        if (!attrs.TryGetValue(key, out var value) || value is null) return null;
        return value switch
        {
            AttributeValue.ObjectValue { Value: AttributeIntValue { Value: var parsed } } => parsed,
            AttributeValue.StringValue { Value: var text }
                when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            AttributeValue.ObjectValue { Value: AttributeDoubleValue { Value: var d } }
                when double.IsFinite(d) => ClampDoubleToInt64(d),
            _ => null
        };
    }

    private static long ClampDoubleToInt64(double value)
    {
        if (value <= -MaxSafeJsonInteger) return -MaxSafeJsonInteger;
        if (value >= MaxSafeJsonInteger) return MaxSafeJsonInteger;
        return (long)Math.Round(value);
    }

    private static long SaturatingAdd(long current, long addend)
    {
        if (addend <= 0) return current;
        return addend >= MaxSafeJsonInteger - current ? MaxSafeJsonInteger : current + addend;
    }

    private static double? GetDouble(Dictionary<string, AttributeValue?> attrs, string key)
    {
        if (!attrs.TryGetValue(key, out var value) || value is null) return null;
        return value switch
        {
            AttributeValue.ObjectValue { Value: AttributeIntValue { Value: var parsed } } => parsed,
            AttributeValue.ObjectValue { Value: AttributeDoubleValue { Value: var d } }
                when double.IsFinite(d) => d,
            AttributeValue.StringValue { Value: var text }
                when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                     double.IsFinite(parsed) => parsed,
            _ => null
        };
    }

    private static bool? GetBool(Dictionary<string, AttributeValue?> attrs, string key)
    {
        if (!attrs.TryGetValue(key, out var value) || value is null) return null;
        return value switch
        {
            AttributeValue.BoolValue { Value: var b } => b,
            AttributeValue.StringValue { Value: var text } when string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) => true,
            AttributeValue.StringValue { Value: var text } when string.Equals(text, "false", StringComparison.OrdinalIgnoreCase) => false,
            _ => null
        };
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? StripPrefix(string? value, string prefix) =>
        value is not null && value.StartsWith(prefix, StringComparison.Ordinal) && value.Length > prefix.Length
            ? value[prefix.Length..]
            : null;

    private static string? ValidHex(string? value, int length)
    {
        if (value is null || value.Length != length) return null;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return null;
        }

        return value;
    }

    private static string? NormalizeCommitSha(string? value)
    {
        if (value is null || (value.Length != 40 && value.Length != 64)) return null;
        Span<char> lower = stackalloc char[value.Length];
        for (var i = 0; i < value.Length; i++)
        {
            var c = char.ToLowerInvariant(value[i]);
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return null;
            lower[i] = c;
        }

        return lower.SequenceEqual(value) ? value : new string(lower);
    }

    private static ToolParametersInfo ParseToolParameters(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return default;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return default;
            var root = doc.RootElement;
            return new ToolParametersInfo(
                ReadJsonString(root, "full_command"),
                ReadJsonString(root, "git_commit_id"),
                ReadJsonString(root, "git_branch"));
        }
        catch (JsonException)
        {
            return default;
        }
    }

    /// <summary>
    ///     Reads ONLY the boolean <c>run_in_background</c> flag from <c>tool_input</c>; never extracts or retains any
    ///     string content from <c>tool_input</c>.
    /// </summary>
    private static bool IsBackgroundToolInput(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson) ||
            (!rawJson.Contains("run_in_background", StringComparison.Ordinal) &&
             !rawJson.Contains("\\u", StringComparison.Ordinal)))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("run_in_background", out var flag) &&
                   flag.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadJsonString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? NonEmpty(prop.GetString())
            : null;

    /// <summary>
    ///     Returns true only when a top-level shell segment invokes <c>git</c> with literal subcommand <c>commit</c>
    ///     (after optional env assignments, <c>env</c>, and git global options such as <c>-C</c>, <c>-c</c>, and
    ///     <c>--no-pager</c>). Rejects commands like <c>git show commit_helper.cs</c> or <c>git log --grep=commit</c>.
    /// </summary>
    internal static bool IsGitCommitCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;

        foreach (var segment in SplitShellSegments(command))
        {
            if (SegmentInvokesGitCommit(segment))
                return true;
        }

        return false;
    }

    private static bool SegmentInvokesGitCommit(List<string> tokens)
    {
        var i = 0;
        // Skip leading shell environment assignments (e.g. GIT_AUTHOR_NAME=foo) and env invocations.
        while (i < tokens.Count)
        {
            if (IsEnvAssignment(tokens[i]))
            {
                i++;
                continue;
            }

            if (tokens[i] is "env" or "/usr/bin/env")
            {
                i++;
                while (i < tokens.Count)
                {
                    if (IsEnvAssignment(tokens[i]) || tokens[i] is "-i" or "-0" or "--ignore-environment")
                    {
                        i++;
                        continue;
                    }

                    if (tokens[i] is "-u" or "--unset" or "-C" or "--chdir")
                    {
                        i += 2;
                        continue;
                    }

                    break;
                }

                continue;
            }

            break;
        }

        if (i >= tokens.Count) return false;
        var executable = tokens[i];
        if (!string.Equals(executable, "git", StringComparison.Ordinal) &&
            !executable.EndsWith("/git", StringComparison.Ordinal))
        {
            return false;
        }

        i++;
        while (i < tokens.Count)
        {
            var token = tokens[i];
            if (token == "--") return false;
            if (token is "-C" or "-c" or "--git-dir" or "--work-tree" or "--namespace" or "--super-prefix"
                or "--config-env" or "--exec-path")
            {
                i += 2;
                continue;
            }

            if (token.StartsWith('-'))
            {
                i++;
                continue;
            }

            return string.Equals(token, "commit", StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsEnvAssignment(string token)
    {
        var eq = token.IndexOf('=');
        if (eq <= 0) return false;
        var first = token[0];
        if (first is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_')) return false;
        for (var i = 1; i < eq; i++)
        {
            var c = token[i];
            if (c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
                return false;
        }

        return true;
    }

    private static List<List<string>> SplitShellSegments(string command)
    {
        var segments = new List<List<string>>();
        var currentSegment = new List<string>();
        var currentToken = new StringBuilder();
        var inToken = false;
        var inSingle = false;
        var inDouble = false;

        void FlushToken()
        {
            if (!inToken) return;
            currentSegment.Add(currentToken.ToString());
            currentToken.Clear();
            inToken = false;
        }

        void FlushSegment()
        {
            FlushToken();
            if (currentSegment.Count == 0) return;
            segments.Add(currentSegment);
            currentSegment = [];
        }

        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (inSingle)
            {
                if (c == '\'') inSingle = false;
                else currentToken.Append(c);
                continue;
            }

            if (inDouble)
            {
                if (c == '\\' && i + 1 < command.Length)
                {
                    currentToken.Append(command[++i]);
                }
                else if (c == '"')
                {
                    inDouble = false;
                }
                else
                {
                    currentToken.Append(c);
                }

                continue;
            }

            if (c == '\\' && i + 1 < command.Length)
            {
                inToken = true;
                currentToken.Append(command[++i]);
                continue;
            }

            if (c == '\'')
            {
                inToken = true;
                inSingle = true;
                continue;
            }

            if (c == '"')
            {
                inToken = true;
                inDouble = true;
                continue;
            }

            if (c is ';' or '\n' or '\r')
            {
                FlushSegment();
                continue;
            }

            if (c is '&' or '|')
            {
                if (i + 1 < command.Length && command[i + 1] == c)
                    i++;
                FlushSegment();
                continue;
            }

            if (c is ' ' or '\t')
            {
                FlushToken();
                continue;
            }

            inToken = true;
            currentToken.Append(c);
        }

        FlushSegment();
        return segments;
    }

    private readonly record struct ToolParametersInfo(
        string? FullCommand,
        string? GitCommitId,
        string? GitBranch);

    // Claude Code logs export every session field; Bash commands, and the commits and gate runs read from them, only
    // with OTEL_LOG_TOOL_DETAILS=1, which adds tool_parameters to each tool_result. GenAI conversation spans carry
    // models, tokens and tool calls, but no effort, no cost and no Bash command, commit or gate payloads. Other logs
    // with session.id carry only the session's existence and its time range.
    private static readonly SessionUnobservedField[] ToolDetailUnobserved =
    [
        SessionUnobservedField.Commands, SessionUnobservedField.Commits, SessionUnobservedField.TestClaims
    ];

    private static readonly SessionUnobservedField[] GenAiSpanUnobserved =
    [
        SessionUnobservedField.Effort, SessionUnobservedField.Efforts, SessionUnobservedField.CostUsdMicros,
        SessionUnobservedField.Commands, SessionUnobservedField.Commits, SessionUnobservedField.TestClaims
    ];

    private static readonly SessionUnobservedField[] BareLogUnobserved =
    [
        SessionUnobservedField.Model, SessionUnobservedField.Models, SessionUnobservedField.Effort,
        SessionUnobservedField.Efforts, SessionUnobservedField.InputTokens, SessionUnobservedField.OutputTokens,
        SessionUnobservedField.CacheReadTokens, SessionUnobservedField.CacheCreationTokens,
        SessionUnobservedField.CostUsdMicros, SessionUnobservedField.ToolCallCount,
        SessionUnobservedField.ToolFailureCount, SessionUnobservedField.ToolCalls, SessionUnobservedField.Commands,
        SessionUnobservedField.Commits, SessionUnobservedField.TestClaims
    ];

    private sealed class SessionAccumulator(string sessionId)
    {
        private readonly Dictionary<string, (int Count, ulong LastSeen)> _models = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (int Count, ulong LastSeen)> _efforts = new(StringComparer.Ordinal);
        private readonly List<ObservedToolResult> _toolResults = [];

        private ulong _firstSeen = ulong.MaxValue;
        private ulong _lastSeen;
        private ulong _agentNameTime = ulong.MaxValue;
        private string? _agentNameLogId;
        private long _inputTokens;
        private long _outputTokens;
        private long _cacheReadTokens;
        private long _cacheCreationTokens;
        private long _costUsdMicros;
        private long _toolCallCount;
        private long _toolFailureCount;
        private bool _hasClaudeCodeEvents;
        private bool _knownClaudeCodeSession;
        private bool _hasObservedGenAiSpans;
        private bool _knownGenAiSession;
        private bool _hasBashResults;
        private bool _hasBashToolDetails;

        internal string SessionId { get; } = sessionId;
        internal string? AgentName { get; private set; }
        internal ulong LastSeenUnixNano => _lastSeen;
        internal bool HasClaudeCodeEvents => _hasClaudeCodeEvents;

        internal void MarkSessionSources(bool claudeCode, bool genAi)
        {
            _knownClaudeCodeSession |= claudeCode;
            _knownGenAiSession |= genAi;
        }

        /// <summary>
        ///     The telemetry the session was read from: Claude Code events win, then GenAI spans; a session with
        ///     neither carried session.id on other logs only.
        /// </summary>
        internal SessionTelemetrySource Source =>
            _hasClaudeCodeEvents || _knownClaudeCodeSession ? SessionTelemetrySource.ClaudeCodeLogs
            : _hasObservedGenAiSpans || _knownGenAiSession ? SessionTelemetrySource.GenAiSpans
            : SessionTelemetrySource.BareLogs;

        /// <summary>
        ///     The fields the records read here do not observe. When a window, service or attributes filter left only
        ///     other logs of a Claude Code or GenAI session, the row keeps the session's source, but nothing read
        ///     observed a model, token, cost or tool field.
        /// </summary>
        internal IReadOnlyList<SessionUnobservedField> UnobservedFields =>
            Source switch
            {
                SessionTelemetrySource.BareLogs => BareLogUnobserved,
                _ when !_hasClaudeCodeEvents && !_hasObservedGenAiSpans => BareLogUnobserved,
                SessionTelemetrySource.GenAiSpans => GenAiSpanUnobserved,
                _ when _hasBashResults && !_hasBashToolDetails => ToolDetailUnobserved,
                _ => []
            };

        internal void Observe(SessionLogCandidate log, bool collectDetails)
        {
            var time = log.EffectiveTimeUnixNano;
            if (time < _firstSeen) _firstSeen = time;
            if (time > _lastSeen) _lastSeen = time;

            var isApiRequest = IsEventKind(log, ApiRequestEvent, ApiRequestBody);
            var isToolResult = !isApiRequest && IsEventKind(log, ToolResultEvent, ToolResultBody);
            if (isApiRequest || isToolResult)
                _hasClaudeCodeEvents = true;

            // Strictly > so equal-timestamp candidates participate in deterministic tie-breaking.
            if (!isApiRequest && !isToolResult && AgentName is not null && time > _agentNameTime)
                return;

            var attrs = ParseAttributes(log.AttributesJson);
            TryObserveAgentName(attrs, log.ResourceJson, time, log.LogId);

            if (isApiRequest)
                ObserveApiRequest(attrs, time);
            else if (isToolResult)
                ObserveToolResult(log, attrs, time, collectDetails);
        }

        internal void ObserveSpan(SessionSpanCandidate span, bool collectDetails)
        {
            if (_hasClaudeCodeEvents) return;

            _hasObservedGenAiSpans = true;
            var start = span.StartTimeUnixNano;
            var end = Math.Max(start, span.EndTimeUnixNano);
            if (start < _firstSeen) _firstSeen = start;
            if (end > _lastSeen) _lastSeen = end;

            var spanKey = "span:" + span.TraceId + ":" + span.SpanId;
            var op = span.GenAiOperationName;
            var isExecuteTool = string.Equals(op, "execute_tool", StringComparison.Ordinal);
            var isInvokeAgent = string.Equals(op, "invoke_agent", StringComparison.Ordinal);
            var canUpdateAgent = AgentName is null || start <= _agentNameTime;

            if (isInvokeAgent)
            {
                if (canUpdateAgent)
                    TryObserveAgentName(ParseAttributes(span.AttributesJson), span.ResourceJson, start, spanKey);
                return;
            }

            if (isExecuteTool)
            {
                if (collectDetails)
                {
                    var toolAttrs = ParseAttributes(span.AttributesJson);
                    if (canUpdateAgent)
                        TryObserveAgentName(toolAttrs, span.ResourceJson, start, spanKey);
                    ObserveToolSpan(span, toolAttrs, spanKey, end, collectDetails: true);
                }
                else
                {
                    if (canUpdateAgent)
                        TryObserveAgentName(ParseAttributes(span.AttributesJson), span.ResourceJson, start, spanKey);
                    ObserveToolSpan(span, null, spanKey, end, collectDetails: false);
                }

                return;
            }

            var attrs = ParseAttributes(span.AttributesJson);
            if (canUpdateAgent)
                TryObserveAgentName(attrs, span.ResourceJson, start, spanKey);

            var inputTokens = span.GenAiInputTokens ?? GetInt64(attrs, "gen_ai.usage.input_tokens");
            var outputTokens = span.GenAiOutputTokens ?? GetInt64(attrs, "gen_ai.usage.output_tokens");
            var cacheReadTokens = span.GenAiCacheReadInputTokens ?? GetInt64(attrs, "gen_ai.usage.cache_read.input_tokens");
            var cacheCreationTokens = span.GenAiCacheWriteInputTokens
                                      ?? GetInt64(attrs, "gen_ai.usage.cache_write.input_tokens")
                                      ?? GetInt64(attrs, "gen_ai.usage.cache_creation.input_tokens");

            if (!string.Equals(op, "chat", StringComparison.Ordinal) &&
                !inputTokens.HasValue && !outputTokens.HasValue &&
                !cacheReadTokens.HasValue && !cacheCreationTokens.HasValue)
            {
                return;
            }

            var model = NonEmpty(span.GenAiResponseModel)
                        ?? NonEmpty(GetString(attrs, "gen_ai.response.model"))
                        ?? NonEmpty(span.GenAiRequestModel)
                        ?? NonEmpty(GetString(attrs, "gen_ai.request.model"));
            if (model is not null)
                Increment(_models, model, end);

            _inputTokens = SaturatingAdd(_inputTokens, NonNegative(inputTokens));
            _outputTokens = SaturatingAdd(_outputTokens, NonNegative(outputTokens));
            _cacheReadTokens = SaturatingAdd(_cacheReadTokens, NonNegative(cacheReadTokens));
            _cacheCreationTokens = SaturatingAdd(_cacheCreationTokens, NonNegative(cacheCreationTokens));
        }

        private void TryObserveAgentName(Dictionary<string, AttributeValue?> attrs, string? resourceJson, ulong time,
            string recordKey)
        {
            var candidateAgent = NonEmpty(GetString(attrs, AgentNameKey))
                                 ?? NonEmpty(GetResourceAttribute(resourceJson, AgentNameKey));
            if (candidateAgent is not null && IsEarlierAgentCandidate(time, recordKey, candidateAgent))
            {
                AgentName = candidateAgent;
                _agentNameTime = time;
                _agentNameLogId = recordKey;
            }
        }

        private void ObserveToolSpan(SessionSpanCandidate span, Dictionary<string, AttributeValue?>? attrs,
            string spanKey, ulong finishedAt, bool collectDetails)
        {
            var success = span.StatusCode != 2;
            _toolCallCount = SaturatingAdd(_toolCallCount, 1);
            if (!success) _toolFailureCount = SaturatingAdd(_toolFailureCount, 1);

            if (!collectDetails || attrs is null) return;

            var toolUseId = SanitizeToolUseId(GetString(attrs, "gen_ai.tool.call.id"), span.SpanId);
            var toolName = NonEmpty(GetString(attrs, "gen_ai.tool.name"))
                           ?? StripPrefix(span.Name, "execute_tool ")
                           ?? NonEmpty(span.Name)
                           ?? "unknown";
            var errorType = success
                ? null
                : NonEmpty(GetString(attrs, "error.type")) ?? NonEmpty(span.StatusMessage);
            var durationMs = span.DurationNs / 1_000_000d;

            _toolResults.Add(new ObservedToolResult(
                spanKey,
                finishedAt,
                false,
                0L,
                toolUseId,
                toolName,
                null,
                success,
                errorType,
                durationMs,
                null,
                ValidHex(span.TraceId, 32),
                ValidHex(span.SpanId, 16),
                false,
                null,
                null,
                false));
        }

        private bool IsEarlierAgentCandidate(ulong time, string logId, string candidateAgent)
        {
            if (AgentName is null) return true;
            if (time != _agentNameTime) return time < _agentNameTime;
            var logCmp = string.CompareOrdinal(logId, _agentNameLogId);
            return logCmp != 0 ? logCmp < 0 : string.CompareOrdinal(candidateAgent, AgentName) < 0;
        }

        private void ObserveApiRequest(Dictionary<string, AttributeValue?> attrs, ulong time)
        {
            var model = NonEmpty(GetString(attrs, "model"))
                        ?? NonEmpty(GetString(attrs, "gen_ai.response.model"))
                        ?? NonEmpty(GetString(attrs, "gen_ai.request.model"));
            if (model is not null)
                Increment(_models, model, time);

            if (NonEmpty(GetString(attrs, "effort")) is { } effort)
                Increment(_efforts, effort, time);

            _inputTokens = SaturatingAdd(_inputTokens, NonNegative(GetInt64(attrs, "input_tokens")));
            _outputTokens = SaturatingAdd(_outputTokens, NonNegative(GetInt64(attrs, "output_tokens")));
            _cacheReadTokens = SaturatingAdd(_cacheReadTokens, NonNegative(GetInt64(attrs, "cache_read_tokens")));
            _cacheCreationTokens = SaturatingAdd(_cacheCreationTokens, NonNegative(GetInt64(attrs, "cache_creation_tokens")));
            _costUsdMicros = SaturatingAdd(_costUsdMicros, NonNegative(GetInt64(attrs, "cost_usd_micros")));
        }

        private void ObserveToolResult(SessionLogCandidate log, Dictionary<string, AttributeValue?> attrs, ulong time,
            bool collectDetails)
        {
            var success = GetBool(attrs, "success") ?? false;
            _toolCallCount = SaturatingAdd(_toolCallCount, 1);
            if (!success) _toolFailureCount = SaturatingAdd(_toolFailureCount, 1);

            // Searched and read alike: a Bash result without full_command/git_commit_id in tool_parameters means
            // Claude Code ran without OTEL_LOG_TOOL_DETAILS, so its commands, commits and gate runs were not sent.
            var toolName = NonEmpty(GetString(attrs, "tool_name")) ?? "unknown";
            var isBash = string.Equals(toolName, "Bash", StringComparison.Ordinal);
            var rawParameters = GetString(attrs, "tool_parameters");
            var parameters = isBash ? ParseToolParameters(rawParameters) : default;
            if (isBash)
            {
                _hasBashResults = true;
                _hasBashToolDetails |= parameters.FullCommand is not null || parameters.GitCommitId is not null;
            }

            if (!collectDetails) return;

            var toolUseId = SanitizeToolUseId(GetString(attrs, "tool_use_id"), log.LogId);
            var errorType = success ? null : NonEmpty(GetString(attrs, "error_type"));
            var durationMs = Math.Max(0d, GetDouble(attrs, "duration_ms") ?? 0d);
            var subagentId = NonEmpty(GetString(attrs, "agent_id"));
            var sequenceValue = GetInt64(attrs, "event.sequence");
            var traceId = ValidHex(log.TraceId, 32);
            var spanId = ValidHex(log.SpanId, 16);

            if (!isBash)
                parameters = ParseToolParameters(rawParameters);
            var bashCommand = isBash ? parameters.FullCommand : null;
            var runInBackground = isBash && IsBackgroundToolInput(GetString(attrs, "tool_input"));

            var explicitRevision = NormalizeCommitSha(GetString(attrs, "vcs.ref.head.revision"))
                                   ?? NormalizeCommitSha(GetResourceAttribute(log.ResourceJson, "vcs.ref.head.revision"))
                                   ?? NormalizeCommitSha(parameters.GitCommitId);
            var headType = GetString(attrs, "vcs.ref.head.type");
            var branch = headType is null || string.Equals(headType, "branch", StringComparison.Ordinal)
                ? NonEmpty(GetString(attrs, "vcs.ref.head.name")) ?? parameters.GitBranch
                : null;
            var isCommit = success &&
                           explicitRevision is not null &&
                           (parameters.GitCommitId is not null || IsGitCommitCommand(bashCommand));

            _toolResults.Add(new ObservedToolResult(
                log.LogId,
                time,
                sequenceValue.HasValue,
                sequenceValue ?? 0L,
                toolUseId,
                toolName,
                bashCommand,
                success,
                errorType,
                durationMs,
                subagentId,
                traceId,
                spanId,
                runInBackground,
                explicitRevision,
                branch,
                isCommit));
        }

        internal SessionSummary ToSummary()
        {
            var first = _firstSeen == ulong.MaxValue ? 0UL : _firstSeen;
            var last = _lastSeen < first ? first : _lastSeen;
            return new SessionSummary
            {
                SessionId = SanitizeSessionIdForOutput(SessionId),
                TelemetrySource = Source,
                UnobservedFields = UnobservedFields,
                AgentName = AgentName,
                Model = SelectPrimary(_models),
                Models = SortedKeys(_models),
                Effort = SelectPrimary(_efforts),
                Efforts = SortedKeys(_efforts),
                InputTokens = _inputTokens,
                OutputTokens = _outputTokens,
                CacheReadTokens = _cacheReadTokens,
                CacheCreationTokens = _cacheCreationTokens,
                CostUsdMicros = _costUsdMicros,
                ToolCallCount = _toolCallCount,
                ToolFailureCount = _toolFailureCount,
                DurationMs = ToolValues.Elapsed(first, last) / 1_000_000d,
                FirstSeen = ToolDispatcher.Timestamp(first),
                LastSeen = ToolDispatcher.Timestamp(last)
            };
        }

        internal SessionDetail ToDetail(IReadOnlyList<SessionClaimCheck.ObservedGateRun> externalRuns)
        {
            _toolResults.Sort(static (left, right) => SessionClaimCheck.CompareIntraSessionOrder(
                left.TimeUnixNano, left.HasSequence, left.Sequence, left.LogId,
                right.TimeUnixNano, right.HasSequence, right.Sequence, right.LogId));

            var toolCalls = new List<SessionToolCall>(_toolResults.Count);
            var commands = new List<SessionCommand>();
            var commits = new List<SessionCommit>();
            var observedCommits = new List<SessionClaimCheck.ObservedCommit>();
            var ownGateRuns = new List<SessionClaimCheck.ObservedGateRun>();

            for (var i = 0; i < _toolResults.Count; i++)
            {
                var item = _toolResults[i];
                var finishedAt = ToolDispatcher.Timestamp(item.TimeUnixNano);
                toolCalls.Add(new SessionToolCall
                {
                    ToolUseId = item.ToolUseId,
                    ToolName = item.ToolName,
                    Command = item.Command,
                    Success = item.Success,
                    ErrorType = item.ErrorType,
                    DurationMs = item.DurationMs,
                    FinishedAt = finishedAt,
                    SubagentId = item.SubagentId,
                    TraceId = item.TraceId,
                    SpanId = item.SpanId
                });

                if (item.Command is not null)
                {
                    commands.Add(new SessionCommand
                    {
                        Command = item.Command,
                        Success = item.Success,
                        ToolUseId = item.ToolUseId,
                        ErrorType = item.ErrorType,
                        DurationMs = item.DurationMs,
                        FinishedAt = finishedAt,
                        RunInBackground = item.RunInBackground ? true : null,
                        SubagentId = item.SubagentId,
                        TraceId = item.TraceId,
                        SpanId = item.SpanId
                    });
                }

                if (item.IsCommit && item.ExplicitRevision is { } revision)
                {
                    commits.Add(new SessionCommit
                    {
                        Revision = revision,
                        Branch = item.Branch,
                        ToolUseId = item.ToolUseId,
                        CommittedAt = finishedAt,
                        SpanId = item.SpanId
                    });
                    observedCommits.Add(new SessionClaimCheck.ObservedCommit(
                        revision, item.TimeUnixNano, item.HasSequence, item.Sequence, item.LogId));
                }
                else if (string.Equals(item.ToolName, "Bash", StringComparison.Ordinal) &&
                         !item.RunInBackground &&
                         item.Command is { } command &&
                         SessionClaimCheck.IsExactGateCommand(command))
                {
                    ownGateRuns.Add(new SessionClaimCheck.ObservedGateRun(
                        SessionId,
                        item.ToolUseId,
                        item.TraceId,
                        item.SpanId,
                        command,
                        item.Success,
                        item.TimeUnixNano,
                        item.HasSequence,
                        item.Sequence,
                        item.LogId,
                        item.ExplicitRevision));
                }
            }

            var summary = ToSummary();
            return new SessionDetail
            {
                SessionId = summary.SessionId,
                TelemetrySource = summary.TelemetrySource,
                UnobservedFields = summary.UnobservedFields,
                AgentName = summary.AgentName,
                Model = summary.Model,
                Models = summary.Models,
                Effort = summary.Effort,
                Efforts = summary.Efforts,
                InputTokens = summary.InputTokens,
                OutputTokens = summary.OutputTokens,
                CacheReadTokens = summary.CacheReadTokens,
                CacheCreationTokens = summary.CacheCreationTokens,
                CostUsdMicros = summary.CostUsdMicros,
                ToolCallCount = summary.ToolCallCount,
                ToolFailureCount = summary.ToolFailureCount,
                DurationMs = summary.DurationMs,
                FirstSeen = summary.FirstSeen,
                LastSeen = summary.LastSeen,
                ToolCalls = toolCalls,
                Commands = commands,
                Commits = commits,
                TestClaims = SessionClaimCheck.Evaluate(SessionId, observedCommits, ownGateRuns, externalRuns)
            };
        }

        private static void Increment(Dictionary<string, (int Count, ulong LastSeen)> counts, string key, ulong time)
        {
            if (counts.TryGetValue(key, out var existing))
                counts[key] = (existing.Count + 1, Math.Max(existing.LastSeen, time));
            else
                counts[key] = (1, time);
        }

        private static string? SelectPrimary(Dictionary<string, (int Count, ulong LastSeen)> counts)
        {
            string? best = null;
            var bestCount = -1;
            var bestTime = 0UL;
            foreach (var (key, stats) in counts)
            {
                if (best is null ||
                    stats.Count > bestCount ||
                    (stats.Count == bestCount && stats.LastSeen > bestTime) ||
                    (stats.Count == bestCount && stats.LastSeen == bestTime &&
                     string.CompareOrdinal(key, best) < 0))
                {
                    best = key;
                    bestCount = stats.Count;
                    bestTime = stats.LastSeen;
                }
            }

            return best;
        }

        private static string[] SortedKeys(Dictionary<string, (int Count, ulong LastSeen)> counts)
        {
            if (counts.Count == 0) return [];
            var keys = counts.Keys.ToArray();
            Array.Sort(keys, StringComparer.Ordinal);
            return keys;
        }

        private static long NonNegative(long? value) => value is > 0 ? value.Value : 0;
    }

    private sealed record ObservedToolResult(
        string LogId,
        ulong TimeUnixNano,
        bool HasSequence,
        long Sequence,
        string ToolUseId,
        string ToolName,
        string? Command,
        bool Success,
        string? ErrorType,
        double DurationMs,
        string? SubagentId,
        string? TraceId,
        string? SpanId,
        bool RunInBackground,
        string? ExplicitRevision,
        string? Branch,
        bool IsCommit);
}
