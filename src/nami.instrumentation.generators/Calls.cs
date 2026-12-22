using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nami.Instrumentation.Generators;

/// <summary>
///     Which method a call means. The generator asks this again of every call with one of its names after each keystroke,
///     because any edit can change the answer, and names such as Build, Create and Start are in every application.
/// </summary>
internal static class Calls
{
    private static readonly ConditionalWeakTable<Compilation, ConcurrentDictionary<SyntaxTree, SemanticModel>> s_models = new();
    private static readonly ConditionalWeakTable<Compilation, ConcurrentDictionary<string, bool>> s_types = new();

    /// <summary>
    ///     The method, or null. The answer comes from a model without nullable analysis: that analysis goes through the whole
    ///     member around the call, and which method is meant does not depend on it.
    /// </summary>
    public static IMethodSymbol? MethodOf(GeneratorSyntaxContext context, CancellationToken cancellationToken) =>
        Model(context).GetSymbolInfo((InvocationExpressionSyntax)context.Node, cancellationToken).Symbol as IMethodSymbol;

    /// <summary>Whether the application knows a type at all. Without it none of its calls is one of that library.</summary>
    public static bool Knows(GeneratorSyntaxContext context, string type) =>
        s_types.GetValue(context.SemanticModel.Compilation, static _ => new ConcurrentDictionary<string, bool>(StringComparer.Ordinal))
            .GetOrAdd(type, name => context.SemanticModel.Compilation.GetTypesByMetadataName(name).Length != 0);

    private static SemanticModel Model(GeneratorSyntaxContext context) =>
        s_models.GetValue(context.SemanticModel.Compilation, static _ => new ConcurrentDictionary<SyntaxTree, SemanticModel>())
#pragma warning disable RSEXPERIMENTAL001 // the option is still marked experimental in Roslyn 5.12.0
            .GetOrAdd(context.Node.SyntaxTree, tree => context.SemanticModel.Compilation.GetSemanticModel(tree, SemanticModelOptions.DisableNullableAnalysis));
#pragma warning restore RSEXPERIMENTAL001
}
