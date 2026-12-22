using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Nami.Instrumentation.Generators;

/// <summary>The calls with which an application starts an OpenTelemetry export of its own.</summary>
internal static class OpenTelemetrySetup
{
    /// <summary>The types that declare them.</summary>
    public static readonly ImmutableArray<string> Types =
    [
        "Microsoft.Extensions.DependencyInjection.OpenTelemetryServicesExtensions", "OpenTelemetry.Sdk", "OpenTelemetry.OpenTelemetrySdk"
    ];

    /// <summary>Asked of every call in the application, so it looks at the name alone.</summary>
    public static bool MayBe(string? name) =>
        name is "AddOpenTelemetry" or "CreateTracerProviderBuilder" or "CreateMeterProviderBuilder" or "Create";

    public static bool Is(IMethodSymbol method) => MayBe(method.Name) && Types.Contains(method.ContainingType?.ToDisplayString() ?? "");
}

/// <summary>
///     The developer's word on nami's export: the MSBuild property <c>NamiExport</c>, true or false. Without it,
///     test projects (<c>IsTestProject</c> or <c>IsTestingPlatformApplication</c>) start no export and report no
///     <c>NAMI003</c>.
/// </summary>
internal static class ExportChoice
{
    public static bool? From(AnalyzerConfigOptions options) =>
        TryGetBool(options, "build_property.NamiExport")
        ?? (TryGetBool(options, "build_property.IsTestProject") is true ||
            TryGetBool(options, "build_property.IsTestingPlatformApplication") is true
            ? false
            : null);

    private static bool? TryGetBool(AnalyzerConfigOptions options, string key) =>
        options.TryGetValue(key, out var value) && bool.TryParse(value, out var flag) ? flag : null;
}
