using Microsoft.CodeAnalysis;

namespace Nami.Instrumentation.Generators;

/// <summary>Whether the compilation's runtime library matches the ABI this generator targets.</summary>
internal enum RuntimeAbiState
{
    /// <summary>The compilation does not reference <c>Nami.Instrumentation</c>.</summary>
    Missing,

    /// <summary>The referenced <c>Nami.Instrumentation</c> assembly carries this generator's ABI version.</summary>
    Matched,

    /// <summary>The referenced <c>Nami.Instrumentation</c> assembly carries another ABI version, none, or conflicts.</summary>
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
    string LibraryAbiDetail)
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
        var candidates = FindRuntimeAssemblies(compilation);
        if (candidates.Length == 0) return new RuntimeAbi(RuntimeAbiState.Missing, "", "", "");

        RuntimeAbi? firstMatched = null;
        foreach (var assembly in candidates)
        {
            var inspected = Inspect(assembly);
            if (inspected.State == RuntimeAbiState.Mismatched) return inspected;
            if (firstMatched is not null)
                return new RuntimeAbi(RuntimeAbiState.Mismatched, assembly.Identity.Name, inspected.LibraryVersion,
                    $"multiple runtime assemblies referenced: {firstMatched.Value.LibraryName} {firstMatched.Value.LibraryVersion} and {assembly.Identity.Name} {inspected.LibraryVersion}");
            firstMatched = inspected;
        }

        return firstMatched!.Value;
    }

    public Diagnostic ToDiagnostic() => Diagnostic.Create(
        MismatchDescriptor,
        Location.None,
        GeneratorAssemblyName,
        BuildVersion.ProductVersion,
        InstrumentationAbi.Version,
        LibraryName,
        LibraryVersion,
        LibraryAbiDetail);

    /// <summary>The package version an assembly was built as: its informational version without the commit.</summary>
    public static string PackageVersion(IAssemblySymbol assembly)
    {
        var informational = assembly.GetAttributes()
            .FirstOrDefault(static attribute =>
                attribute.AttributeClass?.ToDisplayString() == "System.Reflection.AssemblyInformationalVersionAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string;
        if (string.IsNullOrWhiteSpace(informational)) return assembly.Identity.Version.ToString();
        var commit = informational!.IndexOf('+');
        if (commit == 0) return assembly.Identity.Version.ToString();
        return commit < 0 ? informational : informational.Substring(0, commit);
    }

    private static RuntimeAbi Inspect(IAssemblySymbol assembly)
    {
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
        if (values.Length != 1 || values[0] != InstrumentationAbi.Version)
            return new RuntimeAbi(RuntimeAbiState.Mismatched, assembly.Identity.Name, version,
                values.Length == 0 ? "no ABI version" : $"ABI {string.Join(", ", values)}");

        return assembly.GetTypeByMetadataName("Nami.Instrumentation.NamiInstrumentation") is not null
            ? new RuntimeAbi(RuntimeAbiState.Matched, assembly.Identity.Name, version, $"ABI {values[0]}")
            : new RuntimeAbi(RuntimeAbiState.Mismatched, assembly.Identity.Name, version, "missing NamiInstrumentation");
    }

    private static IAssemblySymbol[] FindRuntimeAssemblies(Compilation compilation)
    {
        var found = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
        foreach (var type in compilation.GetTypesByMetadataName("Nami.Instrumentation.NamiInstrumentation"))
            if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly))
                found.Add(type.ContainingAssembly);

        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
            if (string.Equals(assembly.Identity.Name, RuntimeAssemblyName, StringComparison.OrdinalIgnoreCase))
                found.Add(assembly);

        return found
            .OrderBy(static assembly => assembly.Identity.Name, StringComparer.Ordinal)
            .ThenBy(static assembly => assembly.Identity.Version)
            .ToArray();
    }
}
