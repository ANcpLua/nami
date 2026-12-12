using System.ComponentModel;
using System.Diagnostics;

namespace Nami.SkillMigrationPipeline;

internal static class MigrationScripts
{
    [Description("Inspect public API changes of a NuGet package using RefTrace (ref api).")]
    public static Task<string> RunRefTraceApiDiffAsync(
        [Description("NuGet package ID, e.g. OpenTelemetry")] string packageId,
        [Description("Previous pinned version, e.g. 1.20.0")] string sinceVersion,
        CancellationToken cancellationToken = default)
    {
        return RunProcessAsync("ref", $"api {packageId} --since {sinceVersion}", workingDirectory: null, cancellationToken);
    }

    [Description("Run dotnet build on a target project or solution to verify compilation.")]
    public static Task<string> RunBuildGateAsync(
        [Description("Absolute path to the repository root")] string repoPath,
        [Description("Relative path to .csproj or .slnx")] string target,
        CancellationToken cancellationToken = default)
    {
        return RunProcessAsync("dotnet", $"build {target} --nologo", repoPath, cancellationToken);
    }

    [Description("Run dotnet test on a target test project or solution to verify tests.")]
    public static Task<string> RunTestGateAsync(
        [Description("Absolute path to the repository root")] string repoPath,
        [Description("Relative path to test .csproj or .slnx")] string target,
        CancellationToken cancellationToken = default)
    {
        return RunProcessAsync("dotnet", $"test {target} --no-build --nologo", repoPath, cancellationToken);
    }

    private static async Task<string> RunProcessAsync(
        string fileName,
        string arguments,
        string? workingDirectory,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };

        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return $"exit={process.ExitCode}\n{stdout}\n{stderr}".Trim();
    }
}
