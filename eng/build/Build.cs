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

    public Target Registry => d => d.Description("Validate the pinned registry and verify deterministic generated conventions")
        .Executes(() => Run("bash", "registry/generate.sh --check"));
    public Target Contracts => d => d.Description("Generate C# contracts and the six tools' JSON Schemas")
        .Executes(() => Run("bash", "eng/contracts.sh generate"));
    public Target VerifyContracts => d => d.Description("Verify committed contract generation is current")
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
