using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nami.Instrumentation.Generators;

/// <summary>
///     Where an application builds what its loggers come from: a host, a service provider or a logger factory. There
///     nami adds its logger provider, after the application's own logging setup, so a <c>ClearProviders</c> does not
///     remove it and a provider the application or another project registered is seen (docs/specs/instrumentation.md).
/// </summary>
internal static class LoggingRoots
{
    /// <summary>Asked of every call in the application, so it looks at the name alone.</summary>
    public static bool MayBe(string? name) => name is "Build" or "Create" or "BuildServiceProvider";

    /// <summary>The interceptor each kind of root gets, written against public members only.</summary>
    private static readonly ImmutableDictionary<string, string> s_interceptors = new Dictionary<string, string>
    {
        ["WebApplicationBuilder"] = """
                    internal static global::Microsoft.AspNetCore.Builder.WebApplication BuildWithNamiLogs(this global::Microsoft.AspNetCore.Builder.WebApplicationBuilder builder)
                    {
                        // A null builder fails as it does without nami.
                        if (builder is not null) global::Nami.Instrumentation.NamiInstrumentation.AddLogging(builder.Services);
                        return builder!.Build();
                    }
            """,
        ["HostApplicationBuilder"] = """
                    internal static global::Microsoft.Extensions.Hosting.IHost BuildWithNamiLogs(this global::Microsoft.Extensions.Hosting.HostApplicationBuilder builder)
                    {
                        if (builder is not null) global::Nami.Instrumentation.NamiInstrumentation.AddLogging(builder.Services);
                        return builder!.Build();
                    }
            """,
        // The host builder runs its callbacks in Build, in the order they were added: nami's runs last.
        ["IHostBuilder"] = """
                    internal static global::Microsoft.Extensions.Hosting.IHost BuildWithNamiLogs(this global::Microsoft.Extensions.Hosting.IHostBuilder builder)
                    {
                        builder?.ConfigureServices(static (_, services) => global::Nami.Instrumentation.NamiInstrumentation.AddLogging(services));
                        return builder!.Build();
                    }
            """,
        ["HostBuilder"] = """
                    internal static global::Microsoft.Extensions.Hosting.IHost BuildWithNamiLogs(this global::Microsoft.Extensions.Hosting.HostBuilder builder)
                    {
                        builder?.ConfigureServices(static (_, services) => global::Nami.Instrumentation.NamiInstrumentation.AddLogging(services));
                        return builder!.Build();
                    }
            """,
        ["LoggerFactory"] = """
                    internal static global::Microsoft.Extensions.Logging.ILoggerFactory CreateWithNamiLogs(global::System.Action<global::Microsoft.Extensions.Logging.ILoggingBuilder> configure)
                    {
                        if (configure is null) return global::Microsoft.Extensions.Logging.LoggerFactory.Create(configure!);
                        return global::Microsoft.Extensions.Logging.LoggerFactory.Create(logging =>
                        {
                            configure(logging);
                            global::Nami.Instrumentation.NamiInstrumentation.AddLogging(logging);
                        });
                    }
            """,
        ["ServiceProvider"] = """
                    internal static global::Microsoft.Extensions.DependencyInjection.ServiceProvider BuildServiceProviderWithNamiLogs(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)
                    {
                        if (services is not null) global::Nami.Instrumentation.NamiInstrumentation.AddLogging(services);
                        return global::Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services!);
                    }
            """,
        ["ServiceProviderValidating"] = """
                    internal static global::Microsoft.Extensions.DependencyInjection.ServiceProvider BuildServiceProviderWithNamiLogs(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services, bool validateScopes)
                    {
                        if (services is not null) global::Nami.Instrumentation.NamiInstrumentation.AddLogging(services);
                        return global::Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services!, validateScopes);
                    }
            """,
        ["ServiceProviderOptions"] = """
                    internal static global::Microsoft.Extensions.DependencyInjection.ServiceProvider BuildServiceProviderWithNamiLogs(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services, global::Microsoft.Extensions.DependencyInjection.ServiceProviderOptions options)
                    {
                        if (services is not null) global::Nami.Instrumentation.NamiInstrumentation.AddLogging(services);
                        return global::Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services!, options);
                    }
            """
    }.ToImmutableDictionary(StringComparer.Ordinal);

    /// <summary>The kind of root a method is, or null.</summary>
    public static string? KindOf(IMethodSymbol method)
    {
        var declared = method.ReducedFrom ?? method;
        var type = declared.ContainingType?.ToDisplayString();
        return (declared.Name, type, declared.Parameters.Length) switch
        {
            ("Build", "Microsoft.AspNetCore.Builder.WebApplicationBuilder", 0) => "WebApplicationBuilder",
            ("Build", "Microsoft.Extensions.Hosting.HostApplicationBuilder", 0) => "HostApplicationBuilder",
            ("Build", "Microsoft.Extensions.Hosting.IHostBuilder", 0) => "IHostBuilder",
            ("Build", "Microsoft.Extensions.Hosting.HostBuilder", 0) => "HostBuilder",
            ("Create", "Microsoft.Extensions.Logging.LoggerFactory", 1) when declared.IsStatic => "LoggerFactory",
            ("BuildServiceProvider", "Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions", 1) => "ServiceProvider",
            ("BuildServiceProvider", "Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions", 2) =>
                declared.Parameters[1].Type.SpecialType == SpecialType.System_Boolean ? "ServiceProviderValidating" : "ServiceProviderOptions",
            _ => null
        };
    }

    public static void Emit(SourceProductionContext production, ImmutableArray<LoggingRoot> roots)
    {
        if (roots.IsEmpty) return;

        var source = new StringBuilder("""
            // <auto-generated/>
            #nullable enable
            namespace System.Runtime.CompilerServices
            {
                [global::System.AttributeUsage(global::System.AttributeTargets.Method, AllowMultiple = true)]
                file sealed class InterceptsLocationAttribute : global::System.Attribute
                {
                    public InterceptsLocationAttribute(int version, string data)
                    {
                        _ = version;
                        _ = data;
                    }
                }
            }

            namespace Nami.Instrumentation.Generated
            {
                /// <summary>Where the application builds what its loggers come from, nami adds its logger provider first.</summary>
                file static class NamiLogging
                {

            """);
        foreach (var kind in roots.GroupBy(static root => root.Kind).OrderBy(static kind => kind.Key, StringComparer.Ordinal))
        {
            foreach (var root in kind.OrderBy(static root => root.Data, StringComparer.Ordinal))
            {
                source.Append("        // ").AppendLine(root.Display);
                source.Append("        [global::System.Runtime.CompilerServices.InterceptsLocation(")
                    .Append(root.Version.ToString(CultureInfo.InvariantCulture)).Append(", ")
                    .Append(SymbolDisplay.FormatLiteral(root.Data, true)).AppendLine(")]");
            }

            source.AppendLine(s_interceptors[kind.Key]).AppendLine();
        }

        source.Append("""
                }
            }

            """);
        production.AddSource("NamiLogging.g.cs", source.ToString());
    }
}

/// <summary>One call of the application that builds a logging root, as values that compare; empty data for any other call.</summary>
internal readonly record struct LoggingRoot(string Kind, int Version, string Data, string Display)
{
    public static LoggingRoot From(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        return context.SemanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol method &&
               LoggingRoots.KindOf(method) is { } kind &&
               context.SemanticModel.GetInterceptableLocation(invocation, cancellationToken) is { } location
            ? new LoggingRoot(kind, location.Version, location.Data, location.GetDisplayLocation())
            : new LoggingRoot("", 0, "", "");
    }
}
