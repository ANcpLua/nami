using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;

namespace Nami.ChaosBenchmark;

internal sealed class ChaosEvalContext(string scenarioId, string expectedKeyword, int toolCalls, long totalTokens)
    : EvaluationContext("ChaosScenario", [new TextContent($"{scenarioId}:{expectedKeyword}")])
{
    public string ScenarioId { get; } = scenarioId;
    public string ExpectedKeyword { get; } = expectedKeyword;
    public int ToolCalls { get; } = toolCalls;
    public long TotalTokens { get; } = totalTokens;
}

internal sealed class RootCauseEvaluator : IEvaluator
{
    public const string RootCauseHitMetric = "nami.chaos.root_cause_hit";
    public const string ToolCallsMetric = "nami.chaos.tool_calls";
    public const string TotalTokensMetric = "nami.chaos.total_tokens";

    public IReadOnlyCollection<string> EvaluationMetricNames { get; } =
    [
        RootCauseHitMetric,
        ToolCallsMetric,
        TotalTokensMetric
    ];

    public ValueTask<EvaluationResult> EvaluateAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        ChatConfiguration? chatConfiguration = null,
        IEnumerable<EvaluationContext>? additionalContext = null,
        CancellationToken cancellationToken = default)
    {
        var ctx = additionalContext?.OfType<ChaosEvalContext>().FirstOrDefault();
        var text = modelResponse.Text;
        var hit = ctx is not null
                  && ctx.ToolCalls > 0
                  && text.Contains(ctx.ExpectedKeyword, StringComparison.OrdinalIgnoreCase);

        var result = new EvaluationResult(
            new BooleanMetric(RootCauseHitMetric, hit, ctx is null
                ? "No ChaosEvalContext supplied."
                : $"Expected keyword '{ctx.ExpectedKeyword}' for scenario '{ctx.ScenarioId}'."),
            new NumericMetric(ToolCallsMetric, ctx?.ToolCalls ?? 0),
            new NumericMetric(TotalTokensMetric, ctx?.TotalTokens ?? 0));

        return ValueTask.FromResult(result);
    }
}
