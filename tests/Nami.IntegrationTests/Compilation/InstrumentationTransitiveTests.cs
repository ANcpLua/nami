using System.Runtime.InteropServices;
using System.Xml.Linq;
using Google.Protobuf.Collections;
using Nami.Instrumentation;
using OpenTelemetry.Proto.Common.V1;

namespace Nami.IntegrationTests.Compilation;

/// <summary>
///     Verifies transitive <c>ProjectReference</c> asset flow for <c>Nami.Instrumentation</c>
///     (<c>buildTransitive/Nami.Instrumentation.targets</c>, docs/specs/instrumentation.md):
///     on .NET SDK 11.0.101, both default <c>PrivateAssets</c> (omitted) and <c>PrivateAssets="none"</c> flow
///     analyzers and <c>buildTransitive</c> targets to a referencing application, <c>NamiExport=false</c> disables
///     export and build-report emission, stripping <c>Nami.Instrumentation.Generators</c> from <c>@(Analyzer)</c>
///     gates <c>InterceptorsNamespaces</c> and <c>NamiBuildDiagnostics</c> via <c>_NamiFindAnalyzer</c>,
///     <c>PrivateAssets="all"</c> isolates the consumer, and direct-reference apps report inherited, analyzer-stripped,
///     and plain libraries accurately.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed class InstrumentationTransitiveTests(TestContext context)
{
    private const string Count = "nami.build.diagnostic.count";
    private const string ProjectCount = "nami.build.project.count";
    private const string Projects = "nami.build.projects";

    /// <summary>A library with one NAMI002 diagnostic so its SARIF build log is non-empty when analyzed.</summary>
    private const string AssistantSource = """
                                           namespace OpenAI.Chat
                                           {
                                               public class ChatClient
                                               {
                                                   public string CompleteChat() => "answer";
                                               }
                                           }

                                           namespace TransitiveFixture
                                           {
                                               public static class LibraryA
                                               {
                                                   public static string Ask() => new OpenAI.Chat.ChatClient().CompleteChat();
                                               }
                                           }
                                           """;

    private const string AppProgram = """
                                      using System.Diagnostics;
                                      using System.Diagnostics.Metrics;
                                      using Microsoft.Extensions.Logging;

                                      var source = new ActivitySource("TransitiveFixture");
                                      var counter = new Meter("TransitiveFixture").CreateCounter<int>("transitive.count");
                                      using var factory = LoggerFactory.Create(static _ => { });
                                      using (source.StartActivity("work"))
                                      {
                                          counter.Add(1);
                                          factory.CreateLogger("TransitiveFixture").LogWarning("ran {Answer}", TransitiveFixture.LibraryA.Ask());
                                      }

                                      Console.WriteLine("started");
                                      """;

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task TransitiveDefaultPrivateAssets_AppInheritsInstrumentation_AndNamiExportFalseOptsOut()
    {
        await using var workspace = new TransitiveWorkspace();
        var libA = workspace.WriteProject("LibraryA", outputType: "Library", namiPrivateAssets: null, includeNami: true,
            sources: [("LibraryA.cs", AssistantSource)]);
        var appB = workspace.WriteProject("AppB", outputType: "Exe", namiPrivateAssets: null, includeNami: false,
            projectReferences: [libA],
            sources: [("Program.cs", AppProgram)],
            recordProperties: ["InterceptorsNamespaces", "_NamiHasAnalyzer", "_NamiWantsBuildLog"]);
        var appOptOut = workspace.WriteProject("AppOptOut", outputType: "Exe", namiPrivateAssets: null, includeNami: false,
            projectReferences: [libA],
            sources: [("Program.cs", AppProgram)],
            recordProperties: ["InterceptorsNamespaces", "_NamiHasAnalyzer", "_NamiWantsBuildLog"],
            extraProperties: [("NamiExport", "false")]);

        var build = await workspace.BuildAsync(appB, verbosity: "normal", context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        var props = TransitiveWorkspace.ReadRecordedProperties(appB);
        Assert.Contains("Nami.Instrumentation.Generated", props.GetValueOrDefault("InterceptorsNamespaces") ?? "");
        Assert.AreEqual("true", props.GetValueOrDefault("_NamiHasAnalyzer"));
        Assert.AreEqual("true", props.GetValueOrDefault("_NamiWantsBuildLog"));

        var runtimeConfig = await File.ReadAllTextAsync(Path.Combine(build.OutputDir, "AppB.runtimeconfig.json"),
            context.CancellationToken);
        Assert.Contains("Nami.Instrumentation.BuildDiagnosticCount", runtimeConfig);
        Assert.Contains("Nami.Instrumentation.BuildProjects", runtimeConfig);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        var run = await RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [Path.Combine(build.OutputDir, "AppB.dll")]),
            collector.Endpoint);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        Assert.Contains("started", run.Output);
        Assert.IsNotEmpty(collector.Metrics());
        Assert.ContainsSingle(collector.LogRecords());
        var resource = Assert.ContainsSingle(collector.Traces().Select(static spans => spans.Resource).Distinct().ToArray()).Attributes;
        Assert.AreEqual("Nami.Instrumentation", Value(resource, "telemetry.distro.name")?.StringValue);
        Assert.AreEqual(1, Value(resource, Count)?.IntValue, resource.ToString());
        Assert.AreEqual(2, Value(resource, ProjectCount)?.IntValue, resource.ToString());
        Assert.AreSequenceEqual(["AppB: 0", "LibraryA: 1"], List(resource, Projects));

        var optOutBuild = await workspace.BuildAsync(appOptOut, verbosity: "detailed", context.CancellationToken);
        Assert.AreEqual(0, optOutBuild.ExitCode, optOutBuild.Output + optOutBuild.Error);
        var optOutProps = TransitiveWorkspace.ReadRecordedProperties(appOptOut);
        Assert.AreEqual("true", optOutProps.GetValueOrDefault("_NamiHasAnalyzer"));
        Assert.AreEqual("", optOutProps.GetValueOrDefault("_NamiWantsBuildLog") ?? "");
        Assert.DoesNotContain("Using \"NamiBuildDiagnostics\" task", optOutBuild.Output,
            "An app with NamiExport=false must not compile or execute the NamiBuildDiagnostics task.");

        var optOutRuntimeConfig = await File.ReadAllTextAsync(Path.Combine(optOutBuild.OutputDir, "AppOptOut.runtimeconfig.json"),
            context.CancellationToken);
        Assert.DoesNotContain("Nami.Instrumentation.BuildDiagnostic", optOutRuntimeConfig);
        Assert.DoesNotContain("Nami.Instrumentation.BuildProject", optOutRuntimeConfig);

        collector.Clear();
        var optOutRun = await RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [Path.Combine(optOutBuild.OutputDir, "AppOptOut.dll")]),
            collector.Endpoint);
        Assert.AreEqual(0, optOutRun.ExitCode, optOutRun.Output + optOutRun.Error);
        Assert.Contains("started", optOutRun.Output);
        Assert.IsEmpty(collector.Traces(), "NamiExport=false app must export zero traces.");
        Assert.IsEmpty(collector.Metrics(), "NamiExport=false app must export zero metrics.");
        Assert.IsEmpty(collector.LogRecords(), "NamiExport=false app must export zero logs.");
    }

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task TransitiveRemovedAnalyzer_GatesInterceptorsAndBuildReportTask()
    {
        await using var workspace = new TransitiveWorkspace();
        var libA = workspace.WriteProject("LibraryA", outputType: "Library", namiPrivateAssets: null, includeNami: true,
            sources: [("LibraryA.cs", AssistantSource)]);
        var appNoAnalyzer = workspace.WriteProject("AppNoAnalyzer", outputType: "Exe", namiPrivateAssets: null, includeNami: false,
            projectReferences: [libA],
            sources: [("Program.cs", AppProgram)],
            recordProperties: ["InterceptorsNamespaces", "_NamiHasAnalyzer", "_NamiWantsBuildLog"],
            stripNamiAnalyzer: true);

        var build = await workspace.BuildAsync(appNoAnalyzer, verbosity: "detailed", context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        var props = TransitiveWorkspace.ReadRecordedProperties(appNoAnalyzer);
        Assert.DoesNotContain("Nami.Instrumentation.Generated", props.GetValueOrDefault("InterceptorsNamespaces") ?? "",
            "App without Nami.Instrumentation.Generators in @(Analyzer) must not receive Nami.Instrumentation.Generated in InterceptorsNamespaces.");
        Assert.AreEqual("", props.GetValueOrDefault("_NamiHasAnalyzer") ?? "");
        Assert.AreEqual("", props.GetValueOrDefault("_NamiWantsBuildLog") ?? "");
        Assert.DoesNotContain("Using \"NamiBuildDiagnostics\" task", build.Output,
            "App without Nami.Instrumentation.Generators in @(Analyzer) must not execute the NamiBuildDiagnostics task.");

        var runtimeConfig = await File.ReadAllTextAsync(Path.Combine(build.OutputDir, "AppNoAnalyzer.runtimeconfig.json"),
            context.CancellationToken);
        Assert.DoesNotContain("Nami.Instrumentation.BuildDiagnostic", runtimeConfig);
        Assert.DoesNotContain("Nami.Instrumentation.BuildProject", runtimeConfig);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        var run = await RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [Path.Combine(build.OutputDir, "AppNoAnalyzer.dll")]),
            collector.Endpoint);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        Assert.Contains("started", run.Output);
        Assert.IsEmpty(collector.Traces(), "App without Nami.Instrumentation.Generators must export zero traces.");
        Assert.IsEmpty(collector.Metrics(), "App without Nami.Instrumentation.Generators must export zero metrics.");
        Assert.IsEmpty(collector.LogRecords(), "App without Nami.Instrumentation.Generators must export zero logs.");
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task TransitivePrivateAssetsNone_AppInheritsInstrumentationAndBuildReport_UnderJitAndNativeAot()
    {
        await using var workspace = new TransitiveWorkspace();
        var libA = workspace.WriteProject("LibraryA", outputType: "Library", namiPrivateAssets: "none", includeNami: true,
            sources: [("LibraryA.cs", AssistantSource)]);
        var appB = workspace.WriteProject("AppB", outputType: "Exe", namiPrivateAssets: null, includeNami: false,
            projectReferences: [libA],
            sources: [("Program.cs", AppProgram)],
            recordProperties: ["InterceptorsNamespaces", "_NamiHasAnalyzer", "_NamiWantsBuildLog"]);

        var build = await workspace.BuildAsync(appB, verbosity: "normal", context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        var props = TransitiveWorkspace.ReadRecordedProperties(appB);
        Assert.Contains("Nami.Instrumentation.Generated", props.GetValueOrDefault("InterceptorsNamespaces") ?? "");
        Assert.AreEqual("true", props.GetValueOrDefault("_NamiHasAnalyzer"));
        Assert.AreEqual("true", props.GetValueOrDefault("_NamiWantsBuildLog"));

        var runtimeConfig = await File.ReadAllTextAsync(Path.Combine(build.OutputDir, "AppB.runtimeconfig.json"),
            context.CancellationToken);
        Assert.Contains("Nami.Instrumentation.BuildDiagnosticCount", runtimeConfig);
        Assert.Contains("Nami.Instrumentation.BuildProjects", runtimeConfig);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        var jitRun = await RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [Path.Combine(build.OutputDir, "AppB.dll")]),
            collector.Endpoint);
        Assert.AreEqual(0, jitRun.ExitCode, jitRun.Output + jitRun.Error);
        Assert.Contains("started", jitRun.Output);
        AssertTransitiveInstrumentedOutput(collector);

        var native = await workspace.PublishNativeAsync(appB, context.CancellationToken);
        Assert.AreEqual(0, native.ExitCode, native.Output + native.Error);
        collector.Clear();
        var nativeRun = await RunAsync(new ProcessStartInfo(Path.Combine(native.OutputDir, "AppB")), collector.Endpoint);
        Assert.AreEqual(0, nativeRun.ExitCode, nativeRun.Output + nativeRun.Error);
        Assert.Contains("started", nativeRun.Output);
        AssertTransitiveInstrumentedOutput(collector);

        static void AssertTransitiveInstrumentedOutput(OtlpCollector collector)
        {
            Assert.IsNotEmpty(collector.Metrics());
            Assert.ContainsSingle(collector.LogRecords());
            var resource = Assert.ContainsSingle(collector.Traces().Select(static spans => spans.Resource).Distinct().ToArray()).Attributes;
            Assert.AreEqual("Nami.Instrumentation", Value(resource, "telemetry.distro.name")?.StringValue);
            Assert.AreEqual(1, Value(resource, Count)?.IntValue, resource.ToString());
            Assert.AreEqual(2, Value(resource, ProjectCount)?.IntValue, resource.ToString());
            Assert.AreSequenceEqual(["AppB: 0", "LibraryA: 1"], List(resource, Projects));
        }
    }

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task TransitivePrivateAssetsAll_AppIsCleanlyIsolated()
    {
        await using var workspace = new TransitiveWorkspace();
        var libA = workspace.WriteProject("LibraryA", outputType: "Library", namiPrivateAssets: "all", includeNami: true,
            sources: [("LibraryA.cs", AssistantSource)]);
        var appB = workspace.WriteProject("AppB", outputType: "Exe", namiPrivateAssets: null, includeNami: false,
            projectReferences: [libA],
            sources: [("Program.cs", """
                                     using System.Diagnostics;
                                     using System.Diagnostics.Metrics;

                                     var source = new ActivitySource("TransitiveFixture");
                                     var counter = new Meter("TransitiveFixture").CreateCounter<int>("transitive.count");
                                     using (source.StartActivity("work")) counter.Add(1);
                                     Console.WriteLine("started " + TransitiveFixture.LibraryA.Ask());
                                     """)],
            recordProperties: ["InterceptorsNamespaces", "_NamiHasAnalyzer", "_NamiWantsBuildLog"]);

        var build = await workspace.BuildAsync(appB, verbosity: "normal", context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        var props = TransitiveWorkspace.ReadRecordedProperties(appB);
        Assert.DoesNotContain("Nami.Instrumentation.Generated", props.GetValueOrDefault("InterceptorsNamespaces") ?? "");
        Assert.AreEqual("", props.GetValueOrDefault("_NamiHasAnalyzer") ?? "");
        Assert.AreEqual("", props.GetValueOrDefault("_NamiWantsBuildLog") ?? "");
        Assert.IsFalse(File.Exists(Path.Combine(build.OutputDir, "Nami.Instrumentation.dll")),
            "PrivateAssets=all must not flow Nami.Instrumentation.dll to the consumer app.");

        var runtimeConfig = await File.ReadAllTextAsync(Path.Combine(build.OutputDir, "AppB.runtimeconfig.json"),
            context.CancellationToken);
        Assert.DoesNotContain("Nami.Instrumentation.BuildDiagnostic", runtimeConfig);
        Assert.DoesNotContain("Nami.Instrumentation.BuildProject", runtimeConfig);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        var run = await RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [Path.Combine(build.OutputDir, "AppB.dll")]),
            collector.Endpoint);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        Assert.Contains("started answer", run.Output);
        Assert.IsEmpty(collector.Traces());
        Assert.IsEmpty(collector.Metrics());
        Assert.IsEmpty(collector.LogRecords());
    }

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task DirectAppWithMiddleLibraries_ReportsInheritedStrippedAndPlainLibraries()
    {
        await using var workspace = new TransitiveWorkspace();
        var leaf = workspace.WriteProject("LeafLib", outputType: "Library", namiPrivateAssets: null, includeNami: true,
            sources: [("LibraryA.cs", AssistantSource)]);
        var middle = workspace.WriteProject("MiddleLib", outputType: "Library", namiPrivateAssets: null, includeNami: false,
            projectReferences: [leaf],
            sources: [("Middle.cs", "namespace TransitiveFixture; public static class Middle { public static string Call() => LibraryA.Ask(); }")]);
        var strippedMiddle = workspace.WriteProject("StrippedMiddleLib", outputType: "Library", namiPrivateAssets: null, includeNami: false,
            projectReferences: [leaf],
            sources: [("StrippedMiddle.cs", "namespace TransitiveFixture; public static class StrippedMiddle { public static string Call() => LibraryA.Ask(); }")],
            stripNamiAnalyzer: true);
        var plain = workspace.WriteProject("PlainLib", outputType: "Library", namiPrivateAssets: null, includeNami: false,
            sources: [("Plain.cs", "namespace TransitiveFixture; public static class Plain { public static string Ping() => \"ok\"; }")]);
        var app = workspace.WriteProject("AppC", outputType: "Exe", namiPrivateAssets: null, includeNami: true,
            projectReferences: [middle, strippedMiddle, plain],
            sources: [("Program.cs", """
                                     using System.Diagnostics;
                                     using (new ActivitySource("TransitiveFixture").StartActivity("work")) { }
                                     Console.WriteLine("started " + TransitiveFixture.Middle.Call() + " " + TransitiveFixture.StrippedMiddle.Call() + " " + TransitiveFixture.Plain.Ping());
                                     """)]);

        var build = await workspace.BuildAsync(app, verbosity: "normal", context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        var run = await RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [Path.Combine(build.OutputDir, "AppC.dll")]),
            collector.Endpoint);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        Assert.Contains("started answer answer ok", run.Output);

        var resource = Assert.ContainsSingle(collector.Traces().Select(static spans => spans.Resource).Distinct().ToArray()).Attributes;
        Assert.AreEqual(1, Value(resource, Count)?.IntValue, resource.ToString());
        Assert.AreEqual(5, Value(resource, ProjectCount)?.IntValue, resource.ToString());
        Assert.AreSequenceEqual(["AppC: 0", "PlainLib: unknown", "StrippedMiddleLib: unknown", "LeafLib: 1", "MiddleLib: 0"],
            List(resource, Projects));
    }

    private Task<(int ExitCode, string Output, string Error)> RunAsync(ProcessStartInfo start, string endpoint)
    {
        start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
        return ChildProcess.RunAsync(start, "the transitive fixture application", context.CancellationToken);
    }

    private static string[] List(RepeatedField<KeyValue> attributes, string key) =>
        [.. Value(attributes, key)!.ArrayValue.Values.Select(static value => value.StringValue)];

    private static AnyValue? Value(RepeatedField<KeyValue> attributes, string key) =>
        attributes.SingleOrDefault(attribute => attribute.Key == key)?.Value;

    /// <summary>Self-contained isolated temp workspace for multi-project <c>PrivateAssets</c> builds.</summary>
    private sealed class TransitiveWorkspace : IAsyncDisposable
    {
        private readonly string _root;
        private readonly string _namiVersion = InstrumentationGeneratorTests.PackageVersion(typeof(NamiInstrumentation));

        public TransitiveWorkspace()
        {
            _root = Path.Combine(Environment.GetEnvironmentVariable("NAMI_FIXTURE_WORK_ROOT")
                                 ?? Path.GetTempPath(), "nami-transitive-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "fixture-global.json"),
                Path.Combine(_root, "global.json"), true);
            new XDocument(new XElement("Project")).Save(Path.Combine(_root, "Directory.Build.props"));
            new XDocument(new XElement("Project")).Save(Path.Combine(_root, "Directory.Build.targets"));
            new XDocument(new XElement("Project")).Save(Path.Combine(_root, "Directory.Packages.props"));
            new FixtureProjectDefinition("Transitive", "net11.0")
                .AddPackageSource(InstrumentationGeneratorTests.PackageFeed)
                .ToNuGetConfigDocument()
                .Save(Path.Combine(_root, "NuGet.Config"));
        }

        public string WriteProject(
            string name,
            string outputType,
            string? namiPrivateAssets,
            bool includeNami,
            string[]? projectReferences = null,
            (string Path, string Content)[]? sources = null,
            string[]? recordProperties = null,
            (string Name, string Value)[]? extraProperties = null,
            bool stripNamiAnalyzer = false)
        {
            var dir = Path.Combine(_root, name);
            Directory.CreateDirectory(dir);
            var projectPath = Path.Combine(dir, name + ".csproj");

            var packageGroup = includeNami
                ? new XElement("ItemGroup",
                    new XElement("PackageReference",
                        new XAttribute("Include", "Nami.Instrumentation"),
                        new XAttribute("Version", _namiVersion),
                        namiPrivateAssets is null ? null : new XAttribute("PrivateAssets", namiPrivateAssets)))
                : null;

            var projectRefGroup = projectReferences is { Length: > 0 }
                ? new XElement("ItemGroup",
                    projectReferences.Select(static reference => new XElement("ProjectReference", new XAttribute("Include", reference))))
                : null;

            XElement? stripAnalyzerTarget = stripNamiAnalyzer
                ? new XElement("Target",
                    new XAttribute("Name", "_StripNamiAnalyzer"),
                    new XAttribute("AfterTargets", "ResolveLockFileAnalyzers"),
                    new XAttribute("BeforeTargets", "_NamiFindAnalyzer"),
                    new XElement("ItemGroup",
                        new XElement("Analyzer",
                            new XAttribute("Remove", "@(Analyzer)"),
                            new XAttribute("Condition", "'%(Filename)' == 'Nami.Instrumentation.Generators'"))))
                : null;

            XElement? recordTarget = recordProperties is { Length: > 0 }
                ? new XElement("Target", new XAttribute("Name", "_RecordFixtureProperties"), new XAttribute("AfterTargets", "Build"),
                    new XElement("ItemGroup", recordProperties.Select(static prop => new XElement("_FixtureProperty",
                        new XAttribute("Include", prop), new XElement("Value", "$(" + prop + ")")))),
                    new XElement("WriteLinesToFile", new XAttribute("File", "$(IntermediateOutputPath)fixture-properties.txt"),
                        new XAttribute("Lines", "@(_FixtureProperty->'%(Identity)=%(Value)')"),
                        new XAttribute("Overwrite", "true")))
                : null;

            var properties = new XElement("PropertyGroup",
                new XElement("TargetFramework", "net11.0"),
                new XElement("OutputType", outputType),
                new XElement("ImplicitUsings", "enable"),
                new XElement("Nullable", "enable"),
                new XElement("TreatWarningsAsErrors", "false"),
                new XElement("JsonSerializerIsReflectionEnabledByDefault", "false"));
            if (extraProperties is not null)
                foreach (var (propName, propValue) in extraProperties)
                    properties.Add(new XElement(propName, propValue));

            var doc = new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                properties,
                packageGroup,
                projectRefGroup,
                stripAnalyzerTarget,
                recordTarget));
            doc.Save(projectPath);

            if (sources is not null)
                foreach (var (relativePath, content) in sources)
                {
                    var full = Path.Combine(dir, relativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.WriteAllText(full, content);
                }

            return projectPath;
        }

        public async Task<(int ExitCode, string Output, string Error, string OutputDir)> BuildAsync(
            string projectPath, string verbosity, CancellationToken cancellationToken)
        {
            var outputDir = Path.Combine(Path.GetDirectoryName(projectPath)!, "bin", "Release", "net11.0");
            var start = CreateDotnetStart("build", projectPath, outputDir: null);
            start.ArgumentList.Add("-v:" + verbosity);
            var result = await ChildProcess.RunAsync(start, "transitive build " + Path.GetFileName(projectPath), cancellationToken);
            return (result.ExitCode, result.Output, result.Error, outputDir);
        }

        public async Task<(int ExitCode, string Output, string Error, string OutputDir)> PublishNativeAsync(
            string projectPath, CancellationToken cancellationToken)
        {
            var outputDir = Path.Combine(Path.GetDirectoryName(projectPath)!, "native");
            var start = CreateDotnetStart("publish", projectPath, outputDir);
            start.ArgumentList.Add("--runtime");
            start.ArgumentList.Add(RuntimeInformation.RuntimeIdentifier);
            start.ArgumentList.Add("-p:PublishAot=true");
            var result = await ChildProcess.RunAsync(start, "transitive native publish " + Path.GetFileName(projectPath), cancellationToken);
            return (result.ExitCode, result.Output, result.Error, outputDir);
        }

        public static Dictionary<string, string> ReadRecordedProperties(string projectPath)
        {
            var dir = Path.GetDirectoryName(projectPath)!;
            var file = Directory.EnumerateFiles(dir, "fixture-properties.txt", SearchOption.AllDirectories).Single();
            return File.ReadLines(file).Select(static line => line.Split('=', 2))
                .ToDictionary(static pair => pair[0], static pair => pair[1], StringComparer.Ordinal);
        }

        private ProcessStartInfo CreateDotnetStart(string command, string projectPath, string? outputDir)
        {
            var start = new ProcessStartInfo(ChildProcess.DotnetHost) { WorkingDirectory = _root };
            foreach (var argument in new[]
                     {
                         command, projectPath, "-p:Configuration=Release", "-m:1", "-nodeReuse:false",
                         "-p:UseSharedCompilation=false"
                     })
                start.ArgumentList.Add(argument);
            if (outputDir is not null)
            {
                start.ArgumentList.Add("--output");
                start.ArgumentList.Add(outputDir);
            }

            foreach (var key in start.Environment.Keys.Where(key => key is "CI" or "DOTNET_ENVIRONMENT"
                             || key.StartsWith("GITHUB", StringComparison.Ordinal)
                             || key.StartsWith("RUNNER_", StringComparison.Ordinal)
                             || key.StartsWith("VSTEST", StringComparison.OrdinalIgnoreCase))
                         .ToArray())
                start.Environment[key] = "";

            start.Environment["NUGET_PACKAGES"] = Path.Combine(_root, ".nuget", "packages");
            start.Environment["NUGET_HTTP_CACHE_PATH"] = Path.Combine(_root, ".nuget", "http");
            start.Environment["NUGET_SCRATCH"] = Path.Combine(_root, ".nuget", "scratch");
            start.Environment["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(_root, ".nuget", "plugins");
            return start;
        }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
            return ValueTask.CompletedTask;
        }
    }
}
