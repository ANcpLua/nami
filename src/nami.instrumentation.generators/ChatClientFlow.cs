using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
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
///     and return values, without regard to the order of the statements. Two uses of one variable count as two uses
///     of each client it holds, so a client is at worst reported without need.
/// </summary>
internal sealed class ChatClientFlow(IAssemblySymbol application)
{
    private readonly ConcurrentDictionary<ISymbol, ConcurrentBag<Use>> _uses = new(SymbolEqualityComparer.Default);

    /// <summary>Records one use of something that holds a chat client.</summary>
    public void AddUse(ISymbol holder, IOperation value, ISymbol member) => Follow(value, member, UsesOf(holder));

    /// <summary>Where a client made or obtained at <paramref name="origin" /> goes; ask once every use is recorded.</summary>
    public Reach From(IOperation origin, ISymbol member)
    {
        var uses = new ConcurrentBag<Use>();
        Follow(origin, member, uses);
        return Worst(uses, new HashSet<ISymbol>(SymbolEqualityComparer.Default));
    }

    public bool IsOwn(ISymbol symbol) => SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, application);

    private ConcurrentBag<Use> UsesOf(ISymbol holder) => _uses.GetOrAdd(holder.OriginalDefinition, static _ => []);

    private Reach Worst(ConcurrentBag<Use> uses, HashSet<ISymbol> seen)
    {
        var worst = Reach.Builder;
        foreach (var use in uses)
        {
            var reach = use.Holder is null ? use.Reach : Of(use.Holder, seen);
            if (reach > worst) worst = reach;
        }

        return worst;
    }

    private Reach Of(ISymbol holder, HashSet<ISymbol> seen)
    {
        // Coming back to a holder adds no use that is not already counted.
        if (!seen.Add(holder.OriginalDefinition)) return Reach.Builder;
        if (_uses.TryGetValue(holder.OriginalDefinition, out var uses)) return Worst(uses, seen);
        // A variable nobody reads makes no model call. Anything else may be read from where this build does not look,
        // such as a method called through its interface.
        return holder is ILocalSymbol ? Reach.Builder : Reach.Unseen;
    }

    private void Follow(IOperation value, ISymbol member, ConcurrentBag<Use> uses)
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
                    value = access.WhenNotNull.DescendantsAndSelf().OfType<IConditionalAccessInstanceOperation>().First();
                    continue;
                case IConditionalAccessOperation:
                    value = parent;
                    continue;
                case IAssignmentOperation assignment:
                    // Written over, unless the assignment is x ??= y and its result is used.
                    if (assignment.Target == value && assignment is not ICoalesceAssignmentOperation) return;
                    if (assignment.Value == value && assignment.Target is not IDiscardOperation) uses.Add(new Use(HolderOf(assignment.Target)));
                    if (assignment.Parent is IExpressionStatementOperation) return;
                    value = assignment;
                    continue;
                case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                    uses.Add(new Use(declarator.Symbol));
                    return;
                case IFieldInitializerOperation field:
                    uses.Add(new Use(field.InitializedFields[0]));
                    return;
                case IPropertyInitializerOperation property:
                    uses.Add(new Use(property.InitializedProperties[0]));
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
                    uses.Add(new Use(returning is IMethodSymbol { AssociatedSymbol: { } accessed } ? accessed : returning));
                    return;
                case IArgumentOperation { Parent: IInvocationOperation call } argument:
                    if (ChatClientShapes.IsBuilder(call.TargetMethod.ContainingType) || ChatClientShapes.IsBuilder(call.Type)) return;
                    if (Ask(call.TargetMethod.Name) is { } asked)
                    {
                        if (asked == Reach.Called) uses.Add(new Use(asked));
                        return;
                    }

                    if (IsOwn(call.TargetMethod) && argument.Parameter is { } parameter) uses.Add(new Use(parameter));
                    else if (ChatClientShapes.IsOrDeliversChatClient(call.Type))
                    {
                        // A library wraps the client in a layer of its own: what counts is where the layer goes.
                        value = call;
                        continue;
                    }
                    else uses.Add(new Use(Reach.Unseen));

                    return;
                case IArgumentOperation { Parent: IObjectCreationOperation creation } argument:
                    if (ChatClientShapes.IsBuilder(creation.Type)) return;
                    if (ChatClientShapes.IsChatClient(creation.Type))
                    {
                        value = creation;
                        continue;
                    }

                    uses.Add(creation.Constructor is { } constructor && IsOwn(constructor) && argument.Parameter is { } taken
                        ? new Use(taken)
                        : new Use(Reach.Unseen));
                    return;
                case IInvocationOperation call when call.Instance == value:
                    if (call.TargetMethod.Name == "ConfigureAwait")
                    {
                        value = call;
                        continue;
                    }

                    if (Ask(call.TargetMethod.Name) != Reach.Builder) uses.Add(new Use(Ask(call.TargetMethod.Name) ?? Reach.Unseen));
                    return;
                // Dropped, compared or disposed: no model call.
                case IExpressionStatementOperation or IBinaryOperation or IIsPatternOperation or IIsTypeOperation
                    or IUsingOperation or INameOfOperation:
                    return;
                default:
                    uses.Add(new Use(Reach.Unseen));
                    return;
            }

        uses.Add(new Use(Reach.Unseen));
    }

    /// <summary>What a call of this name does with the client it is made on; null for a name that says nothing.</summary>
    private static Reach? Ask(string name) => name switch
    {
        "GetResponseAsync" or "GetStreamingResponseAsync" => Reach.Called,
        "Dispose" or "DisposeAsync" or "GetService" or "GetRequiredService" => Reach.Builder,
        _ => null
    };

    private static ISymbol? HolderOf(IOperation target) => target switch
    {
        ILocalReferenceOperation local => local.Local,
        IFieldReferenceOperation field => field.Field,
        IPropertyReferenceOperation property => property.Property,
        IParameterReferenceOperation parameter => parameter.Parameter,
        _ => null
    };

    /// <summary>One place a client goes to: something that holds it, or an end of the way.</summary>
    private readonly struct Use
    {
        public Use(Reach reach) => Reach = reach;

        public Use(ISymbol? holder)
        {
            Holder = holder;
            Reach = Reach.Unseen;
        }

        public ISymbol? Holder { get; }
        public Reach Reach { get; }
    }
}
