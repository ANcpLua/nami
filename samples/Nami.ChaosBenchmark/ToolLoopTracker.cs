using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Nami.SemanticConventions;

namespace Nami.ChaosBenchmark;

/// <summary>
/// Tool-invocation middleware modeled on AgentFrameworkBook's DirectionChangeTracker:
/// emits an ActivityKind.Internal span, an ActivityEvent on repeated tool calls, and a
/// Counter&lt;int&gt; using Nami.SemanticConventions.
/// </summary>
internal sealed class ToolLoopTracker(ActivitySource activitySource, Counter<int> toolCallCounter)
{
    private string? _previousToolName;
    private int _consecutiveCount;

    public int TotalToolCalls { get; private set; }
    public int RepeatedToolLoops { get; private set; }

    public void Reset()
    {
        _previousToolName = null;
        _consecutiveCount = 0;
        TotalToolCalls = 0;
        RepeatedToolLoops = 0;
    }

    public async ValueTask<object?> TrackToolCallAsync(
        AIAgent agent,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken)
    {
        var toolName = context.Function.Name;
        TotalToolCalls++;

        if (string.Equals(_previousToolName, toolName, StringComparison.Ordinal))
        {
            _consecutiveCount++;
        }
        else
        {
            _previousToolName = toolName;
            _consecutiveCount = 1;
        }

        var isLoop = _consecutiveCount >= 3;
        if (isLoop)
        {
            RepeatedToolLoops++;
        }

        using var activity = activitySource.StartActivity("Detect Agent Tool Loop", ActivityKind.Internal);
        activity?.SetTag(GenAiAttributes.AgentName, agent.Name);
        activity?.SetTag(GenAiAttributes.ToolName, toolName);
        activity?.SetTag("chaos.tool.consecutive_count", _consecutiveCount);
        activity?.SetTag("chaos.tool.loop_detected", isLoop);

        toolCallCounter.Add(
            1,
            new KeyValuePair<string, object?>(GenAiAttributes.AgentName, agent.Name),
            new KeyValuePair<string, object?>(GenAiAttributes.ToolName, toolName),
            new KeyValuePair<string, object?>("loop", isLoop));

        if (isLoop)
        {
            activity?.AddEvent(new ActivityEvent("Agent tool loop detected"));
        }

        return await next(context, cancellationToken);
    }
}
