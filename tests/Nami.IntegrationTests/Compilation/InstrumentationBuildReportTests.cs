using Google.Protobuf.Collections;
using OpenTelemetry.Proto.Common.V1;

namespace Nami.IntegrationTests.Compilation;

/// <summary>
///     What the build says about nami's coverage travels with nami's export (docs/specs/agent-tools.md, Fork 4 B): the
///     package's targets read the NAMI diagnostics from the compiler's error log, and nami's export puts them on the
///     resource as nami.build.diagnostic.count and nami.build.diagnostics, under the JIT and under NativeAOT.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed class InstrumentationBuildReportTests(TestContext context)
{
    private const string Count = "nami.build.diagnostic.count";
    private const string Diagnostics = "nami.build.diagnostics";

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
        AssertReport(await ResourceAsync(collector, new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath])), 2, InFolder, Unreached);

        var native = await project.PublishAsync(true, context.CancellationToken);

        Assert.AreEqual(0, native.ExitCode, native.Output + native.Error);
        AssertReport(await ResourceAsync(collector, new ProcessStartInfo(native.NativePath)), 2, InFolder, Unreached);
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
        AssertReport(await ResourceAsync(collector, new ProcessStartInfo(ChildProcess.DotnetHost, [clean.AssemblyPath])), 0);

        // An error log the project names is read as it is, in the compiler's default format (SARIF 1.0).
        var ownLog = Path.Combine(project.DirectoryPath, "own.sarif");
        var named = await project.WithProperty("DefineConstants", "UNREACHED").WithProperty("ErrorLog", ownLog)
            .BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, named.ExitCode, named.Output + named.Error);
        Assert.Contains("\"version\": \"1.0.0\"", await File.ReadAllTextAsync(ownLog, context.CancellationToken));
        AssertReport(await ResourceAsync(collector, new ProcessStartInfo(ChildProcess.DotnetHost, [named.AssemblyPath])), 2, InFolder, Unreached);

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

    private static FixtureProject Application(FixtureProject project) =>
        InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddSource("Program.cs", Program)
            .AddSource("Logging/Factory.cs", Factory)
            .WithProperty("TreatWarningsAsErrors", "false");

    private static void AssertReport(RepeatedField<KeyValue> resource, long count, params string[] diagnostics)
    {
        Assert.AreEqual("Nami.Instrumentation", Value(resource, "telemetry.distro.name")?.StringValue);
        Assert.AreEqual(count, Value(resource, Count)?.IntValue, resource.ToString());
        if (diagnostics.Length == 0)
            Assert.IsNull(Value(resource, Diagnostics), resource.ToString());
        else
            Assert.AreSequenceEqual(diagnostics, Value(resource, Diagnostics)!.ArrayValue.Values.Select(static value => value.StringValue).ToArray());
    }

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
