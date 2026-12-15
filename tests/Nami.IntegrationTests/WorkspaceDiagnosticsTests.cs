using System.Runtime.CompilerServices;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     The lock that eng/build.sh, eng/test.sh, eng/contracts.sh and eng/typespec.sh start through, and the cleanup it
///     runs before and after them, on a checkout of their own.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class WorkspaceDiagnosticsTests(TestContext context)
{
    [TestCleanup]
    public void Cleanup()
    {
        TestScratch.Cleanup(context);
    }

    [TestMethod]
    public async Task Diagnostics_Cleanup_RemovesReportsAndPreservesSourceAndBuilds()
    {
        var root = Checkout();
        string[] discarded =
        [
            "artifacts/inspection/old/report.sarif", "artifacts/test-results/old/result.trx",
            "artifacts/binlogs/old.binlog", "artifacts/logs/old.log", ".fallout/temp/build.log",
            "artifacts/bin/Nami.IntegrationTests/release/Mock_00000000000000000000000000000000/report.json"
        ];
        string[] preserved =
        [
            "src/Example.cs", "artifacts/bin/Example.dll", "artifacts/obj/project.assets.json",
            "artifacts/publish/nami", ".fallout/parameters.json", ".agents/guide.md",
            "artifacts/bin/Nami.IntegrationTests/release/Nami.IntegrationTests.dll"
        ];
        foreach (var path in discarded.Concat(preserved))
        {
            var full = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, "preserved content", context.CancellationToken);
        }

        var result = await ProcessRunner.RunAsync("python3",
            [Path.Combine(root, "eng/scripts/diagnostics.py"), "clean", root],
            root, context.CancellationToken);
        Assert.AreEqual(0, result.ExitCode, result.Error);
        foreach (var path in discarded) Assert.IsFalse(File.Exists(Path.Combine(root, path)), path);
        foreach (var path in preserved)
        {
            Assert.AreEqual("preserved content",
                await File.ReadAllTextAsync(Path.Combine(root, path), context.CancellationToken), path);
        }
    }

    [TestMethod]
    [DataRow(".")]
    [DataRow("diagnostic-data")]
    public async Task Diagnostics_InternalStorage_IsRejected(string path)
    {
        var root = Checkout();
        var entry = await EntryAsync(root, "entry.sh", "touch started");
        var result = await LockedAsync(root, Path.Combine(root, path), entry);
        Assert.AreEqual(2, result.ExitCode, result.Output + result.Error);
        Assert.Contains("outside the repository", result.Error);
        Assert.IsFalse(File.Exists(Path.Combine(root, "started")));
    }

    [TestMethod]
    public async Task WorkspaceLock_RejectsOverlapAndAllowsNestedEntry()
    {
        var root = Checkout();
        var diagnostics = Path.Combine(TestScratch.Directory(context), "diagnostics");
        var entry = await EntryAsync(root, "entry.sh", "touch started; until [[ -e release ]]; do sleep 0.01; done");
        var running = LockedAsync(root, diagnostics, entry);
        while (!File.Exists(Path.Combine(root, "started")))
        {
            if (running.IsCompleted) Assert.Fail((await running).Output + (await running).Error);
            await Task.Delay(20, context.CancellationToken);
        }

        try
        {
            var overlap = await LockedAsync(root, diagnostics, entry);
            Assert.AreEqual(2, overlap.ExitCode, overlap.Output + overlap.Error);
            Assert.Contains("VERIFICATION BUSY", overlap.Error);
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(root, "release"), "go", context.CancellationToken);
        }

        Assert.AreEqual(0, (await running).ExitCode);
        // The gate holds the lock and starts eng/test.sh, which asks for it again.
        var outer = await EntryAsync(root, "outer.sh",
            "python3 eng/scripts/workspace_lock.py \"$PWD\" \"$PWD/eng/entry.sh\" && touch nested");
        var nested = await LockedAsync(root, diagnostics, outer);
        Assert.AreEqual(0, nested.ExitCode, nested.Output + nested.Error);
        Assert.IsTrue(File.Exists(Path.Combine(root, "nested")));
    }

    /// <summary>A directory with the scripts of the lock, as a checkout has them.</summary>
    private string Checkout()
    {
        var root = Path.Combine(TestScratch.Directory(context), "checkout");
        Directory.CreateDirectory(Path.Combine(root, "eng/scripts"));
        foreach (var file in (string[])["eng/scripts/workspace_lock.py", "eng/scripts/diagnostics.py"])
            File.Copy(Path.Combine(ProcessRunner.RepositoryRoot, file), Path.Combine(root, file));
        return root;
    }

    private async Task<string> EntryAsync(string root, string name, string command)
    {
        var path = Path.Combine(root, "eng", name);
        await File.WriteAllTextAsync(path, "set -euo pipefail\n" + command + "\n", context.CancellationToken);
        return path;
    }

    private Task<ProcessResult> LockedAsync(string root, string diagnostics, string entry) =>
        ProcessRunner.RunAsync("python3", [Path.Combine(root, "eng/scripts/workspace_lock.py"), root, entry],
            Path.GetTempPath(), context.CancellationToken,
            new Dictionary<string, string?> { ["NAMI_DIAGNOSTICS_HOME"] = diagnostics });
}

/// <summary>One scratch directory for a test, which its cleanup removes.</summary>
internal static class TestScratch
{
    private static readonly ConditionalWeakTable<TestContext, DirectoryInfo> s_directories = new();

    internal static string Directory(TestContext context)
    {
        return s_directories.GetValue(context, _ =>
            System.IO.Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("NAMI_DIAGNOSTICS_ROOT")
                                                             ?? Path.GetTempPath(),
                "test-scratch-" + Guid.NewGuid().ToString("N")))).FullName;
    }

    internal static void Cleanup(TestContext context)
    {
        if (!s_directories.TryGetValue(context, out var directory)) return;
        if (directory.Exists) directory.Delete(true);
        s_directories.Remove(context);
    }
}
