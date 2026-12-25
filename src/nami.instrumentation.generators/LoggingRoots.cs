using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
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
    public static bool MayBe(string? name) =>
        name is "Build" or "Create" or "BuildServiceProvider" or "RunConsoleAsync" or "Start" or "StartAsync";

    /// <summary>
    ///     Whether the application has the library that declares a root of this name (<see cref="KindOf" />). Start and
    ///     Create are names of many other things, and an application without the library asks for none of them.
    /// </summary>
    public static bool CouldBe(string? name, Func<string, bool> knows) => name switch
    {
        "Build" => knows(HostBuilderParameter) || knows("Microsoft.AspNetCore.Builder.WebApplicationBuilder"),
        "Create" => knows("Microsoft.Extensions.Logging.LoggerFactory") || knows("Microsoft.AspNetCore.Builder.WebApplication"),
        "Start" or "StartAsync" or "RunConsoleAsync" => knows(HostBuilderParameter),
        _ => true
    };

    /// <summary>The interceptor each kind of root gets, written against public members only.</summary>
    private static readonly ImmutableDictionary<string, string> s_interceptors = new Dictionary<string, string>
    {
        ["WebApplicationBuilder"] = """
                    internal static global::Microsoft.AspNetCore.Builder.WebApplication BuildWithNamiLogs(this global::Microsoft.AspNetCore.Builder.WebApplicationBuilder builder)
                    {
                        // A null builder fails as it does without nami.
                        // Register on Host.ConfigureContainer<object> so nami runs inside Build() after any
                        // ConfigureLogging, ConfigureServices, or deferred ConfigureContainer<IServiceCollection>
                        // callbacks, while safely ignoring non-IServiceCollection third-party container builders.
                        builder?.Host.ConfigureContainer<object>(static (_, container) =>
                        {
                            if (container is global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)
                                global::Nami.Instrumentation.NamiInstrumentation.AddLogging(services);
                        });
                        return builder!.Build();
                    }
            """,
        // WebApplication.Create is new WebApplicationBuilder(new() { Args = args }).Build() (ASP.NET Core v11.0.1,
        // src/DefaultBuilder/src/WebApplication.cs, read 2026-12-17), which CreateBuilder(options) makes: nami adds
        // itself in between. InstrumentationLogsTests binds this to that version (docs/specs/instrumentation.md, rule 2).
        ["WebApplication"] = """
                    internal static global::Microsoft.AspNetCore.Builder.WebApplication CreateWithNamiLogs(string[]? args)
                    {
                        var builder = global::Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(
                            new global::Microsoft.AspNetCore.Builder.WebApplicationOptions { Args = args });
                        builder.Host.ConfigureContainer<object>(static (_, container) =>
                        {
                            if (container is global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)
                                global::Nami.Instrumentation.NamiInstrumentation.AddLogging(services);
                        });
                        return builder.Build();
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
        // The shortcuts of the host builder call its Build inside Microsoft.Extensions.Hosting, where no interceptor reaches.
        // RunConsoleAsync is unsupported on android, browser, ios and tvos (Microsoft.Extensions.Hosting v11.0.1); the
        // application's own call is checked for that, the forwarding here is not a second place.
        ["RunConsoleAsync"] = """
            #pragma warning disable CA1416
                    internal static global::System.Threading.Tasks.Task RunConsoleAsyncWithNamiLogs(this global::Microsoft.Extensions.Hosting.IHostBuilder builder, global::System.Threading.CancellationToken cancellationToken)
                    {
                        builder?.ConfigureServices(static (_, services) => global::Nami.Instrumentation.NamiInstrumentation.AddLogging(services));
                        return global::Microsoft.Extensions.Hosting.HostingHostBuilderExtensions.RunConsoleAsync(builder!, cancellationToken);
                    }
            #pragma warning restore CA1416
            """,
        ["RunConsoleAsyncOptions"] = """
            #pragma warning disable CA1416
                    internal static global::System.Threading.Tasks.Task RunConsoleAsyncWithNamiLogs(this global::Microsoft.Extensions.Hosting.IHostBuilder builder, global::System.Action<global::Microsoft.Extensions.Hosting.ConsoleLifetimeOptions> configureOptions, global::System.Threading.CancellationToken cancellationToken)
                    {
                        builder?.ConfigureServices(static (_, services) => global::Nami.Instrumentation.NamiInstrumentation.AddLogging(services));
                        return global::Microsoft.Extensions.Hosting.HostingHostBuilderExtensions.RunConsoleAsync(builder!, configureOptions, cancellationToken);
                    }
            #pragma warning restore CA1416
            """,
        ["HostBuilderStart"] = """
                    internal static global::Microsoft.Extensions.Hosting.IHost StartWithNamiLogs(this global::Microsoft.Extensions.Hosting.IHostBuilder builder)
                    {
                        builder?.ConfigureServices(static (_, services) => global::Nami.Instrumentation.NamiInstrumentation.AddLogging(services));
                        return global::Microsoft.Extensions.Hosting.HostingAbstractionsHostBuilderExtensions.Start(builder!);
                    }
            """,
        ["HostBuilderStartAsync"] = """
                    internal static global::System.Threading.Tasks.Task<global::Microsoft.Extensions.Hosting.IHost> StartAsyncWithNamiLogs(this global::Microsoft.Extensions.Hosting.IHostBuilder builder, global::System.Threading.CancellationToken cancellationToken)
                    {
                        builder?.ConfigureServices(static (_, services) => global::Nami.Instrumentation.NamiInstrumentation.AddLogging(services));
                        return global::Microsoft.Extensions.Hosting.HostingAbstractionsHostBuilderExtensions.StartAsync(builder!, cancellationToken);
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

    /// <summary>
    ///     The kind of root a method is, or null: matched by type, name and the exact parameter types the interceptor of
    ///     that kind is written for, so an overload a later release adds is left alone.
    /// </summary>
    public static string? KindOf(IMethodSymbol method)
    {
        var declared = method.ReducedFrom ?? method;
        var parameters = string.Join(",", declared.Parameters.Select(static parameter => parameter.Type.ToDisplayString().TrimEnd('?')));
        return (declared.ContainingType?.ToDisplayString(), declared.Name, parameters) switch
        {
            ("Microsoft.AspNetCore.Builder.WebApplicationBuilder", "Build", "") => "WebApplicationBuilder",
            ("Microsoft.AspNetCore.Builder.WebApplication", "Create", "string[]") => "WebApplication",
            ("Microsoft.Extensions.Hosting.HostApplicationBuilder", "Build", "") => "HostApplicationBuilder",
            ("Microsoft.Extensions.Hosting.IHostBuilder", "Build", "") => "IHostBuilder",
            ("Microsoft.Extensions.Hosting.HostBuilder", "Build", "") => "HostBuilder",
            ("Microsoft.Extensions.Logging.LoggerFactory", "Create", "System.Action<Microsoft.Extensions.Logging.ILoggingBuilder>") => "LoggerFactory",
            ("Microsoft.Extensions.Hosting.HostingHostBuilderExtensions", "RunConsoleAsync", HostBuilderParameter + ",System.Threading.CancellationToken") => "RunConsoleAsync",
            ("Microsoft.Extensions.Hosting.HostingHostBuilderExtensions", "RunConsoleAsync",
                HostBuilderParameter + ",System.Action<Microsoft.Extensions.Hosting.ConsoleLifetimeOptions>,System.Threading.CancellationToken") => "RunConsoleAsyncOptions",
            ("Microsoft.Extensions.Hosting.HostingAbstractionsHostBuilderExtensions", "Start", HostBuilderParameter) => "HostBuilderStart",
            ("Microsoft.Extensions.Hosting.HostingAbstractionsHostBuilderExtensions", "StartAsync", HostBuilderParameter + ",System.Threading.CancellationToken") => "HostBuilderStartAsync",
            (ContainerBuilder, "BuildServiceProvider", Services) => "ServiceProvider",
            (ContainerBuilder, "BuildServiceProvider", Services + ",bool") => "ServiceProviderValidating",
            (ContainerBuilder, "BuildServiceProvider", Services + ",Microsoft.Extensions.DependencyInjection.ServiceProviderOptions") => "ServiceProviderOptions",
            _ => null
        };
    }

    private const string ContainerBuilder = "Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions";
    private const string Services = "Microsoft.Extensions.DependencyInjection.IServiceCollection";
    private const string HostBuilderParameter = "Microsoft.Extensions.Hosting.IHostBuilder";

    public static void Emit(SourceProductionContext production, ImmutableArray<LoggingRoot> roots)
    {
        if (roots.IsEmpty) return;

        var source = new StringBuilder(Interceptors.Header).Append("""
            namespace Nami.Instrumentation.Generated
            {
                /// <summary>Where the application builds what its loggers come from, nami adds its logger provider first.</summary>
                file static class NamiLogging
                {

            """);
        foreach (var kind in roots.GroupBy(static root => root.Kind).OrderBy(static kind => kind.Key, StringComparer.Ordinal))
        {
            foreach (var root in kind.OrderBy(static root => root.Data, StringComparer.Ordinal))
                source.AppendLocation(root.Version, root.Data, root.Display);

            source.AppendLine(s_interceptors[kind.Key]).AppendLine();
        }

        source.Append("""
                }
            }

            """);
        production.AddSource("NamiLogging.g.cs", source.ToString());
    }
}

/// <summary>
///     One call of the application that builds a logging root, as values that compare; empty data for any other call and
///     for a root no interceptor can reach (an expression tree), which the analyzer names with NAMI005.
/// </summary>
internal readonly record struct LoggingRoot(string Kind, int Version, string Data, string Display)
{
    public static LoggingRoot From(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        // A library builds none that nami adds logging to (Emit is for applications).
        return context.SemanticModel.Compilation.Options.OutputKind is OutputKind.ConsoleApplication or OutputKind.WindowsApplication &&
               LoggingRoots.CouldBe(InstrumentationGenerator.NameOf(invocation), type => Calls.Knows(context, type)) &&
               Calls.MethodOf(context, cancellationToken) is { } method &&
               LoggingRoots.KindOf(method) is { } kind &&
               Interceptors.LocationOf(context.SemanticModel, invocation, cancellationToken) is { } location
            ? new LoggingRoot(kind, location.Version, location.Data, location.GetDisplayLocation())
            : new LoggingRoot("", 0, "", "");
    }
}
