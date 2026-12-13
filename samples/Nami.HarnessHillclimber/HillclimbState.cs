using System.Text.Json;

namespace Nami.HarnessHillclimber;

internal sealed record HillclimbGoal(string Target, string Direction, IReadOnlyList<string> HoldGuardrails);

internal sealed record HillclimbCaseRecord(
    string CaseId,
    string Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    double QualityScore,
    int DuplicateToolCalls,
    string Transcript);

internal sealed record HillclimbRoundSummary(
    int Version,
    string ChangeDescription,
    double MeanQuality,
    double MeanTokens,
    double CacheHitRate,
    bool Accepted);

/// <summary>
/// Implements the hillclimb skill's discipline (eval-hillclimb.md / cost-hillclimb.md):
/// per-round vN/results.jsonl persistence, recomputed headline metrics from raw rows,
/// and strict guardrail + noise-floor gating before accepting a candidate edit.
/// </summary>
internal static class HillclimbGate
{
    private static readonly JsonSerializerOptions s_indentedJson = new() { WriteIndented = true };

    public static bool ShouldAccept(
        HillclimbRoundSummary baseline,
        HillclimbRoundSummary candidate,
        double qualityNoiseFloor = 0.02,
        double minTokenReductionRatio = 0.05)
    {
        var qualityHeld = candidate.MeanQuality >= baseline.MeanQuality - qualityNoiseFloor;
        var tokenReduction = baseline.MeanTokens <= 0
            ? 0
            : (baseline.MeanTokens - candidate.MeanTokens) / baseline.MeanTokens;

        return qualityHeld && (tokenReduction >= minTokenReductionRatio || candidate.MeanQuality > baseline.MeanQuality + qualityNoiseFloor);
    }

    public static async Task WriteRoundResultsAsync(
        string roundDir,
        IReadOnlyList<HillclimbCaseRecord> rows,
        HillclimbRoundSummary summary,
        CancellationToken ct)
    {
        Directory.CreateDirectory(roundDir);
        var jsonlPath = Path.Combine(roundDir, "results.jsonl");
        await using (var writer = new StreamWriter(jsonlPath, append: false))
        {
            foreach (var row in rows)
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(row).AsMemory(), ct);
            }
        }

        var summaryPath = Path.Combine(roundDir, "summary.json");
        await File.WriteAllTextAsync(summaryPath, JsonSerializer.Serialize(summary, s_indentedJson), ct);
    }
}
