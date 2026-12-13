using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Nami.SemanticConventions;

namespace Nami.SkillMigrationPipeline;

/// <summary>
/// Middleware modeled on AgentFrameworkBook's DirectionChangeTracker:
/// emits an ActivityKind.Internal span for each migration skill/script step,
/// detects failure from the actual process exit code, attaches an ActivityEvent on failure,
/// and increments a Counter&lt;int&gt;.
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
        var hasExitCode = TryExtractExitCode(text, out var exitCode);
        var hasFailure = hasExitCode && exitCode != 0;

        if (hasExitCode)
        {
            activity?.SetTag("migration.step.exit_code", exitCode);
        }

        activity?.SetTag("migration.step.failed", hasFailure);

        stepCounter.Add(
            1,
            new KeyValuePair<string, object?>(GenAiAttributes.AgentName, agent.Name),
            new KeyValuePair<string, object?>(GenAiAttributes.ToolName, context.Function.Name),
            new KeyValuePair<string, object?>("failed", hasFailure));

        if (hasFailure)
        {
            activity?.SetStatus(ActivityStatusCode.Error, $"Migration step exited with code {exitCode}");
            activity?.AddEvent(new ActivityEvent("Migration verification failure detected"));
        }

        return result;
    }

    private static bool TryExtractExitCode(string output, out int exitCode)
    {
        const string Prefix = "exit=";
        var span = output.AsSpan().TrimStart();
        if (!span.StartsWith(Prefix, StringComparison.Ordinal))
        {
            exitCode = 0;
            return false;
        }

        var rest = span[Prefix.Length..];
        var lineEnd = rest.IndexOfAny('\r', '\n');
        var token = lineEnd >= 0 ? rest[..lineEnd] : rest;
        if (token.IsEmpty)
        {
            exitCode = 0;
            return false;
        }

        var negative = token[0] == '-';
        var digits = negative ? token[1..] : token;
        if (digits.IsEmpty)
        {
            exitCode = 0;
            return false;
        }

        var value = 0;
        foreach (var ch in digits)
        {
            if (ch is < '0' or > '9')
            {
                exitCode = 0;
                return false;
            }

            value = (value * 10) + (ch - '0');
        }

        exitCode = negative ? -value : value;
        return true;
    }
}
