using Nami.Api.Contracts;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;

namespace Nami.Tools;

internal static class SessionsSearchTool
{
    public static ToolRows RunFromQuery(SessionsSearchQueryResult query, ToolWindow window, string? agentName) =>
        BuildRows(query.Logs, query.EvidenceCount, window, agentName);

    internal static ToolRows BuildRows(
        IEnumerable<SessionLogCandidate> candidates,
        long evidenceCount,
        ToolWindow window,
        string? agentName)
    {
        var rows = ClaudeCodeSessionAnalyzer.BuildSummaries(candidates, window, agentName);
        return new ToolRows("sessions", rows, evidenceCount, ["logs"],
            ContractFields.For<ProjectedSessionSummary>());
    }
}

internal static class SessionsGetTool
{
    public static ToolRows RunFromQuery(SessionsGetQueryResult query, ToolWindow window, string sessionId) =>
        BuildResult(sessionId, query.SessionLogs, query.ExternalGateLogs, window);

    internal static ToolRows BuildResult(
        string sessionId,
        IReadOnlyList<SessionLogCandidate> sessionLogs,
        IReadOnlyList<SessionLogCandidate> externalGateLogs,
        ToolWindow window)
    {
        if (ClaudeCodeSessionAnalyzer.BuildDetail(sessionId, sessionLogs, externalGateLogs, window) is not
            { } result)
        {
            throw new ToolNotFoundException("session_id", sessionId);
        }

        return new ToolRows("session", [result.Detail], result.Examined, ["logs"],
            ContractFields.For<ProjectedSessionDetail>(), Single: true, PagedArrayMember: "tool_calls");
    }
}
