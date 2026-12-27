using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Nami.Instrumentation.Generators;

/// <summary>What the build can see of the model calls made on one chat client.</summary>
internal enum Reach
{
    /// <summary>Every use goes into a <c>ChatClientBuilder</c>, whose <c>Build</c> nami intercepts.</summary>
    Builder,

    /// <summary>The client leaves the code the build can follow.</summary>
    Unseen,

    /// <summary>A model call is made on the client itself.</summary>
    Called
}

/// <summary>
///     Follows chat clients through the application's own code: through variables, fields, properties, parameters
///     and return values. A variable that is written again in a statement of the same block holds another client from
///     there on (<c>chat = chat.AsBuilder().Build();</c>); apart from that the order of statements does not count, so
///     a client is at worst reported without need, and then as one the build cannot see.
/// </summary>
internal sealed class ChatClientFlow(IAssemblySymbol application, bool isLibrary)
{
    // Only what is read has an entry: something that is written and never read here may be read elsewhere.
    private readonly ConcurrentDictionary<ISymbol, ConcurrentBag<Use>> _uses = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<ISymbol, int> _writes = new(SymbolEqualityComparer.Default);

    /// <summary>Records one place where something that holds a chat client is read or written.</summary>
    public void AddUse(ISymbol holder, IOperation value, ISymbol member)
    {
        if (value.Parent is IAssignmentOperation assignment && assignment.Target == value) AddWrite(holder);
        if (value.Parent is ISimpleAssignmentOperation simple && simple.Target == value) return;
        if (value.Parent is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument)
        {
            AddWrite(holder);
            if (argument.Parameter.RefKind == RefKind.Out) return;
        }

        var (at, captured) = holder is ILocalSymbol or IParameterSymbol ? ReadOf(holder, value.Syntax) : (0, false);
        Follow(value, member, use =>
        {
            foreach (var read in WithBase(holder))
                _uses.GetOrAdd(read.OriginalDefinition, static _ => []).Add(use.ReadAt(at, captured));
        });
        // A use that does nothing still shows that the holder is read here.
        foreach (var read in WithBase(holder)) _uses.GetOrAdd(read.OriginalDefinition, static _ => []);
    }

    public void AddWrite(ISymbol holder) => _writes.AddOrUpdate(holder.OriginalDefinition, 1, static (_, count) => count + 1);

    /// <summary>Where a client made or obtained at <paramref name="origin" /> goes; ask once every use is recorded.</summary>
    public Reach From(IOperation origin, ISymbol member)
    {
        var uses = new List<Use>();
        Follow(origin, member, uses.Add);
        return Worst(uses, []);
    }

    public bool IsOwn(ISymbol symbol) => SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, application);

    private Reach Worst(IEnumerable<Use> uses, HashSet<(string, int, int)> seen)
    {
        var worst = Reach.Builder;
        foreach (var use in uses)
        {
            var reach = use.Holder is null ? use.Reach : Of(use, use.Holder, seen);
            if (reach > worst) worst = reach;
        }

        return worst;
    }

    private Reach Of(Use use, ISymbol holder, HashSet<(string, int, int)> seen)
    {
        // Coming back to a holder adds no use that is not already counted.
        if (!seen.Add((Key(holder), use.From, use.Until))) return Reach.Builder;
        var worst = Reach.Builder;
        var seenHere = false;
        foreach (var read in WithBase(holder))
            // Called through a contract of another assembly, or from another assembly: not seen here.
            if (!IsOwn(read) || (isLibrary && IsVisibleOutside(read))) worst = Max(worst, Reach.Unseen);
            else if (_uses.TryGetValue(read.OriginalDefinition, out var uses))
            {
                seenHere = true;
                worst = Max(worst, Worst(uses.Where(read => read.At < use.Until && (read.Captured || read.At >= use.From)), seen));
            }

        // A variable of a client's type that nobody reads makes no model call. Anything else may be read from where
        // this build does not look: an object, a delegate, a property of a record.
        if (!seenHere && !(holder is ILocalSymbol local && ChatClientShapes.IsOrDeliversChatClient(local.Type))) worst = Max(worst, Reach.Unseen);

        // Written more than once, it may hold another client where it is called.
        return worst == Reach.Called && _writes.TryGetValue(holder.OriginalDefinition, out var writes) && writes > 1 ? Reach.Unseen : worst;
    }

    private void Follow(IOperation value, ISymbol member, Action<Use> add)
    {
        while (value.Parent is { } parent)
            switch (parent)
            {
                case IConversionOperation or IParenthesizedOperation or IAwaitOperation or ICoalesceOperation
                    or ISwitchExpressionArmOperation or ISwitchExpressionOperation or IDelegateCreationOperation:
                case IConditionalOperation conditional when conditional.Condition != value:
                    value = parent;
                    continue;
                case IConditionalAccessOperation access when access.Operation == value:
                    if (access.WhenNotNull.DescendantsAndSelf().OfType<IConditionalAccessInstanceOperation>().FirstOrDefault() is not { } instance)
                    {
                        add(new Use(Reach.Unseen));
                        return;
                    }

                    value = instance;
                    continue;
                case IConditionalAccessOperation:
                    value = parent;
                    continue;
                case IAssignmentOperation assignment:
                    // Written over, unless the assignment is x ??= y and its result is used.
                    if (assignment.Target == value && assignment is not ICoalesceAssignmentOperation) return;
                    if (assignment.Value == value && assignment.Target is not IDiscardOperation) add(WrittenTo(assignment.Target, assignment.Syntax));
                    if (assignment.Parent is IExpressionStatementOperation or IObjectOrCollectionInitializerOperation) return;
                    value = assignment;
                    continue;
                case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                    add(HeldBy(declarator.Symbol, declarator.Syntax));
                    return;
                case IFieldInitializerOperation field:
                    add(new Use(field.InitializedFields[0]));
                    return;
                case IPropertyInitializerOperation property:
                    add(new Use(property.InitializedProperties[0]));
                    return;
                case IReturnOperation { Kind: OperationKind.Return }:
                    var function = parent.Parent;
                    while (function is not (null or IAnonymousFunctionOperation or ILocalFunctionOperation)) function = function.Parent;
                    if (function is IAnonymousFunctionOperation)
                    {
                        // The client a lambda returns goes to whoever takes the lambda.
                        value = function;
                        continue;
                    }

                    var returning = (function as ILocalFunctionOperation)?.Symbol ?? member;
                    add(new Use(returning is IMethodSymbol { AssociatedSymbol: { } accessed } ? accessed : returning));
                    return;
                // A layer that makes its inner client itself, ": base(new X())": what counts is where the layer is made.
                case IArgumentOperation { Parent: IInvocationOperation { TargetMethod: { MethodKind: MethodKind.Constructor } initializer } }
                    when ChatClientShapes.IsChatClient(initializer.ContainingType):
                    return;
                case IArgumentOperation { Parent: IInvocationOperation call } argument:
                    if (ChatClientShapes.IsBuilder(call.TargetMethod.ContainingType) || ChatClientShapes.IsBuilder(call.Type)) return;
                    if (Ask(call.TargetMethod.Name) is { } asked)
                    {
                        if (asked == Reach.Called) add(new Use(asked));
                        return;
                    }

                    if (IsOwn(call.TargetMethod) && argument.Parameter is { } parameter) add(PassedTo(parameter));
                    else if (ChatClientShapes.IsOrDeliversChatClient(call.Type))
                    {
                        // A library wraps the client in a layer of its own: what counts is where the layer goes.
                        value = call;
                        continue;
                    }
                    else add(new Use(Reach.Unseen));

                    return;
                case IArgumentOperation { Parent: IObjectCreationOperation creation } argument:
                    if (ChatClientShapes.IsBuilder(creation.Type)) return;
                    // Around the model itself, outside a builder: it asks the model beneath every layer of nami.
                    if (ChatClientShapes.InvokesTools(creation.Type)) add(new Use(Reach.Unseen));
                    if (ChatClientShapes.IsChatClient(creation.Type))
                    {
                        value = creation;
                        continue;
                    }

                    add(creation.Constructor is { } constructor && IsOwn(constructor) && argument.Parameter is { } taken
                        ? PassedTo(taken)
                        : new Use(Reach.Unseen));
                    return;
                case IInvocationOperation call when call.Instance == value:
                    if (call.TargetMethod.Name == "ConfigureAwait")
                    {
                        value = call;
                        continue;
                    }

                    // A provider's client has calls of its own beside the chat: PullModelAsync of a local model's client.
                    if (Ask(call.TargetMethod.Name) is { } does)
                    {
                        if (does == Reach.Called) add(new Use(does));
                    }
                    else if (IsOwn(call.TargetMethod)) add(new Use(Reach.Unseen));

                    return;
                case IMethodReferenceOperation reference when reference.Instance == value:
                    if (Ask(reference.Method.Name) is { } doesReference)
                    {
                        if (doesReference == Reach.Called) add(new Use(Reach.Unseen));
                    }
                    else if (IsOwn(reference.Method)) add(new Use(Reach.Unseen));
                    return;
                case IMemberReferenceOperation:
                    return;
                // Dropped, compared or disposed: no model call.
                case IExpressionStatementOperation or IBinaryOperation or IIsTypeOperation or IUsingOperation or INameOfOperation:
                    return;
                // Compared with null; any other pattern may give the client a second name.
                case IIsPatternOperation { Pattern: IConstantPatternOperation or INegatedPatternOperation { Pattern: IConstantPatternOperation } }:
                    return;
                default:
                    add(new Use(Reach.Unseen));
                    return;
            }

        add(new Use(Reach.Unseen));
    }

    /// <summary>What a call of this name does with the client it is made on; null for a name that says nothing.</summary>
    private static Reach? Ask(string name) => name switch
    {
        "GetResponseAsync" or "GetStreamingResponseAsync" => Reach.Called,
        "Dispose" or "DisposeAsync" or "GetService" or "GetRequiredService" => Reach.Builder,
        _ => null
    };

    private static Use WrittenTo(IOperation target, SyntaxNode write) => target switch
    {
        ILocalReferenceOperation local => HeldBy(local.Local, write),
        IParameterReferenceOperation { Parameter.RefKind: RefKind.None } parameter => HeldBy(parameter.Parameter, write),
        IFieldReferenceOperation field => new Use(field.Field),
        IPropertyReferenceOperation { Property.IsIndexer: false } property => new Use(property.Property),
        // An out parameter, an element of a collection.
        _ => new Use(Reach.Unseen)
    };

    /// <summary>A variable holds the client from the write on until a statement of the same or an outer block writes it again.</summary>
    private static Use HeldBy(ISymbol variable, SyntaxNode write)
    {
        var from = write.SpanStart;
        var until = int.MaxValue;
        for (var statement = write.FirstAncestorOrSelf<StatementSyntax>(); statement is not null; statement = statement.Parent?.FirstAncestorOrSelf<StatementSyntax>())
        {
            if (statement is LocalFunctionStatementSyntax) break;
            // In a loop, or in a lambda that may run at any time, an earlier read may see this write.
            if (statement is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax) from = 0;
            if (until == int.MaxValue) until = NextWrite(variable.Name, StatementsAround(statement).Where(next => next.SpanStart > statement.SpanStart));
            if (statement.Parent is BlockSyntax { Parent: AnonymousFunctionExpressionSyntax }) from = 0;
        }

        return new Use(variable, from, until);
    }

    private static Use PassedTo(IParameterSymbol parameter)
    {
        if (parameter is { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { IsRecord: true } record } ctor } &&
            ctor.DeclaringSyntaxReferences.Any(static reference => reference.GetSyntax() is TypeDeclarationSyntax) &&
            record.GetMembers(parameter.Name).OfType<IPropertySymbol>().FirstOrDefault() is { } property) return new Use(property);
        var body = parameter.ContainingSymbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() switch
        {
            BaseMethodDeclarationSyntax method => method.Body,
            LocalFunctionStatementSyntax local => local.Body,
            _ => null
        };
        return new Use(parameter, 0, body is null ? int.MaxValue : NextWrite(parameter.Name, body.Statements));
    }

    private static int NextWrite(string name, IEnumerable<StatementSyntax> statements)
    {
        foreach (var statement in statements)
            // The right side is read before the write.
            if (statement is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Left: IdentifierNameSyntax left } assignment } &&
                assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) && left.Identifier.ValueText == name)
                return statement.Span.End;
        return int.MaxValue;
    }

    private static IEnumerable<StatementSyntax> StatementsAround(StatementSyntax statement) => statement.Parent switch
    {
        BlockSyntax block => block.Statements,
        SwitchSectionSyntax section => section.Statements,
        GlobalStatementSyntax { Parent: CompilationUnitSyntax unit } => unit.Members.OfType<GlobalStatementSyntax>().Select(static global => global.Statement),
        _ => []
    };

    /// <summary>
    ///     Where a variable is read, and whether a function within the variable's own reads it. A lambda may run any time
    ///     after its place; a local function runs where it is called, wherever it is written.
    /// </summary>
    private static (int At, bool Captured) ReadOf(ISymbol variable, SyntaxNode read)
    {
        if (variable.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not { } declaration) return (read.SpanStart, false);
        var captured = false;
        var at = read.SpanStart;
        foreach (var function in read.Ancestors().Where(static ancestor => ancestor is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
        {
            if (function.Span.Contains(declaration.Span)) break;
            captured = true;
            at = function is LocalFunctionStatementSyntax local ? FirstCall(local, []) : function.SpanStart;
        }

        return (at, captured);
    }

    private static int FirstCall(LocalFunctionStatementSyntax function, HashSet<SyntaxNode> seen)
    {
        if (!seen.Add(function)) return int.MaxValue;
        var scope = function.Parent is GlobalStatementSyntax { Parent: { } unit } ? unit : function.Parent;
        var first = int.MaxValue;
        foreach (var name in scope?.DescendantNodes().OfType<IdentifierNameSyntax>() ?? [])
        {
            if (name.Identifier.ValueText != function.Identifier.ValueText || function.Span.Contains(name.Span) ||
                (name.Parent is MemberAccessExpressionSyntax access && access.Name == name) ||
                name.Parent is MemberBindingExpressionSyntax or NameColonSyntax or NameEqualsSyntax ||
                (name.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } assignment && assignment.Left == name)) continue;
            // Called by another local function, it runs where that one is called.
            var caller = name.Ancestors().TakeWhile(node => node != scope).OfType<LocalFunctionStatementSyntax>().LastOrDefault();
            first = Math.Min(first, caller is null ? name.SpanStart : FirstCall(caller, seen));
        }

        return first;
    }

    /// <summary>
    ///     The holder and what it overrides or implements. A call through the interface reaches the method that implements
    ///     it, and a client passed to the base method reaches the parameter of the override.
    /// </summary>
    private static IEnumerable<ISymbol> WithBase(ISymbol holder)
    {
        yield return holder;
        if (holder is IParameterSymbol { ContainingSymbol: IMethodSymbol method } parameter)
            foreach (var contract in Contracts(method))
                yield return ((IMethodSymbol)contract).Parameters[parameter.Ordinal];
        else if (holder is IMethodSymbol or IPropertySymbol)
            foreach (var contract in Contracts(holder))
                yield return contract;
    }

    private static IEnumerable<ISymbol> Contracts(ISymbol member)
    {
        for (var current = Overridden(member); current is not null; current = Overridden(current)) yield return current;
        if (member.IsStatic || member.ContainingType is not { } type || type.TypeKind == TypeKind.Interface) yield break;
        foreach (var contract in type.AllInterfaces.SelectMany(candidate => candidate.GetMembers()))
            if (contract.Kind == member.Kind && SameSymbol(type.FindImplementationForInterfaceMember(contract), member))
                yield return contract;

        static ISymbol? Overridden(ISymbol symbol) => symbol switch
        {
            IMethodSymbol method => method.OverriddenMethod,
            IPropertySymbol property => property.OverriddenProperty,
            _ => null
        };
    }

    private static bool SameSymbol(ISymbol? left, ISymbol? right) => SymbolEqualityComparer.Default.Equals(left, right);

    private static Reach Max(Reach left, Reach right) => left > right ? left : right;

    private static string Key(ISymbol holder) =>
        $"{holder.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}@{holder.Locations.FirstOrDefault()}";

    private static bool IsVisibleOutside(ISymbol symbol)
    {
        for (var current = symbol is IParameterSymbol or ILocalSymbol ? null : symbol; current is not null and not INamespaceSymbol; current = current.ContainingSymbol)
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
                return false;
        return symbol is not (IParameterSymbol or ILocalSymbol);
    }

    /// <summary>One place a client goes to: something that holds it for a stretch of the source, or an end of the way.</summary>
    private readonly struct Use
    {
        public Use(Reach reach)
        {
            Reach = reach;
            Until = int.MaxValue;
        }

        public Use(ISymbol holder, int from = 0, int until = int.MaxValue)
        {
            Holder = holder;
            Reach = Reach.Unseen;
            From = from;
            Until = until;
        }

        private Use(Use use, int at, bool captured)
        {
            this = use;
            At = at;
            Captured = captured;
        }

        public ISymbol? Holder { get; }
        public Reach Reach { get; }

        /// <summary>The stretch in which the holder holds the client.</summary>
        public int From { get; }

        public int Until { get; }

        /// <summary>Where the client was read that goes this way, and whether a lambda reads it, later than its place says.</summary>
        public int At { get; }

        public bool Captured { get; }

        public Use ReadAt(int at, bool captured) => new(this, at, captured);
    }
}
