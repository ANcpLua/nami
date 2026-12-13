using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nami.HarnessHillclimber;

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

[JsonSerializable(typeof(HillclimbCaseRecord))]
internal sealed partial class HillclimbCompactJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(HillclimbRoundSummary))]
internal sealed partial class HillclimbIndentedJsonContext : JsonSerializerContext;

/// <summary>
/// Implements the hillclimb skill's discipline (eval-hillclimb.md / cost-hillclimb.md):
/// per-round vN/results.jsonl persistence via source-generated JSON, recomputed headline metrics
/// from raw rows, and strict guardrail + noise-floor gating before accepting a candidate edit.
/// </summary>
internal static class HillclimbGate
{
    private const string OpenTag = "<instructions>";
    private const string CloseTag = "</instructions>";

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

        return qualityHeld && (tokenReduction >= minTokenReductionRatio ||
                               candidate.MeanQuality > baseline.MeanQuality + qualityNoiseFloor);
    }

    public static bool TryExtractCandidateInstructions(IEnumerable<string> transcripts, out string candidate)
    {
        foreach (var transcript in transcripts)
        {
            var start = transcript.IndexOf(OpenTag, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                continue;
            }

            var contentStart = start + OpenTag.Length;
            var end = transcript.IndexOf(CloseTag, contentStart, StringComparison.OrdinalIgnoreCase);
            if (end <= contentStart)
            {
                continue;
            }

            var extracted = transcript[contentStart..end].Trim();
            if (extracted.Length > 0)
            {
                candidate = extracted;
                return true;
            }
        }

        candidate = string.Empty;
        return false;
    }

    public static async Task WriteRoundResultsAsync(
        string roundDir,
        IReadOnlyList<HillclimbCaseRecord> rows,
        HillclimbRoundSummary summary,
        CancellationToken ct)
    {
        Directory.CreateDirectory(roundDir);
        var jsonlPath = Path.Combine(roundDir, "results.jsonl");
        await using (var writer = new StreamWriter(jsonlPath, false))
        {
            foreach (var row in rows)
            {
                var line = JsonSerializer.Serialize(row, HillclimbCompactJsonContext.Default.HillclimbCaseRecord);
                await writer.WriteLineAsync(line.AsMemory(), ct);
            }
        }

        var summaryPath = Path.Combine(roundDir, "summary.json");
        var summaryJson = JsonSerializer.Serialize(summary, HillclimbIndentedJsonContext.Default.HillclimbRoundSummary);
        await File.WriteAllTextAsync(summaryPath, summaryJson, ct);
    }
}
