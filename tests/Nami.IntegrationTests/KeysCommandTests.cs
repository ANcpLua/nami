using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     <c>nami-mcp keys</c> gives programs their keys. What it must never do: take a key from a program that works, hand out
///     one nami does not take, or show one. A stand-in for nami reads its keys as nami does, only when it is started again.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class KeysCommandTests(TestContext context)
{
    private const string Shared = "a-key-of-two-programs-0001", Reading = "a-reading-key-0001";

    private string Folder => context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory.");

    private string KeyOf(string name) => File.ReadAllText(Path.Combine(Folder, name + "-key")).Trim();

    private string Document => File.ReadAllText(Path.Combine(Folder, "project-keys.json"));

    [TestInitialize]
    public void TwoKeysOneOfThemNobodys()
    {
        File.WriteAllText(Path.Combine(Folder, "project-keys.json"),
            $$"""{"default":[{"key":"{{Shared}}","roles":["ingest"]},{"key":"{{Reading}}","roles":["read"]}]}""");
        File.WriteAllText(Path.Combine(Folder, "read-key"), Reading + "\n");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task AddRotateRevoke_ProgramAlwaysHasAKeyNamiTakes_AndNoKeyIsShown()
    {
        await using var nami = await StandIn.StartAsync(Folder, context.CancellationToken);
        // Left behind by a command that was killed.
        await File.WriteAllTextAsync(Path.Combine(Folder, ".keys.lock"), "999999999", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(Folder, "agy-key.999999999.new"), "half", context.CancellationToken);

        var said = await ChangeAsync(nami, 0, "add", "agy");
        var first = KeyOf("agy");
        Assert.AreEqual(200, await nami.AskAsync(first, context.CancellationToken));

        said += await ChangeAsync(nami, 0, "rotate", "agy");
        var second = KeyOf("agy");
        Assert.AreNotEqual(first, second);
        Assert.AreEqual(200, await nami.AskAsync(second, context.CancellationToken));
        Assert.AreEqual(200, await nami.AskAsync(first, context.CancellationToken), "What still runs with the key before goes on.");

        said += await ChangeAsync(nami, 0, "revoke", Print(first));
        Assert.AreEqual(401, await nami.AskAsync(first, context.CancellationToken));
        Assert.AreEqual(200, await nami.AskAsync(second, context.CancellationToken));
        Assert.AreEqual(403, await nami.AskAsync(Reading, context.CancellationToken), "The reading key is left alone.");

        var log = await File.ReadAllLinesAsync(Path.Combine(Folder, "keys.log"), context.CancellationToken);
        Assert.AreSequenceEqual(
            (string[])[$"@tester [31m|added|agy|{Print(first)}", $"@tester [31m|rotated|agy|{Print(second)} after {Print(first)}", $"@tester [31m|revoked|agy|{Print(first)}"],
            log.Select(static line => string.Join('|', line.Split(" | ")[1..5])).ToArray());
        foreach (var key in (string[])[first, second, Shared, Reading])
            Assert.DoesNotContain(key, said + string.Join('\n', log));
        Assert.AreSequenceEqual((string[])["agy-key", "keys.log", "project-keys.json", "read-key", "started"],
            Directory.GetFiles(Folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray(), "Nothing is left lying about.");
        if (!OperatingSystem.IsWindows())
        {
            foreach (var file in (string[])["agy-key", "project-keys.json", "keys.log"])
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(Folder, file)), file);
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    [DataRow("exit 3", DisplayName = "nami does not start")]
    [DataRow("exit 0", DisplayName = "nami goes on with the keys it had")]
    [DataRow("kill -TERM $PPID", DisplayName = "somebody stops the command")]
    [DataRow("kill -TERM $PPID; sleep 50", DisplayName = "somebody stops it while nami starts")]
    [DataRow("sleep 50; true", DisplayName = "the start command does not return")]
    public async Task Rotate_WhenNamiDoesNotTakeTheNewKey_TheProgramKeepsTheOneItHas(string apply)
    {
        await using var nami = await StandIn.StartAsync(Folder, context.CancellationToken);
        _ = await ChangeAsync(nami, 0, "add", "claude");
        var (key, document) = (KeyOf("claude"), Document);

        _ = await RunAsync(1, ["rotate", "claude", "--apply", apply, "--wait", "1", "--url", nami.Url]);

        Assert.AreEqual(key, KeyOf("claude"));
        Assert.AreEqual(document, Document);
        Assert.AreEqual(200, await nami.AskAsync(key, context.CancellationToken));
        Assert.HasCount(1, await File.ReadAllLinesAsync(Path.Combine(Folder, "keys.log"), context.CancellationToken));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Revoke_KeyAProgramUses_IsRefusedAndNamesTheWayOut()
    {
        await using var nami = await StandIn.StartAsync(Folder, context.CancellationToken);
        _ = await ChangeAsync(nami, 0, "add", "agy");
        var document = Document;

        Assert.Contains("keys rotate agy", await ChangeAsync(nami, 1, "revoke", Print(KeyOf("agy"))));
        Assert.Contains("keys rotate read", await ChangeAsync(nami, 1, "revoke", Print(Reading)));

        Assert.AreEqual(document, Document);
        Assert.AreEqual(200, await nami.AskAsync(KeyOf("agy"), context.CancellationToken));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Change_ThatWouldLoseAKeyOrItsLine_IsRefusedBeforeAnythingHappens()
    {
        await using var nami = await StandIn.StartAsync(Folder, context.CancellationToken);
        _ = await ChangeAsync(nami, 0, "add", "agy");
        var (key, document, elsewhere) = (KeyOf("agy"), Document, Path.Combine(Folder, "elsewhere"));

        // The program reads its key through a link to another folder.
        _ = Directory.CreateDirectory(elsewhere);
        File.Move(Path.Combine(Folder, "agy-key"), Path.Combine(elsewhere, "agy-key"));
        File.CreateSymbolicLink(Path.Combine(Folder, "agy-key"), Path.Combine(elsewhere, "agy-key"));
        Assert.Contains("agy uses this key", await ChangeAsync(nami, 1, "revoke", Print(key)));
        Assert.Contains("is a link", await ChangeAsync(nami, 1, "rotate", "agy"));

        // The folder behind the link is away, as a volume can be, and nobody can say which key it holds.
        Directory.Move(elsewhere, elsewhere + "-away");
        Assert.Contains("cannot be read", await ChangeAsync(nami, 1, "revoke", Print(key)));
        Directory.Move(elsewhere + "-away", elsewhere);

        // The log is a link, so its line would stand somewhere else.
        File.Move(Path.Combine(Folder, "keys.log"), Path.Combine(elsewhere, "keys.log"));
        File.CreateSymbolicLink(Path.Combine(Folder, "keys.log"), Path.Combine(elsewhere, "keys.log"));
        Assert.Contains("keys.log cannot be written", await ChangeAsync(nami, 1, "revoke", Print(Shared)));
        File.Delete(Path.Combine(Folder, "keys.log"));
        Assert.AreEqual(document, Document);

        // A project that stands there twice is one to a JSON parser, and half of its keys would go.
        var twice = document.TrimEnd().TrimEnd('}') + $$""","default":[{"key":"a-loose-key-0001","roles":["ingest"]}]}""";
        await File.WriteAllTextAsync(Path.Combine(Folder, "project-keys.json"), twice, context.CancellationToken);
        Assert.Contains("twice", await ChangeAsync(nami, 1, "add", "claude"));
        Assert.AreEqual(twice, Document);
        Assert.AreEqual(200, await nami.AskAsync(key, context.CancellationToken));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task List_NamesProgramsByFingerprint_AndABrokenDocumentIsNotQuoted()
    {
        // A second name for a key is a link and no program: old callers read the key through it.
        File.CreateSymbolicLink(Path.Combine(Folder, "old-key"), Path.Combine(Folder, "read-key"));
        var listed = await RunAsync(0, ["list"]);
        Assert.AreSequenceEqual((string[])[$"{Print(Shared)}  no program  ingest  default", $"{Print(Reading)}  read  read  default"],
            listed.Split('\n', StringSplitOptions.RemoveEmptyEntries));

        // JavaScript puts a name made of digits first; that is no project that stands there twice.
        await File.WriteAllTextAsync(Path.Combine(Folder, "project-keys.json"),
            $$"""{"default":[{"key":"{{Shared}}","roles":["ingest"]}],"2026":[{"key":"{{Reading}}","roles":["read"]}]}""", context.CancellationToken);
        Assert.Contains("read  read  2026", await RunAsync(0, ["list"]));

        await File.WriteAllTextAsync(Path.Combine(Folder, "project-keys.json"), $"{{\"default\":[{{\"key\":\"{Shared}\" oops", context.CancellationToken);
        Assert.DoesNotContain(Shared, await RunAsync(1, ["list"]));
    }

    private static string Print(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8];

    private Task<string> ChangeAsync(StandIn nami, int exitCode, string action, string subject) =>
        RunAsync(exitCode, [action, subject, "--apply", nami.Apply, "--url", nami.Url, "--by", "@tester\u001b[31m"]);

    private async Task<string> RunAsync(int exitCode, string[] arguments)
    {
        var result = await ProcessRunner.RunAsync("bun",
            [Path.Combine(ProcessRunner.RepositoryRoot, "src/nami.mcp/src/cli.ts"), "keys", .. arguments, "--dir", Folder],
            ProcessRunner.RepositoryRoot, context.CancellationToken,
            // Either would show the keys, if the command asked nami with Bun's fetch.
            new Dictionary<string, string?> { ["BUN_CONFIG_VERBOSE_FETCH"] = "1", ["http_proxy"] = "http://127.0.0.1:9", ["NO_PROXY"] = null, ["no_proxy"] = null });
        Assert.AreEqual(exitCode, result.ExitCode, result.Output + result.Error);
        return result.Output + result.Error;
    }

    /// <summary>Answers an export by its key alone. It reads the keys when its start file changes, as a restart would.</summary>
    private sealed class StandIn(WebApplication application, string started) : IAsyncDisposable
    {
        private static readonly HttpClient Client = new();

        public string Url => application.Urls.Single();

        public string Apply => $"echo started >> \"{started}\"";

        public static async Task<StandIn> StartAsync(string folder, CancellationToken cancellationToken)
        {
            var started = Path.Combine(folder, "started");
            await File.WriteAllTextAsync(started, "", cancellationToken);
            var application = LoopbackHost.CreateBuilder().Build();
            application.Urls.Add("http://127.0.0.1:0");
            var (length, roles) = (-1L, new Dictionary<string, string>());
            var gate = new Lock();
            _ = application.MapPost("/v1/logs", (HttpRequest request) =>
            {
                lock (gate)
                {
                    if (new FileInfo(started).Length is var now && now != length)
                    {
                        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "project-keys.json")));
                        roles = document.RootElement.EnumerateObject().SelectMany(static project => project.Value.EnumerateArray())
                            .ToDictionary(static key => key.GetProperty("key").GetString()!, static key => key.GetProperty("roles")[0].GetString()!);
                        length = now;
                    }

                    return Results.StatusCode(!roles.TryGetValue(request.Headers["x-otlp-api-key"].ToString(), out var role) ? 401 : role == "ingest" ? 200 : 403);
                }
            });
            return await application.StartOwnedAsync(() => new StandIn(application, started), cancellationToken);
        }

        public async Task<int> AskAsync(string key, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Url + "/v1/logs");
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            request.Headers.Add("x-otlp-api-key", key);
            using var answer = await Client.SendAsync(request, cancellationToken);
            return (int)answer.StatusCode;
        }

        public ValueTask DisposeAsync() => application.StopAndDisposeAsync(CancellationToken.None);
    }
}
