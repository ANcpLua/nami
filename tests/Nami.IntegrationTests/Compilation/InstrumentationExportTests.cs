using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using OpenTelemetry.Exporter;

namespace Nami.IntegrationTests.Compilation;

/// <summary>
///     What nami's library does to an application that names no telemetry (docs/specs/instrumentation.md): however
///     the process ends, what it reported arrives, and no setting of the exporter keeps it from starting.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed class InstrumentationExportTests(TestContext context)
{
    private const string Logs = "/v1/logs";
    private const string Traces = "/v1/traces";
    private const string Metrics = "/v1/metrics";
    private const string GrpcTraces = "/opentelemetry.proto.collector.trace.v1.TraceService/Export";

    private const string EndingsProgram = """
                                          using System.Diagnostics;
                                          using System.Diagnostics.Metrics;

                                          var source = new ActivitySource("Fixture");
                                          var counter = new Meter("Fixture").CreateCounter<int>("fixture.count");
                                          // A meter the runtime marks private to itself, which nami drops.
                                          new Meter("Private.InternalDiagnostics.System.Net.Quic.MsQuic").CreateCounter<int>("msquic.fixture").Add(1);
                                          using (source.StartActivity("work")) counter.Add(1);
                                          Console.WriteLine("started");
                                          switch (args[0])
                                          {
                                              case "crash":
                                                  throw new InvalidOperationException("the model endpoint is down");
                                              case "signal":
                                                  using (Process.Start("/bin/kill", ["-TERM", $"{Environment.ProcessId}"])) Thread.Sleep(TimeSpan.FromSeconds(30));
                                                  break;
                                          }
                                          """;

    private const string OwnExportProgram = """
                                            using Microsoft.Extensions.DependencyInjection;

                                            new ServiceCollection().AddOpenTelemetry();
                                            Console.WriteLine("started");
                                            """;

    /// <summary>Runs another application's Main, as the OpenAPI step of a build does (GetDocument.Insider).</summary>
    private const string ToolProgram = """
                                       System.Reflection.Assembly.LoadFrom(args[0]).EntryPoint!.Invoke(null, [Array.Empty<string>()]);
                                       """;

    /// <summary>Headers the exporter rejects, with a key nobody may see.</summary>
    private const string Secret = "authorization a-key-in-no-pair";

    private static readonly string[] s_everything = [Metrics, Traces];

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task Application_SendsWhatItReported_HoweverItEnds_UnderNativeAot()
    {
        await using var project = new FixtureProject("Endings");
        var build = await Application(project, EndingsProgram).PublishAsync(true, context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        var requests = new ConcurrentQueue<(string Path, string Body)>();
        var builder = LoopbackHost.CreateBuilder();
        builder.WebHost.ConfigureKestrel(static kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0, static http => http.Protocols = HttpProtocols.Http1);
            kestrel.Listen(IPAddress.Loopback, 0, static grpc => grpc.Protocols = HttpProtocols.Http2);
        });
        var collector = builder.Build();
        collector.MapPost("/{**path}", async http =>
        {
            // The names in a protobuf message are plain UTF-8.
            using var body = new StreamReader(http.Request.Body);
            requests.Enqueue((http.Request.Path, await body.ReadToEndAsync(http.RequestAborted)));
        });
        await collector.StartAsync(context.CancellationToken);
        try
        {
            var endpoints = collector.Urls.ToArray();

            Assert.AreSequenceEqual(s_everything, await ReceivedAfterAsync("plain", 0));
            // .NET raises ProcessExit for neither of these two: 128 + SIGABRT and 128 + SIGTERM.
            // A crash also emits an OTLP exception log record before flushing.
            Assert.AreSequenceEqual([Logs, .. s_everything], await ReceivedAfterAsync("crash", 134));
            Assert.AreSequenceEqual(s_everything, await ReceivedAfterAsync("signal", 143));
            // The settings of one signal come before the general ones and before nami's default protocol.
            Assert.AreSequenceEqual(new[] { GrpcTraces, Metrics }, await ReceivedAfterAsync("plain", 0,
                ("OTEL_EXPORTER_OTLP_TRACES_PROTOCOL", "grpc"), ("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", endpoints[1])));
            // The exporter rejects these headers with an exception, in a module initializer.
            Assert.IsEmpty(await ReceivedAfterAsync("plain", 0, ("OTEL_EXPORTER_OTLP_HEADERS", Secret)));

            async Task<string[]> ReceivedAfterAsync(string ending, int exitCode, params (string Name, string Value)[] settings)
            {
                requests.Clear();
                var run = await RunAsync(new ProcessStartInfo(build.NativePath, ending),
                    [("OTEL_EXPORTER_OTLP_ENDPOINT", endpoints[0]), .. settings]);
                Assert.AreEqual(exitCode, run.ExitCode, run.Output + run.Error);
                Assert.Contains("started", run.Output);
                // The application makes no HTTP request: nami's own export is not its traffic.
                foreach (var (path, body) in requests)
                {
                    Assert.DoesNotContain("System.Net.Http", body, path);
                    Assert.DoesNotContain("Private.InternalDiagnostics", body, path);
                }

                // The application's own meter still arrives beside the dropped ones.
                var metrics = string.Concat(requests.Where(static request => request.Path == Metrics).Select(static request => request.Body));
                if (metrics.Length > 0) Assert.Contains("fixture.count", metrics);
                Assert.DoesNotContain(Secret, run.Output + run.Error);
                return requests.Select(static request => request.Path).Distinct().Order(StringComparer.Ordinal).ToArray();
            }
        }
        finally
        {
            await collector.StopAndDisposeAsync(CancellationToken.None);
        }
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task ApplicationWithItsOwnExport_GetsNoSecondOne_UnlessItAsks()
    {
        await using var project = new FixtureProject("OwnExport");
        Application(project, OwnExportProgram).WithProperty("TreatWarningsAsErrors", "false")
            .AddPackageReference("OpenTelemetry.Extensions.Hosting",
                InstrumentationGeneratorTests.PackageVersion(typeof(OtlpExporterOptions)));

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.Contains("Program.cs(3,1): warning NAMI003: nami starts no export", build.Output);
        Assert.IsFalse(await StartsNamiAsync("OwnExport", build.AssemblyPath));

        var asked = await project.WithProperty("NamiExport", "true").BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, asked.ExitCode, asked.Output + asked.Error);
        Assert.DoesNotContain("NAMI003", asked.Output);
        Assert.IsTrue(await StartsNamiAsync("OwnExport", asked.AssemblyPath));
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task OpenTelemetrySetupInExpressionTree_DoesNotEmitNami003_AndStillStartsNami()
    {
        const string ExpressionOwnExportProgram = """
                                                  using System.Linq.Expressions;
                                                  using Microsoft.Extensions.DependencyInjection;
                                                  using Microsoft.Extensions.Logging;

                                                  Expression<Action<IServiceCollection>> setup = static services => services.AddOpenTelemetry();
                                                  _ = setup;
                                                  using var unreached = new LoggerFactory();
                                                  Console.WriteLine("started");
                                                  """;

        await using var project = new FixtureProject("ExpressionOwnExport");
        Application(project, ExpressionOwnExportProgram)
            .WithProperty("TreatWarningsAsErrors", "false")
            .AddPackageReference("OpenTelemetry.Extensions.Hosting",
                InstrumentationGeneratorTests.PackageVersion(typeof(OtlpExporterOptions)));

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.DoesNotContain("NAMI003", build.Output);
        Assert.Contains("warning NAMI005", build.Output);
        Assert.IsTrue(await StartsNamiAsync("ExpressionOwnExport", build.AssemblyPath));
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task ApplicationLoadedByATool_SendsNothing_UnlessItAsks()
    {
        await using var toolProject = new FixtureProject("Tool");
        var tool = await toolProject.AddSource("Program.cs", ToolProgram).BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, tool.ExitCode, tool.Output + tool.Error);
        await using var project = new FixtureProject("Loaded");

        var build = await Application(project, """Console.WriteLine("started");""").BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.IsTrue(await StartsNamiAsync("Loaded", build.AssemblyPath));
        Assert.IsFalse(await StartsNamiAsync("Loaded", tool.AssemblyPath, build.AssemblyPath));

        var asked = await project.WithProperty("NamiExport", "true").BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, asked.ExitCode, asked.Output + asked.Error);
        Assert.IsTrue(await StartsNamiAsync("Loaded", tool.AssemblyPath, asked.AssemblyPath));
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task TestProject_SendsNothing_UnlessItAsks()
    {
        foreach (var property in new[] { "IsTestProject", "IsTestingPlatformApplication" })
        {
            await using (var project = new FixtureProject($"Test_{property}"))
            {
                Application(project, """Console.WriteLine("started");""")
                    .WithProperty(property, "true");

                var build = await project.BuildAsync(context.CancellationToken);

                Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
                Assert.IsFalse(await StartsNamiAsync($"Test_{property}", build.AssemblyPath));

                var asked = await project.WithProperty("NamiExport", "true").BuildAsync(context.CancellationToken);

                Assert.AreEqual(0, asked.ExitCode, asked.Output + asked.Error);
                Assert.IsTrue(await StartsNamiAsync($"Test_{property}", asked.AssemblyPath));
            }

            await using (var ownExportTest = new FixtureProject($"TestOwnExport_{property}"))
            {
                Application(ownExportTest, OwnExportProgram)
                    .WithProperty(property, "true")
                    .AddPackageReference("OpenTelemetry.Extensions.Hosting",
                        InstrumentationGeneratorTests.PackageVersion(typeof(OtlpExporterOptions)));

                var ownExportBuild = await ownExportTest.BuildAsync(context.CancellationToken);

                Assert.AreEqual(0, ownExportBuild.ExitCode, ownExportBuild.Output + ownExportBuild.Error);
                Assert.DoesNotContain("NAMI003", ownExportBuild.Output);
                Assert.IsFalse(await StartsNamiAsync($"TestOwnExport_{property}", ownExportBuild.AssemblyPath));
            }
        }
    }

    /// <summary>With headers the exporter rejects, nami names itself on standard error wherever it starts.</summary>
    private async Task<bool> StartsNamiAsync(string application, params string[] command)
    {
        var run = await RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, command),
            [("OTEL_EXPORTER_OTLP_HEADERS", Secret)]);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        Assert.Contains("started", run.Output);
        return run.Error.Contains($"nami exports no telemetry of {application}", StringComparison.Ordinal) &&
               run.Error.Contains("Set here: OTEL_EXPORTER_OTLP_HEADERS", StringComparison.Ordinal);
    }

    private static FixtureProject Application(FixtureProject project, string program) =>
        InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddSource("Program.cs", program);

    private Task<(int ExitCode, string Output, string Error)> RunAsync(ProcessStartInfo start,
        (string Name, string Value)[] environment)
    {
        foreach (var (name, value) in environment) start.Environment[name] = value;
        return ChildProcess.RunAsync(start, "the application", context.CancellationToken);
    }
}
