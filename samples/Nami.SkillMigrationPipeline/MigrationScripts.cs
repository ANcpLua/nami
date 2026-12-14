using System.ComponentModel;
using System.Diagnostics;

namespace Nami.SkillMigrationPipeline;

internal static class MigrationScripts
{
    private static readonly TimeSpan s_commandTimeout = TimeSpan.FromMinutes(2);

    [Description("Inspect public API changes of a NuGet package using RefTrace (ref api).")]
    public static Task<string> RunRefTraceApiDiffAsync(
        [Description("NuGet package ID, e.g. OpenTelemetry")]
        string packageId,
        [Description("Previous pinned version, e.g. 1.20.0")]
        string sinceVersion,
        CancellationToken cancellationToken = default) =>
        RunProcessAsync(
            "ref",
            ["api", packageId, "--since", sinceVersion],
            null,
            cancellationToken);

    [Description("Read a UTF-8 file strictly inside the target repository root.")]
    public static async Task<string> ReadRepoFileAsync(
        [Description("Absolute path to the repository root")]
        string repoPath,
        [Description("Repository-relative path of the file to read")]
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        var fullPath = ResolveScopedPath(repoPath, relativePath);
        if (!File.Exists(fullPath))
        {
            return $"exit=1\nFile not found: {relativePath}";
        }

        var content = await File.ReadAllTextAsync(fullPath, cancellationToken);
        return $"exit=0\n{content}";
    }

    [Description("Replace an exact substring inside a file strictly scoped to the target repository root.")]
    public static async Task<string> ReplaceInRepoFileAsync(
        [Description("Absolute path to the repository root")]
        string repoPath,
        [Description("Repository-relative path of the file to edit")]
        string relativePath,
        [Description("Exact text to replace")] string oldText,
        [Description("Replacement text")] string newText,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(oldText))
        {
            return "exit=1\noldText must not be empty.";
        }

        var fullPath = ResolveScopedPath(repoPath, relativePath);
        if (!File.Exists(fullPath))
        {
            return $"exit=1\nFile not found: {relativePath}";
        }

        var content = await File.ReadAllTextAsync(fullPath, cancellationToken);
        if (!content.Contains(oldText, StringComparison.Ordinal))
        {
            return $"exit=1\nTarget snippet not found in {relativePath}.";
        }

        var updated = content.Replace(oldText, newText, StringComparison.Ordinal);
        await File.WriteAllTextAsync(fullPath, updated, cancellationToken);
        return $"exit=0\nUpdated {relativePath}.";
    }

    [Description("Run dotnet build on a target project or solution to verify compilation.")]
    public static Task<string> RunBuildGateAsync(
        [Description("Absolute path to the repository root")]
        string repoPath,
        [Description("Relative path to .csproj or .slnx")]
        string target,
        CancellationToken cancellationToken = default)
    {
        var (fullRoot, relativeTarget) = ResolveRelativeTarget(repoPath, target);
        return RunProcessAsync(
            "dotnet",
            ["build", relativeTarget, "--nologo"],
            fullRoot,
            cancellationToken);
    }

    [Description("Run dotnet test on a target test project or solution to verify tests.")]
    public static Task<string> RunTestGateAsync(
        [Description("Absolute path to the repository root")]
        string repoPath,
        [Description("Relative path to test .csproj or .slnx")]
        string target,
        CancellationToken cancellationToken = default)
    {
        var (fullRoot, relativeTarget) = ResolveRelativeTarget(repoPath, target);
        return RunProcessAsync(
            "dotnet",
            ["test", relativeTarget, "--no-build", "--nologo"],
            fullRoot,
            cancellationToken);
    }

    private static (string FullRoot, string RelativeTarget) ResolveRelativeTarget(string repoPath, string target)
    {
        var (fullRoot, fullTarget) = ResolveScopedTarget(repoPath, target);
        var relativeTarget = Path.GetRelativePath(fullRoot, fullTarget);
        if (relativeTarget.StartsWith('-'))
        {
            throw new UnauthorizedAccessException(
                $"Target '{target}' must be a relative path inside '{fullRoot}' and must not start with '-'.");
        }

        return (fullRoot, relativeTarget);
    }

    private static string ResolveScopedPath(string repoPath, string relativePath) =>
        ResolveScopedTarget(repoPath, relativePath).FullTarget;

    private static (string FullRoot, string FullTarget) ResolveScopedTarget(string repoPath, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            throw new ArgumentException("Repository root path must be provided.", nameof(repoPath));
        }

        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new UnauthorizedAccessException(
                $"Path '{relativePath}' must be a non-empty relative path inside '{repoPath}'.");
        }

        var fullRoot = Path.GetFullPath(repoPath);
        var rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var fullTarget = Path.GetFullPath(Path.Combine(fullRoot, relativePath));

        if (!fullTarget.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException($"Path '{relativePath}' escapes repository root '{fullRoot}'.");
        }

        return (fullRoot, fullTarget);
    }

    private static async Task<string> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process();
        process.StartInfo = startInfo;

        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start process '{fileName}'.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(s_commandTimeout);
        var effectiveToken = timeoutCts.Token;

        var stdoutTask = process.StandardOutput.ReadToEndAsync(effectiveToken);
        var stderrTask = process.StandardError.ReadToEndAsync(effectiveToken);

        try
        {
            await process.WaitForExitAsync(effectiveToken);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return $"exit={process.ExitCode}\n{stdout}\n{stderr}".Trim();
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited between HasExited and Kill.
        }
    }
}
