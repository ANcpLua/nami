using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
public sealed class BuildDiagnosticsTests(TestContext context)
{
    private const string ValidReport =
        """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"InspectCode"}},"invocations":[{"executionSuccessful":true}],"results":[]}]}""";

    private string Temporary => InspectionFixture.Temporary(context);

    [TestCleanup]
    public void Cleanup()
    {
        InspectionFixture.Cleanup(context);
    }

    private async Task<ProcessResult> ReportAsync(string? report = ValidReport, string log = "", int exitCode = 0)
    {
        var reportPath = Path.Combine(Temporary, "report.sarif");
        var logPath = Path.Combine(Temporary, "tool.log");
        if (report is not null) await File.WriteAllTextAsync(reportPath, report, context.CancellationToken);
        await File.WriteAllTextAsync(logPath, log, context.CancellationToken);
        return await ProcessRunner.RunAsync("python3",
            [
                Path.Combine(ProcessRunner.RepositoryRoot, "eng/scripts/inspect_report.py"), reportPath, logPath,
                exitCode.ToString(CultureInfo.InvariantCulture)
            ],
            Temporary, context.CancellationToken);
    }

    [TestMethod]
    public async Task InspectReport_EmptySuccessfulInvocation_IsClean()
    {
        var result = await ReportAsync();
        Assert.AreEqual(0, result.ExitCode, result.Error);
        Assert.Contains("INSPECTCODE CLEAN: total=0", result.Output);
    }

    [TestMethod]
    public async Task InspectReport_Warning_ShowsRuleLocationAndFails()
    {
        var document = JsonNode.Parse(ValidReport)!;
        document["runs"]![0]!["results"] = JsonNode.Parse(
            """[{"ruleId":"MSTEST0052","level":"warning","message":{"text":"Remove DynamicDataSourceType"},"locations":[{"physicalLocation":{"artifactLocation":{"uri":"tests/HostTransportTests.cs"},"region":{"startLine":97,"startColumn":6}}}]}]""");
        var result = await ReportAsync(document.ToJsonString());
        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("WARNING MSTEST0052 x1 tests/HostTransportTests.cs:97:6: Remove DynamicDataSourceType",
            result.Output);
        Assert.Contains("total=1 errors=0 warnings=1 notes=0", result.Output);
    }

    [TestMethod]
    public async Task InspectReport_Note_IsAVisibleFinding()
    {
        var document = JsonNode.Parse(ValidReport)!;
        document["runs"]![0]!["results"] =
            JsonNode.Parse("""[{"ruleId":"UnusedMember.Global","level":"note","message":{"text":"Unused member"}}]""");
        var result = await ReportAsync(document.ToJsonString());
        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("INSPECTCODE FINDINGS", result.Output);
        Assert.Contains("notes=1", result.Output);
    }

    [TestMethod]
    public async Task InspectReport_RoslynLoadFailure_RejectsSuccessfulReport()
    {
        var result =
            await ReportAsync(
                log: "Roslyn error AssemblyLoading: missing Microsoft.CodeAnalysis.Features.ExternalAccess\n");
        Assert.AreEqual(2, result.ExitCode);
        Assert.Contains("TOOL ERROR: Roslyn error AssemblyLoading", result.Output);
        Assert.Contains("INSPECTCODE FAILED", result.Output);
    }

    [TestMethod]
    public async Task InspectReport_SourceGeneratorFailure_IsIncomplete()
    {
        var result = await ReportAsync(log: "Warning: Roslyn Source Generator error from RegexGenerator\n");
        Assert.AreEqual(2, result.ExitCode);
        Assert.Contains("TOOL ERROR: Warning: Roslyn Source Generator error", result.Output);
    }

    [TestMethod]
    public async Task InspectReport_FailedInvocation_IsNotClean()
    {
        var result = await ReportAsync(ValidReport.Replace("true", "false", StringComparison.Ordinal));
        Assert.AreEqual(2, result.ExitCode);
        Assert.Contains("successful analysis invocation", result.Output);
    }

    [TestMethod]
    public async Task InspectReport_MissingReport_IsNotSuccessful()
    {
        var result = await ReportAsync(null);
        Assert.AreEqual(2, result.ExitCode);
        Assert.Contains("Invalid or missing report", result.Output);
    }

    [TestMethod]
    public async Task InspectReport_NonzeroToolExit_IsPreserved()
    {
        var result = await ReportAsync(exitCode: 37);
        Assert.AreEqual(37, result.ExitCode);
        Assert.Contains("TOOL EXIT: 37", result.Output);
    }

    private async Task<ProcessResult> QuietAsync(string command)
    {
        var name = "diagnostics-regression-" + Guid.NewGuid().ToString("N");
        var result = await ProcessRunner.RunAsync("bash",
            [Path.Combine(ProcessRunner.RepositoryRoot, "eng/scripts/quiet.sh"), name, "--", "bash", "-c", command],
            Temporary, context.CancellationToken, new Dictionary<string, string?>
            {
                ["NAMI_VERBOSE"] = "0", ["NAMI_DIAGNOSTICS_ROOT"] = Path.Combine(Temporary, "diagnostics")
            });
        File.Delete(Path.Combine(Temporary, "diagnostics/build/current", name + ".log"));
        return result;
    }

    // The verdict is the last line. What it counts is listed directly above it, a repeated line once, so a reader
    // of the end of the output sees both and nothing has to be looked up elsewhere. A line that
    // eng/accepted-warnings.json does not accept fails the run, also when its command exited with 0.
    private static void AssertFailListing(ProcessResult result, string warningOrError)
    {
        Assert.AreEqual(1, result.ExitCode);
        var lines = result.Output.TrimEnd().Split('\n');
        Assert.MatchesRegex(@"^1 warning or error line in the output of diagnostics-regression-[0-9a-f]{32} \(", lines[^3]);
        Assert.AreEqual("  " + warningOrError, lines[^2]);
        Assert.MatchesRegex(
            @"^FAIL diagnostics-regression-[0-9a-f]{32} in \d+s \(exit 1: 1 warning or error line, listed above\); status: mise diagnostics$",
            lines[^1]);
        Assert.HasCount(1, lines.Where(line => line.Contains(warningOrError, StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task QuietOutput_SuccessfulBuildWarning_IsListedOnceAboveTheFailThatCountsIt()
    {
        const string Warning = "tests/HostTransportTests.cs(97,6): warning MSTEST0052: Remove DynamicDataSourceType";
        AssertFailListing(await QuietAsync($"printf '{Warning}\\n{Warning}\\n'"), Warning);
    }

    // The entries of the one file that accepts a line, and for each the line ILC prints for it: the assembly's
    // file in the folder NuGet gives that version of the package, the code and the assembly's name.
    private static (string Line, string Package, string Version, string Reason)[] AcceptedLines(string? version = null)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(ProcessRunner.RepositoryRoot, "eng/accepted-warnings.json")));
        return [.. document.RootElement.GetProperty("accepted").EnumerateArray().Select(entry =>
        {
            var (code, assembly, package) = (entry.GetProperty("code").GetString(),
                entry.GetProperty("assembly").GetString(), entry.GetProperty("package").GetString()!);
            var folder = version ?? entry.GetProperty("version").GetString();
            return ($"/home/runner/.nuget/packages/{package.ToLowerInvariant()}/{folder}/lib/net10.0/{assembly}.dll : " +
                    $"warning {code}: Assembly '{assembly}' produced warnings. [/home/runner/work/nami/src/nami/nami.csproj]",
                package, entry.GetProperty("version").GetString()!, entry.GetProperty("reason").GetString()!);
        })];
    }

    [TestMethod]
    public async Task QuietOutput_AcceptedPackageWarning_IsListedWithItsReasonAboveThePass()
    {
        var accepted = AcceptedLines();
        Assert.IsNotEmpty(accepted);
        foreach (var (line, package, version, reason) in accepted)
        {
            var result = await QuietAsync($"printf '%s\\n' \"{line}\" \"{line}\"");
            Assert.AreEqual(0, result.ExitCode, result.Output);
            var lines = result.Output.TrimEnd().Split('\n');
            Assert.MatchesRegex(
                @"^1 accepted warning or error line in the output of diagnostics-regression-[0-9a-f]{32} \(eng/accepted-warnings\.json\):$",
                lines[^4]);
            Assert.AreEqual("  " + line, lines[^3]);
            Assert.AreEqual($"    accepted for {package} {version}: {reason}", lines[^2]);
            Assert.MatchesRegex(
                @"^PASS diagnostics-regression-[0-9a-f]{32} in \d+s; 1 accepted warning or error line, listed above$",
                lines[^1]);
        }
    }

    [TestMethod]
    public async Task QuietOutput_AcceptedWarningUnderAnotherPackageVersion_CountsAgain()
    {
        foreach (var (line, _, _, _) in AcceptedLines("999.0.0"))
        {
            var result = await QuietAsync($"printf '%s\\n' \"{line}\"");
            AssertFailListing(result, line);
            Assert.DoesNotContain("accepted", result.Output);
        }
    }

    [TestMethod]
    public async Task QuietOutput_RunWithoutWarnings_PassesPlainly()
    {
        var result = await QuietAsync("echo built");
        Assert.AreEqual(0, result.ExitCode);
        Assert.MatchesRegex(@"^PASS diagnostics-regression-[0-9a-f]{32} in \d+s$", result.Output.TrimEnd().Split('\n')[^1]);
        Assert.DoesNotContain("warning or error line", result.Output);
    }

    [TestMethod]
    public async Task QuietOutput_FailedCommand_PreservesExitAndError()
    {
        var result = await QuietAsync("printf 'project.csproj : error MSB4019: Missing import\\n'; exit 23");
        Assert.AreEqual(23, result.ExitCode);
        Assert.Contains("error MSB4019: Missing import", result.Output);
        Assert.Contains("FAIL diagnostics-regression", result.Output);
    }

    [TestMethod]
    public async Task QuietOutput_UncodedToolError_IsListedOnceAboveTheFailThatCountsIt()
    {
        // The step's header in the log repeats this command, with the words "error:" in it; it is not counted.
        AssertFailListing(await QuietAsync("printf '12:34:56 [DBG]   xcode-select: error: tool requires Xcode\\n'"),
            "xcode-select: error: tool requires Xcode");
    }

    [TestMethod]
    public async Task QuietOutput_RiderInspection_IsListedOnceAboveTheFailThatCountsIt()
    {
        // ref warnings --gate prints a Rider inspection with its id, which has no digits and in some a dot. These are
        // RefTrace 0.17.1's lines for a finding planted in the gate's Warnings step on 2026-12-10, where Fallout
        // printed each twice: with its time and level, and indented in the failed step's output.
        const string Source = "  [Rider only; ReSharper inspection (Rider's own engine; dotnet build never runs it)]";
        string[] findings =
        [
            "tests/Nami.Tests/PlantedFinding.cs:8: warning CollectionNeverQueried.Local: Content of collection 'seen' " +
            "is only updated but never used" + Source,
            "tests/Nami.Tests/PlantedFinding.cs:9: warning UsingStatementResourceInitialization: Initialize object " +
            "properties inside the 'using' statement to ensure that the object is disposed if an exception is thrown " +
            "during initialization" + Source
        ];
        foreach (var finding in findings)
            AssertFailListing(
                await QuietAsync($"printf '%s\\n' \"05:02:45 [DBG] {finding}\" 'FAIL  0 errors, 1 warning' \"   {finding}\""),
                finding);
    }

    [TestMethod]
    public async Task QuietOutput_TypeSpecDiagnostic_IsListedOnceAboveTheFailThatCountsIt()
    {
        // The TypeSpec compiler prints a finding with a code in lower case: after the file's name with line and
        // column, or at the line's start when the finding has no place. These are the lines of the pinned compiler
        // 1.19.0, seen on 2026-12-10: the first three for findings planted in contracts/main.tsp (the second is a
        // warning that `tsp compile --warn-as-error` prints as an error, the third a linter's warning without that
        // switch), the fourth for an entry file that does not exist, with a CI checkout's path. The gate's
        // VerifyContracts step printed such a line twice: with Fallout's time and level, and indented in the
        // failed step's output.
        string[] findings =
        [
            "main.tsp:40:10 - error invalid-ref: Unknown identifier MissingType",
            "main.tsp:42:10 - error deprecated: Deprecated: planted",
            "main.tsp:39:1 - warning @typespec/compiler/unused-using: 'using TypeSpec.Http' is declared but never " +
            "used.",
            "error file-not-found: File /home/runner/work/nami/nami/contracts/nosuch.tsp not found."
        ];
        foreach (var finding in findings)
            AssertFailListing(
                await QuietAsync($"printf '%s\\n' \"05:31:46 [DBG]   {finding}\" 'Found 1 error.' \"     {finding}\""),
                finding);
    }

    [TestMethod]
    public async Task QuietOutput_SentenceWithErrorOrWarning_PassesPlainly()
    {
        // An inspection id or a TypeSpec code has no digit to tell it from a word, so a sentence must not read as a
        // finding: one lower-case word at the line's start is no code, and a time is no file.
        var result = await QuietAsync(
            "printf '%s\\n' 'Error messages:' 'error messages: none' 'Warning Summary: 0 of 3' 'FAIL  0 errors, 2 warnings' " +
            "'Diagnostics were reported during compilation:' 'Found 1 error.' 'error deprecated: one word' " +
            "'12:30:45 - error handling: done'");
        Assert.AreEqual(0, result.ExitCode, result.Output);
        Assert.MatchesRegex(@"^PASS diagnostics-regression-[0-9a-f]{32} in \d+s$", result.Output.TrimEnd().Split('\n')[^1]);
        Assert.DoesNotContain("warning or error line", result.Output);
    }

    [TestMethod]
    public async Task InspectWrapper_ForeignDirectory_DoesNotReusePreviousReport()
    {
        var fixture = await InspectionFixture.CreateAsync(context);
        var first = await fixture.RunAsync([]);
        Assert.AreEqual(0, first.ExitCode, first.Output + first.Error);
        var firstRun = fixture.LatestRun();
        fixture.Environment["FAKE_OMIT_REPORT"] = "1";
        var second = await fixture.RunAsync(["--no-build"]);
        Assert.AreEqual(2, second.ExitCode, second.Output + second.Error);
        Assert.Contains("INSPECT ANALYSIS_FAILED", second.Output);
        Assert.AreEqual(firstRun, fixture.LatestRun());
        Assert.IsFalse(File.Exists(Path.Combine(firstRun, "inspectcode.sarif")));
    }

    [TestMethod]
    public async Task TestEntry_IgnoredMtpExitCodes_IsRefused()
    {
        var result = await ProcessRunner.RunAsync("bash",
            [Path.Combine(ProcessRunner.RepositoryRoot, "eng/test.sh"), "--suite", "Unit", "--no-build"],
            Temporary, context.CancellationToken,
            new Dictionary<string, string?> { ["TESTINGPLATFORM_EXITCODE_IGNORE"] = "2;8" });
        Assert.AreEqual(10, result.ExitCode, result.Output + result.Error);
        Assert.Contains("TESTINGPLATFORM_EXITCODE_IGNORE", result.Error);
    }

    private async Task<ProcessResult> RunWithRestoreStateAsync(bool includeImports, bool completePackage)
    {
        var root = Path.Combine(Temporary, "checkout");
        var extensions = Path.Combine(root, "obj");
        var packageRoot = Path.Combine(root, "packages");
        var package = Path.Combine(packageRoot, "example", "1.0");
        var assembly = Path.Combine(root, "Nami.UnitTests.dll");
        Directory.CreateDirectory(Path.Combine(root, "eng"));
        Directory.CreateDirectory(extensions);
        Directory.CreateDirectory(package);
        File.Copy(Path.Combine(ProcessRunner.RepositoryRoot, "eng/test-suites.json"),
            Path.Combine(root, "eng/test-suites.json"));
        await File.WriteAllTextAsync(assembly, "fixture", context.CancellationToken);
        if (includeImports)
        {
            await File.WriteAllTextAsync(Path.Combine(extensions, "Nami.UnitTests.csproj.nuget.g.props"), "<Project />",
                context.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(extensions, "Nami.UnitTests.csproj.nuget.g.targets"),
                "<Project />", context.CancellationToken);
        }

        if (completePackage)
            await File.WriteAllTextAsync(Path.Combine(package, "example.nuspec"), "fixture", context.CancellationToken);
        var assets = new JsonObject
        {
            ["packageFolders"] = new JsonObject { [packageRoot] = new JsonObject() },
            ["libraries"] = new JsonObject
            {
                ["Example/1.0"] = new JsonObject
                {
                    ["type"] = "package", ["path"] = "example/1.0", ["files"] = new JsonArray("example.nuspec")
                }
            }
        };
        var assetsPath = Path.Combine(extensions, "project.assets.json");
        await File.WriteAllTextAsync(assetsPath, assets.ToJsonString(), context.CancellationToken);
        var evaluation = new JsonObject
        {
            ["Properties"] = new JsonObject
            {
                ["IsTestingPlatformApplication"] = "true", ["TargetPath"] = assembly,
                ["ProjectAssetsFile"] = assetsPath, ["MSBuildProjectExtensionsPath"] = extensions
            }
        };
        var dotnet = Path.Combine(root, "dotnet");
        await File.WriteAllTextAsync(dotnet, $$"""
                                               #!/bin/sh
                                               [ "$1" = "msbuild" ] || { echo 'Unexpected test discovery' >&2; exit 99; }
                                               cat <<'NAMI_PROPERTIES'
                                               {{evaluation.ToJsonString()}}
                                               NAMI_PROPERTIES
                                               """, context.CancellationToken);
        File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return await ProcessRunner.RunAsync("python3",
            [
                Path.Combine(ProcessRunner.RepositoryRoot, "eng/scripts/run_tests.py"), "--root", root, "--dotnet",
                dotnet,
                "--suite", "Unit", "--no-build"
            ], Temporary, context.CancellationToken,
            new Dictionary<string, string?> { ["NAMI_DIAGNOSTICS_HOME"] = Path.Combine(Temporary, "diagnostics") });
    }

    [TestMethod]
    public async Task TestEntry_MissingNuGetImports_IsExplicitSetupFailure()
    {
        var result = await RunWithRestoreStateAsync(false, true);
        Assert.AreEqual(10, result.ExitCode, result.Output + result.Error);
        Assert.Contains("Missing restore/build state", result.Error);
        Assert.Contains("Nami.UnitTests.csproj.nuget.g.props", result.Error);
        Assert.DoesNotContain("Unexpected test discovery", result.Error);
    }

    [TestMethod]
    public async Task TestEntry_IncompleteGlobalPackages_IsExplicitSetupFailure()
    {
        var result = await RunWithRestoreStateAsync(true, false);
        Assert.AreEqual(10, result.ExitCode, result.Output + result.Error);
        Assert.Contains("Global package Example/1.0 is incomplete", result.Error);
        Assert.Contains("example.nuspec", result.Error);
        Assert.DoesNotContain("Unexpected test discovery", result.Error);
    }

    [TestMethod]
    public async Task TestEntry_EmptySelection_PreservesMinimumFailure()
    {
        var result = await ProcessRunner.RunAsync("bash",
            [
                Path.Combine(ProcessRunner.RepositoryRoot, "eng/test.sh"), "--suite", "Integration", "--no-build",
                "--filter", "FullyQualifiedName~Nami.NoSuchCase"
            ],
            Temporary, context.CancellationToken);
        Assert.AreEqual(9, result.ExitCode, result.Output + result.Error);
        Assert.Contains("minimum", result.Output.ToLowerInvariant());
    }

    [TestMethod]
    public async Task TestStatus_DiagnosticEvents_NamesUnfinishedCase()
    {
        await File.WriteAllTextAsync(Path.Combine(Temporary, "progress.diag"),
            "mstest-trace INFORMATION Executing test FinishedCase\nmstest-trace INFORMATION Executed test FinishedCase\nmstest-trace INFORMATION Executing test PendingCase\n",
            context.CancellationToken);
        var result = await ProcessRunner.RunAsync("bash",
            [Path.Combine(ProcessRunner.RepositoryRoot, "eng/test.sh"), "--status", Temporary],
            Temporary, context.CancellationToken);
        Assert.AreEqual(0, result.ExitCode, result.Error);
        Assert.Contains("completed=1 pending=PendingCase", result.Output);
    }
}
