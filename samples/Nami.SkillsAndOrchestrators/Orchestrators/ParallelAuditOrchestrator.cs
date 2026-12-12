using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Agents.AI;

namespace Nami.SkillsAndOrchestrators.Orchestrators;

/// <summary>
/// Concurrent fan-out / fan-in orchestrator: runs all specialist agents in parallel
/// and synthesizes one consolidated report via a synthesizer agent.
/// </summary>
internal sealed class ParallelAuditOrchestrator(
    IReadOnlyList<AIAgent> auditors,
    AIAgent synthesizer,
    ActivitySource activitySource,
    Counter<int> fanOutCounter)
{
    public async Task<string> RunAsync(string auditScope, CancellationToken cancellationToken = default)
    {
        using var root = activitySource.StartActivity("Orchestrator Parallel Audit", ActivityKind.Internal);
        root?.SetTag("orchestrator.kind", "parallel-fan-out");
        root?.SetTag("orchestrator.worker_count", auditors.Count);

        fanOutCounter.Add(auditors.Count, new KeyValuePair<string, object?>("orchestrator.kind", "parallel-fan-out"));

        var tasks = auditors.Select(async auditor =>
        {
            var response = await auditor.RunAsync(auditScope, cancellationToken: cancellationToken);
            return $"## {auditor.Name}\n{response.Text}";
        });

        var reports = await Task.WhenAll(tasks);
        root?.AddEvent(new ActivityEvent("All parallel auditors completed"));

        var combined = string.Join("\n\n", reports);
        var finalResponse = await synthesizer.RunAsync(
            $"Synthesize these specialist audit reports into one prioritized action list:\n\n{combined}",
            cancellationToken: cancellationToken);

        return finalResponse.Text;
    }
}
