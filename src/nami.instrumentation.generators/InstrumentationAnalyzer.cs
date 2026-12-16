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
///     nobody has tried, NAMI002 a call shape that is not reported, NAMI003 an application with an export of its own.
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
        ("Microsoft.Agents.AI", "1.29.0", ByHand)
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
        "Send this export to nami too (AddSource(\"*\") hears every library), or set the MSBuild property NamiExport: false keeps it this way, true starts nami's export beside this one.",
        Category, DiagnosticSeverity.Warning, true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [s_untriedVersion, s_unsupportedShape, s_ownExport];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationAction(NameLibraries);
        context.RegisterCompilationStartAction(static start =>
        {
            if (start.Compilation.Options.OutputKind is OutputKind.ConsoleApplication or OutputKind.WindowsApplication &&
                ChatClientShapes.ReferencesRuntime(start.Compilation) &&
                ExportChoice.From(start.Options.AnalyzerConfigOptionsProvider.GlobalOptions) is null)
                start.RegisterOperationAction(NameOwnExport, OperationKind.Invocation);
            if (start.Compilation.GetTypeByMetadataName("Microsoft.Extensions.AI.ChatClientBuilder") is null) return;

            // Asked of every variable, field and call of the application, so each type is looked at once.
            var clients = new ConcurrentDictionary<ITypeSymbol, bool>(SymbolEqualityComparer.Default);
            var flow = new ChatClientFlow(start.Compilation.Assembly, start.Compilation.Options.OutputKind == OutputKind.DynamicallyLinkedLibrary);
            var builders = new ConcurrentBag<(ISymbol Builder, IOperation Call, bool Builds)>();
            var canIntercept = ChatClientShapes.CanIntercept(start.Compilation);
            var origins = new ConcurrentBag<(IOperation Client, ISymbol Member, string Name)>();
            start.RegisterOperationAction(operation => ReadBuilder(operation, builders, canIntercept), OperationKind.Invocation,
                OperationKind.LocalReference, OperationKind.ParameterReference);
            start.RegisterOperationAction(operation =>
            {
                if (operation.Operation is IVariableDeclaratorOperation { Initializer: not null } declarator) flow.AddWrite(declarator.Symbol);
            }, OperationKind.VariableDeclarator);
            start.RegisterOperationAction(operation => Read(operation, flow, origins, type => type is not null && clients.GetOrAdd(type, ChatClientShapes.IsOrDeliversChatClient)), OperationKind.Invocation,
                OperationKind.ObjectCreation, OperationKind.MethodReference, OperationKind.LocalReference,
                OperationKind.FieldReference, OperationKind.PropertyReference, OperationKind.ParameterReference);
            start.RegisterCompilationEndAction(end =>
            {
                foreach (var late in LateLayers(builders)) end.ReportDiagnostic(Unsupported(late,
                    "each model call beneath this layer. The builder was built before, and nami's layer stays where the first Build put it: above what is added later. Add every layer before the first Build, or start a new builder",
                    "Perhaps not"));
                foreach (var (client, member, name) in origins)
                    switch (flow.From(client, member))
                    {
                        case Reach.Called:
                            end.ReportDiagnostic(Unsupported(client, $"model calls made on {name}. {WhereSwitchedOn}this client is called without a builder"));
                            break;
                        case Reach.Unseen:
                            end.ReportDiagnostic(Unsupported(client, $"model calls made on {name}. {WhereSwitchedOn}the build cannot see that this client goes into a builder",
                                "Perhaps not"));
                            break;
                    }
            });
        });
    }

    private static Diagnostic Unsupported(IOperation place, string text, string certainty = "Not") =>
        Diagnostic.Create(s_unsupportedShape, place.Syntax.GetLocation(), certainty, text);

    private static void NameLibraries(CompilationAnalysisContext context)
    {
        foreach (var assembly in context.Compilation.SourceModule.ReferencedAssemblySymbols)
        {
            var (library, tried, how) = s_tried.FirstOrDefault(entry => entry.Assembly == assembly.Identity.Name);
            if (library is null) continue;
            var version = PackageVersion(assembly);
            if (version != tried)
                context.ReportDiagnostic(Diagnostic.Create(s_untriedVersion, Location.None, library, version, tried, how));
            if (library == "Microsoft.Agents.AI")
                context.ReportDiagnostic(Diagnostic.Create(s_unsupportedShape, Location.None, "Not",
                    "agent invocations of Microsoft.Agents.AI. It reports invoke_agent only after UseOpenTelemetry on the agent, and nami does not switch that on"));
        }
    }

    private static void NameOwnExport(OperationAnalysisContext context)
    {
        if (OpenTelemetrySetup.Is(((IInvocationOperation)context.Operation).TargetMethod))
            context.ReportDiagnostic(Diagnostic.Create(s_ownExport, context.Operation.Syntax.GetLocation()));
    }

    /// <summary>The calls that build a chat client and, for <see cref="LateLayers" />, where a variable's builder is built or extended.</summary>
    private static void ReadBuilder(OperationAnalysisContext context, ConcurrentBag<(ISymbol Builder, IOperation Call, bool Builds)> builders,
        bool canIntercept)
    {
        if (context.Operation is IInvocationOperation build)
        {
            if (!ChatClientShapes.IsBuild(build.TargetMethod)) return;
            if (!canIntercept)
                context.ReportDiagnostic(Unsupported(build,
                    "the chat client built here. nami intercepts Build in C# 12 or newer, in a project that references Nami.Instrumentation"));
            else if (build.Syntax is InvocationExpressionSyntax syntax &&
                     build.SemanticModel.GetInterceptableLocation(syntax, context.CancellationToken) is null)
                context.ReportDiagnostic(Unsupported(build, "the chat client built here. The compiler offers no interceptable location for this call"));
            return;
        }

        if (!ChatClientShapes.IsBuilder(context.Operation.Type)) return;
        var call = context.Operation.Parent is IArgumentOperation argument ? argument.Parent as IInvocationOperation : context.Operation.Parent as IInvocationOperation;
        if (call is null || (!ChatClientShapes.IsBuild(call.TargetMethod) && !ChatClientShapes.IsBuilder(call.Type))) return;
        ISymbol builder = context.Operation is ILocalReferenceOperation local ? local.Local : ((IParameterReferenceOperation)context.Operation).Parameter;
        builders.Add((builder, call, ChatClientShapes.IsBuild(call.TargetMethod)));
    }

    /// <summary>Layers added to a builder after a Build that surely came before them: in an earlier statement around them.</summary>
    private static IEnumerable<IOperation> LateLayers(ConcurrentBag<(ISymbol Builder, IOperation Call, bool Builds)> builders) =>
        builders.Where(layer => !layer.Builds && builders.Any(build =>
                build.Builds && SymbolEqualityComparer.Default.Equals(build.Builder, layer.Builder) &&
                build.Call.Syntax.FirstAncestorOrSelf<StatementSyntax>() is { } statement and not ReturnStatementSyntax &&
                statement.Span.End <= layer.Call.Syntax.SpanStart &&
                (statement.Parent is GlobalStatementSyntax global ? global.Parent : statement.Parent) is { } around &&
                around.Span.Contains(layer.Call.Syntax.Span)))
            .Select(static layer => layer.Call);

    private static void Read(OperationAnalysisContext context, ChatClientFlow flow,
        ConcurrentBag<(IOperation Client, ISymbol Member, string Name)> origins, Func<ITypeSymbol?, bool> isClient)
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
                    "model calls of the chat clients this reference to ChatClientBuilder.Build makes. Only a call of Build can be intercepted"));
                break;
            case IObjectCreationOperation creation:
                if (isClient(creation.Type) && !TakesClient(creation.Arguments))
                    origins.Add((creation, member, $"this {creation.Type!.Name}"));
                break;
            case IInvocationOperation call:
                var method = call.TargetMethod;
                if (ChatClientShapes.IsBuild(method)) break;
                // Microsoft.Extensions.AI's registration and any other of that name that hands out a builder.
                if (method.Name is "AddChatClient" or "AddKeyedChatClient" && ChatClientShapes.IsBuilder(method.ReturnType))
                    context.ReportDiagnostic(Unsupported(call,
                        $"model calls of the chat client registered with {method.Name}. Microsoft.Extensions.AI builds it inside the library, where nami cannot switch its telemetry on"));
                else if (RegisteredByType(call) is { } registered)
                    context.ReportDiagnostic(Unsupported(call,
                        $"model calls of the {registered.Name} registered with {method.Name}. The container makes this client, and the build cannot see that it goes into a builder",
                        "Perhaps not"));
                else if (isClient(method.ReturnType))
                {
                    if (flow.IsOwn(method)) flow.AddUse(method, call, member);
                    // What a generic method returns was put there by someone: GetRequiredService<IChatClient>().
                    else if (ChatClientShapes.IsOrDeliversChatClient(method.OriginalDefinition.ReturnType) && !TakesClient(call.Arguments) &&
                             !ChatClientShapes.IsChatClient(call.Instance?.Type))
                        origins.Add((call, member, $"the chat client {method.Name} returns"));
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
        var type = method.TypeArguments.LastOrDefault() ??
                   call.Arguments.Select(static argument => argument.Value).OfType<ITypeOfOperation>().LastOrDefault()?.TypeOperand;
        return type is { TypeKind: TypeKind.Class, IsAbstract: false } && ChatClientShapes.IsChatClient(type) ? type : null;
    }

    /// <summary>A client made from another one is a layer; the one it was made from is the one to follow.</summary>
    private static bool TakesClient(ImmutableArray<IArgumentOperation> arguments) =>
        arguments.Any(static argument => ChatClientShapes.IsChatClient(argument.Value.Type));

    /// <summary>The package version an assembly was built as: its informational version without the commit.</summary>
    private static string PackageVersion(IAssemblySymbol assembly)
    {
        var informational = assembly.GetAttributes()
            .FirstOrDefault(static attribute => attribute.AttributeClass?.Name == "AssemblyInformationalVersionAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string;
        if (informational is null) return assembly.Identity.Version.ToString();
        var commit = informational.IndexOf('+');
        return commit < 0 ? informational : informational.Substring(0, commit);
    }
}
