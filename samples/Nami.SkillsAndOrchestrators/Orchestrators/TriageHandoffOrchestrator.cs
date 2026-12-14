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
internal sealed class TriageHandoffOrchestrator
{
    private readonly AIAgent _triageAgent;
    private readonly IReadOnlyDictionary<string, AIAgent> _specialists;
    private readonly ActivitySource _activitySource;
    private readonly Counter<int> _handoffCounter;

    public TriageHandoffOrchestrator(
        AIAgent triageAgent,
        IReadOnlyDictionary<string, AIAgent> specialists,
        ActivitySource activitySource,
        Counter<int> handoffCounter)
    {
        if (specialists.Count is 0)
        {
            throw new ArgumentException("At least one specialist agent is required.", nameof(specialists));
        }

        _triageAgent = triageAgent;
        _specialists = specialists;
        _activitySource = activitySource;
        _handoffCounter = handoffCounter;
    }

    public async Task<string> RunAsync(string alertPrompt, CancellationToken cancellationToken = default)
    {
        using var root = _activitySource.StartActivity("Orchestrator Triage Handoff", ActivityKind.Internal);
        root?.SetTag("orchestrator.kind", "handoff");

        var triageResponse = await _triageAgent.RunAsync(
            $"Classify this alert and reply with exactly one specialist key ({string.Join(", ", _specialists.Keys)}): {alertPrompt}",
            cancellationToken: cancellationToken);

        var matchedKey =
            _specialists.Keys.FirstOrDefault(key =>
                triageResponse.Text.Contains(key, StringComparison.OrdinalIgnoreCase));

        var usedFallback = matchedKey is null;
        var selectedKey = matchedKey ?? _specialists.Keys.First();

        _handoffCounter.Add(
            1,
            new KeyValuePair<string, object?>(GenAiAttributes.AgentName, _triageAgent.Name),
            new KeyValuePair<string, object?>("handoff.target", selectedKey),
            new KeyValuePair<string, object?>("handoff.fallback", usedFallback));

        root?.SetTag("handoff.target", selectedKey);
        root?.SetTag("handoff.fallback", usedFallback);

        if (usedFallback)
        {
            root?.AddEvent(new ActivityEvent("Triage routing fallback triggered"));
        }

        root?.AddEvent(new ActivityEvent($"Handoff to {selectedKey}"));

        var specialist = _specialists[selectedKey];
        var specialistResponse = await specialist.RunAsync(alertPrompt, cancellationToken: cancellationToken);
        return $"[handoff -> {selectedKey}, fallback={usedFallback}]\n{specialistResponse.Text}";
    }
}
