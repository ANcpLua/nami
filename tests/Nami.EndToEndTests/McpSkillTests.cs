using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Nami.Tests.Infrastructure;

namespace Nami.EndToEndTests;

/// <summary>
///     The investigation playbook travels with the tools it describes: the AOT-compiled host serves
///     <c>skills/nami-debug/SKILL.md</c> through the MCP Skills extension (<c>io.modelcontextprotocol/skills</c>,
///     SEP-2640), compiled into the binary by <c>src/nami.mcp/src/skills.ts</c>. A client sees what the repository holds,
///     byte for byte, over both transports.
/// </summary>
[TestClass]
[TestCategory("EndToEnd")]
public sealed class McpSkillTests(TestContext context)
{
    private const string SkillUri = "skill://nami-debug/SKILL.md";

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    [DataRow(false, DisplayName = "HTTP MCP skill nami-debug")]
    [DataRow(true, DisplayName = "stdio MCP skill nami-debug")]
    public async Task SkillsList_OverHttpAndStdio_ServesNamiDebugAsTheRepositoryFile(bool stdio)
    {
        var file = await File.ReadAllBytesAsync(
            Path.Combine(ProcessRunner.RepositoryRoot, "skills", "nami-debug", "SKILL.md"), context.CancellationToken);
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, stdio,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);

        var extensions = host.Client.ServerCapabilities.Extensions;
        Assert.IsNotNull(extensions, "The host declares no MCP extensions.");
        Assert.IsTrue(extensions.ContainsKey("io.modelcontextprotocol/skills"),
            "The host does not declare the skills extension: " + string.Join(", ", extensions.Keys));

        var response = await host.Client.SendRequestAsync(new JsonRpcRequest { Method = "skills/list" },
            context.CancellationToken);
        var listed = response.Result?["skills"]?.AsArray() ?? throw new InvalidOperationException(
            "skills/list returned no skills array: " + response.Result?.ToJsonString());
        var skill = Assert.ContainsSingle(listed) ?? throw new InvalidOperationException("Null skill entry");
        Assert.AreEqual(SkillUri, (string?)skill["uri"]);
        Assert.AreEqual("nami-debug", (string?)skill["frontmatter"]?["name"]);
        var resources = skill["resources"]?.AsArray() ?? throw new InvalidOperationException(
            "The skill lists no resources: " + skill.ToJsonString());
        var resource = Assert.ContainsSingle(resources) ?? throw new InvalidOperationException("Null resource entry");
        Assert.AreEqual(SkillUri, (string?)resource["uri"]);
        Assert.AreEqual(file.Length, (int?)resource["size"]);
        Assert.AreEqual("sha256:" + Convert.ToHexStringLower(SHA256.HashData(file)), (string?)resource["digest"]);

        var read = await host.Client.ReadResourceAsync(SkillUri, cancellationToken: context.CancellationToken);
        var contents = Assert.IsExactInstanceOfType<TextResourceContents>(Assert.ContainsSingle(read.Contents));
        Assert.AreSequenceEqual(file, Encoding.UTF8.GetBytes(contents.Text));
    }
}
