using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nami.Instrumentation.Generators;

/// <summary>
///     Where the application runs a Microsoft.Agents.AI agent: <c>AIAgent.RunAsync</c> and <c>RunStreamingAsync</c>,
///     whichever way the agent was made (<c>AsAIAgent</c>, <c>new ChatClientAgent</c>, a builder). There nami switches on
///     the library's own <c>invoke_agent</c> telemetry, its <c>OpenTelemetryAgent</c>, unless the agent carries one
///     already (docs/specs/instrumentation.md).
/// </summary>
/// <remarks>
///     Each <c>OpenTelemetryAgent</c> makes its own <c>OpenTelemetryChatClient</c>, with an ActivitySource and a Meter
///     that live until it is disposed (Microsoft.Agents.AI 1.29.0, OpenTelemetryAgent.cs; 20,000 agents kept 84 MiB,
///     measured 2026-12-17), and disposing one ends the metrics of all the others. So nami makes one per provider for the
///     whole process, over a layer that hands each run to the agent it was asked of: the library reads the agent's id,
///     name and description per run, and the provider when it is made.
/// </remarks>
internal static class AgentRuns
{
    internal const string Agent = "Microsoft.Agents.AI.AIAgent";

    // Its own overloads take ChatClientAgentRunOptions and hand the run to AIAgent's with the options cast
    // (Microsoft.Agents.AI 1.29.0, ChatClient/ChatClientAgentCustomOptions.cs): a call with such options binds to them.
    private const string ChatClientAgent = "Microsoft.Agents.AI.ChatClientAgent";

    private static readonly SymbolDisplayFormat s_type = SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
        SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>Asked of every call in the application, so it looks at the name alone.</summary>
    public static bool MayBe(string? name) => name is "RunAsync" or "RunStreamingAsync";

    /// <summary>A run of an agent, as AIAgent declares it; null for any other method.</summary>
    public static IMethodSymbol? RunOf(IMethodSymbol method)
    {
        var declared = method.OriginalDefinition;
        return !declared.IsStatic && MayBe(declared.Name) &&
               declared.ContainingType?.ToDisplayString() is Agent or ChatClientAgent
            ? declared
            : null;
    }

    public static void Emit(SourceProductionContext production, ImmutableArray<AgentRun> runs)
    {
        if (runs.IsEmpty) return;

        var source = new StringBuilder(Interceptors.Header).Append("""
            namespace Nami.Instrumentation.Generated
            {
                /// <summary>Where the application runs an agent, nami switches on Microsoft.Agents.AI's own invoke_agent span.</summary>
                file static class NamiAgents
                {

            """);
        var overload = 0;
        foreach (var signature in runs.GroupBy(static run => run.Signature).OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            foreach (var run in signature.OrderBy(static run => run.Data, StringComparer.Ordinal))
                source.AppendLocation(run.Version, run.Data, run.Display);
            source.AppendLine(signature.First().Interceptor.Replace("$N", (overload++).ToString(System.Globalization.CultureInfo.InvariantCulture)))
                .AppendLine();
        }

        source.Append("""
                }

                /// <summary>
                ///     One OpenTelemetryAgent per provider for the process, over <see cref="NamiAgentTarget" />. An agent that
                ///     carries one of its own keeps it: a second would make a second invoke_agent span.
                /// </summary>
                file static class NamiAgentTelemetry
                {
                    private static readonly global::System.Collections.Generic.Dictionary<string, global::Microsoft.Agents.AI.OpenTelemetryAgent> s_agents = new();

                    internal static global::Microsoft.Agents.AI.AIAgent For(global::Microsoft.Agents.AI.AIAgent agent)
                    {
                        // A null agent fails as it does without nami.
                        if (agent is null || agent.GetService(typeof(global::Microsoft.Agents.AI.OpenTelemetryAgent)) is not null || WithinARun()) return agent!;
                        var metadata = agent.GetService(typeof(global::Microsoft.Agents.AI.AIAgentMetadata)) as global::Microsoft.Agents.AI.AIAgentMetadata;
                        global::Microsoft.Agents.AI.OpenTelemetryAgent telemetry;
                        lock (s_agents)
                        {
                            var provider = metadata?.ProviderName ?? "";
                            if (!s_agents.TryGetValue(provider, out telemetry!))
                                // Its spans are wanted, its metrics are the chat call's a second time: they stay out of the export.
                                s_agents.Add(provider, telemetry = global::Nami.Instrumentation.NamiInstrumentation.WithoutMetrics(
                                    "Experimental.Microsoft.Agents.AI", () => new global::Microsoft.Agents.AI.OpenTelemetryAgent(new NamiAgentTarget(metadata))));
                        }

                        NamiAgentTarget.Next = agent;
                        return telemetry;
                    }

                    internal static global::System.Collections.Generic.IAsyncEnumerable<global::Microsoft.Agents.AI.AgentResponseUpdate> Stream(
                        global::Microsoft.Agents.AI.AIAgent agent,
                        global::System.Func<global::Microsoft.Agents.AI.AIAgent, global::System.Collections.Generic.IAsyncEnumerable<global::Microsoft.Agents.AI.AgentResponseUpdate>> run) =>
                        agent is null ? run(agent!) : Enumerate(agent, run, default);

                    private static async global::System.Collections.Generic.IAsyncEnumerable<global::Microsoft.Agents.AI.AgentResponseUpdate> Enumerate(
                        global::Microsoft.Agents.AI.AIAgent agent,
                        global::System.Func<global::Microsoft.Agents.AI.AIAgent, global::System.Collections.Generic.IAsyncEnumerable<global::Microsoft.Agents.AI.AgentResponseUpdate>> run,
                        [global::System.Runtime.CompilerServices.EnumeratorCancellation] global::System.Threading.CancellationToken cancellationToken)
                    {
                        try
                        {
                            // Two streams made before either is enumerated each find their own agent here.
                            await foreach (var update in run(For(agent)).WithCancellation(cancellationToken).ConfigureAwait(false)) yield return update;
                        }
                        finally
                        {
                            NamiAgentTarget.Clear(agent);
                        }
                    }

                    /// <summary>
                    ///     An agent the application's code runs within another agent's run, such as a layer handing the run to
                    ///     the agent it wraps, is that run: it has its span. A tool that runs an agent starts a run of its own.
                    /// </summary>
                    private static bool WithinARun()
                    {
                        for (var activity = global::System.Diagnostics.Activity.Current; activity is not null; activity = activity.Parent)
                        {
                            switch (activity.GetTagItem("gen_ai.operation.name") as string)
                            {
                                case "execute_tool": return false;
                                case "invoke_agent": return true;
                            }
                        }

                        return false;
                    }
                }

                /// <summary>
                ///     What the shared OpenTelemetryAgent wraps: the agent the application ran, in this flow. The library
                ///     reads its id, name and description while it opens the span, then runs it here.
                /// </summary>
                file sealed class NamiAgentTarget(global::Microsoft.Agents.AI.AIAgentMetadata? metadata) : global::Microsoft.Agents.AI.AIAgent
                {
                    private static readonly global::System.Threading.AsyncLocal<global::Microsoft.Agents.AI.AIAgent?> s_next = new();

                    internal static global::Microsoft.Agents.AI.AIAgent? Next
                    {
                        set => s_next.Value = value;
                    }

                    private static global::Microsoft.Agents.AI.AIAgent Current => s_next.Value ?? throw new global::System.InvalidOperationException(
                        "This agent belongs to nami and runs the agents nami reports. Run the agent it was asked from.");

                    internal static void Clear(global::Microsoft.Agents.AI.AIAgent agent)
                    {
                        if (ReferenceEquals(s_next.Value, agent)) s_next.Value = null;
                    }

                    // The run starts here: the agent is taken, so that an agent it runs in turn is not mistaken for it.
                    private static global::Microsoft.Agents.AI.AIAgent Take()
                    {
                        var agent = Current;
                        s_next.Value = null;
                        return agent;
                    }

                    protected override string IdCore => s_next.Value?.Id ?? "nami";

                    public override string? Name => s_next.Value?.Name;

                    public override string? Description => s_next.Value?.Description;

                    public override object? GetService(global::System.Type serviceType, object? serviceKey = null) =>
                        serviceKey is null && serviceType == typeof(global::Microsoft.Agents.AI.AIAgentMetadata) ? metadata : null;

                    protected override global::System.Threading.Tasks.Task<global::Microsoft.Agents.AI.AgentResponse> RunCoreAsync(
                        global::System.Collections.Generic.IEnumerable<global::Microsoft.Extensions.AI.ChatMessage> messages,
                        global::Microsoft.Agents.AI.AgentSession? session = null, global::Microsoft.Agents.AI.AgentRunOptions? options = null,
                        global::System.Threading.CancellationToken cancellationToken = default) =>
                        Take().RunAsync(messages, session, options, cancellationToken);

                    protected override global::System.Collections.Generic.IAsyncEnumerable<global::Microsoft.Agents.AI.AgentResponseUpdate> RunCoreStreamingAsync(
                        global::System.Collections.Generic.IEnumerable<global::Microsoft.Extensions.AI.ChatMessage> messages,
                        global::Microsoft.Agents.AI.AgentSession? session = null, global::Microsoft.Agents.AI.AgentRunOptions? options = null,
                        global::System.Threading.CancellationToken cancellationToken = default) =>
                        Take().RunStreamingAsync(messages, session, options, cancellationToken);

                    protected override global::System.Threading.Tasks.ValueTask<global::Microsoft.Agents.AI.AgentSession> CreateSessionCoreAsync(
                        global::System.Threading.CancellationToken cancellationToken = default) =>
                        Current.CreateSessionAsync(cancellationToken);

                    protected override global::System.Threading.Tasks.ValueTask<global::Microsoft.Agents.AI.AgentSession> DeserializeSessionCoreAsync(
                        global::System.Text.Json.JsonElement serializedState, global::System.Text.Json.JsonSerializerOptions? jsonSerializerOptions = null,
                        global::System.Threading.CancellationToken cancellationToken = default) =>
                        Current.DeserializeSessionAsync(serializedState, jsonSerializerOptions, cancellationToken);

                    protected override global::System.Threading.Tasks.ValueTask<global::System.Text.Json.JsonElement> SerializeSessionCoreAsync(
                        global::Microsoft.Agents.AI.AgentSession session, global::System.Text.Json.JsonSerializerOptions? jsonSerializerOptions = null,
                        global::System.Threading.CancellationToken cancellationToken = default) =>
                        Current.SerializeSessionAsync(session, jsonSerializerOptions, cancellationToken);
                }
            }

            """);
        production.AddSource("NamiAgents.g.cs", source.ToString());
    }

    /// <summary>The interceptor of one overload: the same parameters, the call made on what <c>NamiAgentTelemetry.For</c> gives.</summary>
    public static string InterceptorFor(IMethodSymbol run)
    {
        var typeParameters = run.TypeParameters.IsEmpty ? "" : "<" + string.Join(", ", run.TypeParameters.Select(static t => t.Name)) + ">";
        var parameters = string.Concat(run.Parameters.Select(static p => ", " + p.Type.ToDisplayString(s_type) + " " + p.Name));
        var arguments = string.Join(", ", run.Parameters.Select(static p => p.Name));
        var head = $"        internal static {run.ReturnType.ToDisplayString(s_type)} {run.Name}WithNami$N{typeParameters}(this {run.ContainingType.ToDisplayString(s_type)} agent{parameters}) =>\n";
        // A stream runs when it is enumerated, not when it is made: nami chooses the agent then, in the flow that enumerates.
        return run.Name == "RunStreamingAsync"
            ? head + $"            NamiAgentTelemetry.Stream(agent, telemetry => telemetry.RunStreamingAsync{typeParameters}({arguments}));"
            : head.Replace(" =>\n", "\n") +
              "        {\n" +
              "            var telemetry = NamiAgentTelemetry.For(agent);\n" +
              "            // A run that fails before it starts leaves no agent behind for the next one.\n" +
              $"            try {{ return telemetry.{run.Name}{typeParameters}({arguments}); }}\n" +
              "            finally { NamiAgentTarget.Clear(agent); }\n" +
              "        }";
    }
}

/// <summary>One run of an agent in the application, as values that compare; empty data for any other call.</summary>
internal readonly record struct AgentRun(string Signature, string Interceptor, int Version, string Data, string Display)
{
    public static AgentRun From(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        return Calls.Knows(context, AgentRuns.Agent) && Calls.MethodOf(context, cancellationToken) is { } method &&
               AgentRuns.RunOf(method) is { } run &&
               Interceptors.LocationOf(context.SemanticModel, invocation, cancellationToken) is { } location
            ? new AgentRun(run.ToDisplayString(), AgentRuns.InterceptorFor(run), location.Version, location.Data, location.GetDisplayLocation())
            : new AgentRun("", "", 0, "", "");
    }
}
