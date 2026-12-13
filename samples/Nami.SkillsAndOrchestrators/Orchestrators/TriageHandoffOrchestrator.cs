using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Agents.AI;
using Nami.SemanticConventions;

namespace Nami.SkillsAndOrchestrators.Orchestrators;

/// <summary>
/// Handoff orchestrator: triages an incoming alert and routes it to the matching specialist agent,
/// emitting an ActivityKind.Internal handoff span, ActivityEvent (including explicit fallback telemetry),
/// and Counter&lt;int&gt;.
/// </summary>
internal sealed class TriageHandoffOrchestrator(
    AIAgent triageAgent,
    IReadOnlyDictionary<string, AIAgent> specialists,
    ActivitySource activitySource,
    Counter<int> handoffCounter)
{
    public async Task<string> RunAsync(string alertPrompt, CancellationToken cancellationToken = default)
    {
        using var root = activitySource.StartActivity("Orchestrator Triage Handoff", ActivityKind.Internal);
        root?.SetTag("orchestrator.kind", "handoff");

        var triageResponse = await triageAgent.RunAsync(
            $"Classify this alert and reply with exactly one specialist key ({string.Join(", ", specialists.Keys)}): {alertPrompt}",
            cancellationToken: cancellationToken);

        var matchedKey =
            specialists.Keys.FirstOrDefault(key =>
                triageResponse.Text.Contains(key, StringComparison.OrdinalIgnoreCase));

        var usedFallback = matchedKey is null;
        var selectedKey = matchedKey ?? specialists.Keys.First();

        handoffCounter.Add(
            1,
            new KeyValuePair<string, object?>(GenAiAttributes.AgentName, triageAgent.Name),
            new KeyValuePair<string, object?>("handoff.target", selectedKey),
            new KeyValuePair<string, object?>("handoff.fallback", usedFallback));

        root?.SetTag("handoff.target", selectedKey);
        root?.SetTag("handoff.fallback", usedFallback);

        if (usedFallback)
        {
            root?.AddEvent(new ActivityEvent("Triage routing fallback triggered"));
        }

        root?.AddEvent(new ActivityEvent($"Handoff to {selectedKey}"));

        var specialist = specialists[selectedKey];
        var specialistResponse = await specialist.RunAsync(alertPrompt, cancellationToken: cancellationToken);
        return $"[handoff -> {selectedKey}, fallback={usedFallback}]\n{specialistResponse.Text}";
    }
}
