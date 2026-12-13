using System.ComponentModel;
using Microsoft.Agents.AI;

namespace Nami.SkillsAndOrchestrators.Skills;

internal static class NamiSkills
{
    public static AgentInlineSkill CreateScrubLeakAuditSkill() =>
        new AgentInlineSkill(
                "scrub-leak-audit",
                "Audit nami traces and logs for unredacted secrets, bearer tokens, or PII.",
                """
                Inspect recent spans and logs via nami's MCP tools for unredacted credentials, bearer tokens, or email addresses.
                Verify whether nami's collector sanitization replaced sensitive values.
                Report exact span names and attribute keys for any finding.
                """)
            .AddScript("CheckRedactionPatterns", CheckRedactionPatternsAsync);

    public static AgentInlineSkill CreateLatencyRegressionSkill() =>
        new AgentInlineSkill(
                "latency-regression",
                "Investigate P95 latency spikes and isolate critical-path bottlenecks in nami traces.",
                """
                Compare baseline P95 latency against the current window using nami's MCP tools.
                Identify the slowest child spans (DB queries, lock waits, or external calls) on the critical path.
                Return a concise root-cause summary with span durations.
                """)
            .AddScript("ClassifyLatencyDelta", ClassifyLatencyDeltaAsync);

    [Description("Scan a trace payload snippet for unredacted secret or PII patterns.")]
    private static Task<string> CheckRedactionPatternsAsync(
        [Description("Raw attribute snippet from a nami span")]
        string snippet)
    {
        var hasBearer = snippet.Contains("Bearer ", StringComparison.OrdinalIgnoreCase);
        var hasEmail = snippet.Contains('@', StringComparison.Ordinal);
        return Task.FromResult($"bearer_detected={hasBearer}; email_detected={hasEmail}");
    }

    [Description("Classify whether a P95 latency delta constitutes a regression.")]
    private static Task<string> ClassifyLatencyDeltaAsync(
        [Description("Baseline P95 in milliseconds")]
        double baselineP95Ms,
        [Description("Current P95 in milliseconds")]
        double currentP95Ms)
    {
        var ratio = baselineP95Ms <= 0 ? 1.0 : currentP95Ms / baselineP95Ms;
        var severity = ratio >= 2.0 ? "critical" : ratio >= 1.35 ? "warning" : "normal";
        return Task.FromResult($"ratio={ratio:F2}x; severity={severity}");
    }
}
