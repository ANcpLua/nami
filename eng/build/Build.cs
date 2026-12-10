using Fallout.Common;
using Fallout.Common.Tooling;
using Fallout.Components;

namespace Nami.Build;

#pragma warning disable CA1822 // Fallout discovers instance target properties.
sealed class Build : FalloutBuild, IHasConfiguration
{
    string Configuration => ((IHasConfiguration)this).Configuration;
    static string CpuLimit => $"-maxcpucount:{Environment.GetEnvironmentVariable("NAMI_BUILD_WORKERS") ?? "2"}";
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
    public Target Contracts => d => d.Description("Generate C# contracts and the six tools' JSON Schemas")
        .Executes(() => Run("bash", "eng/contracts.sh generate"));
    public Target VerifyContracts => d => d.Description("Verify committed contract generation is current")
        .Before(Compile)
        .Executes(() => Run("bash", "eng/contracts.sh verify"));
    public Target Mcp => d => d.Description("Build the TypeScript MCP adapter and validate generated wire types")
        .Executes(() => Run("dotnet", $"build src/nami.mcp/nami.mcp.esproj -c {Configuration} {CpuLimit} -nodeReuse:false {BinaryLog("mcp")}"));
    public Target Compile => d => d.Description("Build the Nami solution, including the TypeScript MCP adapter")
        .Executes(() => Run("dotnet", $"build nami.slnx -c {Configuration} {CpuLimit} -nodeReuse:false -p:UseSharedCompilation=false {BinaryLog("compile")}"));
    public Target BuildDiagnostics => d => d.Description("Verify build and inspection diagnostic reporting")
        .DependsOn(Compile)
        .Executes(() => Run("bash", $"eng/test.sh --suite Integration --configuration {Configuration} --no-build --filter FullyQualifiedName~BuildDiagnosticsTests"));
    // ref warnings rebuilds the solution into a folder of its own and runs jb on the outputs Compile left. RefTrace
    // starts that build, so the two switches the other targets pass on the command line reach it through env.
    // In the gate it runs before the publish and the suites: a finding fails the run within the first minutes.
    // Before(PublishNative) puts it there; without it the step ran after the suites (the comment at Check says why).
    public Target Warnings => d => d.Description("Fail on every warning or error of the build and of Rider's inspections (ref warnings --gate)")
        .DependsOn(Compile).Before(PublishNative)
        .Executes(() =>
        {
            Run("dotnet", "tool restore");
            Run("env", $"MSBUILDDISABLENODEREUSE=1 UseSharedCompilation=false dotnet tool run ref -- warnings nami.slnx --gate -c {Configuration}");
        });
    public Target InspectCode => d => d.Description("Inspect the entire solution and reject findings or incomplete analysis")
        .Executes(() => Run("bash", $"eng/inspect.sh --configuration {Configuration}"));
    public Target Test => d => d.Description("Run the .NET verification suite")
        .DependsOn(Compile).DependsOn(PublishNative)
        .Executes(() => Run("bash", $"eng/test.sh --configuration {Configuration} --no-build --no-restore"));
    public Target PublishNative => d => d.Description("Compile the NativeAOT application")
        .DependsOn(Compile)
        .Executes(() =>
        {
            Run("dotnet", $"publish src/nami/nami.csproj -c {Configuration} -o artifacts/publish {CpuLimit} -nodeReuse:false -p:UseSharedCompilation=false {BinaryLog("publish")}");
            var output = (RootDirectory / "artifacts/publish/mcp").ToString();
            Directory.CreateDirectory(output);
            // The bundle and the container's health probe, as the image holds them.
            foreach (var file in (string[])["main.js", "healthcheck.js"])
                File.Copy(Path.Combine((RootDirectory / "src/nami.mcp/dist").ToString(), file), Path.Combine(output, file), true);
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
    public Target M2Acceptance => d => d.Description("Test lane m2-acceptance: M2's acceptance tests, outside the gate until M2 lands")
        .DependsOn(Compile).DependsOn(PublishNative)
        .Executes(() => Run("bash", $"eng/test.sh --lane m2-acceptance --configuration {Configuration} --no-build --no-restore"));
    public Target LiveNami => d => d.Description("Test lane live-nami: the live check against the nami running on this Mac")
        .DependsOn(Compile).DependsOn(PublishNative)
        .Executes(() => Run("bash", $"eng/test.sh --lane live-nami --configuration {Configuration} --no-build --no-restore"));
    public Target Publish => d => d.Description("Verify and publish the NativeAOT binary")
        .DependsOn(Check);
    public static int Main() => Execute<Build>(static x => x.Check);
}
