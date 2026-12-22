using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace Nami.EndToEndTests.SignIn;

/// <summary>An answer of the sign-in, read to its end.</summary>
internal sealed record Answered(HttpStatusCode Status, HttpResponseHeaders Headers, string Body)
{
    internal JsonElement Json
    {
        get
        {
            using var document = JsonDocument.Parse(Body);
            return document.RootElement.Clone();
        }
    }

    internal string? Error => Json.TryGetProperty("error", out var error) ? error.GetString() : null;

    /// <summary>The parameters the browser is sent back to the program with; the test fails when it is not sent anywhere.</summary>
    internal System.Collections.Specialized.NameValueCollection Redirected
    {
        get
        {
            Assert.AreEqual(HttpStatusCode.SeeOther, Status, Body);
            return HttpUtility.ParseQueryString(Headers.Location!.Query);
        }
    }

    /// <summary>What the consent page's form carries back.</summary>
    internal string SealedRequest => Regex.Match(Body, "name=\"request\" value=\"([^\"]+)\"").Groups[1].Value;
}

/// <summary>
///     The two parties in front of nami's sign-in: the program that wants access and the person's browser. Each step
///     sends one request as they do; nothing is followed or repeated by itself.
/// </summary>
internal sealed class SignInSteps(McpHarness host, string origin, CancellationToken cancellationToken) : IDisposable
{
    internal const string Callback = "http://localhost:3118/callback";
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });

    internal string Verifier { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    internal string Resource => origin + "/mcp";

    public void Dispose() => _http.Dispose();

    internal async Task<Answered> SendAsync(HttpMethod method, string path, HttpContent? content = null,
        params (string Name, string? Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{host.HttpPort}{path}");
        request.Content = content;
        request.Headers.Host = new Uri(origin).Authority;
        foreach (var (name, value) in headers)
        {
            if (name is "Host") request.Headers.Host = value;
            else if (value is not null) request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return new Answered(response.StatusCode, response.Headers, await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
    }

    internal Task<Answered> GetAsync(string path) => SendAsync(HttpMethod.Get, path);

    /// <summary>tools/list or a tool call with an access token, with a project key, or with neither.</summary>
    internal Task<Answered> McpAsync(string? token, string body = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
        string? key = null, string query = "")
    {
        return SendAsync(HttpMethod.Post, "/mcp" + query, new StringContent(body, Encoding.UTF8, "application/json"),
            ("Accept", "application/json, text/event-stream"), ("Authorization", token is null ? null : "Bearer " + token), ("x-otlp-api-key", key));
    }

    internal Task<Answered> RegisterAsync(string document) =>
        SendAsync(HttpMethod.Post, "/register", new StringContent(document, Encoding.UTF8, "application/json"));

    /// <summary>A registered program with <see cref="Callback" />: its client id.</summary>
    internal async Task<string> RegisterAsync()
    {
        var registered = await RegisterAsync($$"""{"client_name":"Test program","redirect_uris":["{{Callback}}"]}""").ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Created, registered.Status, registered.Body);
        return registered.Json.GetProperty("client_id").GetString()!;
    }

    /// <summary>GET /authorize as Claude sends it; <paramref name="changes" /> replaces parameters, or drops them with null.</summary>
    internal Task<Answered> AskAsync(string client, params (string Name, string? Value)[] changes)
    {
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = client, ["redirect_uri"] = Callback, ["state"] = "state-of-the-test",
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier))), ["code_challenge_method"] = "S256",
            ["scope"] = "read", ["resource"] = Resource
        };
        foreach (var (name, value) in changes) query[name] = value;
        return GetAsync("/authorize?" + string.Join('&', query.Where(static pair => pair.Value is not null)
            .Select(static pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value!)}")));
    }

    /// <summary>The person's answer on the consent page, as a browser sends the form.</summary>
    internal Task<Answered> DecideAsync(string sealedRequest, string key, string answer = "allow", string? from = "",
        params (string Name, string? Value)[] headers)
    {
        return SendAsync(HttpMethod.Post, "/authorize", Form(("request", sealedRequest), ("key", key), ("answer", answer)),
            [("Origin", from is "" ? origin : from), .. headers]);
    }

    /// <summary>Consent from the page to the code.</summary>
    internal async Task<string> CodeAsync(string client, string key, string redirectUri = Callback)
    {
        var page = await AskAsync(client, ("redirect_uri", redirectUri)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, page.Status, page.Body);
        var sent = (await DecideAsync(page.SealedRequest, key).ConfigureAwait(false)).Redirected;
        Assert.AreEqual("state-of-the-test", sent["state"]);
        Assert.AreEqual(origin, sent["iss"]);
        return sent["code"] ?? throw new InvalidOperationException("No code: " + sent);
    }

    internal Task<Answered> PostAsync(string path, params (string Name, string Value)[] fields) =>
        SendAsync(HttpMethod.Post, path, Form(fields));

    internal Task<Answered> ExchangeAsync(string client, string code, string? verifier = null, string redirectUri = Callback, string? resource = null) =>
        PostAsync("/token", ("grant_type", "authorization_code"), ("client_id", client), ("code", code),
            ("code_verifier", verifier ?? Verifier), ("redirect_uri", redirectUri), ("resource", resource ?? Resource));

    internal Task<Answered> RefreshAsync(string client, string refreshToken, string? resource = null) =>
        PostAsync("/token", ("grant_type", "refresh_token"), ("client_id", client), ("refresh_token", refreshToken), ("resource", resource ?? Resource));

    /// <summary>The whole sign-in: the program's id and its tokens.</summary>
    internal async Task<(string Client, string Access, string Refresh)> SignInAsync(string key)
    {
        var client = await RegisterAsync().ConfigureAwait(false);
        var answer = await ExchangeAsync(client, await CodeAsync(client, key).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, answer.Status, answer.Body);
        return (client, answer.Json.GetProperty("access_token").GetString()!, answer.Json.GetProperty("refresh_token").GetString()!);
    }

    private static FormUrlEncodedContent Form(params (string Name, string Value)[] fields) =>
        new(fields.Select(static field => KeyValuePair.Create(field.Name, field.Value)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
