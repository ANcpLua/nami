using System.Text;
using System.Text.RegularExpressions;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     Decision 0004: nami serves Claude only and never reads or sets a variable whose name starts with <c>ANT_</c>.
///     No file that git tracks, or would track once added, names one: code, scripts, workflows, configuration,
///     fixtures and prose alike. The two files that state the rule are exempt.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed partial class AntVariableNameTests(TestContext context)
{
    private static readonly string[] s_stateTheRule =
    [
        "docs/decisions/0004-nami-serves-claude-only.md",
        "tests/Nami.IntegrationTests/AntVariableNameTests.cs"
    ];

    // The prefix at the start of a name only: OTEL_LOG_ASSISTANT_RESPONSES holds the four characters inside a word.
    [GeneratedRegex(@"(?<![A-Za-z0-9_])ANT_\w*")]
    private static partial Regex Prefixed();

    [TestMethod]
    public async Task RepositoryFiles_TrackedOrNew_NameNoAntVariable()
    {
        var listed = await ProcessRunner.RunAsync("git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard"],
            ProcessRunner.RepositoryRoot, context.CancellationToken);
        Assert.AreEqual(0, listed.ExitCode, listed.Output + listed.Error);
        var files = listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Assert.IsGreaterThan(100, files.Length, "git listed almost no files, so the scan proves nothing");

        var found = new List<string>();
        foreach (var file in files.Except(s_stateTheRule, StringComparer.Ordinal))
        {
            var path = Path.Combine(ProcessRunner.RepositoryRoot, file);
            if (!File.Exists(path)) continue; // tracked, but deleted in the working tree
            var bytes = await File.ReadAllBytesAsync(path, context.CancellationToken);
            if (bytes.AsSpan(0, Math.Min(bytes.Length, 8000)).Contains((byte)0)) continue; // binary, as git tells it
            found.AddRange(Prefixed().Matches(Encoding.UTF8.GetString(bytes)).Select(match => file + ": " + match.Value));
        }

        Assert.IsEmpty(found, string.Join(Environment.NewLine, found));
    }
}
