using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Nami.SemanticConventions;

namespace Nami.SkillMigrationPipeline;

/// <summary>
/// Middleware modeled on AgentFrameworkBook's DirectionChangeTracker:
/// emits an ActivityKind.Internal span for each migration skill/script step,
/// attaches an ActivityEvent when a compiler or test error surfaces, and
/// increments a Counter&lt;int&gt; using Nami.SemanticConventions.
/// </summary>
internal sealed class MigrationStepTracker(ActivitySource activitySource, Counter<int> stepCounter)
{
    public async ValueTask<object?> TrackStepAsync(
        AIAgent agent,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken)
    {
        using var activity = activitySource.StartActivity("Migration Pipeline Step", ActivityKind.Internal);
        activity?.SetTag(GenAiAttributes.AgentName, agent.Name);
        activity?.SetTag(GenAiAttributes.ToolName, context.Function.Name);

        var result = await next(context, cancellationToken);
        var text = result?.ToString() ?? string.Empty;
        var hasFailure = text.Contains("error CS", StringComparison.OrdinalIgnoreCase)
            || text.Contains("FAILED", StringComparison.OrdinalIgnoreCase);

        activity?.SetTag("migration.step.failed", hasFailure);

        stepCounter.Add(
            1,
            new KeyValuePair<string, object?>(GenAiAttributes.AgentName, agent.Name),
            new KeyValuePair<string, object?>(GenAiAttributes.ToolName, context.Function.Name),
            new KeyValuePair<string, object?>("failed", hasFailure));

        if (hasFailure)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Compiler or test failure in migration step");
            activity?.AddEvent(new ActivityEvent("Migration verification failure detected"));
        }

        return result;
    }
}
