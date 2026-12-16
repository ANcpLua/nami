using Microsoft.CodeAnalysis;

namespace Nami.Instrumentation.Generators;

/// <summary>What Microsoft.Extensions.AI's chat clients look like in a compilation.</summary>
internal static class ChatClientShapes
{
    private const string Namespace = "Microsoft.Extensions.AI";

    public static bool IsBuild(IMethodSymbol method) => method.Name == "Build" && IsBuilder(method.ContainingType);

    public static bool IsBuilder(ITypeSymbol? type) => Is(type, "ChatClientBuilder");

    public static bool IsChatClient(ITypeSymbol? type) =>
        type is not null && (Is(type, "IChatClient") || type.AllInterfaces.Any(static candidate => Is(candidate, "IChatClient")));

    /// <summary>A chat client, or a task that delivers one.</summary>
    public static bool IsOrDeliversChatClient(ITypeSymbol? type) =>
        IsChatClient(type) || (type is INamedTypeSymbol { Name: "Task" or "ValueTask", TypeArguments.Length: 1 } task && IsChatClient(task.TypeArguments[0]));

    /// <summary>A layer around another client, which Microsoft.Extensions.AI gives a base class.</summary>
    public static bool IsLayer(ITypeSymbol? type)
    {
        for (var current = type; current is not null; current = current.BaseType)
            if (Is(current, "DelegatingChatClient"))
                return true;
        return false;
    }

    private static bool Is(ITypeSymbol? type, string name) =>
        type is not null && type.Name == name && type.ContainingNamespace?.ToDisplayString() == Namespace;
}
