using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Nami.SemanticConventions;

namespace Nami.HarnessHillclimber;

/// <summary>
/// Middleware modeled on AgentFrameworkBook's DirectionChangeTracker:
/// emits an ActivityKind.Internal span, an ActivityEvent when a duplicate tool call
/// (matched by function name + canonically sorted arguments) occurs, and increments a Counter&lt;int&gt;.
/// </summary>
internal sealed class TraceAntiPatternTracker(ActivitySource activitySource, Counter<int> antiPatternCounter)
{
    private readonly HashSet<string> _seenCalls = new(StringComparer.Ordinal);

    public int DuplicateCalls { get; private set; }

    public void Reset()
    {
        _seenCalls.Clear();
        DuplicateCalls = 0;
    }

    public async ValueTask<object?> TrackAntiPatternAsync(
        AIAgent agent,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken)
    {
        var signature = BuildCanonicalSignature(context.Function.Name, context.Arguments);
        var isDuplicate = !_seenCalls.Add(signature);
        if (isDuplicate)
        {
            DuplicateCalls++;
        }

        using var activity = activitySource.StartActivity("Detect Harness Anti-Pattern", ActivityKind.Internal);
        activity?.SetTag(GenAiAttributes.AgentName, agent.Name);
        activity?.SetTag(GenAiAttributes.ToolName, context.Function.Name);
        activity?.SetTag("hillclimb.antipattern.duplicate_tool_call", isDuplicate);

        if (isDuplicate)
        {
            antiPatternCounter.Add(
                1,
                new KeyValuePair<string, object?>(GenAiAttributes.AgentName, agent.Name),
                new KeyValuePair<string, object?>(GenAiAttributes.ToolName, context.Function.Name),
                new KeyValuePair<string, object?>("kind", "duplicate_tool_call"));
            activity?.AddEvent(new ActivityEvent("Duplicate tool call detected"));
        }

        return await next(context, cancellationToken);
    }

    private static string BuildCanonicalSignature(string functionName, AIFunctionArguments arguments)
    {
        var builder = new StringBuilder(functionName);
        builder.Append('(');

        var first = true;
        foreach (var pair in arguments.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            if (!first)
            {
                builder.Append('&');
            }

            first = false;
            builder.Append(pair.Key);
            builder.Append('=');
            builder.Append(pair.Value?.ToString() ?? "<null>");
        }

        builder.Append(')');
        return builder.ToString();
    }
}
