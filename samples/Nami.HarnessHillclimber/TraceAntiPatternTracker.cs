using System.Collections;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Json;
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
            AppendCanonicalValue(builder, pair.Value);
        }

        builder.Append(')');
        return builder.ToString();
    }

    private static void AppendCanonicalValue(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null:
                builder.Append("<null>");
                return;
            case string text:
                builder.Append(text);
                return;
            case JsonElement json:
                AppendCanonicalJson(builder, json);
                return;
            case IDictionary dictionary:
            {
                var entries = new List<(string Key, object? Value)>(dictionary.Count);
                foreach (DictionaryEntry entry in dictionary)
                {
                    entries.Add((entry.Key.ToString() ?? "<null>", entry.Value));
                }

                AppendCanonicalEntries(builder, entries);
                return;
            }
            case IReadOnlyDictionary<string, object?> readOnlyDictionary:
            {
                var entries = new List<(string Key, object? Value)>(readOnlyDictionary.Count);
                foreach (var entry in readOnlyDictionary)
                {
                    entries.Add((entry.Key, entry.Value));
                }

                AppendCanonicalEntries(builder, entries);
                return;
            }
            case IEnumerable sequence:
            {
                builder.Append('[');
                var first = true;
                foreach (var item in sequence)
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    AppendCanonicalValue(builder, item);
                }

                builder.Append(']');
                return;
            }
            case IFormattable formattable:
                builder.Append(formattable.ToString(null, CultureInfo.InvariantCulture));
                return;
            default:
                builder.Append(value.ToString() ?? "<null>");
                return;
        }
    }

    private static void AppendCanonicalEntries(StringBuilder builder, List<(string Key, object? Value)> entries)
    {
        builder.Append('{');
        entries.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
        for (var i = 0; i < entries.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(entries[i].Key);
            builder.Append('=');
            AppendCanonicalValue(builder, entries[i].Value);
        }

        builder.Append('}');
    }

    private static void AppendCanonicalJson(StringBuilder builder, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                builder.Append('{');
                var first = true;
                foreach (var property in element.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    builder.Append(property.Name);
                    builder.Append(':');
                    AppendCanonicalJson(builder, property.Value);
                }

                builder.Append('}');
                return;
            }
            case JsonValueKind.Array:
            {
                builder.Append('[');
                var first = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    AppendCanonicalJson(builder, item);
                }

                builder.Append(']');
                return;
            }
            default:
                builder.Append(element.GetRawText());
                return;
        }
    }
}
