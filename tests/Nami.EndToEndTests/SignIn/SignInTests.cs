using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using Nami.Tests.Infrastructure;

namespace Nami.EndToEndTests.SignIn;

/// <summary>
///     nami's own sign-in (docs/specs/sign-in.md) against the published host: Claude's whole path, and what is refused
///     on it. Nothing here reaches into nami; the document server and the clock-bound rules have their own seams
///     (<see cref="ClaudeSite" />, SignInClockTests).
/// </summary>
[TestClass]
[TestCategory("EndToEnd")]
public sealed class SignInTests(TestContext context)
{
    // Not secrets: the keys of the two projects these tests configure.
    private const string AlphaIngest = "fake-alpha-ingest-key-0123456789abcdef";
    private const string AlphaRead = "fake-alpha-read-key-0123456789abcdef";
    private const string BetaIngest = "fake-beta-ingest-key-0123456789abcdef";
    private const string BetaRead = "fake-beta-read-key-0123456789abcdef";
    private const string Public = "https://nami.example";

    private const string Keys =
        $$"""{"alpha":[{"key":"{{AlphaIngest}}","roles":["ingest"]},{"key":"{{AlphaRead}}","roles":["read"]}],"beta":[{"key":"{{BetaIngest}}","roles":["ingest"]},{"key":"{{BetaRead}}","roles":["read"]}]}""";

    private static readonly string[] s_ownPaths =
        ["/authorize", "/token", "/register", "/revoke", "/.well-known/oauth-protected-resource/mcp", "/.well-known/oauth-authorization-server"];

    private string Directory => context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
    private string StoreFile => Path.Combine(Directory, "nami.duckdb.sign-in");

    /// <summary>A host with the sign-in on, at <see cref="Public" /> unless told otherwise; null leaves the address to nami.</summary>
    private async Task<(McpHarness Host, SignInSteps Steps)> StartAsync(string? publicUrl = Public, string keys = Keys,
        string readKey = AlphaRead, Dictionary<string, string?>? environment = null, string? directory = null)
    {
        environment ??= [];
        environment["NAMI_SIGN_IN"] = "on";
        environment["NAMI_PUBLIC_URL"] = publicUrl;
        var host = await McpHarness.StartAsync(TestData.HostBinary, false, directory ?? Directory, context.CancellationToken, keys, readKey, environment);
        return (host, new SignInSteps(host, publicUrl ?? $"http://127.0.0.1:{host.HttpPort}", context.CancellationToken));
    }

    private static void AssertRefused(Answered answer, string error, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        Assert.AreEqual(status, answer.Status, answer.Body);
        Assert.AreEqual(error, answer.Error);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Off_TheDefault_NothingOfTheSignInIsThere()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false, Directory, context.CancellationToken, Keys, AlphaRead,
            new Dictionary<string, string?> { ["NAMI_SIGN_IN"] = null });
        using var steps = new SignInSteps(host, $"http://127.0.0.1:{host.HttpPort}", context.CancellationToken);
        foreach (var path in s_ownPaths)
        {
            Assert.AreEqual(HttpStatusCode.NotFound, (await steps.GetAsync(path)).Status, path);
            Assert.AreEqual(HttpStatusCode.NotFound, (await steps.PostAsync(path)).Status, path);
        }

        var refused = await steps.McpAsync("nami_access_0123456789012345678901.0123456789012345678901234567890123456789012");
        Assert.AreEqual(HttpStatusCode.Unauthorized, refused.Status);
        Assert.AreEqual("x-otlp-api-key realm=\"nami\"", refused.Headers.WwwAuthenticate.Single().ToString());
        Assert.IsFalse(File.Exists(StoreFile), "Off, nami makes no store for sign-ins.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    [DataRow("yes", "ApiKey", Keys, "NAMI_SIGN_IN must be on or off", ArgumentsDisplayName = "A value that is neither on nor off")]
    [DataRow("on", "Unsecured", Keys, "needs NAMI_OTLP_AUTH_MODE=ApiKey", ArgumentsDisplayName = "No keys asked at all")]
    [DataRow("on", "ApiKey", """{"alpha":[{"key":"fake-alpha-ingest-key-0123456789abcdef","roles":["ingest"]}]}""", "needs a key with the role read",
        ArgumentsDisplayName = "No read key")]
    [DataRow("on", "ApiKey", """{"alpha":[{"key":"fake-short-read-key-0123456789","roles":["read"]}]}""", "at least 32 characters; project 'alpha'",
        ArgumentsDisplayName = "A read key short enough to be guessed")]
    public async Task Start_WithoutWhatTheSignInNeeds_RefusedInOneLine(string signIn, string mode, string keys, string reason)
    {
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
        {
            await using var host = await McpHarness.StartAsync(TestData.HostBinary, false, Directory, context.CancellationToken, keys, AlphaRead,
                new Dictionary<string, string?> { ["NAMI_SIGN_IN"] = signIn, ["NAMI_OTLP_AUTH_MODE"] = mode });
        });
        Assert.Contains(reason, failure.Message);
        Assert.DoesNotContain("fake-short-read-key", failure.Message, "A refusal never repeats a key.");
        Assert.HasCount(1, failure.Message.Trim().Split('\n'));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Start_WithADamagedStoreOfSignIns_RefusedInOneLineThatNamesTheFile()
    {
        await File.WriteAllTextAsync(StoreFile, new string('x', 4096), context.CancellationToken);
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await StartAsync());
        Assert.Contains($"{StoreFile} cannot be opened (", failure.Message);
        Assert.HasCount(1, failure.Message.Trim().Split('\n'));
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Discovery_FromThe401ToBothDocuments_NamesThisCopyOnly()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var refused = await steps.McpAsync(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, refused.Status);
        var challenge = refused.Headers.WwwAuthenticate.Single();
        Assert.AreEqual("Bearer", challenge.Scheme);
        Assert.Contains($"resource_metadata=\"{Public}/.well-known/oauth-protected-resource/mcp\"", challenge.Parameter!);
        Assert.Contains("scope=\"read\"", challenge.Parameter!);

        var resource = (await steps.GetAsync("/.well-known/oauth-protected-resource/mcp")).Json;
        Assert.AreEqual(Public + "/mcp", resource.GetProperty("resource").GetString());
        Assert.AreEqual(Public, Assert.ContainsSingle(resource.GetProperty("authorization_servers").EnumerateArray()).GetString());

        var server = (await steps.GetAsync("/.well-known/oauth-authorization-server")).Json;
        Assert.AreEqual(Public, server.GetProperty("issuer").GetString(), "Clients compare the issuer character by character.");
        foreach (var (name, path) in ((string, string)[])[("authorization_endpoint", "/authorize"), ("token_endpoint", "/token"),
                     ("registration_endpoint", "/register"), ("revocation_endpoint", "/revoke")])
            Assert.AreEqual(Public + path, server.GetProperty(name).GetString());
        Assert.AreEqual("S256", Assert.ContainsSingle(server.GetProperty("code_challenge_methods_supported").EnumerateArray()).GetString());
        // Claude takes its metadata document only when both of these are there (its connector pages, 2026-12-22).
        Assert.IsTrue(server.GetProperty("client_id_metadata_document_supported").GetBoolean());
        Assert.AreEqual("none", Assert.ContainsSingle(server.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray()).GetString());
        Assert.IsTrue(server.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());

        // The documents say the configured address, whatever name the request came under; a foreign name is refused.
        var byLoopback = await steps.SendAsync(HttpMethod.Get, "/.well-known/oauth-authorization-server", null, ("Host", "localhost"));
        Assert.AreEqual(Public, byLoopback.Json.GetProperty("issuer").GetString());
        foreach (var path in s_ownPaths)
            Assert.AreEqual(HttpStatusCode.Forbidden, (await steps.SendAsync(HttpMethod.Get, path, null, ("Host", "evil.example"))).Status, path);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    [DataRow(false, ArgumentsDisplayName = "By dynamic registration")]
    [DataRow(true, ArgumentsDisplayName = "By its metadata document")]
    public async Task McpClient_SignsInByItself_AndReadsTheProjectOfTheKey(bool byDocument)
    {
        // The client is the .NET MCP SDK with its own OAuth code: discovery, client identity, PKCE, state, issuer and
        // token exchange are its, not this test's. nami names itself by its loopback address, as a local copy does.
        await using var site = new ClaudeSite(Path.Combine(Directory, "site"));
        var (host, steps) = await StartAsync(null, environment: site.Environment);
        await using var _ = host;
        using var __ = steps;
        await SendSpanAsync(host, "alpha", AlphaIngest);
        await SendSpanAsync(host, "beta", BetaIngest);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(steps.Resource),
            OAuth = new ClientOAuthOptions
            {
                RedirectUri = new Uri(SignInSteps.Callback),
                ClientMetadataDocumentUri = byDocument ? new Uri(ClaudeSite.ClaudeCode) : null,
                AuthorizationCallbackHandler = async (asked, _) =>
                {
                    var page = await steps.GetAsync(asked.AuthorizationUri.PathAndQuery);
                    Assert.Contains(byDocument ? "<dt>Vouched for by</dt><dd>claude.ai</dd>" : "<dt>Vouched for by</dt><dd>nobody:", page.Body);
                    var sent = (await steps.DecideAsync(page.SealedRequest, BetaRead)).Redirected;
                    return new AuthorizationResult { Code = sent["code"], State = sent["state"], Iss = sent["iss"] };
                }
            }
        });
        await using var client = await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = "2026-07-28" },
            cancellationToken: context.CancellationToken);
        Assert.HasCount(10, await client.ListToolsAsync(cancellationToken: context.CancellationToken));
        var status = ToolAnswers.Content(await client.CallToolAsync("sources_status", cancellationToken: context.CancellationToken)).GetRawText();
        Assert.Contains("service-beta", status);
        Assert.DoesNotContain("service-alpha", status, "The token reads the project whose key was typed and no other.");
        Assert.HasCount(byDocument ? 1 : 0, site.Requests);
    }

    /// <summary>One span of the service <c>service-{project}</c>.</summary>
    private async Task SendSpanAsync(McpHarness host, string project, string key)
    {
        using var accepted = await host.SendJsonAsync("traces",
            OtlpData.Traces(TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-2)), project: project, service: "service-" + project),
            context.CancellationToken, key);
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task HostedClaude_SignsInAtItsOneCallback_AndTheDocumentIsReadOnce()
    {
        const string Callback = "https://claude.ai/api/mcp/auth_callback";
        await using var site = new ClaudeSite(Path.Combine(Directory, "site"));
        var (host, steps) = await StartAsync(environment: site.Environment);
        await using var _ = host;
        using var __ = steps;
        // Two at once and one later: a stranger's requests do not become as many requests to claude.ai.
        var pages = await Task.WhenAll(steps.AskAsync(ClaudeSite.Claude, ("redirect_uri", Callback)), steps.AskAsync(ClaudeSite.Claude, ("redirect_uri", Callback)));
        foreach (var page in pages)
        {
            Assert.AreEqual(HttpStatusCode.OK, page.Status, page.Body);
            Assert.Contains("<dt>Vouched for by</dt><dd>claude.ai</dd>", page.Body);
            Assert.Contains("<dt>Answer goes to</dt><dd>claude.ai</dd>", page.Body);
        }

        var code = await steps.CodeAsync(ClaudeSite.Claude, AlphaRead, Callback);
        var tokens = await steps.ExchangeAsync(ClaudeSite.Claude, code, redirectUri: Callback);
        Assert.AreEqual(HttpStatusCode.OK, (await steps.McpAsync(tokens.Json.GetProperty("access_token").GetString())).Status);
        var request = Assert.ContainsSingle(site.Requests);
        Assert.StartsWith("GET /oauth/mcp-oauth-client-metadata HTTP/1.1", request);
        foreach (var header in (string[])["cookie:", "authorization:", "referer:"])
            Assert.DoesNotContain(header, request, StringComparison.OrdinalIgnoreCase);

        // An address the document does not have, Claude Code's loopback one included.
        foreach (var other in (string[])["https://claude.ai/api/mcp/auth_callback/", "https://claude.ai/other", "https://claude.ai.evil.example/api/mcp/auth_callback", SignInSteps.Callback])
            AssertNotSentOn(await steps.AskAsync(ClaudeSite.Claude, ("redirect_uri", other)), other);
    }

    private static void AssertNotSentOn(Answered answer, string what, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        Assert.AreEqual(status, answer.Status, what);
        Assert.IsNull(answer.Headers.Location, what);
        Assert.AreEqual("", answer.SealedRequest, what);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task ClientDocument_ThatIsNotClaudesOwn_IsRefusedAndNoOtherAddressIsAsked()
    {
        await using var site = new ClaudeSite(Path.Combine(Directory, "site"));
        var (host, steps) = await StartAsync(environment: site.Environment);
        await using var _ = host;
        using var __ = steps;
        // Addresses of somebody's choice: this machine, a cloud's metadata service, another site, other pages of claude.ai.
        foreach (var id in (string[])["https://127.0.0.1/client", "https://169.254.169.254/latest/meta-data", $"https://localhost:{host.OtlpPort}/v1/traces",
                     "https://evil.example/client.json", "http://claude.ai/oauth/claude-code-client-metadata", ClaudeSite.ClaudeCode + "/../x",
                     ClaudeSite.ClaudeCode + "?x=1", ClaudeSite.ClaudeCode + "#x", "https://claude.ai:443/oauth/claude-code-client-metadata",
                     "https://user@claude.ai/oauth/claude-code-client-metadata", "HTTPS://claude.ai/oauth/claude-code-client-metadata", "file:///etc/passwd", ""])
            AssertNotSentOn(await steps.AskAsync(id), id);
        Assert.IsEmpty(site.Requests, "nami asks the two addresses on its list and no other.");

        var document = ClaudeSite.Document(ClaudeSite.ClaudeCode);
        foreach (var (what, answer) in ((string, string)[])[
                     ("Another client's document", ClaudeSite.Json(ClaudeSite.Document(ClaudeSite.Claude))),
                     ("A redirect", "HTTP/1.1 302 Found\r\nLocation: https://claude.ai/oauth/elsewhere\r\nContent-Length: 0\r\n\r\n"),
                     ("Not found", "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n"),
                     ("Out of order", "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\n\r\n"),
                     ("No JSON", ClaudeSite.Json("<html>")),
                     ("No redirect addresses", ClaudeSite.Json($$"""{"client_id":"{{ClaudeSite.ClaudeCode}}","client_name":"x"}""")),
                     ("Too long", ClaudeSite.Json(document.Replace("Claude Code", new string('x', 6000), StringComparison.Ordinal))),
                     ("A client with a key pair", ClaudeSite.Json(document.Replace("\"none\"", "\"private_key_jwt\"", StringComparison.Ordinal)))])
        {
            site.Requests.Clear();
            site.Answer = _ => answer;
            AssertNotSentOn(await steps.AskAsync(ClaudeSite.ClaudeCode), what, HttpStatusCode.ServiceUnavailable);
            Assert.HasCount(1, site.Requests, what + ": asked once, and a redirect is not followed.");
        }

        // None of these answers was kept: the right document works at once. Its name is text, not markup.
        site.Answer = static _ => ClaudeSite.Json(ClaudeSite.Document(ClaudeSite.ClaudeCode).Replace("Claude Code", "<b>Claude</b>\\u202e", StringComparison.Ordinal));
        var page = await steps.AskAsync(ClaudeSite.ClaudeCode);
        Assert.AreEqual(HttpStatusCode.OK, page.Status, page.Body);
        Assert.DoesNotContain("<b>", page.Body);
        Assert.DoesNotContain("\u202e", page.Body);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Ask_WithSomethingWrong_TellsTheProgramOnlyWhereItRegistered()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var client = await steps.RegisterAsync();
        // An address the program did not register gets nothing, neither a code nor an error.
        foreach (var other in (string?[])[null, "", "https://evil.example/callback", "http://localhost:3118/other", "http://localhost:3118/callback?x=1",
                     "http://127.0.0.1:3118/callback", "https://localhost:3118/callback", "http://localhost:3118@evil.example/callback",
                     "http://localhost.evil.example:3118/callback", "http://localhost:3118/callback#x", "http://localhost:3118/callback/../callback2", "javascript:alert(1)"])
            AssertNotSentOn(await steps.AskAsync(client, ("redirect_uri", other)), other ?? "no address");
        AssertNotSentOn(await steps.AskAsync(client + "x"), "a forged id");
        AssertNotSentOn(await steps.AskAsync("nami_client_" + Convert.ToBase64String("""["x",["https://evil.example"]]"""u8.ToArray()) + ".x"), "a made-up id");

        // A program on this computer listens on another port each time (RFC 8252, section 7.3).
        Assert.AreEqual(HttpStatusCode.OK, (await steps.AskAsync(client, ("redirect_uri", "http://localhost:49152/callback"))).Status);

        foreach (var (name, value, error) in ((string, string?, string)[])[
                     ("code_challenge", null, "invalid_request"), ("code_challenge", "too-short", "invalid_request"),
                     ("code_challenge_method", "plain", "invalid_request"), ("code_challenge_method", null, "invalid_request"),
                     ("response_type", "token", "unsupported_response_type"), ("resource", "https://other.example/mcp", "invalid_target"),
                     ("resource", Public, "invalid_target"), ("resource", "nonsense", "invalid_target")])
        {
            var sent = (await steps.AskAsync(client, (name, value))).Redirected;
            Assert.AreEqual(error, sent["error"], $"{name}={value}");
            Assert.AreEqual("state-of-the-test", sent["state"]);
            Assert.AreEqual(Public, sent["iss"], "An error names its issuer too (RFC 9207).");
            Assert.IsNull(sent["code"]);
        }

        // The canonical address in other spellings is still this copy; a parameter that is there twice is refused.
        Assert.AreEqual(HttpStatusCode.OK, (await steps.AskAsync(client, ("resource", "HTTPS://NAMI.example:443/mcp/"))).Status);
        var twice = await steps.GetAsync($"/authorize?client_id={Uri.EscapeDataString(client)}&redirect_uri={Uri.EscapeDataString(SignInSteps.Callback)}"
            + "&response_type=code&code_challenge_method=S256&code_challenge_method=plain&code_challenge=0123456789012345678901234567890123456789012");
        Assert.AreEqual("invalid_request", twice.Redirected["error"]);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Consent_IsTakenFromNamisOwnPageWithAReadKey_AndFromNothingElse()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var client = await steps.RegisterAsync();
        var page = await steps.AskAsync(client);
        Assert.AreEqual("DENY", page.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.DoesNotContain("<script", page.Body);
        Assert.Contains("a program on this computer (localhost:3118)", page.Body);

        // A page of another site, of another port of this machine, a sandboxed frame, or no browser at all.
        foreach (var from in (string?[])[null, "https://evil.example", "http://localhost:3118", "http://nami.example", "null"])
            AssertNotSentOn(await steps.DecideAsync(page.SealedRequest, AlphaRead, from: from), from ?? "no Origin", HttpStatusCode.Forbidden);
        // A request nami did not put into its page.
        var (body, seal) = (page.SealedRequest.Split('.')[0], page.SealedRequest.Split('.')[1]);
        var forged = Convert.ToBase64String(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Convert.FromBase64String(Padded(body)))
            .Replace("localhost:3118", "evil.example", StringComparison.Ordinal))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        foreach (var made in (string[])[$"{forged}.{seal}", body, $"{body}.", $"{body}.{seal}.x", client["nami_client_".Length..]])
            AssertNotSentOn(await steps.DecideAsync(made, AlphaRead), made);

        // Wrong keys, among them one that is right for sending telemetry, show the page again and send nobody anywhere.
        foreach (var key in (string[])["", "wrong", AlphaIngest, AlphaRead + "x", AlphaRead[..^1]])
        {
            var again = await steps.DecideAsync(page.SealedRequest, key);
            Assert.AreEqual(HttpStatusCode.Forbidden, again.Status, key);
            Assert.IsNull(again.Headers.Location);
            Assert.AreEqual(page.SealedRequest, again.SealedRequest);
            if (key.Length > 0) Assert.DoesNotContain(key, again.Body, "The page does not repeat what was typed.");
        }

        var denied = (await steps.DecideAsync(page.SealedRequest, "", "deny")).Redirected;
        Assert.AreEqual("access_denied", denied["error"]);
        Assert.IsNull(denied["code"]);

        static string Padded(string text)
        {
            var plain = text.Replace('-', '+').Replace('_', '/');
            return plain.PadRight((plain.Length + 3) / 4 * 4, '=');
        }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    [DataRow("RAILWAY_PUBLIC_DOMAIN", "X-Real-IP", ArgumentsDisplayName = "Railway")]
    [DataRow("FLY_APP_NAME", "Fly-Client-IP", ArgumentsDisplayName = "Fly.io")]
    public async Task Consent_TenWrongKeys_ClosesThePageToThatCallerAlone(string platform, string header)
    {
        var (host, steps) = await StartAsync(environment: new Dictionary<string, string?> { [platform] = "nami.example" });
        await using var _ = host;
        using var __ = steps;
        var sealedRequest = (await steps.AskAsync(await steps.RegisterAsync())).SealedRequest;
        // The platform's proxy connects from a private network, as this test does, and names the caller.
        for (var attempt = 0; attempt < 10; attempt++)
            Assert.AreEqual(HttpStatusCode.Forbidden, (await FromAsync("2001:db8:1:2::" + attempt.ToString(CultureInfo.InvariantCulture), "wrong")).Status);
        var closed = await FromAsync("2001:db8:1:2:ffff::1", AlphaRead);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, closed.Status, "The right key does not help either: that would tell the guesser.");
        Assert.IsGreaterThan(0, (int)closed.Headers.RetryAfter!.Delta!.Value.TotalSeconds);
        Assert.IsNull(closed.Headers.Location);
        Assert.IsNotNull((await FromAsync("2001:db8:1:3::1", AlphaRead)).Redirected["code"], "Somebody else signs in as before.");
        Assert.IsNotNull((await steps.DecideAsync(sealedRequest, AlphaRead)).Redirected["code"]);

        // Fly.io ends X-Forwarded-For with an address of its own, the same for everybody.
        Task<Answered> FromAsync(string caller, string key) =>
            steps.DecideAsync(sealedRequest, key, headers: [(header, caller), ("X-Forwarded-For", caller + ", 2001:db8:f::1")]);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Code_WorksOnceForTheProgramThatAsked()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var client = await steps.RegisterAsync();
        var other = (await steps.RegisterAsync($$"""{"client_name":"Other","redirect_uris":["{{SignInSteps.Callback}}"]}""")).Json.GetProperty("client_id").GetString()!;

        // Each wrong attempt uses the code up, so a stolen code cannot be tried again with something else.
        foreach (var (what, attempt) in ((string, Func<string, Task<Answered>>)[])[
                     ("another verifier", code => steps.ExchangeAsync(client, code, new string('a', 64))),
                     ("another program", code => steps.ExchangeAsync(other, code)),
                     ("another redirect address", code => steps.ExchangeAsync(client, code, redirectUri: "http://localhost:3119/callback"))])
        {
            var code = await steps.CodeAsync(client, AlphaRead);
            AssertRefused(await attempt(code), "invalid_grant");
            AssertRefused(await steps.ExchangeAsync(client, code), "invalid_grant");
            Assert.AreNotEqual("", what);
        }

        // OAuth 2.1 (draft-ietf-oauth-v2-1-18, §10.2): pure 2.1 clients omit redirect_uri on /token; PKCE binds the code.
        var omittedRedirectCode = await steps.CodeAsync(client, AlphaRead);
        var omittedRedirectExchange = await steps.PostAsync("/token", ("grant_type", "authorization_code"),
            ("client_id", client), ("code", omittedRedirectCode), ("code_verifier", steps.Verifier), ("resource", steps.Resource));
        Assert.AreEqual(HttpStatusCode.OK, omittedRedirectExchange.Status);
        Assert.AreEqual(HttpStatusCode.OK, (await steps.McpAsync(omittedRedirectExchange.Json.GetProperty("access_token").GetString()!)).Status);

        var good = await steps.CodeAsync(client, AlphaRead);
        AssertRefused(await steps.PostAsync("/token", ("grant_type", "authorization_code"), ("client_id", client), ("code", good)), "invalid_request");
        AssertRefused(await steps.ExchangeAsync(client, good, resource: "https://other.example/mcp"), "invalid_target");
        AssertRefused(await steps.ExchangeAsync("https://evil.example/client", good), "invalid_client", HttpStatusCode.Unauthorized);
        var tokens = (await steps.ExchangeAsync(client, good)).Json;
        var access = tokens.GetProperty("access_token").GetString()!;
        Assert.AreEqual("Bearer", tokens.GetProperty("token_type").GetString());
        Assert.AreEqual(3600, tokens.GetProperty("expires_in").GetInt32());
        Assert.AreEqual(HttpStatusCode.OK, (await steps.McpAsync(access)).Status);

        // The code comes back: somebody else holds it, so what it gave is taken away.
        AssertRefused(await steps.ExchangeAsync(client, good), "invalid_grant");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await steps.McpAsync(access)).Status);
        AssertRefused(await steps.RefreshAsync(client, tokens.GetProperty("refresh_token").GetString()!), "invalid_grant");
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Refresh_RotatesEachTime_AndAnOldTokenEndsTheSignIn()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var (client, access1, refresh1) = await steps.SignInAsync(AlphaRead);
        var (_, bystander, _) = await steps.SignInAsync(AlphaRead);
        var second = (await steps.RefreshAsync(client, refresh1)).Json;
        var (access2, refresh2) = (second.GetProperty("access_token").GetString()!, second.GetProperty("refresh_token").GetString()!);
        Assert.AreNotEqual(refresh1, refresh2);
        Assert.AreEqual(HttpStatusCode.OK, (await steps.McpAsync(access1)).Status, "Calls under way still carry the token from before.");
        Assert.AreEqual(HttpStatusCode.OK, (await steps.McpAsync(access2)).Status);

        // The same request again, as after an answer that got lost: the same tokens, not a second line of them.
        var repeated = (await steps.RefreshAsync(client, refresh1)).Json;
        Assert.AreEqual(refresh2, repeated.GetProperty("refresh_token").GetString());
        Assert.AreEqual(access2, repeated.GetProperty("access_token").GetString());

        // Another program, another copy and the wrong kind of token get nothing, and cost the owner nothing.
        AssertRefused(await steps.RefreshAsync(await RegisterOtherAsync(), refresh2), "invalid_grant");
        AssertRefused(await steps.RefreshAsync(client, refresh2, "https://other.example/mcp"), "invalid_target");
        AssertRefused(await steps.RefreshAsync(client, access2), "invalid_grant");
        AssertRefused(await steps.PostAsync("/token", ("grant_type", "refresh_token"), ("client_id", client), ("refresh_token", refresh2), ("scope", "read write")), "invalid_scope");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await steps.McpAsync(refresh2)).Status, "A refresh token opens nothing by itself.");

        var refresh3 = (await steps.RefreshAsync(client, refresh2)).Json.GetProperty("refresh_token").GetString()!;
        AssertRefused(await steps.RefreshAsync(client, refresh1), "invalid_grant");
        AssertRefused(await steps.RefreshAsync(client, refresh3), "invalid_grant");
        foreach (var access in (string[])[access1, access2])
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await steps.McpAsync(access)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await steps.McpAsync(bystander)).Status, "Another sign-in with the same key goes on.");

        async Task<string> RegisterOtherAsync() =>
            (await steps.RegisterAsync($$"""{"client_name":"Other","redirect_uris":["{{SignInSteps.Callback}}"]}""")).Json.GetProperty("client_id").GetString()!;
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    [DataRow(true, ArgumentsDisplayName = "With the refresh token")]
    [DataRow(false, ArgumentsDisplayName = "With the access token")]
    public async Task Revoke_EndsTheWholeSignIn(bool withRefreshToken)
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var (client, access, refresh) = await steps.SignInAsync(AlphaRead);
        Assert.AreEqual(HttpStatusCode.OK, (await steps.PostAsync("/revoke", ("token", "unknown"), ("client_id", client))).Status, "RFC 7009, section 2.2.");
        // The id in a token is not the token: it lies in every code and with it in a browser's history.
        foreach (var kind in (string[])["access", "refresh", "code"])
        {
            var made = $"nami_{kind}_{access.Split('_', 3)[2].Split('.')[0]}.{new string('A', 43)}.{new string('A', 43)}";
            Assert.AreEqual(HttpStatusCode.OK, (await steps.PostAsync("/revoke", ("token", made))).Status);
            AssertRefused(await steps.RefreshAsync(client, made), "invalid_grant");
            AssertRefused(await steps.ExchangeAsync(client, made), "invalid_grant");
        }

        Assert.AreEqual(HttpStatusCode.OK, (await steps.McpAsync(access)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await steps.PostAsync("/revoke", ("token", withRefreshToken ? refresh : access), ("client_id", client))).Status);
        var refused = await steps.McpAsync(access);
        Assert.AreEqual(HttpStatusCode.Unauthorized, refused.Status);
        Assert.Contains("error=\"invalid_token\"", refused.Headers.WwwAuthenticate.Single().Parameter!);
        AssertRefused(await steps.RefreshAsync(client, refresh), "invalid_grant");
    }

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task Token_OpensOneProjectOfThisCopyAtThisAddress()
    {
        string client, access, refresh;
        var (first, steps) = await StartAsync();
        await using (first)
        using (steps)
        {
            await SendSpanAsync(first, "alpha", AlphaIngest);
            await SendSpanAsync(first, "beta", BetaIngest);
            (client, access, refresh) = await steps.SignInAsync(AlphaRead);
            Assert.IsTrue(await ReadsAlphaAloneAsync(steps, access));
            // Reading only, and only at /mcp: the OTLP listener knows keys, not tokens, and a token is no key.
            using var export = await first.SendJsonAsync("traces", OtlpData.Traces(TestData.Nanos(DateTimeOffset.UtcNow)), context.CancellationToken, access);
            Assert.AreEqual(HttpStatusCode.Unauthorized, export.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await steps.McpAsync(null, key: access)).Status);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await steps.McpAsync(null, query: "?access_token=" + access)).Status);
        }

        // A second copy with the same keys at the same address, but with a store of its own.
        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(Public, Keys, "another-copy"));
        // This store, opened under another address: a volume that was cloned for a second copy.
        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync("https://clone.example", Keys));
        // This copy with the project's read key replaced, and with that key moved to the other project.
        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(Public, Keys.Replace(AlphaRead, "fake-alpha-read-key-that-came-after-it", StringComparison.Ordinal)));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(Public, Keys.Replace("alpha\":", "gamma\":", StringComparison.Ordinal)));
        // Nothing of that ended the sign-in: with its address and key back it goes on after a restart.
        Assert.AreEqual(HttpStatusCode.OK, await StatusAsync(Public, Keys));
        // And a refresh whose answer the restart swallowed can be asked for again.
        Assert.AreEqual(HttpStatusCode.OK, await StatusAsync(Public, Keys));

        async Task<HttpStatusCode> StatusAsync(string address, string keys, string directory = "")
        {
            var (host, there) = await StartAsync(address, keys, BetaRead, directory: Path.Combine(Directory, directory));
            await using var _ = host;
            using var __ = there;
            var status = (await there.McpAsync(access)).Status;
            var renewed = await there.RefreshAsync(client, refresh);
            Assert.AreEqual(status == HttpStatusCode.OK, renewed.Status == HttpStatusCode.OK, "The refresh token follows the same rule: " + renewed.Body);
            return status;
        }

        static async Task<bool> ReadsAlphaAloneAsync(SignInSteps steps, string token)
        {
            var body = (await steps.McpAsync(token, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"sources_status","arguments":{}}}""")).Body;
            return body.Contains("service-alpha", StringComparison.Ordinal) && !body.Contains("service-beta", StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Registration_TakesClaudesCallbackOrThisComputer_AndAFloodLeavesNothing()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        foreach (var refused in (string[])["https://evil.example/callback", "https://claude.ai/other", "http://claude.ai/api/mcp/auth_callback",
                     "https://claude.ai/api/mcp/auth_callback?x=1", "http://localhost.evil.example/callback", "http://user@localhost/callback", "claude://callback", "http://10.0.0.1/callback"])
            AssertRefused(await steps.RegisterAsync($$"""{"redirect_uris":["{{SignInSteps.Callback}}","{{refused}}"]}"""), "invalid_redirect_uri");
        foreach (var (document, error, status) in ((string, string, HttpStatusCode)[])[
                     ("nonsense", "invalid_client_metadata", HttpStatusCode.BadRequest), ("[]", "invalid_redirect_uri", HttpStatusCode.BadRequest),
                     ("""{"redirect_uris":"http://localhost/callback"}""", "invalid_redirect_uri", HttpStatusCode.BadRequest),
                     ("""{"redirect_uris":[]}""", "invalid_redirect_uri", HttpStatusCode.BadRequest),
                     ($$"""{"client_name":"{{new string('x', 5000)}}"}""", "invalid_client_metadata", HttpStatusCode.RequestEntityTooLarge)])
            AssertRefused(await steps.RegisterAsync(document), error, status);

        // What a client asks for beyond nami's own terms is answered with those terms (RFC 7591, section 3.2.1).
        var registered = (await steps.RegisterAsync("""{"client_name":"<i>Claude</i>\u0000","redirect_uris":["https://claude.ai/api/mcp/auth_callback"],"token_endpoint_auth_method":"client_secret_basic","scope":"admin"}""")).Json;
        Assert.AreEqual("none", registered.GetProperty("token_endpoint_auth_method").GetString());
        Assert.AreEqual("read", registered.GetProperty("scope").GetString());
        Assert.IsFalse(registered.TryGetProperty("client_secret", out var _));
        Assert.DoesNotContain("<i>", (await steps.AskAsync(registered.GetProperty("client_id").GetString()!, ("redirect_uri", "https://claude.ai/api/mcp/auth_callback"))).Body);

        var before = new FileInfo(StoreFile).Length;
        var client = await steps.RegisterAsync();
        await Parallel.ForEachAsync(Enumerable.Range(0, 1000), context.CancellationToken, async (_, _) =>
        {
            await steps.RegisterAsync();
            await steps.AskAsync(client);
        });
        Assert.AreEqual(before, new FileInfo(StoreFile).Length, "Nothing is stored before somebody typed a key.");
        Assert.AreEqual(HttpStatusCode.OK, (await steps.AskAsync(client)).Status, "And no registration pushes another one out.");
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Store_HoldsNoTokenAndNoKey_AndKeysWorkAsBefore()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var client = await steps.RegisterAsync();
        var code = await steps.CodeAsync(client, AlphaRead);
        var tokens = (await steps.ExchangeAsync(client, code)).Json;
        var bytes = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(StoreFile, context.CancellationToken));
        foreach (var secret in (string[])[code, tokens.GetProperty("access_token").GetString()!, tokens.GetProperty("refresh_token").GetString()!, AlphaRead])
            Assert.DoesNotContain(secret[^20..], bytes);
        if (!OperatingSystem.IsWindows())
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(StoreFile));

        // With the sign-in on, a key in the header is judged as it is with it off.
        foreach (var (key, status) in ((string, HttpStatusCode)[])[(AlphaRead, HttpStatusCode.OK), (AlphaIngest, HttpStatusCode.Forbidden), ("wrong", HttpStatusCode.Unauthorized)])
        {
            var answer = await steps.McpAsync(null, key: key);
            Assert.AreEqual(status, answer.Status, key);
            if (status != HttpStatusCode.OK) Assert.AreEqual("x-otlp-api-key realm=\"nami\"", answer.Headers.WwwAuthenticate.Single().ToString());
        }
    }
}
