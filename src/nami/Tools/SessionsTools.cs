using Nami.Api.Contracts;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;

namespace Nami.Tools;

internal static class SessionsSearchTool
{
    private static readonly string[] s_logsOnly = ["logs"];
    private static readonly string[] s_tracesOnly = ["traces"];
    private static readonly string[] s_logsAndTraces = ["logs", "traces"];

    public static ToolRows RunFromQuery(SessionsSearchQueryResult query, ToolWindow window, string? agentName) =>
        BuildRows(query.Logs, query.Spans, query.ClaudeCodeSessionIds, query.GenAiSessionIds, query.EvidenceCount,
            window, agentName);

    internal static ToolRows BuildRows(
        IEnumerable<SessionLogCandidate> logs,
        IEnumerable<SessionSpanCandidate> spans,
        IReadOnlySet<string> claudeCodeSessionIds,
        IReadOnlySet<string> genAiSessionIds,
        long evidenceCount,
        ToolWindow window,
        string? agentName)
    {
        var rows = ClaudeCodeSessionAnalyzer.BuildSummaries(logs, spans, claudeCodeSessionIds, genAiSessionIds, window,
            agentName);
        return new ToolRows("sessions", rows, evidenceCount, ResolveSignals(window),
            ContractFields.For<ProjectedSessionSummary>());
    }

    internal static IReadOnlyList<string> ResolveSignals(ToolWindow window)
    {
        var hasLogs = window.Watermarks?.ContainsKey("logs") == true;
        var hasTraces = window.Watermarks?.ContainsKey("traces") == true;
        return (hasLogs, hasTraces) switch
        {
            (true, false) => s_logsOnly,
            (false, true) => s_tracesOnly,
            _ => s_logsAndTraces
        };
    }
}

internal static class SessionsGetTool
{
    public static ToolRows RunFromQuery(SessionsGetQueryResult query, ToolWindow window, string sessionId) =>
        BuildResult(sessionId, query.SessionLogs, query.SessionSpans, window);

    internal static ToolRows BuildResult(
        string sessionId,
        IReadOnlyList<SessionLogCandidate> sessionLogs,
        IReadOnlyList<SessionSpanCandidate> sessionSpans,
        ToolWindow window)
    {
        var (detail, examined) =
            ClaudeCodeSessionAnalyzer.BuildDetail(sessionId, sessionLogs, sessionSpans, window);
        if (detail is null)
        {
            throw examined == 0
                ? new ToolNotFoundException("session_id", sessionId)
                : new ToolNotFoundException("session_id", sessionId, window);
        }

        return new ToolRows("session", [detail], examined, SessionsSearchTool.ResolveSignals(window),
            ContractFields.For<ProjectedSessionDetail>(), Single: true, PagedLists: ["commits", "test_claims", "tool_calls"],
            Noted: "test_claims");
    }
}
