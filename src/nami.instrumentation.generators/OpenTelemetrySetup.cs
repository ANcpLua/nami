using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Nami.Instrumentation.Generators;

/// <summary>The calls with which an application starts an OpenTelemetry export of its own.</summary>
internal static class OpenTelemetrySetup
{
    /// <summary>Asked of every call in the application, so it looks at the name alone.</summary>
    public static bool MayBe(string? name) =>
        name is "AddOpenTelemetry" or "CreateTracerProviderBuilder" or "CreateMeterProviderBuilder" or "Create";

    public static bool Is(IMethodSymbol method) => MayBe(method.Name) && method.ContainingType?.ToDisplayString() is
        "Microsoft.Extensions.DependencyInjection.OpenTelemetryServicesExtensions" or
        "OpenTelemetry.Sdk" or "OpenTelemetry.OpenTelemetrySdk";
}

/// <summary>The developer's word on nami's export: the MSBuild property <c>NamiExport</c>, true or false.</summary>
internal static class ExportChoice
{
    public static bool? From(AnalyzerConfigOptions options) =>
        options.TryGetValue("build_property.NamiExport", out var value) && bool.TryParse(value, out var export) ? export : null;
}
