using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;

namespace Nami.HarnessHillclimber;

internal sealed class HillclimbEvalContext(string expectedSignal, int duplicateCalls, long totalTokens)
    : EvaluationContext("HillclimbCase", [new TextContent(expectedSignal)])
{
    public string ExpectedSignal { get; } = expectedSignal;
    public int DuplicateCalls { get; } = duplicateCalls;
    public long TotalTokens { get; } = totalTokens;
}

internal sealed class HillclimbEvaluator : IEvaluator
{
    public const string QualityMetric = "nami.hillclimb.quality";
    public const string DuplicateCallsMetric = "nami.hillclimb.duplicate_tool_calls";
    public const string TokensMetric = "nami.hillclimb.tokens";

    public IReadOnlyCollection<string> EvaluationMetricNames { get; } =
    [
        QualityMetric,
        DuplicateCallsMetric,
        TokensMetric
    ];

    public ValueTask<EvaluationResult> EvaluateAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        ChatConfiguration? chatConfiguration = null,
        IEnumerable<EvaluationContext>? additionalContext = null,
        CancellationToken cancellationToken = default)
    {
        var ctx = additionalContext?.OfType<HillclimbEvalContext>().FirstOrDefault();
        var text = modelResponse.Text ?? string.Empty;
        var score = ctx is not null && text.Contains(ctx.ExpectedSignal, StringComparison.OrdinalIgnoreCase)
            ? 1.0
            : 0.0;

        var result = new EvaluationResult(
            new NumericMetric(QualityMetric, score),
            new NumericMetric(DuplicateCallsMetric, ctx?.DuplicateCalls ?? 0),
            new NumericMetric(TokensMetric, ctx?.TotalTokens ?? 0));

        return ValueTask.FromResult(result);
    }
}
