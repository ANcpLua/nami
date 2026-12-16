using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Nami.Instrumentation.Generators;

/// <summary>What Microsoft.Extensions.AI's chat clients look like in a compilation.</summary>
internal static class ChatClientShapes
{
    private const string Namespace = "Microsoft.Extensions.AI";

    public static bool ReferencesRuntime(Compilation compilation) =>
        RuntimeAbi.From(compilation).State == RuntimeAbiState.Matched &&
        compilation.GetTypeByMetadataName("Nami.Instrumentation.NamiInstrumentation") is not null;

    /// <summary>The generated layers are C# 12 and share what they know of each other through nami's library.</summary>
    public static bool CanIntercept(Compilation compilation) =>
        ReferencesRuntime(compilation) && compilation is CSharpCompilation { LanguageVersion: >= LanguageVersion.CSharp12 };

    public static bool IsBuild(IMethodSymbol method) => method.Name == "Build" && IsBuilder(method.ContainingType);

    public static bool IsBuilder(ITypeSymbol? type) => Is(type, "ChatClientBuilder");

    public static bool IsChatClient(ITypeSymbol? type) =>
        type is not null && (Is(type, "IChatClient") || type.AllInterfaces.Any(static candidate => Is(candidate, "IChatClient")));

    /// <summary>A chat client, or a task that delivers one.</summary>
    public static bool IsOrDeliversChatClient(ITypeSymbol? type) =>
        IsChatClient(type) || (type is INamedTypeSymbol { Name: "Task" or "ValueTask", TypeArguments.Length: 1 } task && IsChatClient(task.TypeArguments[0]));

    /// <summary>A layer around another client, which Microsoft.Extensions.AI gives a base class.</summary>
    public static bool IsLayer(ITypeSymbol? type) => DerivesFrom(type, "DelegatingChatClient");

    /// <summary>The layer that runs tools and asks the model again with their results.</summary>
    public static bool InvokesTools(ITypeSymbol? type) => DerivesFrom(type, "FunctionInvokingChatClient");

    private static bool DerivesFrom(ITypeSymbol? type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
            if (Is(current, name))
                return true;
        return false;
    }

    private static bool Is(ITypeSymbol? type, string name) =>
        type is not null && type.Name == name && type.ContainingNamespace?.ToDisplayString() == Namespace;
}
