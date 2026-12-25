using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Exporter;
using OpenTelemetry.Proto.Logs.V1;

namespace Nami.IntegrationTests.Compilation;

/// <summary>
///     The application's own logging, written to nami's export by the provider nami's generator adds where the
///     application builds its loggers (docs/specs/instrumentation.md): with the message, the state, the scopes and the
///     span a record is written in, after the application's own setup, and only where nobody else exports the logs.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed partial class InstrumentationLogsTests(TestContext context)
{
    private const string Shipped = "Order 42 shipped to Lisbon";

    private const string LogsProgram = """
                                       using System.Diagnostics;
                                       using Microsoft.Extensions.DependencyInjection;
                                       using Microsoft.Extensions.Hosting;
                                       using Microsoft.Extensions.Logging;

                                       var source = new ActivitySource("Fixture");
                                       IHost? host = null;
                                       ILoggerFactory factory;
                                       if (args[0] == "host")
                                       {
                                           var builder = Host.CreateApplicationBuilder();
                                           // Set up after nami could have added itself when the builder was made.
                                           builder.Logging.ClearProviders();
                                           builder.Logging.SetMinimumLevel(LogLevel.Debug);
                                           host = builder.Build();
                                           factory = host.Services.GetRequiredService<ILoggerFactory>();
                                       }
                                       else if (args[0] == "hostbuilder")
                                       {
                                           // HostBuilder.Build: the call is made on the HostBuilder, not on what ConfigureLogging returns.
                                           var hostBuilder = new HostBuilder();
                                           hostBuilder.ConfigureLogging(static logging => logging.ClearProviders().SetMinimumLevel(LogLevel.Debug));
                                           host = hostBuilder.Build();
                                           factory = host.Services.GetRequiredService<ILoggerFactory>();
                                       }
                                       else if (args[0] == "default")
                                       {
                                           // IHostBuilder.Build, on the default builder.
                                           host = Host.CreateDefaultBuilder()
                                               .ConfigureLogging(static logging => logging.ClearProviders().SetMinimumLevel(LogLevel.Debug)).Build();
                                           factory = host.Services.GetRequiredService<ILoggerFactory>();
                                       }
                                       else
                                       {
                                           factory = LoggerFactory.Create(static logging => logging.SetMinimumLevel(LogLevel.Debug));
                                       }

                                       var logger = factory.CreateLogger("Fixture.Orders");
                                       using (var activity = source.StartActivity("work"))
                                       using (logger.BeginScope(new Dictionary<string, object> { ["tenant"] = "acme" }))
                                       {
                                           logger.LogDebug("Order {OrderId} shipped to {City}", 42, "Lisbon");
                                           logger.LogTrace("below the application's level");
                                           Console.WriteLine($"span {activity?.TraceId.ToHexString()} {activity?.SpanId.ToHexString()}");
                                       }

                                       Console.WriteLine("started");
                                       if (args[0] == "signal")
                                           using (Process.Start("/bin/kill", ["-TERM", $"{Environment.ProcessId}"])) Thread.Sleep(TimeSpan.FromSeconds(30));
                                       // The host's factory is the host's to dispose.
                                       if (host is null) factory.Dispose();
                                       else host.Dispose();
                                       """;

    // The two roots of the program in OlderLanguageVersion_NamesEveryLoggingRoot.
    private static readonly int[] s_oldLanguageLines = [4, 5];

    // In ShortcutsProgram: the delegate taken of Build, the subclass of LoggerFactory and the expression tree; nameof is no use.
    private static readonly int[] s_shortcutLines = [7, 8, 10];

    // new LoggerFactory in WebProgram.
    private static readonly int[] s_unreachedLines = [11];

    private const string WebProgram = """
                                      using Microsoft.AspNetCore.Builder;
                                      using Microsoft.Extensions.Logging;

                                      // WebApplication.Create, with and without arguments, is rebuilt from CreateBuilder and Build.
                                      var app = args switch
                                      {
                                          [] => WebApplication.CreateBuilder(args).Build(),
                                          ["--create"] => WebApplication.Create(args),
                                          _ => WebApplication.Create()
                                      };
                                      using var own = new LoggerFactory();
                                      app.Logger.LogWarning("Order {OrderId} shipped to {City}", 42, "Lisbon");
                                      Console.WriteLine("started");
                                      """;

    private const string ShortcutsProgram = """
                                            using System.Linq.Expressions;
                                            using Microsoft.Extensions.DependencyInjection;
                                            using Microsoft.Extensions.Hosting;
                                            using Microsoft.Extensions.Logging;
                                            using static Microsoft.Extensions.Logging.LoggerFactory;

                                            Func<IHost> later = new HostBuilder().Build;
                                            using var own = new OwnFactory();
                                            _ = nameof(LoggerFactory.Create);
                                            Expression<Func<IHost>> tree = () => Host.CreateApplicationBuilder().Build();
                                            switch (args[0])
                                            {
                                                case "console":
                                                    // Builds inside Microsoft.Extensions.Hosting; the hosted service logs and stops it.
                                                    await new HostBuilder().ConfigureServices(static services => services.AddHostedService<Stopper>())
                                                        .ConfigureLogging(Quiet).RunConsoleAsync();
                                                    break;
                                                case "console-options":
                                                    await new HostBuilder().ConfigureServices(static services => services.AddHostedService<Stopper>())
                                                        .ConfigureLogging(Quiet).RunConsoleAsync(static options => options.SuppressStatusMessages = true);
                                                    break;
                                                case "start":
                                                    using (var host = HostingAbstractionsHostBuilderExtensions.Start(new HostBuilder().ConfigureLogging(Quiet)))
                                                        Write(host.Services);
                                                    break;
                                                case "startasync":
                                                    using (var host = await new HostBuilder().ConfigureLogging(Quiet).StartAsync())
                                                        Write(host.Services);
                                                    break;
                                                case "provider":
                                                    using (var provider = ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(new ServiceCollection().AddLogging(Quiet)))
                                                        Write(provider);
                                                    break;
                                                case "provider-validating":
                                                    using (var provider = new ServiceCollection().AddLogging(Quiet).BuildServiceProvider(true))
                                                        Write(provider);
                                                    break;
                                                case "provider-options":
                                                    using (var provider = new ServiceCollection().AddLogging(Quiet).BuildServiceProvider(new ServiceProviderOptions()))
                                                        Write(provider);
                                                    break;
                                                case "conditional":
                                                    HostApplicationBuilder? builder = Host.CreateApplicationBuilder();
                                                    builder.Logging.ClearProviders();
                                                    using (var host = builder?.Build())
                                                        Write(host!.Services);
                                                    break;
                                                case "static":
                                                    using (var factory = Create(Quiet))
                                                        WriteTo(factory);
                                                    break;
                                            }

                                            Console.WriteLine("started");

                                            static void Quiet(ILoggingBuilder logging) => logging.ClearProviders();

                                            static void Write(IServiceProvider services) => WriteTo(services.GetRequiredService<ILoggerFactory>());

                                            static void WriteTo(ILoggerFactory factory) =>
                                                factory.CreateLogger("Fixture.Orders").LogWarning("Order {OrderId} shipped to {City}", 42, "Lisbon");

                                            sealed class OwnFactory : LoggerFactory;

                                            sealed class Stopper(ILogger<Stopper> logger, IHostApplicationLifetime lifetime) : BackgroundService
                                            {
                                                protected override Task ExecuteAsync(CancellationToken stoppingToken)
                                                {
                                                    logger.LogWarning("Order {OrderId} shipped to {City}", 42, "Lisbon");
                                                    lifetime.StopApplication();
                                                    return Task.CompletedTask;
                                                }
                                            }
                                            """;

    private const string OwnLogsProgram = """
                                          using Microsoft.Extensions.DependencyInjection;
                                          using Microsoft.Extensions.Hosting;
                                          using Microsoft.Extensions.Logging;
                                          using OpenTelemetry;
                                          using OpenTelemetry.Logs;

                                          var builder = Host.CreateApplicationBuilder();
                                          #if SERVICES
                                          // The shape of Aspire's ServiceDefaults.
                                          builder.Services.AddOpenTelemetry().WithLogging(static logging => logging.AddOtlpExporter());
                                          #else
                                          builder.Logging.AddOpenTelemetry(static logging => logging.AddOtlpExporter());
                                          #endif
                                          using var host = builder.Build();
                                          host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Fixture.Orders")
                                              .LogWarning("Order {OrderId} shipped to {City}", 42, "Lisbon");
                                          Console.WriteLine("started");
                                          """;

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task ApplicationLogs_ArriveWithTheirSpanStateAndScopes_HoweverTheyAreBuilt_UnderNativeAot()
    {
        await using var project = new FixtureProject("Logs");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddPackageReference("Microsoft.Extensions.Hosting", InstrumentationGeneratorTests.PackageVersion(typeof(Host)))
            .AddSource("Program.cs", LogsProgram)
            .PublishAsync(true, context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);

        foreach (var (mode, exitCode) in new[] { ("factory", 0), ("host", 0), ("hostbuilder", 0), ("default", 0), ("signal", 143) })
        {
            var (run, records) = await RunAsync(mode, exitCode);
            var record = Assert.ContainsSingle(records, $"{mode}: {run.Output}");
            Assert.AreEqual(Shipped, record.Body.StringValue, mode);
            Assert.AreEqual(SeverityNumber.Debug, record.SeverityNumber, mode);
            var attributes = record.Attributes.ToDictionary(static a => a.Key, static a => a.Value);
            Assert.AreEqual(42L, attributes["OrderId"].IntValue, mode);
            Assert.AreEqual("Lisbon", attributes["City"].StringValue, mode);
            // The scope the application opened around the record.
            Assert.AreEqual("acme", attributes["tenant"].StringValue, mode);
            // The span the record was written in.
            var span = run.Output.Split('\n').Single(static line => line.StartsWith("span ", StringComparison.Ordinal)).Split(' ');
            Assert.AreEqual(span[1], Convert.ToHexStringLower(record.TraceId.ToByteArray()), mode);
            Assert.AreEqual(span[2].Trim(), Convert.ToHexStringLower(record.SpanId.ToByteArray()), mode);
            // nami's export of these logs is not the application's HTTP traffic.
            foreach (var metrics in collector.Bodies("/v1/metrics"))
                Assert.DoesNotContain("System.Net.Http", System.Text.Encoding.UTF8.GetString(metrics), mode);
        }

        foreach (var (mode, exitCode) in new[] { ("factory", 0), ("signal", 143) })
        {
            var (_, none) = await RunAsync(mode, exitCode, ("OTEL_LOGS_EXPORTER", "none"));
            Assert.IsEmpty(none, mode);
            Assert.IsNotEmpty(collector.Bodies("/v1/traces"), $"{mode}: only the logs are turned off.");
        }

        async Task<((int ExitCode, string Output, string Error) Run, LogRecord[] Records)> RunAsync(string mode, int expectedExit,
            params (string Name, string Value)[] settings)
        {
            collector.Clear();
            var start = new ProcessStartInfo(build.NativePath, mode);
            start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Endpoint;
            foreach (var (name, value) in settings) start.Environment[name] = value;
            var run = await ChildProcess.RunAsync(start, $"the application ({mode})", context.CancellationToken);
            Assert.AreEqual(expectedExit, run.ExitCode, run.Output + run.Error);
            Assert.Contains("started", run.Output);
            return (run, collector.LogRecords());
        }
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task WebApplication_LogsArrive_AndTheShapesNamiCannotReachAreNamed()
    {
        // nami rebuilds WebApplication.Create from CreateBuilder(options) and Build, as ASP.NET Core v11.0.1 does it
        // (src/DefaultBuilder/src/WebApplication.cs, read 2026-12-17). A raised ASP.NET Core stops here until its
        // WebApplication.Create is read again and this version follows (docs/specs/instrumentation.md, Grundregel 2).
        Assert.AreEqual("11.0.1", InstrumentationGeneratorTests.PackageVersion(typeof(WebApplication)),
            "Read WebApplication.Create at the new ASP.NET Core tag; if it is still CreateBuilder(new() { Args = args }).Build(), raise this version.");

        await using var project = new FixtureProject("WebLogs");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddFrameworkReference("Microsoft.AspNetCore.App")
            .WithProperty("TreatWarningsAsErrors", "false")
            .AddSource("Program.cs", WebProgram)
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.AreSequenceEqual(s_unreachedLines,
            Reached(build.Output),
            build.Output);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        foreach (var arguments in new[] { new[] { build.AssemblyPath }, [build.AssemblyPath, "--create"], [build.AssemblyPath, "--none"] })
        {
            collector.Clear();
            var start = new ProcessStartInfo(ChildProcess.DotnetHost, arguments);
            start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Endpoint;
            var run = await ChildProcess.RunAsync(start, "the application", context.CancellationToken);
            Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);

            var record = Assert.ContainsSingle(collector.LogRecords(), $"{arguments.Length}: {run.Output}");
            Assert.AreEqual(Shipped, record.Body.StringValue);
        }
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task HostShortcuts_LogsArrive_AndDelegatesAreNamed()
    {
        await using var project = new FixtureProject("ShortcutLogs");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddPackageReference("Microsoft.Extensions.Hosting", InstrumentationGeneratorTests.PackageVersion(typeof(Host)))
            .WithProperty("TreatWarningsAsErrors", "false")
            .WithProperty("EmitCompilerGeneratedFiles", "true")
            .AddSource("Program.cs", ShortcutsProgram)
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.AreSequenceEqual(s_shortcutLines,
            Reached(build.Output),
            build.Output);
        // The call in the expression tree (line 10) is left alone: no interceptor points at it, the calls in the switch below have them.
        var generated = File.ReadAllText(Directory.EnumerateFiles(project.DirectoryPath, "NamiLogging.g.cs", SearchOption.AllDirectories).Single());
        Assert.Contains("RunConsoleAsyncWithNamiLogs", generated);
        Assert.DoesNotContain("Program.cs(10,", generated);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        foreach (var mode in new[]
                 {
                     "console", "console-options", "start", "startasync", "provider", "provider-validating", "provider-options",
                     "conditional", "static"
                 })
        {
            collector.Clear();
            var start = new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath, mode]);
            start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Endpoint;
            var run = await ChildProcess.RunAsync(start, $"the application ({mode})", context.CancellationToken);
            Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);

            var records = collector.LogRecords();
            _ = Assert.ContainsSingle(static record => record.Body.StringValue == Shipped, records, $"{mode}: {run.Output}");
            // The host's own records come too: the console lifetime writes its start before the hosted service stops it.
            if (mode == "console")
                Assert.Contains(static record => record.Body.StringValue.StartsWith("Application started", StringComparison.Ordinal), records);
        }
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task OlderLanguageVersion_NamesEveryLoggingRoot()
    {
        await using var project = new FixtureProject("OldLogs");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddPackageReference("Microsoft.Extensions.Hosting", InstrumentationGeneratorTests.PackageVersion(typeof(Host)))
            .WithProperty("LangVersion", "11")
            .WithProperty("TreatWarningsAsErrors", "false")
            .AddSource("Program.cs", """
                using Microsoft.Extensions.Hosting;
                using Microsoft.Extensions.Logging;

                using var host = Host.CreateApplicationBuilder().Build();
                using var factory = LoggerFactory.Create(static _ => { });
                """)
            .BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.AreSequenceEqual(s_oldLanguageLines,
            Reached(build.Output),
            build.Output);
        Assert.Contains("in C# 12 or newer", build.Output);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task ApplicationThatExportsItsOwnLogs_GetsNoSecondCopy()
    {
        await using var project = new FixtureProject("OwnLogs");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddPackageReference("Microsoft.Extensions.Hosting", InstrumentationGeneratorTests.PackageVersion(typeof(Host)))
            .AddPackageReference("OpenTelemetry.Exporter.OpenTelemetryProtocol",
                InstrumentationGeneratorTests.PackageVersion(typeof(OtlpExporterOptions)))
            .AddPackageReference("OpenTelemetry.Extensions.Hosting",
                InstrumentationGeneratorTests.PackageVersion(typeof(OtlpExporterOptions)))
            .AddSource("Program.cs", OwnLogsProgram)
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        // Logs alone are the application's; its spans and metrics are still nami's to export.
        Assert.DoesNotContain("NAMI003", build.Output);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        await AssertOneRecordAsync(build.AssemblyPath);

        // The shape of Aspire's ServiceDefaults: in its own project it stops nami's export of everything (NAMI003); in
        // another project of the solution, which this build stands for with NamiExport, only the logs stay its own.
        var services = await project.WithProperty("DefineConstants", "SERVICES").WithProperty("NamiExport", "true")
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, services.ExitCode, services.Output + services.Error);
        await AssertOneRecordAsync(services.AssemblyPath);

        async Task AssertOneRecordAsync(string assembly)
        {
            collector.Clear();
            var start = new ProcessStartInfo(ChildProcess.DotnetHost, assembly);
            start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Endpoint;
            start.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
            var run = await ChildProcess.RunAsync(start, "the application", context.CancellationToken);
            Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);

            var record = Assert.ContainsSingle(collector.LogRecords(), run.Output);
            // The application's own provider formats no message unless asked: the record is its, not nami's.
            Assert.AreEqual("Order {OrderId} shipped to {City}", record.Body.StringValue);
        }
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task WebApplicationBuilder_HostCallbacks_PreserveNamiLogsAndOwnerCheck()
    {
        const string WebHostProgram = """
                                      using Microsoft.AspNetCore.Builder;
                                      using Microsoft.Extensions.DependencyInjection;
                                      using Microsoft.Extensions.Hosting;
                                      using Microsoft.Extensions.Logging;
                                      #if OWN_OTEL
                                      using OpenTelemetry;
                                      using OpenTelemetry.Logs;
                                      #endif

                                      var builder = WebApplication.CreateBuilder();
                                      switch (args[0])
                                      {
                                          case "host-clear":
                                              // Intentionally exercise WebApplicationBuilder.Host.ConfigureLogging ordering.
                                              #pragma warning disable ASP0011
                                              builder.Host.ConfigureLogging(static l => l.ClearProviders().SetMinimumLevel(LogLevel.Debug));
                                              #pragma warning restore ASP0011
                                              break;
                                          case "container-clear":
                                              // Deferred inside WebApplicationBuilder.Build() via Host.ApplyServiceProviderFactory.
                                              builder.Host.ConfigureContainer<IServiceCollection>(static (_, services) =>
                                                  services.AddLogging(static l => l.ClearProviders().SetMinimumLevel(LogLevel.Debug)));
                                              break;
                                          case "custom-factory":
                                              // Non-IServiceCollection third-party container builder must never throw InvalidCastException.
                                              builder.Host.UseServiceProviderFactory(new CustomContainerFactory());
                                              break;
                                      #if OWN_OTEL
                                          case "host-otel":
                                              builder.Host.ConfigureServices(static (_, services) =>
                                                  services.AddOpenTelemetry().WithLogging(static l => l.AddOtlpExporter()));
                                              break;
                                          case "container-otel":
                                              builder.Host.ConfigureContainer<IServiceCollection>(static (_, services) =>
                                                  services.AddOpenTelemetry().WithLogging(static l => l.AddOtlpExporter()));
                                              break;
                                      #endif
                                      }

                                      await using var app = builder.Build();
                                      app.Logger.LogWarning("Order {OrderId} shipped to {City}", 42, "Lisbon");
                                      Console.WriteLine("started");

                                      sealed class CustomContainer(IServiceCollection services)
                                      {
                                          public IServiceCollection Services { get; } = services;
                                      }

                                      sealed class CustomContainerFactory : IServiceProviderFactory<CustomContainer>
                                      {
                                          public CustomContainer CreateBuilder(IServiceCollection services) => new(services);
                                          public IServiceProvider CreateServiceProvider(CustomContainer containerBuilder) =>
                                              containerBuilder.Services.BuildServiceProvider();
                                      }
                                      """;

        await using var project = new FixtureProject("WebHostOrder");
        InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddFrameworkReference("Microsoft.AspNetCore.App")
            .AddPackageReference("OpenTelemetry.Exporter.OpenTelemetryProtocol",
                InstrumentationGeneratorTests.PackageVersion(typeof(OtlpExporterOptions)))
            .AddPackageReference("OpenTelemetry.Extensions.Hosting",
                InstrumentationGeneratorTests.PackageVersion(typeof(OtlpExporterOptions)))
            .AddSource("Program.cs", WebHostProgram);

        var clearBuild = await project.BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, clearBuild.ExitCode, clearBuild.Output + clearBuild.Error);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        foreach (var mode in new[] { "host-clear", "container-clear" })
        {
            var records = await RunAsync(clearBuild.AssemblyPath, mode);
            var record = Assert.ContainsSingle(records, mode);
            Assert.AreEqual(Shipped, record.Body.StringValue, mode);
        }

        // Custom non-IServiceCollection container factory builds cleanly without throwing InvalidCastException.
        _ = await RunAsync(clearBuild.AssemblyPath, "custom-factory");

        var otelBuild = await project
            .WithProperty("DefineConstants", "OWN_OTEL")
            .WithProperty("NamiExport", "true")
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, otelBuild.ExitCode, otelBuild.Output + otelBuild.Error);

        foreach (var mode in new[] { "host-otel", "container-otel" })
        {
            var records = await RunAsync(otelBuild.AssemblyPath, mode);
            var record = Assert.ContainsSingle(records, mode);
            // The application's own OpenTelemetry provider leaves the body unformatted: confirms nami stepped aside.
            Assert.AreEqual("Order {OrderId} shipped to {City}", record.Body.StringValue, mode);
        }

        async Task<LogRecord[]> RunAsync(string assembly, string mode)
        {
            collector.Clear();
            var start = new ProcessStartInfo(ChildProcess.DotnetHost, [assembly, mode]);
            start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Endpoint;
            start.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
            var run = await ChildProcess.RunAsync(start, $"web host order ({mode})", context.CancellationToken);
            Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
            Assert.Contains("started", run.Output, mode);
            return collector.LogRecords();
        }
    }

    [GeneratedRegex(@"Program\.cs\((\d+),\d+\): warning NAMI005: Logs not reported by nami")]
    private static partial Regex ReachedLines();

    /// <summary>The lines of Program.cs that NAMI005 names, in order.</summary>
    private static int[] Reached(string output) =>
    [
        .. ReachedLines().Matches(output).Select(static match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
            .Distinct().Order()
    ];
}
