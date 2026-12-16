using Microsoft.CodeAnalysis;

namespace Nami.Instrumentation.Generators;

/// <summary>Whether the compilation's runtime library matches the ABI this generator targets.</summary>
internal enum RuntimeAbiState
{
    /// <summary>The compilation does not reference <c>Nami.Instrumentation</c>.</summary>
    Missing,

    /// <summary>The referenced <c>Nami.Instrumentation</c> assembly carries this generator's ABI version.</summary>
    Matched,

    /// <summary>The referenced <c>Nami.Instrumentation</c> assembly carries another ABI version, or none.</summary>
    Mismatched
}

/// <summary>
///     The generator/runtime ABI state of one compilation, as values that compare in the incremental generator
///     pipeline. A mismatch stops the build with <c>NAMI004</c>, naming both the generator and the library.
/// </summary>
internal readonly record struct RuntimeAbi(
    RuntimeAbiState State,
    string LibraryName,
    string LibraryVersion,
    string? LibraryAbi)
{
    private const string RuntimeAssemblyName = "Nami.Instrumentation";
    private const string GeneratorAssemblyName = "Nami.Instrumentation.Generators";

    internal static readonly DiagnosticDescriptor MismatchDescriptor = new(
        "NAMI004",
        "Generator and library ABI versions do not match",
        "{0} {1} (ABI {2}) does not match {3} {4} ({5}). Reference matching versions of the generator and library.",
        "Nami.Instrumentation",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.NotConfigurable);

    public static RuntimeAbi From(Compilation compilation)
    {
        var assembly = FindRuntimeAssembly(compilation);
        if (assembly is null) return new RuntimeAbi(RuntimeAbiState.Missing, "", "", null);

        var values = assembly.GetAttributes()
            .Where(static attribute =>
                attribute.AttributeClass?.ToDisplayString() == "System.Reflection.AssemblyMetadataAttribute" &&
                attribute.ConstructorArguments.Length == 2 &&
                attribute.ConstructorArguments[0].Value as string == InstrumentationAbi.MetadataKey)
            .Select(static attribute => attribute.ConstructorArguments[1].Value as string)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var version = PackageVersion(assembly);
        return values.Length == 1 && values[0] == InstrumentationAbi.Version
            ? new RuntimeAbi(RuntimeAbiState.Matched, assembly.Identity.Name, version, values[0])
            : new RuntimeAbi(RuntimeAbiState.Mismatched, assembly.Identity.Name, version,
                values.Length == 0 ? null : string.Join(", ", values));
    }

    public Diagnostic ToDiagnostic() => Diagnostic.Create(
        MismatchDescriptor,
        Location.None,
        GeneratorAssemblyName,
        BuildVersion.ProductVersion,
        InstrumentationAbi.Version,
        LibraryName,
        LibraryVersion,
        LibraryAbi is null ? "no ABI version" : $"ABI {LibraryAbi}");

    /// <summary>The package version an assembly was built as: its informational version without the commit.</summary>
    public static string PackageVersion(IAssemblySymbol assembly)
    {
        var informational = assembly.GetAttributes()
            .FirstOrDefault(static attribute => attribute.AttributeClass?.Name == "AssemblyInformationalVersionAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string;
        if (informational is null) return assembly.Identity.Version.ToString();
        var commit = informational.IndexOf('+');
        return commit < 0 ? informational : informational.Substring(0, commit);
    }

    private static IAssemblySymbol? FindRuntimeAssembly(Compilation compilation)
    {
        if (compilation.GetTypeByMetadataName("Nami.Instrumentation.NamiInstrumentation")?.ContainingAssembly is { } byType &&
            !SymbolEqualityComparer.Default.Equals(byType, compilation.Assembly))
            return byType;

        return compilation.SourceModule.ReferencedAssemblySymbols.FirstOrDefault(static assembly =>
            string.Equals(assembly.Identity.Name, RuntimeAssemblyName, StringComparison.OrdinalIgnoreCase));
    }
}
