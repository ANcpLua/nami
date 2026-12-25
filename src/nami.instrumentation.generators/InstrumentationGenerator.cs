using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nami.Instrumentation.Generators;

/// <summary>
///     Gives an application nami's instrumentation without a line written by its developer
///     (docs/specs/instrumentation.md): a module initializer that starts the export, interceptors where the application
///     builds what its loggers come from (<see cref="LoggingRoots" />), and one interceptor where it builds a chat
///     client, which switches on the telemetry Microsoft.Extensions.AI already has unless the model call has an owner. What it does not cover is named by <see cref="InstrumentationAnalyzer" />.
/// </summary>
[Generator]
public sealed class InstrumentationGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var application = context.CompilationProvider.Select(static (compilation, _) => Application.From(compilation));
        context.RegisterSourceOutput(application, static (production, app) =>
        {
            if (app.Abi.State == RuntimeAbiState.Mismatched) production.ReportDiagnostic(app.Abi.ToDiagnostic());
        });
        var choice = context.AnalyzerConfigOptionsProvider.Select(static (options, _) => ExportChoice.From(options.GlobalOptions));
        var ownExport = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is InvocationExpressionSyntax call && OpenTelemetrySetup.MayBe(NameOf(call)),
                static (syntax, cancellationToken) =>
                    OpenTelemetrySetup.Types.Any(type => Calls.Knows(syntax, type)) &&
                    Calls.MethodOf(syntax, cancellationToken) is { } method && OpenTelemetrySetup.Is(method) &&
                    !Interceptors.InExpressionTree(syntax.Node, syntax.SemanticModel, cancellationToken))
            .Where(static found => found)
            .Collect()
            .Select(static (found, _) => found.Length != 0);
        // One owner of the export, as of every span: a second provider in the process would send each span twice and
        // override the application's sampling. The developer's own word goes first.
        var exports = application.Combine(choice).Combine(ownExport)
            .Select(static (input, _) => (App: input.Left.Left, Starts: input.Left.Right ?? !input.Right, Wherever: input.Left.Right is true));
        context.RegisterSourceOutput(exports, static (production, input) =>
        {
            if (input.Starts) EmitStartup(production, input.App, input.Wherever);
        });

        // Where nami exports, the application's loggers write to it too, added where they are built.
        var loggingRoots = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is InvocationExpressionSyntax { ArgumentList.Arguments.Count: <= 3 } call &&
                                    LoggingRoots.MayBe(NameOf(call)),
                static (syntax, cancellationToken) => LoggingRoot.From(syntax, cancellationToken))
            .Where(static root => root.Data.Length != 0)
            .Collect();
        context.RegisterSourceOutput(loggingRoots.Combine(exports), static (production, input) =>
        {
            var (roots, (app, starts, _)) = input;
            if (starts && app.IsExecutable && app.CanIntercept) LoggingRoots.Emit(production, roots);
        });

        // Where the application runs a Microsoft.Agents.AI agent, its own invoke_agent telemetry is switched on.
        var agentRuns = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is InvocationExpressionSyntax call && AgentRuns.MayBe(NameOf(call)),
                static (syntax, cancellationToken) => AgentRun.From(syntax, cancellationToken))
            .Where(static run => run.Data.Length != 0)
            .Collect();
        context.RegisterSourceOutput(agentRuns.Combine(application), static (production, input) =>
        {
            if (input.Right.CanIntercept && input.Right.HasAgents) AgentRuns.Emit(production, input.Left);
        });

        var builds = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is InvocationExpressionSyntax { ArgumentList.Arguments.Count: <= 1 } call &&
                                    NameOf(call) == "Build",
                static (syntax, cancellationToken) => Build.From(syntax, cancellationToken))
            .Where(static build => build.Data.Length != 0)
            .Collect();
        context.RegisterSourceOutput(builds.Combine(application),
            static (production, input) => EmitChatClients(production, input.Left, input.Right));
    }

    internal static string? NameOf(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => null
    };

    private static void EmitStartup(SourceProductionContext production, Application app, bool wherever)
    {
        if (!app.IsExecutable || !app.ReferencesRuntime) return;

        // The initializer runs wherever the assembly is loaded. A build that writes an OpenAPI document loads the
        // application and runs its Main (GetDocument.Insider), and nami would show a service that never ran.
        var onlyAsItself = wherever ? "" : """
                        if (global::System.Reflection.Assembly.GetEntryAssembly() is { } running &&
                            running != typeof(NamiStartup).Assembly) return;

            """;

        production.AddSource("NamiStartup.g.cs", $$"""
            // <auto-generated/>
            #nullable enable
            namespace Nami.Instrumentation.Generated
            {
                file static class NamiStartup
                {
                    [global::System.Runtime.CompilerServices.ModuleInitializer]
                    internal static void Start()
                    {
            {{onlyAsItself}}            global::Nami.Instrumentation.NamiInstrumentation.Start({{SymbolDisplay.FormatLiteral(app.Name, true)}}, {{SymbolDisplay.FormatLiteral(app.Version, true)}});
                    }
                }
            }

            """);
    }

    private static void EmitChatClients(SourceProductionContext production, ImmutableArray<Build> builds, Application app)
    {
        if (builds.IsEmpty || !app.CanIntercept) return;

        var source = new StringBuilder(Interceptors.Header).Append("""
            namespace Nami.Instrumentation.Generated
            {
                using global::Microsoft.Extensions.AI;

                file static class NamiChatClients
                {
                    // The builders that carry nami's factory.
                    private static readonly global::System.Runtime.CompilerServices.ConditionalWeakTable<ChatClientBuilder, object> s_builders = new();

                    // The intercepted Build this thread is in; Build calls its factories before it returns.
                    [global::System.ThreadStatic] private static NamiBuild? t_build;


            """);
        foreach (var build in builds.OrderBy(static build => build.Data, StringComparer.Ordinal))
            source.AppendLocation(build.Version, build.Data, build.Display);

        source.Append("""
                    internal static IChatClient Build(this ChatClientBuilder builder, global::System.IServiceProvider? services)
                    {
                        // Fails as it does without nami.
                        if (builder is null) return builder!.Build(services);

                        // The builder is the application's, which may build it any number of times and from many threads:
                        // it gets nami's factory once, before the first Build reads its list. Added last, the factory
                        // runs first and sees the client the application wraps. In a Build that nami does not intercept
                        // it changes nothing.
                        lock (s_builders)
                        {
                            if (!s_builders.TryGetValue(builder, out _))
                            {
                                builder.Use((inner, _) =>
                                    t_build is { } build && ReferenceEquals(build.Builder, builder) ? build.Report(inner) : inner);
                                s_builders.Add(builder, s_builders);
                            }
                        }

                        // A factory of the application may build another client.
                        var outer = t_build;
                        var current = new NamiBuild(builder);
                        t_build = current;
                        IChatClient client;
                        try
                        {
                            client = builder.Build(services);
                        }
                        finally
                        {
                            t_build = outer;
                        }

                        current.StepAsideIn(client);
                        return client;
                    }
                }

                /// <summary>One intercepted Build: which layer of nami reports the model calls of this pipeline.</summary>
                file sealed class NamiBuild(ChatClientBuilder builder)
                {
                    private IModelCallGate? _gate;
                    private NamiChatGate? _own;
                    private NamiChatMute? _mute;

                    internal ChatClientBuilder Builder { get; } = builder;

                    internal IChatClient Report(IChatClient inner)
                    {
                        // A client built earlier carries nami's layer already, and keeps it for its own callers.
                        if (inner.GetService(typeof(IModelCallGate)) is IModelCallGate earlier)
                        {
                            _gate = earlier;
                            return _mute = new NamiChatMute(inner, earlier);
                        }

                        if (OwnsItsModelCalls(inner)) return inner;
                        _gate = _own = new NamiChatGate(inner);
                        return _own;
                    }

                    /// <summary>
                    ///     The application switched the telemetry on itself further out: that one reports, nami's must not.
                    ///     A layer that answers nothing leaves nami's on: a second span shows, a missing one would not.
                    /// </summary>
                    internal void StepAsideIn(IChatClient client)
                    {
                        if (_gate is null || client.GetService(typeof(OpenTelemetryChatClient)) is not { } outermost ||
                            ReferenceEquals(outermost, _gate.Telemetry)) return;
                        _own?.TurnOff();
                        _mute?.TurnOn();
                    }

                    /// <summary>One owner per model call: a client that reports its calls itself is left alone.</summary>
                    private static bool OwnsItsModelCalls(IChatClient inner)
                    {
                        if (inner.GetService(typeof(OpenTelemetryChatClient)) is not null) return true;

            """);
        if (app.AnthropicReportsItself)
            source.Append("""
                            // Anthropic reports messages.create from its own source unless its traces are turned off.
                            if (inner.GetService(typeof(global::Anthropic.IAnthropicClient)) is global::Anthropic.IAnthropicClient anthropic &&
                                anthropic.OpenTelemetry?.Traces?.Enabled != false)
                                return true;

                """);
        if (app.OpenAiHasSwitch)
            source.Append("""
                            // OpenAI reports chat from its own source once the application sets its switch, or without one its variable.
                            if (inner.GetService(typeof(global::OpenAI.Chat.ChatClient)) is not null &&
                                (global::System.AppContext.TryGetSwitch("OpenAI.Experimental.EnableOpenTelemetry", out var openAiReports)
                                    ? openAiReports
                                    : global::System.Environment.GetEnvironmentVariable("OPENAI_EXPERIMENTAL_ENABLE_OPEN_TELEMETRY") is { } openAiVariable &&
                                      (openAiVariable == "1" || openAiVariable.Equals("true", global::System.StringComparison.OrdinalIgnoreCase))))
                                return true;

                """);
        source.Append("""
                        return false;
                    }
                }

                /// <summary>Sits on the model: hands a call to Microsoft.Extensions.AI's own telemetry client, or past it when another layer reports it.</summary>
                file sealed class NamiChatGate(IChatClient inner) : DelegatingChatClient(inner), IModelCallGate
                {
                    private readonly OpenTelemetryChatClient _telemetry = NamiTelemetry.For(inner);

                    // Made outside a builder, it found no ActivitySource beneath and runs its tools without a span.
                    private readonly bool _hidesTools = inner.GetService(typeof(FunctionInvokingChatClient)) is not null &&
                                                        inner.GetService(typeof(global::System.Diagnostics.ActivitySource)) is null;
                    private volatile bool _off;

                    public object Telemetry => _telemetry;

                    internal void TurnOff() => _off = true;

                    private bool Reports => !_off && !ReportedModelCall.Covers(this);

                    public override async global::System.Threading.Tasks.Task<ChatResponse> GetResponseAsync(
                        global::System.Collections.Generic.IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                        global::System.Threading.CancellationToken cancellationToken = default)
                    {
                        if (!Reports) return await AskModelAsync(messages, options, cancellationToken).ConfigureAwait(false);
                        NamiTelemetry.Target = this;
                        try
                        {
                            return await _telemetry.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            NamiTelemetry.Clear(this);
                        }
                    }

                    public override async global::System.Collections.Generic.IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                        global::System.Collections.Generic.IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                        [global::System.Runtime.CompilerServices.EnumeratorCancellation] global::System.Threading.CancellationToken cancellationToken = default)
                    {
                        if (!Reports)
                        {
                            await foreach (var update in AskModelStreamingAsync(messages, options, cancellationToken).ConfigureAwait(false))
                                yield return update;
                            yield break;
                        }

                        // The telemetry client asks for its target in the first step, in which the target is set.
                        NamiTelemetry.Target = this;
                        try
                        {
                            await foreach (var update in _telemetry.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
                                yield return update;
                        }
                        finally
                        {
                            NamiTelemetry.Clear(this);
                        }
                    }

                    /// <summary>
                    ///     The call beneath this layer. The client there may be the application's own and ask clients that carry
                    ///     a layer of nami: this call is reported here or further out, so they are silent.
                    /// </summary>
                    internal global::System.Threading.Tasks.Task<ChatResponse> AskModelAsync(global::System.Collections.Generic.IEnumerable<ChatMessage> messages, ChatOptions? options, global::System.Threading.CancellationToken cancellationToken) =>
                        NamiFlow.AskAsync(Beneath(), InnerClient, messages, options, cancellationToken);

                    internal global::System.Collections.Generic.IAsyncEnumerable<ChatResponseUpdate> AskModelStreamingAsync(global::System.Collections.Generic.IEnumerable<ChatMessage> messages, ChatOptions? options, global::System.Threading.CancellationToken cancellationToken) =>
                        NamiFlow.AskStreamingAsync(Beneath, InnerClient, messages, options, cancellationToken);

                    private ReportedModelCall Beneath() => _hidesTools ? ReportedModelCall.None : new ReportedModelCall(null);

                    public override object? GetService(global::System.Type serviceType, object? serviceKey = null) =>
                        !_off && serviceKey is null && (serviceType == typeof(OpenTelemetryChatClient) || serviceType == typeof(global::System.Diagnostics.ActivitySource))
                            ? _telemetry.GetService(serviceType)
                            : base.GetService(serviceType, serviceKey);
                }

                /// <summary>
                ///     In a later pipeline around a client that carries a layer of nami: once that pipeline reports its model
                ///     calls itself, the layer stays silent for the calls that come this way, and for no others.
                /// </summary>
                file sealed class NamiChatMute(IChatClient inner, IModelCallGate gate) : DelegatingChatClient(inner)
                {
                    private volatile bool _on;

                    internal void TurnOn() => _on = true;

                    public override global::System.Threading.Tasks.Task<ChatResponse> GetResponseAsync(
                        global::System.Collections.Generic.IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                        global::System.Threading.CancellationToken cancellationToken = default) =>
                        _on
                            ? NamiFlow.AskAsync(new ReportedModelCall(gate), InnerClient, messages, options, cancellationToken)
                            : InnerClient.GetResponseAsync(messages, options, cancellationToken);

                    public override global::System.Collections.Generic.IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                        global::System.Collections.Generic.IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                        global::System.Threading.CancellationToken cancellationToken = default) =>
                        _on
                            ? NamiFlow.AskStreamingAsync(() => new ReportedModelCall(gate), InnerClient, messages, options, cancellationToken)
                            : InnerClient.GetStreamingResponseAsync(messages, options, cancellationToken);
                }

                /// <summary>A call of a client within a mark that ends with it.</summary>
                file static class NamiFlow
                {
                    internal static async global::System.Threading.Tasks.Task<ChatResponse> AskAsync(ReportedModelCall call, IChatClient client,
                        global::System.Collections.Generic.IEnumerable<ChatMessage> messages, ChatOptions? options, global::System.Threading.CancellationToken cancellationToken)
                    {
                        call.Enter();
                        try
                        {
                            return await client.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            call.End();
                        }
                    }

                    internal static async global::System.Collections.Generic.IAsyncEnumerable<ChatResponseUpdate> AskStreamingAsync(global::System.Func<ReportedModelCall> begin, IChatClient client,
                        global::System.Collections.Generic.IEnumerable<ChatMessage> messages, ChatOptions? options,
                        [global::System.Runtime.CompilerServices.EnumeratorCancellation] global::System.Threading.CancellationToken cancellationToken)
                    {
                        // In the first step and not before it: only then is the activity of the call the current one.
                        var call = begin();
                        call.Enter();
                        try
                        {
                            await using var updates = client.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
                            while (true)
                            {
                                call.Enter();
                                if (!await updates.MoveNextAsync().ConfigureAwait(false)) yield break;
                                yield return updates.Current;
                            }
                        }
                        finally
                        {
                            call.End();
                        }
                    }
                }

                /// <summary>
                ///     Microsoft.Extensions.AI's telemetry clients, one per provider, endpoint and model for the whole process.
                ///     Each opens an ActivitySource and a Meter that live until it is disposed, and all meters share one name:
                ///     disposing one ends the metrics of the others (OpenTelemetry 1.22.0). So nami makes few and disposes none.
                /// </summary>
                file sealed class NamiTelemetry(ChatClientMetadata? metadata) : IChatClient
                {
                    private static readonly global::System.Collections.Generic.Dictionary<(string?, global::System.Uri?, string?), OpenTelemetryChatClient> s_clients = new();
                    private static readonly global::System.Threading.AsyncLocal<NamiChatGate?> s_target = new();

                    /// <summary>The layer the model call of this flow comes from, and goes on beneath.</summary>
                    internal static NamiChatGate Target
                    {
                        private get
                        {
                            var target = s_target.Value ?? throw new global::System.InvalidOperationException(
                                "This telemetry client belongs to nami and serves the chat clients nami reports. Call the chat client it was asked from.");
                            s_target.Value = null;
                            return target;
                        }
                        set => s_target.Value = value;
                    }

                    internal static void Clear(NamiChatGate gate)
                    {
                        if (ReferenceEquals(s_target.Value, gate)) s_target.Value = null;
                    }

                    internal static OpenTelemetryChatClient For(IChatClient inner)
                    {
                        var metadata = inner.GetService(typeof(ChatClientMetadata)) as ChatClientMetadata;
                        var key = (metadata?.ProviderName, metadata?.ProviderUri, metadata?.DefaultModelId);
                        lock (s_clients)
                        {
                            if (!s_clients.TryGetValue(key, out var client))
                                s_clients.Add(key, client = new OpenTelemetryChatClient(new NamiTelemetry(metadata)));
                            return client;
                        }
                    }

                    public global::System.Threading.Tasks.Task<ChatResponse> GetResponseAsync(
                        global::System.Collections.Generic.IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                        global::System.Threading.CancellationToken cancellationToken = default) =>
                        Target.AskModelAsync(messages, options, cancellationToken);

                    public global::System.Collections.Generic.IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                        global::System.Collections.Generic.IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                        global::System.Threading.CancellationToken cancellationToken = default) =>
                        Target.AskModelStreamingAsync(messages, options, cancellationToken);

                    public object? GetService(global::System.Type serviceType, object? serviceKey = null) =>
                        serviceType == typeof(ChatClientMetadata) ? metadata : null;

                    public void Dispose() { }
                }
            }

            """);
        production.AddSource("NamiChatClients.g.cs", source.ToString());
    }

    /// <summary>A <c>ChatClientBuilder.Build</c> of the application, as values that compare; empty data for any other call.</summary>
    private readonly record struct Build(int Version, string Data, string Display)
    {
        public static Build From(GeneratorSyntaxContext context, CancellationToken cancellationToken)
        {
            var invocation = (InvocationExpressionSyntax)context.Node;
            return Calls.Knows(context, ChatClientShapes.Builder) && Calls.MethodOf(context, cancellationToken) is { } method &&
                   ChatClientShapes.IsBuild(method) &&
                   Interceptors.LocationOf(context.SemanticModel, invocation, cancellationToken) is { } location
                ? new Build(location.Version, location.Data, location.GetDisplayLocation())
                : new Build(0, "", "");
        }
    }

    /// <summary>What the generated code depends on in the compilation, as values that compare.</summary>
    private readonly record struct Application(
        string Name,
        string Version,
        RuntimeAbi Abi,
        bool IsExecutable,
        bool ReferencesRuntime,
        bool CanIntercept,
        bool AnthropicReportsItself,
        bool OpenAiHasSwitch,
        bool HasAgents)
    {
        public static Application From(Compilation compilation)
        {
            var version = compilation.Assembly.Identity.Version;
            var abi = RuntimeAbi.From(compilation);
            var referencesRuntime = abi.State == RuntimeAbiState.Matched;
            return new Application(
                compilation.AssemblyName ?? "application",
                $"{version.Major}.{version.Minor}.{version.Build}",
                abi,
                compilation.Options.OutputKind is OutputKind.ConsoleApplication or OutputKind.WindowsApplication,
                referencesRuntime,
                ChatClientShapes.CanIntercept(compilation, referencesRuntime),
                // The generated owner checks are written against public members; a version without them gets none.
                compilation.GetTypeByMetadataName("Anthropic.IAnthropicClient") is { } anthropic &&
                anthropic.GetMembers("OpenTelemetry").OfType<IPropertySymbol>().Any(static options =>
                    options.Type.GetMembers("Traces").OfType<IPropertySymbol>().Any(static traces =>
                        traces.Type.GetMembers("Enabled").Length != 0)),
                compilation.GetTypeByMetadataName("OpenAI.Chat.ChatClient") is not null,
                // The routing layer is written against these public members of Microsoft.Agents.AI 1.29.0.
                compilation.GetTypeByMetadataName("Microsoft.Agents.AI.OpenTelemetryAgent") is not null &&
                compilation.GetTypeByMetadataName("Microsoft.Agents.AI.AIAgentMetadata") is not null);
        }
    }
}
