using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Nami.Instrumentation.Generators;

/// <summary>
///     Names what nami's instrumentation does not cover (docs/specs/instrumentation.md): NAMI001 a library version
///     nobody has tried, NAMI002 a call shape that is not reported, NAMI003 an application with an export of its own, NAMI005 a logging
///     setup where nami cannot add its logger provider.
///     An analyzer and not the generator says it: it reads the trees the compiler has bound already, and a
///     <c>#pragma</c> at the place silences it.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class InstrumentationAnalyzer : DiagnosticAnalyzer
{
    private const string Category = "Nami.Instrumentation";

    private const string WhereSwitchedOn = "nami switches telemetry on where ChatClientBuilder.Build is called, and ";

    private const string ByTests = "by the tests of nami " + BuildVersion.ProductVersion;
    private const string ByHand = "on 2026-12-16";

    /// <summary>
    ///     The libraries whose telemetry was looked at, by the assembly that reports, with the version and who looked.
    ///     Another version is reported as NAMI001: what it sends is passed on, unseen. The versions nami's tests run
    ///     are this repository's pins, written into <see cref="PinnedVersions" /> by the build, so a raised pin is
    ///     tried by the gate that lets it in. The two no test runs were read in a trial and are kept by hand.
    /// </summary>
    private static readonly (string Assembly, string Version, string Tried)[] s_tried =
    [
        ("Anthropic", PinnedVersions.Anthropic, ByTests),
        ("Microsoft.Extensions.AI", PinnedVersions.Microsoft_Extensions_AI, ByTests),
        ("ModelContextProtocol.Core", PinnedVersions.ModelContextProtocol, ByTests),
        ("OpenAI", PinnedVersions.OpenAI, ByTests),
        ("A2A", "1.0.0-preview4", ByHand),
        ("Microsoft.Agents.AI", PinnedVersions.Microsoft_Agents_AI, ByTests)
    ];

    private static readonly DiagnosticDescriptor s_untriedVersion = new("NAMI001",
        "A library version nobody has tried with nami",
        "{0} {1} has not been tried with nami (tried: {2} {3}); its telemetry is passed on as the library reports it, unverified",
        Category, DiagnosticSeverity.Warning, true, customTags: WellKnownDiagnosticTags.CompilationEnd);

    private static readonly DiagnosticDescriptor s_unsupportedShape = new("NAMI002",
        "A call shape nami does not report",
        "{0} reported by nami: {1}",
        Category, DiagnosticSeverity.Warning, true, customTags: WellKnownDiagnosticTags.CompilationEnd);

    private static readonly DiagnosticDescriptor s_ownExport = new("NAMI003",
        "An application that exports its own telemetry",
        "nami starts no export: the application sets up OpenTelemetry here, and a second export would send every span twice and override its sampling. " +
        "Send this export to nami too (AddSource(\"*\") and AddMeter(\"*\") hear every library), or set the MSBuild property NamiExport: false keeps it this way, true starts nami's export beside this one.",
        Category, DiagnosticSeverity.Warning, true);

    private static readonly DiagnosticDescriptor s_unreachedLogging = new("NAMI005",
        "A logging setup nami does not reach",
        "Logs not reported by nami: {0}",
        Category, DiagnosticSeverity.Warning, true, customTags: WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [s_untriedVersion, s_unsupportedShape, s_ownExport, s_unreachedLogging];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            var abi = RuntimeAbi.From(start.Compilation);
            if (abi.State == RuntimeAbiState.Mismatched) return;
            var referencesRuntime = abi.State == RuntimeAbiState.Matched;
            start.RegisterCompilationEndAction(NameLibraries);
            var executable = start.Compilation.Options.OutputKind is OutputKind.ConsoleApplication or OutputKind.WindowsApplication;
            var canIntercept = ChatClientShapes.CanIntercept(start.Compilation, referencesRuntime);
            var choice = ExportChoice.From(start.Options.AnalyzerConfigOptionsProvider.GlobalOptions);
            if (executable && referencesRuntime && choice is null)
                start.RegisterOperationAction(NameOwnExport, OperationKind.Invocation);
            // Where nami exports, its logger provider is added where the application builds its loggers. Named here: where
            // it cannot be, in the cases the generator starts the export in (NamiExport=true, or no export of its own).
            if (executable && referencesRuntime && choice is not false)
            {
                var unreached = new ConcurrentBag<Diagnostic>();
                var ownExport = 0;
                start.RegisterOperationAction(operation =>
                {
                    if (operation.Operation is IInvocationOperation call && IsOwnExport(call, operation.CancellationToken))
                        Interlocked.Exchange(ref ownExport, 1);
                    else if (!InNameOf(operation.Operation) && UnreachedLogging(operation.Operation, canIntercept, operation.CancellationToken) is { } reason)
                        unreached.Add(Diagnostic.Create(s_unreachedLogging, operation.Operation.Syntax.GetLocation(), reason));
                }, OperationKind.Invocation, OperationKind.ObjectCreation, OperationKind.MethodReference);
                start.RegisterCompilationEndAction(end =>
                {
                    if (choice is true || Volatile.Read(ref ownExport) == 0)
                        foreach (var diagnostic in unreached) end.ReportDiagnostic(diagnostic);
                });
            }
            // Where the application runs an agent, nami switches on invoke_agent; named here: the runs it cannot reach.
            // The same condition as the generator's: the routing layer is written against these two public types.
            if (start.Compilation.GetTypeByMetadataName("Microsoft.Agents.AI.OpenTelemetryAgent") is not null &&
                start.Compilation.GetTypeByMetadataName("Microsoft.Agents.AI.AIAgentMetadata") is not null)
            {
                var unreachedRuns = new ConcurrentBag<Diagnostic>();
                start.RegisterOperationAction(operation =>
                {
                    if (!InNameOf(operation.Operation) && UnreachedRun(operation.Operation, canIntercept, operation.CancellationToken) is { } reason)
                        unreachedRuns.Add(Unsupported(operation.Operation, reason));
                }, OperationKind.Invocation, OperationKind.MethodReference);
                start.RegisterCompilationEndAction(end =>
                {
                    foreach (var diagnostic in unreachedRuns) end.ReportDiagnostic(diagnostic);
                });
            }

            // A model call on OpenAI's own ChatClient goes around Microsoft.Extensions.AI, where nami switches telemetry
            // on; OpenAI reports it itself only behind its experimental switch, so the build says "perhaps".
            if (start.Compilation.GetTypeByMetadataName("OpenAI.Chat.ChatClient") is { } openAiChat)
            {
                // The application's own IChatClient over OpenAI is followed like any client: its calls are its own.
                var chatClientInterface = start.Compilation.GetTypeByMetadataName("Microsoft.Extensions.AI.IChatClient");
                var direct = new ConcurrentBag<Diagnostic>();
                start.RegisterOperationAction(operation =>
                {
                    var method = operation.Operation switch
                    {
                        IInvocationOperation call => call.TargetMethod,
                        IMethodReferenceOperation reference => reference.Method,
                        _ => null
                    };
                    if (method is not null && IsDirectOpenAiChat(method, openAiChat) && !InNameOf(operation.Operation) &&
                        !InsideChatClient(operation.ContainingSymbol, chatClientInterface))
                        direct.Add(Unsupported(operation.Operation,
                            $"the model call {method.Name} made on OpenAI's ChatClient directly. {WhereSwitchedOn}this call goes around Microsoft.Extensions.AI; " +
                            "OpenAI reports it itself only with the switch OpenAI.Experimental.EnableOpenTelemetry (or OPENAI_EXPERIMENTAL_ENABLE_OPEN_TELEMETRY=true). " +
                            "Call the model through chatClient.AsIChatClient().AsBuilder().Build()",
                            "Perhaps not"));
                }, OperationKind.Invocation, OperationKind.MethodReference);
                start.RegisterCompilationEndAction(end =>
                {
                    foreach (var diagnostic in direct) end.ReportDiagnostic(diagnostic);
                });
            }

            if (start.Compilation.GetTypeByMetadataName("Microsoft.Extensions.AI.ChatClientBuilder") is null) return;

            // Asked of every variable, field and call of the application, so each type is looked at once.
            var clients = new ConcurrentDictionary<ITypeSymbol, bool>(SymbolEqualityComparer.Default);
            var flow = new ChatClientFlow(start.Compilation.Assembly, start.Compilation.Options.OutputKind == OutputKind.DynamicallyLinkedLibrary);
            var builders = new ConcurrentBag<BuilderUse>();
            var builderWrites = new ConcurrentBag<BuilderWrite>();
            var origins = new ConcurrentBag<(IOperation Client, ISymbol Member, string Name, Sureness Sure)>();
            start.RegisterOperationAction(operation => ReadBuilder(operation, builders, builderWrites, canIntercept), OperationKind.Invocation,
                OperationKind.LocalReference, OperationKind.ParameterReference, OperationKind.FieldReference, OperationKind.PropertyReference,
                OperationKind.SimpleAssignment, OperationKind.CoalesceAssignment);
            start.RegisterOperationAction(operation =>
            {
                ImmutableArray<ISymbol> written = operation.Operation switch
                {
                    IVariableDeclaratorOperation { Initializer: not null } variable => [variable.Symbol],
                    IFieldInitializerOperation field => ImmutableArray<ISymbol>.CastUp(field.InitializedFields),
                    IPropertyInitializerOperation property => ImmutableArray<ISymbol>.CastUp(property.InitializedProperties),
                    _ => []
                };
                foreach (var holder in written) flow.AddWrite(holder);
            }, OperationKind.VariableDeclarator, OperationKind.FieldInitializer, OperationKind.PropertyInitializer);
            start.RegisterOperationAction(operation => Read(operation, flow, origins, type => type is not null && clients.GetOrAdd(type, ChatClientShapes.IsOrDeliversChatClient)), OperationKind.Invocation,
                OperationKind.ObjectCreation, OperationKind.MethodReference, OperationKind.LocalReference,
                OperationKind.FieldReference, OperationKind.PropertyReference, OperationKind.ParameterReference);
            start.RegisterCompilationEndAction(end =>
            {
                foreach (var late in LateLayers(builders, builderWrites)) end.ReportDiagnostic(Unsupported(late,
                    "each model call beneath this layer. The builder was built before, and nami's layer stays where the first Build put it: above what is added later. Add every layer before the first Build, or start a new builder",
                    "Perhaps not"));
                foreach (var (client, member, name, sure) in origins)
                    switch (flow.From(client, member))
                    {
                        case Reach.Called when sure == Sureness.Sure:
                            end.ReportDiagnostic(Unsupported(client, $"model calls made on {name}. {WhereSwitchedOn}this client is called without a builder"));
                            break;
                        case Reach.Unseen when sure == Sureness.OnlyIfCalled:
                            break;
                        case Reach.Called or Reach.Unseen:
                            end.ReportDiagnostic(Unsupported(client, $"model calls made on {name}. {WhereSwitchedOn}the build cannot see that this client goes into a builder",
                                "Perhaps not"));
                            break;
                    }
            });
        });
    }

    /// <summary>What a model call on a client says of it.</summary>
    private enum Sureness
    {
        /// <summary>The client was made here: a call on it is not reported.</summary>
        Sure,

        /// <summary>A generic method returned it, and may have found one that is.</summary>
        Unsure,

        /// <summary>Taken out from beneath a pipeline, often for a call of the provider's own: only a model call counts.</summary>
        OnlyIfCalled
    }

    private static Diagnostic Unsupported(IOperation place, string text, string certainty = "Not") =>
        Diagnostic.Create(s_unsupportedShape, place.Syntax.GetLocation(), certainty, text);

    private static void NameLibraries(CompilationAnalysisContext context)
    {
        foreach (var assembly in context.Compilation.SourceModule.ReferencedAssemblySymbols)
        {
            var (library, tried, how) = s_tried.FirstOrDefault(entry => entry.Assembly == assembly.Identity.Name);
            if (library is null) continue;
            var version = RuntimeAbi.PackageVersion(assembly);
            if (version != tried)
                context.ReportDiagnostic(Diagnostic.Create(s_untriedVersion, Location.None, library, version, tried, how));
        }
    }

    private static void NameOwnExport(OperationAnalysisContext context)
    {
        if (IsOwnExport((IInvocationOperation)context.Operation, context.CancellationToken))
            context.ReportDiagnostic(Diagnostic.Create(s_ownExport, context.Operation.Syntax.GetLocation()));
    }

    private static bool IsOwnExport(IInvocationOperation call, CancellationToken cancellationToken) =>
        OpenTelemetrySetup.Is(call.TargetMethod) &&
        !(call.SemanticModel is { } model && Interceptors.InExpressionTree(call.Syntax, model, cancellationToken));

    private static string? UnreachedRun(IOperation operation, bool interceptsRuns, CancellationToken cancellationToken) =>
        operation switch
        {
            IInvocationOperation run when AgentRuns.RunOf(run.TargetMethod) is not null && !interceptsRuns =>
                "the agent run here. nami switches on invoke_agent where an agent is run, in C# 12 or newer, in a project that references Nami.Instrumentation",
            IInvocationOperation { Syntax: InvocationExpressionSyntax syntax } run when AgentRuns.RunOf(run.TargetMethod) is not null &&
                                                                                         run.SemanticModel is { } model &&
                                                                                         Interceptors.LocationOf(model, syntax, cancellationToken) is null =>
                "the agent run here. nami intercepts the run where it stands, and cannot here (an expression tree, for one)",
            IMethodReferenceOperation reference when AgentRuns.RunOf(reference.Method) is not null =>
                $"the agent runs made through this delegate of {reference.Method.Name}. nami intercepts calls, not delegates: call it directly",
            _ => null
        };

    /// <summary>
    ///     A completion method of OpenAI's <c>ChatClient</c>, or an override of one: <c>CompleteChat</c>,
    ///     <c>CompleteChatAsync</c>, <c>CompleteChatStreaming</c> and <c>CompleteChatStreamingAsync</c> (OpenAI 2.15.0).
    /// </summary>
    private static bool IsDirectOpenAiChat(IMethodSymbol method, INamedTypeSymbol chatClient)
    {
        if (method.Name is not ("CompleteChat" or "CompleteChatAsync" or "CompleteChatStreaming" or "CompleteChatStreamingAsync"))
            return false;
        for (var current = method.OriginalDefinition; current is not null; current = current.OverriddenMethod)
            if (SymbolEqualityComparer.Default.Equals(current.ContainingType, chatClient))
                return true;
        return false;
    }

    /// <summary>Whether the code that calls sits in an instance member of a type that is an <c>IChatClient</c> itself, such as an adapter.</summary>
    private static bool InsideChatClient(ISymbol? caller, INamedTypeSymbol? chatClient) =>
        chatClient is not null &&
        caller is { IsStatic: false, ContainingType: { } type } &&
        type.AllInterfaces.Contains(chatClient, SymbolEqualityComparer.Default);

    /// <summary><c>nameof(WebApplication.Create)</c> names a method; it does not take it.</summary>
    private static bool InNameOf(IOperation operation)
    {
        for (var current = operation.Parent; current is not null; current = current.Parent)
            if (current.Kind == OperationKind.NameOf)
                return true;
        return false;
    }

    private static bool DerivesFromLoggerFactory(ITypeSymbol type)
    {
        for (ITypeSymbol? current = type; current is not null; current = current.BaseType)
            if (current.ToDisplayString() == "Microsoft.Extensions.Logging.LoggerFactory")
                return true;
        return false;
    }

    private static string? UnreachedLogging(IOperation operation, bool interceptsLogging, CancellationToken cancellationToken) =>
        operation switch
        {
            IInvocationOperation root when !interceptsLogging && LoggingRoots.KindOf(root.TargetMethod) is not null =>
                "nami adds its logger provider where the application builds its loggers, in C# 12 or newer",
            IInvocationOperation { Syntax: InvocationExpressionSyntax syntax } root when LoggingRoots.KindOf(root.TargetMethod) is not null &&
                                                                                          root.SemanticModel is { } model &&
                                                                                          Interceptors.LocationOf(model, syntax, cancellationToken) is null =>
                "nami cannot intercept this call where it stands (an expression tree, for one). Make the call outside it",
            IMethodReferenceOperation reference when LoggingRoots.KindOf(reference.Method) is not null =>
                $"{(reference.Method.ReducedFrom ?? reference.Method).Name} is taken as a delegate, and nami intercepts calls, not delegates. Call it directly",
            IObjectCreationOperation { Type: { } type } when DerivesFromLoggerFactory(type) =>
                "a LoggerFactory made with new keeps the providers it is given. Make it with LoggerFactory.Create, or take it from a host",
            _ => null
        };

    /// <summary>The calls that build a chat client and, for <see cref="LateLayers" />, where a variable's builder is built or extended.</summary>
    private static void ReadBuilder(OperationAnalysisContext context, ConcurrentBag<BuilderUse> builders,
        ConcurrentBag<BuilderWrite> builderWrites, bool canIntercept)
    {
        if (context.Operation is IAssignmentOperation assignment)
        {
            if (ChatClientShapes.IsBuilder(assignment.Target.Type) && HolderOf(assignment.Target) is { } target)
                builderWrites.Add(new BuilderWrite(target, assignment.Syntax));
            return;
        }

        if (context.Operation is IInvocationOperation build)
        {
            if (!ChatClientShapes.IsBuild(build.TargetMethod)) return;
            if (!canIntercept)
                context.ReportDiagnostic(Unsupported(build,
                    "the chat client built here. nami intercepts Build in C# 12 or newer, in a project that references Nami.Instrumentation"));
            else if (build is { Syntax: InvocationExpressionSyntax syntax, SemanticModel: { } model } &&
                     Interceptors.LocationOf(model, syntax, context.CancellationToken) is null)
                context.ReportDiagnostic(Unsupported(build,
                    "the chat client built here. nami intercepts Build where it stands, and cannot here (an expression tree, for one)"));
            return;
        }

        if (!ChatClientShapes.IsBuilder(context.Operation.Type) || HolderOf(context.Operation) is not { } builder) return;
        var argument = context.Operation.Parent as IArgumentOperation;
        if (argument is { Parameter.RefKind: RefKind.Out })
        {
            builderWrites.Add(new BuilderWrite(builder, argument.Syntax));
            return;
        }
        if (argument is { Parameter.RefKind: RefKind.Ref })
            builderWrites.Add(new BuilderWrite(builder, argument.Syntax));
        var call = argument is not null ? argument.Parent : context.Operation.Parent as IInvocationOperation;
        if (call is not (IInvocationOperation or IObjectCreationOperation)) return;
        var builds = call is IInvocationOperation invocation && ChatClientShapes.IsBuild(invocation.TargetMethod);
        // A method of the application that takes the builder builds or extends it if it does so to its parameter.
        // The body of a generic method names the parameter of the definition. Where no one body is known to run, the
        // call is judged by what it returns.
        var taken = argument?.Parameter is { } parameter &&
                    SymbolEqualityComparer.Default.Equals(parameter.ContainingAssembly, context.Compilation.Assembly) &&
                    HasOneBody(parameter.ContainingSymbol)
            ? parameter.OriginalDefinition
            : null;
        builders.Add(new BuilderUse(builder, call, builds, taken));
    }

    private static bool HasOneBody(ISymbol owner) =>
        owner is IMethodSymbol { IsAbstract: false, IsExtern: false, MethodKind: not MethodKind.DelegateInvoke } method &&
        !((method.IsVirtual || method.IsOverride) && !method.IsSealed && method.ContainingType?.IsSealed != true) &&
        !method.OriginalDefinition.DeclaringSyntaxReferences.IsEmpty;

    private static ISymbol? HolderOf(IOperation operation) => operation switch
    {
        ILocalReferenceOperation local => local.Local,
        IParameterReferenceOperation parameter => parameter.Parameter,
        IFieldReferenceOperation field => field.Field,
        IPropertyReferenceOperation property => property.Property,
        _ => null
    };

    /// <summary>
    ///     Layers added to a builder that was surely built before, in an earlier statement around them. A type that keeps
    ///     its builder may call its members in any order, and is not judged.
    /// </summary>
    private static IEnumerable<IOperation> LateLayers(ConcurrentBag<BuilderUse> builders, ConcurrentBag<BuilderWrite> builderWrites)
    {
        return builders.Where(layer => Adds(layer) && builders.Any(build =>
                SymbolEqualityComparer.Default.Equals(build.Builder, layer.Builder) &&
                IsBefore(build.Call.Syntax, layer.Call.Syntax, build.Builder, builderWrites) && Built(build)))
            .Select(static layer => layer.Call);

        bool Built(BuilderUse use, HashSet<ISymbol>? seen = null) =>
            use.Builds || (use.PassedTo is { } parameter && (seen ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(parameter) &&
                           builders.Any(next => SymbolEqualityComparer.Default.Equals(next.Builder, parameter) && Built(next, seen)));

        bool Adds(BuilderUse use, HashSet<ISymbol>? seen = null) =>
            !use.Builds && (use.PassedTo is not { } parameter
                ? ChatClientShapes.IsBuilder(use.Call.Type)
                : (seen ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(parameter) &&
                  builders.Any(next => SymbolEqualityComparer.Default.Equals(next.Builder, parameter) && Adds(next, seen)));
    }

    private static bool IsBefore(SyntaxNode build, SyntaxNode layer, ISymbol builder, ConcurrentBag<BuilderWrite> writes)
    {
        if (build.SyntaxTree != layer.SyntaxTree ||
            build.FirstAncestorOrSelf<StatementSyntax>() is not ({ } statement and not ReturnStatementSyntax and not LocalFunctionStatementSyntax) ||
            statement.Span.End > layer.SpanStart)
            return false;
        for (var node = build.Parent; node is not null && node != statement; node = node.Parent)
            if (node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                return false;
        // Within if and else without braces neither branch comes before the other.
        if ((statement.Parent is GlobalStatementSyntax global ? global.Parent : statement.Parent) is not
            ((BlockSyntax or CompilationUnitSyntax or SwitchSectionSyntax) and { } around) ||
            !around.Span.Contains(layer.Span))
            return false;
        foreach (var write in writes)
            if (SymbolEqualityComparer.Default.Equals(write.Builder, builder) &&
                write.Syntax.SyntaxTree == build.SyntaxTree &&
                around.Span.Contains(write.Syntax.Span) &&
                statement.Span.End <= write.Syntax.SpanStart &&
                write.Syntax.Span.End <= layer.SpanStart)
                return false;
        return true;
    }

    /// <summary>A place where a builder is built, gets a layer or is passed on.</summary>
    private readonly struct BuilderUse(ISymbol builder, IOperation call, bool builds, ISymbol? passedTo)
    {
        public ISymbol Builder { get; } = builder;
        public IOperation Call { get; } = call;
        public bool Builds { get; } = builds;
        public ISymbol? PassedTo { get; } = passedTo;
    }

    /// <summary>A write that gives a builder holder a new value.</summary>
    private readonly struct BuilderWrite(ISymbol builder, SyntaxNode syntax)
    {
        public ISymbol Builder { get; } = builder;
        public SyntaxNode Syntax { get; } = syntax;
    }

    private static void Read(OperationAnalysisContext context, ChatClientFlow flow,
        ConcurrentBag<(IOperation Client, ISymbol Member, string Name, Sureness Sure)> origins, Func<ITypeSymbol?, bool> isClient)
    {
        var member = context.ContainingSymbol;
        switch (context.Operation)
        {
            case ILocalReferenceOperation local:
                AddUse(local.Local, local.Type);
                break;
            case IParameterReferenceOperation parameter:
                AddUse(parameter.Parameter, parameter.Type);
                break;
            case IFieldReferenceOperation field:
                AddUse(field.Field, field.Type);
                break;
            case IPropertyReferenceOperation property:
                AddUse(property.Property, property.Type);
                break;
            case IMethodReferenceOperation reference when flow.IsOwn(reference.Method) && isClient(reference.Method.ReturnType):
                flow.AddUse(reference.Method, reference, member);
                break;
            case IMethodReferenceOperation reference when ChatClientShapes.IsBuild(reference.Method):
                context.ReportDiagnostic(Unsupported(reference,
                    "model calls of the chat clients this reference to ChatClientBuilder.Build makes. Only a call of Build can be intercepted; building through the reference while another thread makes the first call of Build on the same builder can fail"));
                break;
            case IObjectCreationOperation creation:
                if (isClient(creation.Type) && !TakesClient(creation.Arguments))
                    origins.Add((creation, member, $"this {creation.Type!.Name}", Sureness.Sure));
                else if (creation.Type is { Name: "ServiceDescriptor" } && MadeFrom(creation.Arguments) is { } described)
                    context.ReportDiagnostic(Registered(creation, described, "ServiceDescriptor"));
                break;
            case IInvocationOperation call:
                var method = call.TargetMethod;
                if (ChatClientShapes.IsBuild(method)) break;
                // Microsoft.Extensions.AI's registration and any other of that name that hands out a builder.
                if (method.Name is "AddChatClient" or "AddKeyedChatClient" && ChatClientShapes.IsBuilder(method.ReturnType))
                    context.ReportDiagnostic(Unsupported(call,
                        $"model calls of the chat client registered with {method.Name}. Microsoft.Extensions.AI builds it inside the library, where nami cannot switch its telemetry on"));
                else if (RegisteredByType(call) is { } registered)
                    context.ReportDiagnostic(Registered(call, registered, method.Name));
                else if (isClient(method.ReturnType))
                {
                    var generic = !ChatClientShapes.IsOrDeliversChatClient(method.OriginalDefinition.ReturnType);
                    var asksClient = isClient(call.Instance?.Type) || TakesClient(call.Arguments);
                    if (generic)
                    {
                        // A generic method makes the client of the type it is asked for, or finds one someone put there:
                        // GetRequiredService<X>(). Asked of a client, it takes out the one beneath nami's layer.
                        var type = method.ReturnType;
                        if (type is { TypeKind: TypeKind.Class, IsAbstract: false } && !ChatClientShapes.IsLayer(type) &&
                            (asksClient || !method.Name.StartsWith("Get", StringComparison.Ordinal)))
                            origins.Add((call, member, $"the {type.Name} {method.Name} returns", asksClient ? Sureness.OnlyIfCalled : Sureness.Unsure));
                    }
                    else if (flow.IsOwn(method)) flow.AddUse(method, call, member);
                    else if (!asksClient) origins.Add((call, member, $"the chat client {method.Name} returns", Sureness.Sure));
                }

                break;
        }

        void AddUse(ISymbol holder, ITypeSymbol? type)
        {
            if (isClient(type)) flow.AddUse(holder, context.Operation, member);
        }
    }

    /// <summary>The client a container is told to make itself: AddSingleton&lt;IChatClient, X&gt;(), AddSingleton(typeof(X)).</summary>
    private static ITypeSymbol? RegisteredByType(IInvocationOperation call)
    {
        var method = call.TargetMethod;
        if ((!method.Name.StartsWith("Add", StringComparison.Ordinal) && !method.Name.StartsWith("TryAdd", StringComparison.Ordinal) &&
             method.ContainingType?.Name != "ServiceDescriptor") ||
            !method.ContainingNamespace.ToDisplayString().StartsWith("Microsoft.Extensions.DependencyInjection", StringComparison.Ordinal) ||
            call.Arguments.Any(static argument => argument.Parameter?.Type.TypeKind == TypeKind.Delegate) || TakesClient(call.Arguments))
            return null;
        return method.TypeArguments.LastOrDefault() is { } type ? IsMadeFrom(type) ? type : null : MadeFrom(call.Arguments);
    }

    /// <summary>The client class named with typeof.</summary>
    private static ITypeSymbol? MadeFrom(ImmutableArray<IArgumentOperation> arguments) =>
        arguments.Select(static argument => argument.Value).OfType<ITypeOfOperation>().LastOrDefault()?.TypeOperand is { } type && IsMadeFrom(type) ? type : null;

    private static bool IsMadeFrom(ITypeSymbol type) => type is { TypeKind: TypeKind.Class, IsAbstract: false } && ChatClientShapes.IsChatClient(type);

    private static Diagnostic Registered(IOperation place, ITypeSymbol client, string how) => Unsupported(place,
        $"model calls of the {client.Name} registered with {how}. The container makes this client, and the build cannot see that it goes into a builder",
        "Perhaps not");

    /// <summary>A client made from another one is a layer; the one it was made from is the one to follow.</summary>
    private static bool TakesClient(ImmutableArray<IArgumentOperation> arguments) =>
        arguments.Any(static argument => ChatClientShapes.IsChatClient(argument.Value.Type));
}
