using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DuckDB.NET.Data;
using Grpc.Core;
using Grpc.Net.Client;
using Nami.EndToEndTests.SignIn;
using Nami.Tests.Infrastructure;
using RpcStatus = Google.Rpc.Status;

namespace Nami.EndToEndTests.Hosted;

/// <summary>
///     The hosted mode (docs/specs/hosted.md) against the published host: a stranger's whole way from "Create a project" to
///     an answer in a tool, and each refusal on it. What depends on time or on the inside of the store is in
///     HostedProjectsTests.
/// </summary>
[TestClass]
[TestCategory("EndToEnd")]
public sealed partial class HostedTests(TestContext context)
{
    private const string Public = "https://nami.example";
    private const string Operator = "Test Operator";
    private const string Contact = "contact@nami.example";

    private string Directory => context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");

    private sealed record Project(string Id, string Read, string Send);

    private async Task<(McpHarness Host, SignInSteps Steps)> StartAsync(params (string Name, string? Value)[] settings)
    {
        var environment = new Dictionary<string, string?>
        {
            ["NAMI_OTLP_AUTH_MODE"] = "ApiKey", ["NAMI_SIGN_IN"] = "on", ["NAMI_HOSTED"] = "on", ["NAMI_PUBLIC_URL"] = Public,
            ["NAMI_HOSTED_OPERATOR"] = Operator, ["NAMI_HOSTED_CONTACT"] = Contact,
            // On Linux the kernel counts the processor time, on a machine that is no container that of everything on it, these tests included.
            ["NAMI_HOSTED_CPU_PERCENT"] = "6400"
        };
        foreach (var (name, value) in settings) environment[name] = value;
        var host = await McpHarness.StartAsync(TestData.HostBinary, false, Directory, context.CancellationToken, OperatorKeys, OperatorRead, environment);
        return (host, new SignInSteps(host, Public, context.CancellationToken));
    }

    // Not secrets: the operator's own project beside the strangers', which the harness connects with.
    private const string OperatorRead = "fake-operator-read-key-0123456789abcdef";
    private const string OperatorSend = "fake-operator-send-key-0123456789abcdef";
    private const string OperatorKeys = $$"""{"operator":[{"key":"{{OperatorRead}}","roles":["read"]},{"key":"{{OperatorSend}}","roles":["ingest"]}]}""";

    [GeneratedRegex("p_[0-9a-f]{24}")]
    private static partial Regex Id();

    [GeneratedRegex("nami_read_[\\w-]{43}")]
    private static partial Regex ReadKey();

    [GeneratedRegex("nami_send_[\\w-]{43}")]
    private static partial Regex SendKey();

    private static Task<Answered> FormAsync(SignInSteps steps, string answer, string key = "", string? from = Public, string? caller = null) =>
        steps.SendAsync(HttpMethod.Post, "/project", new FormUrlEncodedContent([KeyValuePair.Create("answer", answer), KeyValuePair.Create("key", key)]),
            ("Origin", from), ("X-Forwarded-For", caller));

    private static Project Keys(Answered page)
    {
        Assert.AreEqual(HttpStatusCode.OK, page.Status, page.Body);
        return new Project(Id().Match(page.Body).Value, ReadKey().Match(page.Body).Value, SendKey().Match(page.Body).Value);
    }

    private static async Task<Project> CreateAsync(SignInSteps steps) => Keys(await FormAsync(steps, "create"));

    /// <summary>An export over the public port, as a program on somebody's computer sends it.</summary>
    private static Task<Answered> SendAsync(SignInSteps steps, string key, string json, string signal = "logs", params (string Name, string? Value)[] headers) =>
        steps.SendAsync(HttpMethod.Post, "/v1/" + signal, new StringContent(json, Encoding.UTF8, "application/json"), [("x-otlp-api-key", key), .. headers]);

    private static async Task<Answered> SendPackedAsync(SignInSteps steps, string key, byte[] packed)
    {
        using var content = new ByteArrayContent(packed);
        content.Headers.ContentType = new("application/json");
        content.Headers.ContentEncoding.Add("gzip");
        return await steps.SendAsync(HttpMethod.Post, "/v1/logs", content, ("x-otlp-api-key", key));
    }

    private static string Logs(int count, string body = "hello", string service = "claude-code", string session = "s-1") => new System.Text.Json.Nodes.JsonObject
    {
        ["resourceLogs"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
        {
            ["resource"] = new System.Text.Json.Nodes.JsonObject { ["attributes"] = new System.Text.Json.Nodes.JsonArray(OtlpData.Attribute("service.name", service)) },
            ["scopeLogs"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
            {
                ["logRecords"] = new System.Text.Json.Nodes.JsonArray([.. Enumerable.Range(0, count).Select(index => new System.Text.Json.Nodes.JsonObject
                {
                    ["timeUnixNano"] = (TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-1)) + (ulong)index).ToString(CultureInfo.InvariantCulture),
                    ["body"] = new System.Text.Json.Nodes.JsonObject { ["stringValue"] = $"{body} {index}" },
                    ["attributes"] = new System.Text.Json.Nodes.JsonArray(OtlpData.Attribute("session.id", session), OtlpData.Attribute("event.name", "tool_result"))
                })])
            })
        })
    }.ToJsonString();

    private static string Call(string tool, string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""";

    /// <summary>
    ///     A tool's answer, with an access token or with the read key in the header: its structured content, or the refusal,
    ///     which stands in its second text because an error has no structured content.
    /// </summary>
    private static async Task<JsonElement> ToolAsync(SignInSteps steps, string? token, string? key, string tool, string arguments = "{}")
    {
        var answer = await steps.McpAsync(token, Call(tool, arguments), key);
        Assert.AreEqual(HttpStatusCode.OK, answer.Status, answer.Body);
        var json = answer.Body.Split('\n').FirstOrDefault(static line => line.StartsWith("data:", StringComparison.Ordinal))?[5..] ?? answer.Body;
        using var document = JsonDocument.Parse(json);
        var result = document.RootElement.GetProperty("result");
        if (result.TryGetProperty("structuredContent", out var content)) return content.Clone();
        using var refusal = JsonDocument.Parse(result.GetProperty("content")[1].GetProperty("text").GetString()!);
        return refusal.RootElement.Clone();
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Stranger_FromCreateAProject_ToAnAnswerInATool_AndToItsDeletion()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;

        // Claude opens the page; the person learns what it is before they agree to anything.
        var client = await steps.RegisterAsync();
        var page = await steps.AskAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, page.Status, page.Body);
        foreach (var said in (string[])["Create a project", "deleted after 14 days", "no email address", Public + "/privacy"])
            Assert.Contains(said, page.Body);

        // "Create a project": both keys, once, and the settings with the right address and key in them.
        var shown = await steps.DecideAsync(page.SealedRequest, "", "create");
        var project = Keys(shown);
        Assert.AreEqual("no-store", shown.Headers.CacheControl!.ToString());
        Assert.Contains("40,000 records or 100 MB a month", shown.Body);
        Assert.Contains($"\"OTEL_EXPORTER_OTLP_ENDPOINT\": \"{Public}\"", WebUtility.HtmlDecode(shown.Body));
        Assert.Contains($"\"OTEL_EXPORTER_OTLP_HEADERS\": \"x-otlp-api-key={project.Send}\"", WebUtility.HtmlDecode(shown.Body));

        // The button under the keys takes the person back to Claude, which gets its tokens.
        var code = (await steps.DecideAsync(shown.SealedRequest, project.Read)).Redirected["code"]!;
        var tokens = (await steps.ExchangeAsync(client, code)).Json;
        var (access, refresh) = (tokens.GetProperty("access_token").GetString()!, tokens.GetProperty("refresh_token").GetString()!);

        // Their Claude Code sends over the public port, and Claude reads it.
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, project.Send, Logs(3, "from their computer"))).Status);
        var found = await ToolAsync(steps, access, null, "logs_search", """{"query":"from their computer"}""");
        Assert.AreEqual(3, found.GetProperty("records").GetArrayLength());
        Assert.IsFalse(found.GetProperty("freshness").TryGetProperty("not_recorded", out var _));

        // Only the read key deletes, only from nami's own page.
        Assert.AreEqual(HttpStatusCode.Forbidden, (await FormAsync(steps, "delete", project.Send)).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await FormAsync(steps, "delete", project.Read, "https://evil.example")).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await steps.McpAsync(access)).Status);
        var deleted = await FormAsync(steps, "delete", project.Read);
        Assert.AreEqual(HttpStatusCode.OK, deleted.Status, deleted.Body);
        Assert.Contains("The project is deleted", deleted.Body);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await steps.McpAsync(access)).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await steps.McpAsync(null, key: project.Read)).Status);
        Assert.AreEqual("invalid_grant", (await steps.RefreshAsync(client, refresh)).Error);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(steps, project.Send, Logs(1))).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await FormAsync(steps, "delete", project.Read)).Status);
    }

    /// <summary>The consent page once the sample project is there, which nami makes right after its start.</summary>
    private async Task<Answered> SamplePageAsync(SignInSteps steps, string client)
    {
        while (true)
        {
            var page = await steps.AskAsync(client);
            Assert.AreEqual(HttpStatusCode.OK, page.Status, page.Body);
            if (page.Body.Contains("Try it with sample data", StringComparison.Ordinal)) return page;
            await Task.Delay(50, context.CancellationToken);
        }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Sample_WithOneButton_AnswersBeforeAnybodySentAnything_AndOutlastsARestart()
    {
        string client, access, refresh, versions;
        var (host, steps) = await StartAsync();
        await using (host)
        using (steps)
        {
            client = await steps.RegisterAsync();
            var page = await SamplePageAsync(steps, client);
            var tokens = (await steps.ExchangeAsync(client, (await steps.DecideAsync(page.SealedRequest, "", "sample")).Redirected["code"]!)).Json;
            (access, refresh) = (tokens.GetProperty("access_token").GetString()!, tokens.GetProperty("refresh_token").GetString()!);
            // nami tells the past a day at a time, the traces of a day before its logs, and every piece of 15 minutes has a log about a
            // card. So one of the last half hour comes with the last day, whatever the time is.
            while ((await ToolAsync(steps, access, null, "logs_search", """{"query":"the card was","since":"-30m"}""")).GetProperty("records").GetArrayLength() == 0)
                await Task.Delay(50, context.CancellationToken);

            // The three example questions of /docs and of the directory's form have their answers in it. Until the session of a day is told,
            // up to 16 minutes after it began at 10:39, the one before is more than 24 hours old.
            var sessions = await ToolAsync(steps, access, null, "sessions_search", """{"since":"-25h"}""");
            var session = (await ToolAsync(steps, access, null, "sessions_get",
                $$"""{"session_id":"{{sessions.GetProperty("sessions")[0].GetProperty("session_id").GetString()}}"}""")).GetProperty("session");
            Assert.Contains("git push", session.GetProperty("tool_calls").GetRawText());
            var claim = Assert.ContainsSingle(session.GetProperty("test_claims").EnumerateArray().ToArray());
            Assert.AreEqual("passed", claim.GetProperty("status").GetString(), "The session ran every test before its commit.");
            Assert.Contains("System.TimeoutException", (await ToolAsync(steps, access, null, "errors_recent", """{"since":"-24h"}""")).GetRawText());
            Assert.Contains("GET /orders/{id}", (await ToolAsync(steps, access, null, "traces_slowest", """{"since":"-24h","operation":"GET /orders/{id}","limit":1}""")).GetRawText());
            versions = (await ToolAsync(steps, access, null, "changes_recent", """{"since":"-1h"}""")).GetProperty("changes").GetRawText();
            Assert.Contains("service.version", versions);

            // Claude reads that it is the sample when it connects, over the old protocol and the new one, whose answer a cache keeps for nobody else.
            Assert.Contains("\"instructions\":\"Made-up data: nami's sample project", (await steps.McpAsync(access, Connect)).Body);
            var discovered = (await DiscoverAsync(steps, access, null)).GetProperty("result");
            Assert.StartsWith("Made-up data: nami's sample project", discovered.GetProperty("instructions").GetString()!);
            Assert.AreEqual("private 0", discovered.GetProperty("cacheScope").GetString() + " " + discovered.GetProperty("ttlMs").GetInt32());

            // Every answer says first that it is the sample: from every tool, without a name of the shop among the fields, with nothing in it, and
            // as a refusal of the engine's or the host's own.
            var trace = (await ToolAsync(steps, access, null, "traces_slowest", """{"since":"-24h","limit":1}""")).GetProperty("traces")[0].GetProperty("trace_id").GetString();
            foreach (var (tool, arguments) in ((string, string)[])[
                         ("sources_status", "{}"), ("errors_recent", """{"since":"-24h","fields":["count"]}"""), ("traces_slowest", """{"since":"-24h","fields":["duration_ms"]}"""),
                         ("traces_get", $$"""{"trace_id":"{{trace}}","fields":["span_count"]}"""), ("logs_search", """{"query":"nobody wrote this"}"""), ("changes_recent", """{"fields":["to"]}"""),
                         ("conventions_check", """{"names":["http.method"]}"""), ("instrumentation_status", """{"service":"sample-shop-web","fields":["scope_count"]}"""), ("interfaces_status", """{"fields":["state"]}"""),
                         ("sessions_search", """{"since":"-30s"}"""), ("sessions_get", $$"""{"session_id":"{{sessions.GetProperty("sessions")[0].GetProperty("session_id").GetString()}}","fields":["duration_ms"]}"""),
                         ("errors_recent", """{"service":"my-shop"}"""), ("errors_recent", """{"sinse":"-24h"}""")])
                Assert.StartsWith("Made-up data: nami's sample project", First(await ToolAsync(steps, access, null, tool, arguments), "sample"), $"{tool} {arguments}");

            // It is a project apart, and one caller opens it so often a day.
            var own = await CreateAsync(steps);
            var ownAnswer = await ToolAsync(steps, null, own.Read, "sources_status");
            Assert.DoesNotContain("shop-", ownAnswer.GetRawText());
            Assert.IsFalse(ownAnswer.TryGetProperty("sample", out var _));
            Assert.Contains("\"instructions\":\"nami answers questions", (await steps.McpAsync(null, Connect, own.Read)).Body);
            discovered = (await DiscoverAsync(steps, null, own.Read)).GetProperty("result");
            Assert.StartsWith("nami answers questions", discovered.GetProperty("instructions").GetString()!);
            Assert.AreEqual("private", discovered.GetProperty("cacheScope").GetString(), "Whoever goes on to the sample gets its own.");
            for (var looks = 0; looks < 30; looks++)
                Assert.IsNotNull((await steps.DecideAsync(page.SealedRequest, "", "sample", headers: ("X-Forwarded-For", "203.0.113.7"))).Redirected["code"]);
            Assert.AreEqual(HttpStatusCode.TooManyRequests, (await steps.DecideAsync(page.SealedRequest, "", "sample", headers: ("X-Forwarded-For", "203.0.113.7"))).Status);
        }

        var (again, more) = await StartAsync();
        await using var _ = again;
        using var __ = more;
        await SamplePageAsync(more, client);
        Assert.AreEqual(HttpStatusCode.OK, (await more.McpAsync(access)).Status, "The same project, so the same sign-in.");
        Assert.AreEqual(HttpStatusCode.OK, (await more.RefreshAsync(client, refresh)).Status);
    }

    /// <summary>How a client of the revision 2025-11-25 connects.</summary>
    private const string Connect = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""";

    /// <summary>What a client of the revision 2026-07-28 asks first.</summary>
    private static async Task<JsonElement> DiscoverAsync(SignInSteps steps, string? token, string? key)
    {
        const string Ask = """
                           {"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28",
                           "io.modelcontextprotocol/clientInfo":{"name":"test","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}}}
                           """;
        var answer = await steps.SendAsync(HttpMethod.Post, "/mcp", new StringContent(Ask, Encoding.UTF8, "application/json"),
            ("Accept", "application/json, text/event-stream"), ("MCP-Protocol-Version", "2026-07-28"), ("Mcp-Method", "server/discover"),
            ("Authorization", token is null ? null : "Bearer " + token), ("x-otlp-api-key", key));
        Assert.AreEqual(HttpStatusCode.OK, answer.Status, answer.Body);
        return answer.Json;
    }

    /// <summary>The first member of an answer, which has to be this one.</summary>
    private static string First(JsonElement answer, string name)
    {
        var first = answer.EnumerateObject().First();
        Assert.AreEqual(name, first.Name, answer.GetRawText());
        return first.Value.GetString()!;
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Pages_SayWhatThisCopyDoes_AndLoadNothingFromElsewhere()
    {
        var (host, steps) = await StartAsync(("NAMI_RETENTION_DAYS", "9"), ("NAMI_HOSTED_PROJECT_RECORDS", "12345"), ("NAMI_HOSTED_IDLE_DAYS", "21"),
            ("RAILWAY_PUBLIC_DOMAIN", "nami.example"), ("RAILWAY_REPLICA_REGION", "europe-west4-drams3a"));
        await using var _ = host;
        using var __ = steps;
        var pages = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in (string[])["/", "/docs", "/privacy", "/support", "/project"])
        {
            var page = await steps.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.OK, page.Status, path);
            Assert.DoesNotContain("<script", page.Body, path);
            Assert.StartsWith("default-src 'none'; img-src 'self'; style-src 'sha256-", page.Headers.GetValues("Content-Security-Policy").Single(), path);
            foreach (Match loaded in Loads().Matches(page.Body)) Assert.StartsWith("/favicon.", loaded.Groups[1].Value, path);
            pages[path] = WebUtility.HtmlDecode(page.Body);
        }

        Assert.Contains(Public + "/mcp", pages["/docs"]);
        Assert.Contains("connectorUrl=" + Uri.EscapeDataString(Public + "/mcp"), pages["/"], "The button opens Claude with the address filled in.");
        Assert.Contains("12,345 records", pages["/docs"]);
        // The policy states the settings of this copy, not the defaults, and who answers for it.
        foreach (var said in (string[])["9 days", "a project 21 days after the day it was last used", "at most 90 days after the day somebody last asked", "goes 7 days after its creation", Operator, "mailto:" + Contact, "Amsterdam", "Datenschutzbehörde", "Last changed on"])
            Assert.Contains(said, pages["/privacy"]);
        Assert.Contains("github.com/ANcpLua/nami/issues", pages["/support"]);
        Assert.Contains("mailto:" + Contact, pages["/support"]);

        Assert.AreEqual(HttpStatusCode.OK, (await steps.SendAsync(HttpMethod.Head, "/privacy")).Status);
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, (await steps.SendAsync(HttpMethod.Post, "/privacy")).Status);
        Assert.Contains("<svg", (await steps.GetAsync("/favicon.svg")).Body);
        Assert.IsGreaterThan(1000, (await steps.GetAsync("/favicon.ico")).Body.Length);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Privacy_OnFly_SaysWhoseServerItIs_AndWhatThatCompanyKeeps()
    {
        var (host, steps) = await StartAsync(("FLY_APP_NAME", "nami"), ("FLY_REGION", "fra"));
        await using var _ = host;
        using var __ = steps;
        var page = WebUtility.HtmlDecode((await steps.GetAsync("/privacy")).Body);
        foreach (var said in (string[])["Fly.io, Inc. is a company in the USA", "Frankfurt in Germany, which is in the EU", "https://fly.io/compliance/",
                     "https://fly.io/legal/privacy-policy/", "https://fly.io/legal/sub-processors/", "for 7 days, in the USA", "Fly.io is certified under the EU-U.S. Data Privacy Framework"])
            Assert.Contains(said, page);
        Assert.DoesNotContain("Railway", page);
        Assert.DoesNotContain("which one it is", page, "The reader does not have to ask whose server it is.");
    }

    /// <summary>What a browser fetches with a page by itself.</summary>
    [GeneratedRegex("<(?:img|link|iframe|source|video|audio|embed|object)[^>]*(?:src|href|data)=\"([^\"]*)\"")]
    private static partial Regex Loads();

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Stores_HoldNoKeyAndNoToken()
    {
        string[] secrets;
        var (host, steps) = await StartAsync();
        await using (host)
        using (steps)
        {
            var project = await CreateAsync(steps);
            var (_, access, refresh) = await steps.SignInAsync(project.Read);
            Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, project.Send, Logs(1))).Status);
            secrets = [project.Read, project.Send, access, refresh];
        }

        var files = System.IO.Directory.GetFiles(Directory, "nami.duckdb*");
        Assert.IsGreaterThanOrEqualTo(2, files.Length, "The telemetry and the sign-ins.");
        foreach (var file in files)
        {
            var bytes = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(file, context.CancellationToken));
            foreach (var secret in secrets) Assert.DoesNotContain(secret[^30..], bytes, file);
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Off_TheDefault_NobodyCreatesAProject_AndThePublicPortTakesNoTelemetry()
    {
        var (host, steps) = await StartAsync(("NAMI_HOSTED", null), ("NAMI_HOSTED_OPERATOR", null), ("NAMI_HOSTED_CONTACT", null));
        await using var _ = host;
        using var __ = steps;
        Assert.AreEqual(HttpStatusCode.NotFound, (await steps.GetAsync("/project")).Status);
        Assert.AreEqual(HttpStatusCode.NotFound, (await FormAsync(steps, "create")).Status);
        foreach (var path in (string[])["/", "/docs", "/privacy", "/support"]) Assert.AreEqual(HttpStatusCode.NotFound, (await steps.GetAsync(path)).Status, path);
        Assert.AreEqual(HttpStatusCode.OK, (await steps.GetAsync("/favicon.ico")).Status, "Claude shows the icon of any connector.");
        Assert.AreEqual(HttpStatusCode.NotFound, (await SendAsync(steps, OperatorSend, Logs(1))).Status);
        var page = await steps.AskAsync(await steps.RegisterAsync());
        Assert.DoesNotContain("Create a project", page.Body);
        Assert.DoesNotContain("sample", page.Body);
        foreach (var answer in (string[])["create", "sample"])
            Assert.AreEqual("access_denied", (await steps.DecideAsync(page.SealedRequest, "", answer)).Redirected["error"], "An answer this copy does not offer is no yes.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    [DataRow("NAMI_HOSTED", "yes", "NAMI_HOSTED must be on or off")]
    [DataRow("NAMI_SIGN_IN", "off", "needs NAMI_SIGN_IN=on")]
    [DataRow("NAMI_HOSTED_OPERATOR", null, "needs NAMI_HOSTED_OPERATOR")]
    [DataRow("NAMI_HOSTED_CONTACT", null, "needs NAMI_HOSTED_CONTACT")]
    [DataRow("NAMI_HOSTED_CONTACT", "CONTACT_EMAIL", "needs NAMI_HOSTED_CONTACT")]
    [DataRow("NAMI_OTLP_AUTH_MODE", "Unsecured", "NAMI_OTLP_AUTH_MODE")]
    [DataRow("NAMI_RETENTION_DAYS", "0", "needs NAMI_RETENTION_DAYS above 0")]
    public async Task Start_WithoutWhatTheModeNeeds_IsRefusedWithTheReason(string name, string? value, string reason)
    {
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => StartAsync((name, value)));
        Assert.Contains(reason, failure.Message);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Month_WhenItIsUsedUp_ExportsAreRefusedOverEveryWay_AndEveryAnswerSaysWhatIsMissing()
    {
        var (host, steps) = await StartAsync(("NAMI_HOSTED_PROJECT_RECORDS", "10"));
        Project full;
        await using (host)
        using (steps)
            full = await RefusedAsync(host, steps);

        // Nothing was sent since the start, and the answer still knows why nothing is there.
        var (again, more) = await StartAsync(("NAMI_HOSTED_PROJECT_RECORDS", "10"));
        await using var _ = again;
        using var __ = more;
        var missing = (await ToolAsync(more, null, full.Read, "errors_recent")).GetProperty("freshness").GetProperty("not_recorded");
        Assert.AreEqual(JsonValueKind.Null, Assert.ContainsSingle(missing.EnumerateArray().ToArray()).GetProperty("until").ValueKind);
    }

    /// <summary>A project whose month is used up, once every way to send to it was refused and every answer said so.</summary>
    private async Task<Project> RefusedAsync(McpHarness host, SignInSteps steps)
    {
        var (full, other) = (await CreateAsync(steps), await CreateAsync(steps));
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, full.Send, Logs(10))).Status);

        // Refused for good, in words, in the encoding of the request, over the public port, the engine's own and gRPC.
        var refused = await SendAsync(steps, full.Send, Logs(1));
        Assert.AreEqual(HttpStatusCode.Forbidden, refused.Status);
        Assert.IsNull(refused.Headers.RetryAfter);
        Assert.Contains("reached its limit for the month, 10 records or 100 MB", refused.Json.GetProperty("message").GetString()!);
        using (var direct = await host.SendJsonAsync("logs", Logs(1), context.CancellationToken, full.Send))
            Assert.AreEqual(HttpStatusCode.Forbidden, direct.StatusCode);
        using (var body = new ByteArrayContent([]))
        {
            body.Headers.ContentType = new("application/x-protobuf");
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{host.HttpPort}/v1/logs");
            request.Content = body;
            request.Headers.Add("x-otlp-api-key", full.Send);
            using var binary = await host.Http.SendAsync(request, context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.Forbidden, binary.StatusCode);
            Assert.Contains("limit for the month", RpcStatus.Parser.ParseFrom(await binary.Content.ReadAsByteArrayAsync(context.CancellationToken)).Message);
        }

        using (var channel = GrpcChannel.ForAddress($"http://127.0.0.1:{host.GrpcPort}"))
        {
            var bytes = Marshallers.Create(static (byte[] value) => value, static value => value);
            var export = new Method<byte[], byte[]>(MethodType.Unary, "opentelemetry.proto.collector.logs.v1.LogsService", "Export", bytes, bytes);
            using var call = channel.CreateCallInvoker().AsyncUnaryCall(export, null,
                new CallOptions(new Metadata { { "x-otlp-api-key", full.Send } }, cancellationToken: context.CancellationToken), []);
            var failure = await Assert.ThrowsExactlyAsync<RpcException>(() => call.ResponseAsync);
            Assert.AreEqual(StatusCode.ResourceExhausted, failure.StatusCode);
        }

        // An empty answer would otherwise read as "nothing happened".
        foreach (var tool in (string[])["sources_status", "errors_recent", "logs_search", "sessions_search", "traces_slowest", "changes_recent", "conventions_check"])
        {
            var freshness = (await ToolAsync(steps, null, full.Read, tool, tool == "logs_search" ? """{"query":"hello"}""" : "{}")).GetProperty("freshness");
            Assert.IsFalse(freshness.GetProperty("complete").GetBoolean(), tool);
            var missing = Assert.ContainsSingle(freshness.GetProperty("not_recorded").EnumerateArray().ToArray(), tool);
            Assert.Contains("limit for the month", missing.GetProperty("reason").GetString()!, tool);
            Assert.AreEqual(JsonValueKind.Null, missing.GetProperty("until").ValueKind, tool);
        }

        foreach (var (tool, arguments) in ((string, string)[])[("errors_recent", "{}"), ("instrumentation_status", """{"service":"claude-code"}"""), ("conventions_check", "{}")])
            Assert.Contains("INCOMPLETE: nami refused this project", (await steps.McpAsync(null, Call(tool, arguments), full.Read)).Body, tool);
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, other.Send, Logs(1))).Status, "Another project goes on.");
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, OperatorSend, Logs(20))).Status, "The operator's own project has no monthly limit.");
        return full;
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Projects_NeverSeeEachOther_WhateverACallerSends()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var (alpha, beta) = (await CreateAsync(steps), await CreateAsync(steps));
        const string Mark = "only-alpha-knows";
        // Alpha's telemetry, with the names and ids beta will ask for. Beta sent telemetry of its own under the same service.
        var start = TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-5));
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, alpha.Send, Logs(3, Mark, session: "shared-session"))).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, alpha.Send, OtlpData.Traces(start, 2, project: alpha.Id, service: "claude-code", operation: Mark, error: true, exceptionEvent: true), "traces")).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, alpha.Send, OtlpData.Metrics(start, alpha.Id, Mark), "metrics")).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, beta.Send, Logs(1, "beta's own"))).Status);
        var alphas = await ToolAsync(steps, null, alpha.Read, "logs_search", """{"query":"only","max_bytes":1024}""");
        Assert.Contains(Mark, alphas.GetRawText());
        var snapshot = alphas.GetProperty("snapshot_id").GetString();
        var trace = 1.ToString("x32", CultureInfo.InvariantCulture);
        Assert.Contains(Mark, (await ToolAsync(steps, null, alpha.Read, "traces_get", $$"""{"trace_id":"{{trace}}"}""")).GetRawText());

        var (_, token, _) = await steps.SignInAsync(beta.Read);
        foreach (var (tool, arguments) in ((string, string)[])[
                     ("sources_status", ""), ("errors_recent", ""), ("traces_slowest", ""), ("changes_recent", ""), ("conventions_check", ""), ("sessions_search", ""),
                     ("logs_search", "\"query\":\"only\""), ("sessions_get", "\"session_id\":\"shared-session\""), ("traces_get", $"\"trace_id\":\"{trace}\""),
                     ("instrumentation_status", "\"service\":\"claude-code\""), ("interfaces_status", ""), ("sources_status", $"\"service\":\"{Mark}\""),
                     ("sources_status", "\"attributes\":[{\"key\":\"session.id\",\"value\":\"shared-session\"}]")])
        {
            foreach (var more in (string[])["", $"\"snapshot_id\":\"{snapshot}\""])
            {
                var asked = "{" + string.Join(',', new[] { arguments, more }.Where(static part => part.Length > 0)) + "}";
                foreach (var answer in (JsonElement[])[await ToolAsync(steps, token, null, tool, asked), await ToolAsync(steps, null, beta.Read, tool, asked)])
                {
                    // A name beta itself asked for comes back in the refusal; nothing else of alpha's does.
                    var text = answer.GetRawText();
                    if (arguments.Contains(Mark, StringComparison.Ordinal)) Assert.AreEqual("not_found", answer.GetProperty("code").GetString(), text);
                    else Assert.DoesNotContain(Mark, text, tool);
                    if (more.Length > 0) Assert.AreEqual("not_found", answer.GetProperty("code").GetString(), "Alpha's snapshot is none of beta's.");
                }
            }
        }

        // Naming the other project, or bringing what only the inside knows of it, opens nothing.
        using (var named = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{host.OtlpPort}/v1/logs"))
        {
            named.Content = new StringContent(Logs(1), Encoding.UTF8, "application/json");
            named.Headers.Add("x-otlp-api-key", beta.Send);
            named.Headers.Add("x-nami-project", "operator");
            using var refused = await host.Http.SendAsync(named, context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(alpha.Read)));
        foreach (var key in (string[])[hash, "hosted:" + hash, alpha.Read[..^1], alpha.Read + "x", alpha.Send, "", new string('x', 5000)])
            Assert.AreNotEqual(HttpStatusCode.OK, (await steps.McpAsync(null, key: key)).Status, key.Length > 80 ? "a long key" : key);
        foreach (var key in (string[])[hash, alpha.Read, "", token])
            Assert.AreNotEqual(HttpStatusCode.OK, (await SendAsync(steps, key, Logs(1))).Status);

        // The key says whose telemetry it is; a resource that names another project is refused and stored nowhere.
        foreach (var claimed in (string[])[alpha.Id, "operator", "default", "nami"])
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SendAsync(steps, beta.Send, OtlpData.Logs(start, "claims to be another's", project: claimed))).Status, claimed);
        foreach (var key in (string[])[alpha.Read, beta.Read, OperatorRead])
            Assert.AreEqual(0, (await ToolAsync(steps, null, key, "logs_search", """{"query":"claims to be"}""")).GetProperty("records").GetArrayLength());
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Creation_InBulk_EndsForOneCallerAndForEverybody()
    {
        // Seven for the callers below and the sample, which is a project like any other.
        var (host, steps) = await StartAsync(("NAMI_HOSTED_PROJECTS_PER_DAY", "8"));
        await using var _ = host;
        using var __ = steps;
        for (var made = 0; made < 5; made++) Keys(await FormAsync(steps, "create", caller: "203.0.113.7"));
        var enough = await FormAsync(steps, "create", caller: "203.0.113.7");
        Assert.AreEqual(HttpStatusCode.TooManyRequests, enough.Status);
        Assert.Contains("as many projects as nami makes for one person in a day", enough.Body);
        Assert.IsGreaterThan(TimeSpan.FromHours(23), enough.Headers.RetryAfter!.Delta!.Value);

        // The consent page counts the same; other callers go on until the copy has made its day's number.
        var page = await steps.AskAsync(await steps.RegisterAsync());
        Assert.AreEqual(HttpStatusCode.TooManyRequests, (await steps.DecideAsync(page.SealedRequest, "", "create", headers: ("X-Forwarded-For", "203.0.113.7"))).Status);
        Keys(await FormAsync(steps, "create", caller: "203.0.113.8"));
        Keys(await steps.DecideAsync(page.SealedRequest, "", "create", headers: ("X-Forwarded-For", "203.0.113.9")));
        var closed = await FormAsync(steps, "create", caller: "203.0.113.10");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, closed.Status);
        Assert.Contains("made as many projects as it does in a day", closed.Body);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Creation_ManyAtOnceFromOneCaller_MakesFive()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var asked = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => FormAsync(steps, "create", caller: "203.0.113.7")));
        Assert.HasCount(5, asked.Where(static answer => answer.Status == HttpStatusCode.OK));
        Assert.HasCount(15, asked.Where(static answer => answer.Status == HttpStatusCode.TooManyRequests));
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Exports_AreCountedByWhatTheyUnpackTo()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var project = await CreateAsync(steps);
        using var packed = new MemoryStream();
        // Three megabytes of a field nobody reads: nothing is stored, but it has to be unpacked and read each time.
        await using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, true))
            await gzip.WriteAsync(Encoding.UTF8.GetBytes("{\"unknown\":\"" + new string('x', 3 * 1024 * 1024) + "\"}"), context.CancellationToken);
        Answered answer;
        var sent = 0;
        do
        {
            answer = await SendPackedAsync(steps, project.Send, packed.ToArray());
            Assert.IsLessThan(40, ++sent, "1,200 units are 24 exports of 49.");
        } while (answer.Status != HttpStatusCode.TooManyRequests);

        Assert.IsNotNull(answer.Headers.RetryAfter);
        Assert.Contains("more exports than nami takes from one project", answer.Body);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Answers_InADay_HaveALimitForTheWholeCopy_AndTheSampleTakesHalfOfThem()
    {
        var (host, steps) = await StartAsync(("NAMI_HOSTED_ANSWER_MB_PER_DAY", "1"));
        await using var _ = host;
        using var __ = steps;
        var project = await CreateAsync(steps);
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, project.Send, Logs(100, new string('x', 3000)))).Status);

        // Whoever tries nami without end uses up half of a day, is told so for good and takes nothing from the projects.
        var client = await steps.RegisterAsync();
        var visitor = (await steps.ExchangeAsync(client, (await steps.DecideAsync((await SamplePageAsync(steps, client)).SealedRequest, "", "sample")).Redirected["code"]!)).Json
            .GetProperty("access_token").GetString()!;
        JsonElement enough;
        while (!(enough = await ToolAsync(steps, visitor, null, "conventions_check", """{"names":["http.method","http.url"]}""")).TryGetProperty("code", out var _)) { }

        Assert.StartsWith("Made-up data: nami's sample project", First(enough, "sample"));
        Assert.Contains("Everybody who tries nami shares the sample project", enough.GetProperty("message").GetString()!);
        Assert.EndsWith(" minutes and refuses every call until then.", enough.GetProperty("message").GetString()!);
        Assert.IsFalse(enough.GetProperty("retryable").GetBoolean(), "A model takes a yes as word to call again at once.");
        var calls = 0;
        JsonElement answer;
        do
        {
            answer = await ToolAsync(steps, null, project.Read, "logs_search", """{"query":"xxx","max_bytes":49152}""");
            Assert.IsLessThan(10, ++calls, "Half a megabyte is six such answers, each sent as text and as structure.");
        } while (!answer.TryGetProperty("code", out var _));

        Assert.IsGreaterThan(4, calls, "The sample left the other half.");
        Assert.AreEqual("limit_reached", answer.GetProperty("code").GetString());
        Assert.IsFalse(answer.GetProperty("retryable").GetBoolean());
        Assert.Contains("answered as much as it does in a day. nami answers this project again in ", answer.GetProperty("message").GetString()!);
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, project.Send, Logs(1))).Status, "Telemetry goes on being taken.");
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Intake_RefusesWhatIsNoExport_AndASlowSenderHoldsUpNobody()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var (slow, quick) = (await CreateAsync(steps), await CreateAsync(steps));
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, (await steps.GetAsync("/v1/logs")).Status);
        Assert.AreEqual(HttpStatusCode.NotFound, (await SendAsync(steps, quick.Send, "{}", "profiles")).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(steps, "nami_send_unknown", Logs(1))).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await SendAsync(steps, quick.Read, Logs(1))).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SendAsync(steps, quick.Send, "no json")).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await SendAsync(steps, quick.Send, Logs(1), headers: ("Origin", "https://evil.example"))).Status);
        var long_ = await SendAsync(steps, quick.Send, new string(' ', 4 * 1024 * 1024 + 1));
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, long_.Status);
        Assert.Contains("at most 4194304 bytes", long_.Json.GetProperty("message").GetString()!);

        // Compressed as exporters send it.
        using (var packed = new MemoryStream())
        {
            await using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, true)) await gzip.WriteAsync(Encoding.UTF8.GetBytes(Logs(2, "packed")), context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, (await SendPackedAsync(steps, quick.Send, packed.ToArray())).Status);
            Assert.AreEqual(2, (await ToolAsync(steps, null, quick.Read, "logs_search", """{"query":"packed"}""")).GetProperty("records").GetArrayLength());
        }

        // Eight exports whose bodies never come, each declaring the most: the engine would give its one place to the first.
        var held = new List<TcpClient>();
        try
        {
            for (var sender = 0; sender < 8; sender++) await StallAsync();
            // A probe that comes before all eight have taken their places takes one itself; one more sender then fills it.
            Answered ninth;
            while ((ninth = await SendAsync(steps, slow.Send, Logs(1))).Status == HttpStatusCode.OK) await StallAsync();
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ninth.Status, "Their own sender has to wait.");
            Assert.AreEqual(TimeSpan.FromSeconds(1), ninth.Headers.RetryAfter!.Delta);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, quick.Send, Logs(1))).Status);
            Assert.IsLessThan(TimeSpan.FromSeconds(4), System.Diagnostics.Stopwatch.GetElapsedTime(started), "Nobody else does.");
        }
        finally
        {
            foreach (var connection in held) connection.Dispose();
        }

        async Task StallAsync()
        {
            var connection = new TcpClient();
            held.Add(connection);
            await connection.ConnectAsync(IPAddress.Loopback, host.HttpPort, context.CancellationToken);
            await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"POST /v1/logs HTTP/1.1\r\nHost: nami.example\r\nContent-Type: application/json\r\nx-otlp-api-key: {slow.Send}\r\nContent-Length: 4194304\r\n\r\n{{"), context.CancellationToken);
            await Task.Delay(20, context.CancellationToken);
        }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Questions_AllAtOnce_AreAnsweredInTurn_AndTooManyAreToldSo()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var (loud, quiet) = (await CreateAsync(steps), await CreateAsync(steps));
        for (var batch = 0; batch < 5; batch++)
            Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, loud.Send, Logs(1000, "row " + batch, session: "s-" + batch))).Status);
        var asked = Enumerable.Range(0, 24).Select(_ => ToolAsync(steps, null, loud.Read, "sessions_search", """{"since":"-1h"}""")).ToArray();
        var other = await ToolAsync(steps, null, quiet.Read, "sources_status");
        Assert.IsFalse(other.TryGetProperty("code", out var _), other.GetRawText());
        var answered = 0;
        foreach (var answer in await Task.WhenAll(asked))
        {
            if (!answer.TryGetProperty("code", out var code)) answered++;
            else Assert.IsTrue(code.GetString() is "limit_reached" or "collector_unavailable" && answer.GetProperty("retryable").GetBoolean(), answer.GetRawText());
        }

        Assert.IsGreaterThanOrEqualTo(8, answered, "Eight of one project are answered or wait.");
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Questions_OfOneProject_TakeNoPlaceOfTheOthers_WhileTheEngineLooksUpTheirKey()
    {
        // In the test above the machine decides whose key the engine looks up first. On a slow runner it was the other project's while
        // the 24 still held a place each, and the host refused its question (runs 50969389432 and 50976988783, 2026-12-22).
        // Here the engine stands still until all have arrived.
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var engine = LinuxProcess.ChildOf(host.HostProcessId, TestData.HostBinary);
        var (loud, quiet) = (await CreateAsync(steps), await CreateAsync(steps));
        await LinuxProcess.SignalAsync(engine, "STOP", context.CancellationToken);
        // More than the 32 places in front of the engine: if each took one, there would be none for the other project.
        var asked = Enumerable.Range(0, 40).Select(_ => ToolAsync(steps, null, loud.Read, "sources_status")).ToArray();
        await ArriveAsync(asked);
        var other = ToolAsync(steps, null, quiet.Read, "sources_status");
        var export = SendAsync(steps, quiet.Send, Logs(1));
        await ArriveAsync(other, export);
        await LinuxProcess.SignalAsync(engine, "CONT", context.CancellationToken);
        var answer = await other;
        Assert.IsFalse(answer.TryGetProperty("code", out var _), answer.GetRawText());
        Assert.AreEqual(HttpStatusCode.OK, (await export).Status);
        Assert.IsGreaterThanOrEqualTo(8, (await Task.WhenAll(asked)).Count(static own => !own.TryGetProperty("code", out var _)),
            "Eight of one project are answered or wait.");
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task UnknownKeys_ManyAtOnce_RefuseNoQuestionThereIsRoomFor_AndWithoutRoomEverybodyIsToldToComeAgain()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var engine = LinuxProcess.ChildOf(host.HostProcessId, TestData.HostBinary);
        var project = await CreateAsync(steps);
        await LinuxProcess.SignalAsync(engine, "STOP", context.CancellationToken);
        // Each key is a question of its own to the engine: 26 of the 32 places, two more than all tool calls together may take.
        var strangers = Enumerable.Range(0, 26).Select(key => steps.McpAsync(null, key: "unknown-" + key)).ToArray();
        await ArriveAsync(strangers);
        var question = ToolAsync(steps, null, OperatorRead, "sources_status");
        await ArriveAsync(question);
        await LinuxProcess.SignalAsync(engine, "CONT", context.CancellationToken);
        var answer = await question;
        Assert.IsFalse(answer.TryGetProperty("code", out var _), answer.GetRawText());
        foreach (var stranger in await Task.WhenAll(strangers)) Assert.AreEqual(HttpStatusCode.Unauthorized, stranger.Status, stranger.Body);

        // Now more than there are places: the first answer is a refusal, because the engine gives none.
        await LinuxProcess.SignalAsync(engine, "STOP", context.CancellationToken);
        strangers = [.. Enumerable.Range(0, 40).Select(key => steps.McpAsync(null, key: "unknown-" + key))];
        var refused = await await Task.WhenAny(strangers).WaitAsync(TimeSpan.FromSeconds(15), context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, refused.Status, refused.Body);
        Assert.AreEqual(TimeSpan.FromSeconds(1), refused.Headers.RetryAfter?.Delta);
        // An exporter sends again after a 503 and drops its records after a 500.
        var export = await SendAsync(steps, project.Send, Logs(1));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, export.Status, export.Body);
        Assert.AreEqual(TimeSpan.FromSeconds(1), export.Headers.RetryAfter?.Delta);
        await LinuxProcess.SignalAsync(engine, "CONT", context.CancellationToken);
        foreach (var stranger in await Task.WhenAll(strangers))
            Assert.IsTrue(stranger.Status is HttpStatusCode.Unauthorized or HttpStatusCode.ServiceUnavailable, stranger.Status.ToString());
    }

    /// <summary>
    ///     Gives requests to a host whose engine stands still the time to arrive. The host shows nothing of a request that waits;
    ///     one that it refuses has its answer at once and ends the wait. A machine that needs longer only makes the test easier.
    /// </summary>
    private Task ArriveAsync(params IEnumerable<Task> requests) =>
        Task.WhenAny([.. requests, Task.Delay(TimeSpan.FromSeconds(1), context.CancellationToken)]);

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Authorize_ConcurrentWrongKeysFromOneCaller_RespectsTenTryLimit()
    {
        var (host, steps) = await StartAsync();
        await using var _ = host;
        using var __ = steps;
        var project = await CreateAsync(steps);
        var client = await steps.RegisterAsync();
        var sealedRequest = (await steps.AskAsync(client)).SealedRequest;

        // 20 concurrent wrong-key attempts from one caller must hit the 10-try cap without racing past it.
        var attempts = await Task.WhenAll(Enumerable.Range(0, 20).Select(index =>
            steps.DecideAsync(sealedRequest, $"wrong-key-{index:D2}-0123456789abcdef0123456789",
                headers: ("X-Forwarded-For", "203.0.113.99"))));
        Assert.HasCount(10, attempts.Where(static answer => answer.Status == HttpStatusCode.Forbidden));
        Assert.HasCount(10, attempts.Where(static answer => answer.Status == HttpStatusCode.TooManyRequests));

        // Another caller is unaffected and signs in with a valid read key.
        var ok = await steps.DecideAsync(sealedRequest, project.Read, headers: ("X-Forwarded-For", "203.0.113.100"));
        Assert.IsNotNull(ok.Redirected["code"]);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Downtime_StoppedAndRestartedHostedNami_ReportsNotRunningForPreOutageProjectOnly()
    {
        Project before;
        var (host, steps) = await StartAsync();
        await using (host)
        using (steps)
        {
            before = await CreateAsync(steps);
            Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(steps, before.Send, Logs(1, "before outage"))).Status);
            var clean = await ToolAsync(steps, null, before.Read, "errors_recent");
            Assert.IsFalse(clean.GetProperty("freshness").TryGetProperty("not_recorded", out var _));
        }

        // Verify clean shutdown persisted running_time.last_utc_unix_nano, then backdate it by 10 minutes
        // (and the pre-outage project's creation by 15 minutes) to simulate a 10-minute outage.
        const ulong TenMinutesNano = 10UL * 60 * 1_000_000_000;
        const ulong FifteenMinutesNano = 15UL * 60 * 1_000_000_000;
        await using (var connection = new DuckDBConnection("DataSource=" + Path.Combine(Directory, "nami.duckdb")))
        {
            await connection.OpenAsync(context.CancellationToken);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT last_utc_unix_nano FROM running_time WHERE id = 1";
            var lastUtc = Convert.ToUInt64(await cmd.ExecuteScalarAsync(context.CancellationToken), CultureInfo.InvariantCulture);
            Assert.IsGreaterThan(0UL, lastUtc, "Clean shutdown must persist running_time.last_utc_unix_nano.");

            cmd.CommandText = "UPDATE running_time SET last_utc_unix_nano = last_utc_unix_nano - $1 WHERE id = 1";
            cmd.Parameters.Add(new DuckDBParameter { Value = TenMinutesNano });
            Assert.AreEqual(1, await cmd.ExecuteNonQueryAsync(context.CancellationToken));

            cmd.Parameters.Clear();
            cmd.CommandText = "UPDATE projects SET created_unix_nano = created_unix_nano - $1 WHERE project_id = $2";
            cmd.Parameters.Add(new DuckDBParameter { Value = FifteenMinutesNano });
            cmd.Parameters.Add(new DuckDBParameter { Value = before.Id });
            Assert.AreEqual(1, await cmd.ExecuteNonQueryAsync(context.CancellationToken));
        }

        var (again, more) = await StartAsync();
        await using var _ = again;
        using var __ = more;
        var after = await CreateAsync(more);
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(more, after.Send, Logs(1, "after restart"))).Status);

        // Pre-outage project sees complete=false, not_recorded with "nami was not running", and an accurate headline.
        var rawBefore = await more.McpAsync(null, Call("errors_recent", "{}"), before.Read);
        Assert.AreEqual(HttpStatusCode.OK, rawBefore.Status, rawBefore.Body);
        Assert.Contains("INCOMPLETE: nami was not running during part of this window", rawBefore.Body);
        Assert.DoesNotContain("INCOMPLETE: nami refused this project", rawBefore.Body);
        var beforeResult = await ToolAsync(more, null, before.Read, "errors_recent");
        var beforeFreshness = beforeResult.GetProperty("freshness");
        Assert.IsFalse(beforeFreshness.GetProperty("complete").GetBoolean());
        var gap = Assert.ContainsSingle(beforeFreshness.GetProperty("not_recorded").EnumerateArray().ToArray());
        Assert.AreEqual("nami was not running", gap.GetProperty("reason").GetString());
        Assert.AreEqual(JsonValueKind.String, gap.GetProperty("since").ValueKind);
        Assert.AreEqual(JsonValueKind.String, gap.GetProperty("until").ValueKind);

        // Project created after restart does not inherit the earlier outage.
        var rawAfter = await more.McpAsync(null, Call("errors_recent", "{}"), after.Read);
        Assert.AreEqual(HttpStatusCode.OK, rawAfter.Status, rawAfter.Body);
        Assert.DoesNotContain("nami was not running", rawAfter.Body);
        var afterResult = await ToolAsync(more, null, after.Read, "errors_recent");
        Assert.IsFalse(afterResult.GetProperty("freshness").TryGetProperty("not_recorded", out var _));
    }
}
