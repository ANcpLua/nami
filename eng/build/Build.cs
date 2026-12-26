using Fallout.Common;
using Fallout.Common.Tooling;
using Fallout.Components;

namespace Nami.Build;

#pragma warning disable CA1822 // Fallout discovers instance target properties.
sealed class Build : FalloutBuild, IHasConfiguration
{
    string Configuration => ((IHasConfiguration)this).Configuration;
    static void Run(string tool, string arguments, string? directory = null) =>
        ProcessTasks.StartProcess(tool, arguments, directory ?? RootDirectory.ToString(), logOutput: true).AssertZeroExitCode();
    static string BinaryLog(string name)
    {
        var state = Environment.GetEnvironmentVariable("NAMI_DIAGNOSTICS_ROOT")
                    ?? throw new InvalidOperationException("Run builds through eng/build.sh.");
        var directory = Path.Combine(state, "build", "current");
        Directory.CreateDirectory(directory);
        return $"-bl:\"{Path.Combine(directory, name + "-{}.binlog")}\"";
    }

    // Registry and VerifyContracts read sources and tools, no output of Compile: Registry the registry's definitions,
    // policies and templates and the pinned upstream commits, through Weaver; VerifyContracts contracts/, after its
    // own bun install, through tsc, bun test and the TypeSpec compiler. They take seconds, so Before(Compile) puts
    // them first in the gate and stale contracts fail the run at once, not after the suites. Registry, the cheaper
    // of the two, also names VerifyContracts. The comment at Check says how Fallout orders the steps.
    public Target Registry => d => d.Description("Validate the pinned registry and verify deterministic generated conventions")
        .Before(VerifyContracts).Before(Compile)
        .Executes(() => Run("bash", "registry/generate.sh --check"));
    public Target Contracts => d => d.Description("Generate C# contracts and the tools' JSON Schemas")
        .Executes(() => Run("bash", "eng/contracts.sh generate"));
    public Target VerifyContracts => d => d.Description("Verify committed contract generation is current")
        .Before(Compile)
        .Executes(() => Run("bash", "eng/contracts.sh verify"));
    public Target Compile => d => d.Description("Build the Nami solution, including the TypeScript MCP adapter")
        .Executes(() => Run("dotnet", $"build nami.slnx -c {Configuration} -nodeReuse:false -p:UseSharedCompilation=false {BinaryLog("compile")}"));
    // ref warnings runs jb on the outputs Compile left. Compile has just built this tree with every warning an error
    // (the Sdk sets TreatWarningsAsErrors and EnforceCodeStyleInBuild for Release), so the rebuild into a folder of
    // its own that RefTrace makes for the build's warnings could only say "0 warnings" again: --rider-only leaves it
    // out (RefTrace 0.24.0; on 2026-12-15 Rider took 58.5 s alone and 102.7 s beside that rebuild of 52.9 s).
    // RefTrace still builds in place, which finds nothing to do after Compile; the two switches the other targets
    // pass on the command line reach that build through env.
    // In the gate it runs before the publish and the suites: a finding fails the run within the first minutes.
    // Before(PublishNative) puts it there; without it the step ran after the suites (the comment at Check says why).
    // ref effects comes first, because it takes seconds. It follows every call from the OTLP converter through the
    // engine's five assemblies and fails where one reaches the clock, randomness, the environment, a file, the network,
    // a database or a process: the endpoints read the clock and hand the converter the time of receipt. The DLLs are
    // those in the engine's folder, whose runtimeconfig.json tells ref that the culture is invariant. What the converter
    // still changes in memory (its budget, the lists it fills, the counters) is not forbidden yet.
    public Target Warnings => d => d.Description("Fail when the OTLP converter reaches outside the process (ref effects) and on every warning or error of Rider's inspections (ref warnings --gate --rider-only), after Compile failed on the build's")
        .DependsOn(Compile).Before(PublishNative)
        .Executes(() =>
        {
            Run("dotnet", "tool restore");
            var engine = $"artifacts/bin/nami/{Configuration.ToLowerInvariant()}";
            Run("dotnet", $"tool run ref -- effects {engine}/nami.dll {engine}/nami.collector.ingestion.dll {engine}/nami.collector.storage.dll " +
                          $"{engine}/Nami.Api.Contracts.dll {engine}/Nami.SemanticConventions.dll --type \"Nami.Collector.Ingestion.OtlpConverter*\" " +
                          "--forbid non-determinism --forbid environment --forbid filesystem --forbid network --forbid database --forbid process");
            Run("env", $"MSBUILDDISABLENODEREUSE=1 UseSharedCompilation=false dotnet tool run ref -- warnings nami.slnx --gate -c {Configuration} --rider-only");
        });
    public Target Test => d => d.Description("Run the .NET verification suite")
        .DependsOn(Compile).DependsOn(PublishNative)
        .Executes(() => Run("bash", $"eng/test.sh --configuration {Configuration} --no-build --no-restore"));
    public Target PublishNative => d => d.Description("Compile the NativeAOT application")
        .DependsOn(Compile)
        .Executes(() =>
        {
            Run("dotnet", $"publish src/nami/nami.csproj -c {Configuration} -o artifacts/publish -nodeReuse:false -p:UseSharedCompilation=false {BinaryLog("publish")}");
            // The AOT-compiled MCP host (also serves --healthcheck), matching the container's /app layout.
            File.Copy(Path.Combine((RootDirectory / "src/nami.mcp/dist").ToString(), "nami-mcp"),
                Path.Combine((RootDirectory / "artifacts/publish").ToString(), "nami-mcp"), true);
        });
    public Target Conformance => d => d.Description("Run the end-to-end proof against the published native binary")
        .DependsOn(Compile).DependsOn(PublishNative)
        .Executes(() => Run("bash", $"eng/test.sh --suite EndToEnd --configuration {Configuration} --no-build --no-restore"));
    // The order of the gate's steps is not the order of the DependsOn calls here. Fallout takes the targets in the
    // order this class declares them and runs those that no DependsOn, Before or After puts in order in reverse: a
    // target declared later runs earlier. So a step that should fail early says so with Before or After, as
    // Registry, VerifyContracts and Warnings do. Measured with Fallout 10.5.0 on 2026-12-10: Registry,
    // VerifyContracts, Compile, Warnings, PublishNative, Test. Without Registry's Before(VerifyContracts) the first
    // two swap. Without the Before(Compile) of the two, which are declared first, they ran last: Compile, Warnings,
    // PublishNative, Test, VerifyContracts, Registry. Without Warnings' Before as well it was Compile, PublishNative,
    // Test, Warnings, VerifyContracts, Registry, also with the calls below in another order.
    // `./eng/build.sh Check --skip --verbose` prints the plan as its target table and runs none of the steps.
    public Target Check => d => d.Description("Registry, contract parity, warnings, tests and NativeAOT conformance")
        .DependsOn(Registry).DependsOn(VerifyContracts).DependsOn(Warnings).DependsOn(Test);
    // Test lanes (plan rule 14, eng/test-suites.json): named tests the gate leaves out; Check depends on none of them.
    public Target LiveNami => d => d.Description("Test lane live-nami: the live check against the nami running on this Mac")
        .DependsOn(Compile).DependsOn(PublishNative)
        .Executes(() => Run("bash", $"eng/test.sh --lane live-nami --configuration {Configuration} --no-build --no-restore"));
    public Target Publish => d => d.Description("Verify and publish the NativeAOT binary")
        .DependsOn(Check);
    public static int Main() => Execute<Build>(static x => x.Check);
}
