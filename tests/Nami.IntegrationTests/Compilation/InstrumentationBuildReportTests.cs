using Google.Protobuf.Collections;
using OpenTelemetry.Proto.Common.V1;

namespace Nami.IntegrationTests.Compilation;

/// <summary>
///     What the build says about nami's coverage travels with nami's export (docs/specs/agent-tools.md, Fork 4 B): the
///     package's targets read the NAMI diagnostics from the error logs the compiler left for the application and the projects
///     it references, and nami's export puts them on the resource as nami.build.*, under the JIT and under NativeAOT.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed class InstrumentationBuildReportTests(TestContext context)
{
    private const string Count = "nami.build.diagnostic.count";
    private const string Diagnostics = "nami.build.diagnostics";
    private const string ProjectCount = "nami.build.project.count";
    private const string Projects = "nami.build.projects";

    private const string InFolder =
        "Logging/Factory.cs(6,38): warning NAMI005: Logs not reported by nami: a LoggerFactory made with new keeps the providers it is given. Make it with LoggerFactory.Create, or take it from a host";

    /// <summary>A second NAMI005 behind <c>UNREACHED</c>, in a folder of the project: its entry names the folder.</summary>
    private const string Factory = """
                                   #if UNREACHED
                                   namespace BuildReport.Logging;

                                   internal static class Factory
                                   {
                                       internal static object Make() => new Microsoft.Extensions.Logging.LoggerFactory();
                                   }
                                   #endif
                                   """;

    private const string Unreached =
        "Program.cs(5,23): warning NAMI005: Logs not reported by nami: a LoggerFactory made with new keeps the providers it is given. Make it with LoggerFactory.Create, or take it from a host";

    /// <summary>One NAMI005 behind <c>UNREACHED</c>, and one the application silences with <c>#pragma</c>.</summary>
    private const string Program = """
                                   using System.Diagnostics;
                                   using Microsoft.Extensions.Logging;

                                   #if UNREACHED
                                   using var unreached = new LoggerFactory();
                                   #endif
                                   #pragma warning disable NAMI005
                                   using var silenced = new LoggerFactory();
                                   #pragma warning restore NAMI005
                                   using (new ActivitySource("Fixture").StartActivity("work")) { }
                                   Console.WriteLine("started");
                                   """;

    /// <summary>
    ///     A library's own NAMI002: a model call on OpenAI's ChatClient, which the library declares itself so that no
    ///     package is needed. The body changes without the application's compiler seeing a difference.
    /// </summary>
    private const string Assistant = """
                                     namespace OpenAI.Chat
                                     {
                                         public class ChatClient
                                         {
                                             public string CompleteChat() => "answer";
                                         }
                                     }

                                     namespace Shop
                                     {
                                         public static class Assistant
                                         {
                                             public static string Ask() => new OpenAI.Chat.ChatClient().CompleteChat();
                                         }
                                     }
                                     """;

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task BuildReport_TravelsOnTheResource_UnderTheJitAndNativeAot()
    {
        await using var project = new FixtureProject("BuildReport");
        Application(project).WithProperty("DefineConstants", "UNREACHED");
        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.Contains(Unreached, build.Output);
        AssertReport(await ResourceAsync(collector, new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath])), "BuildReport", InFolder, Unreached);

        var native = await project.PublishAsync(true, context.CancellationToken);

        Assert.AreEqual(0, native.ExitCode, native.Output + native.Error);
        AssertReport(await ResourceAsync(collector, new ProcessStartInfo(native.NativePath)), "BuildReport", InFolder, Unreached);
    }

    /// <summary>
    ///     An application's report covers the projects it references, also through another project: each diagnostic names
    ///     its project, and a project compiled without nami's analyzer is unknown and not clean. A library that is compiled
    ///     again changes the report of an application that is not, and one that is up to date keeps its part of it.
    /// </summary>
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task BuildReport_CoversReferencedProjects_AndNamesTheUnknownOnes_UnderTheJitAndNativeAot()
    {
        await using var domain = new FixtureProject("Shop.Domain");
        InstrumentationGeneratorTests.WithNamiPackage(Library(domain)).AddSource("Order.cs", "namespace Shop; public sealed class Order;");
        await using var legacy = new FixtureProject("Shop.Legacy");
        Library(legacy).AddSource("Old.cs", "namespace Shop; public sealed class Old;");
        await using var assistant = new FixtureProject("Shop.Assistant");
        InstrumentationGeneratorTests.WithNamiPackage(Library(assistant)).AddSource("Assistant.cs", Assistant).AddProjectReference(domain);
        await using var project = new FixtureProject("Shop.Api");
        Application(project).WithProperty("DefineConstants", "UNREACHED").AddProjectReference(legacy).AddProjectReference(assistant);
        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        string[] found =
        [
            InFolder + " [Shop.Api]", Unreached + " [Shop.Api]",
            "Assistant.cs(13,39): warning NAMI002: Perhaps not reported by nami: the model call CompleteChat made on OpenAI's ChatClient directly."
        ];
        string[] projects = ["Shop.Api: 2", "Shop.Legacy: unknown", "Shop.Assistant: 1", "Shop.Domain: 0"];

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        AssertSolution(await ResourceAsync(collector, new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath])));

        // The library is compiled again, with the call silenced. Its public surface is the same, so the application is not.
        var compiled = Path.Combine(project.DirectoryPath, "obj", "Release", project.Definition.Properties["TargetFramework"], "Shop.Api.dll");
        var before = File.GetLastWriteTimeUtc(compiled);
        await File.WriteAllTextAsync(Path.Combine(assistant.DirectoryPath, "Assistant.cs"),
            "#pragma warning disable NAMI002\n" + Assistant, context.CancellationToken);
        var again = await project.BuildAgainAsync(context.CancellationToken);

        Assert.AreEqual(0, again.ExitCode, again.Output + again.Error);
        Assert.AreEqual(before, File.GetLastWriteTimeUtc(compiled), "The application was compiled again; the test needs it up to date.");
        var silenced = await ResourceAsync(collector, new ProcessStartInfo(ChildProcess.DotnetHost, [again.AssemblyPath]));
        Assert.AreEqual(2, Value(silenced, Count)?.IntValue, silenced.ToString());
        Assert.AreSequenceEqual(["Shop.Api: 2", "Shop.Legacy: unknown", "Shop.Assistant: 0", "Shop.Domain: 0"], List(silenced, Projects));

        var native = await project.PublishAsync(true, context.CancellationToken);

        Assert.AreEqual(0, native.ExitCode, native.Output + native.Error);
        AssertSolution(await ResourceAsync(collector, new ProcessStartInfo(native.NativePath)));

        void AssertSolution(RepeatedField<KeyValue> resource)
        {
            Assert.AreEqual(3, Value(resource, Count)?.IntValue, resource.ToString());
            var diagnostics = List(resource, Diagnostics);
            Assert.HasCount(3, diagnostics);
            Assert.AreSequenceEqual(found[..2], diagnostics[..2]);
            Assert.StartsWith(found[2], diagnostics[2]);
            Assert.EndsWith(" [Shop.Assistant]", diagnostics[2]);
            Assert.AreEqual(4, Value(resource, ProjectCount)?.IntValue, resource.ToString());
            Assert.AreSequenceEqual(projects, List(resource, Projects));
        }
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task BuildReport_SaysZeroForACleanBuild_ReadsTheProjectsOwnLog_AndStaysOutWhereNamiDoesNotExport()
    {
        await using var project = new FixtureProject("BuildReportOwnLog");
        Application(project);
        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);

        // Nothing to report is a report: a count of 0 and no list.
        var clean = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, clean.ExitCode, clean.Output + clean.Error);
        AssertReport(await ResourceAsync(collector, new ProcessStartInfo(ChildProcess.DotnetHost, [clean.AssemblyPath])), "BuildReportOwnLog");

        // An error log the project names is read as it is, in the compiler's default format (SARIF 1.0), where it lies in the
        // project's intermediate folder.
        var ownLog = Path.Combine(project.DirectoryPath, "obj", "Release", project.Definition.Properties["TargetFramework"], "own.sarif");
        var named = await project.WithProperty("DefineConstants", "UNREACHED").WithProperty("ErrorLog", ownLog)
            .BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, named.ExitCode, named.Output + named.Error);
        Assert.Contains("\"version\": \"1.0.0\"", await File.ReadAllTextAsync(ownLog, context.CancellationToken));
        AssertReport(await ResourceAsync(collector, new ProcessStartInfo(ChildProcess.DotnetHost, [named.AssemblyPath])), "BuildReportOwnLog", InFolder, Unreached);

        // Without nami's analyzer the log holds no NAMI result: no count, rather than a 0 that nobody checked.
        var unanalyzed = await project.WithProperty("RunAnalyzers", "false").BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, unanalyzed.ExitCode, unanalyzed.Output + unanalyzed.Error);
        var noAnalyzer = await ResourceAsync(collector, new ProcessStartInfo(ChildProcess.DotnetHost, [unanalyzed.AssemblyPath]));
        Assert.AreEqual("Nami.Instrumentation", Value(noAnalyzer, "telemetry.distro.name")?.StringValue);
        Assert.IsNull(Value(noAnalyzer, Count), noAnalyzer.ToString());
        project.WithProperty("RunAnalyzers", "");

        // Where nami starts no export, the build asks for no log and the application carries no report.
        var off = await project.WithProperty("NamiExport", "false").WithProperty("ErrorLog", "").BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, off.ExitCode, off.Output + off.Error);
        Assert.DoesNotContain("Nami.Instrumentation.BuildDiagnostic",
            await File.ReadAllTextAsync(Path.Combine(off.OutputDirectory, "BuildReportOwnLog.runtimeconfig.json"), context.CancellationToken));
    }

    /// <summary>
    ///     A log that does not prove what it seems to say makes its project unknown, whatever the compiler printed: one that
    ///     names no rule of nami's analyzer (a clean SARIF 1.0 log, as after an analyzer that could not be loaded), and one
    ///     outside the project's intermediate folder, which another project may have written.
    /// </summary>
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task BuildReport_CallsAProjectUnknown_WhereItsLogProvesNothing()
    {
        await using var silent = new FixtureProject("Shop.Silent");
        InstrumentationGeneratorTests.WithNamiPackage(Library(silent)).WithProperty("ErrorLog", "$(IntermediateOutputPath)own.sarif")
            .AddSource("Order.cs", "namespace Shop; public sealed class Order;");
        await using var shared = new FixtureProject("Shop.Shared");
        InstrumentationGeneratorTests.WithNamiPackage(Library(shared)).WithProperty("ErrorLog", "all.sarif,version=2.1")
            .AddSource("Assistant.cs", Assistant);
        await using var project = new FixtureProject("Shop.Api");
        Application(project).AddProjectReference(silent).AddProjectReference(shared);
        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.Contains("warning NAMI002", build.Output);
        var resource = await ResourceAsync(collector, new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath]));
        Assert.AreEqual(0, Value(resource, Count)?.IntValue, resource.ToString());
        Assert.AreSequenceEqual(["Shop.Api: 0", "Shop.Shared: unknown", "Shop.Silent: unknown"], List(resource, Projects));
    }

    private static FixtureProject Application(FixtureProject project) =>
        InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddSource("Program.cs", Program)
            .AddSource("Logging/Factory.cs", Factory)
            .WithProperty("TreatWarningsAsErrors", "false");

    private static FixtureProject Library(FixtureProject project) =>
        project.WithProperty("OutputType", "Library").WithProperty("TreatWarningsAsErrors", "false");

    /// <summary>The report of an application that references no other project.</summary>
    private static void AssertReport(RepeatedField<KeyValue> resource, string project, params string[] diagnostics)
    {
        Assert.AreEqual("Nami.Instrumentation", Value(resource, "telemetry.distro.name")?.StringValue);
        Assert.AreEqual(diagnostics.Length, Value(resource, Count)?.IntValue, resource.ToString());
        if (diagnostics.Length == 0)
            Assert.IsNull(Value(resource, Diagnostics), resource.ToString());
        else
            Assert.AreSequenceEqual(diagnostics.Select(entry => $"{entry} [{project}]").ToArray(), List(resource, Diagnostics));
        Assert.AreEqual(1, Value(resource, ProjectCount)?.IntValue, resource.ToString());
        Assert.AreSequenceEqual([$"{project}: {diagnostics.Length}"], List(resource, Projects));
    }

    private static string[] List(RepeatedField<KeyValue> attributes, string key) =>
        [.. Value(attributes, key)!.ArrayValue.Values.Select(static value => value.StringValue)];

    private static AnyValue? Value(RepeatedField<KeyValue> attributes, string key) =>
        attributes.SingleOrDefault(attribute => attribute.Key == key)?.Value;

    /// <summary>Runs the application against the collector and returns the resource of the spans it sent.</summary>
    private async Task<RepeatedField<KeyValue>> ResourceAsync(OtlpCollector collector, ProcessStartInfo start)
    {
        collector.Clear();
        start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Endpoint;
        var run = await ChildProcess.RunAsync(start, "the application", context.CancellationToken);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        Assert.Contains("started", run.Output);
        return Assert.ContainsSingle(collector.Traces().Select(static spans => spans.Resource).Distinct().ToArray()).Attributes;
    }
}
