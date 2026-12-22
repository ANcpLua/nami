using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Nami.EndToEndTests.SignIn;

/// <summary>
///     Stands in for https://claude.ai, from which nami reads the documents Claude identifies itself with. The published
///     binary has no switch for tests: it is started behind an HTTPS proxy, this one, and with one more certificate
///     authority, so what it does here is what it does on the Internet. Every address it asks for is recorded.
/// </summary>
internal sealed class ClaudeSite : IAsyncDisposable
{
    internal const string ClaudeCode = "https://claude.ai/oauth/claude-code-client-metadata";
    internal const string Claude = "https://claude.ai/oauth/mcp-oauth-client-metadata";

    private readonly X509Certificate2 _certificate;
    private readonly string _certificateFile;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;

    internal ClaudeSite(string directory)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=claude.ai", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("claude.ai");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        // Through PKCS#12, because SslStream on macOS takes no key that exists in memory only.
        _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        System.IO.Directory.CreateDirectory(directory);
        _certificateFile = Path.Combine(directory, "claude-site.pem");
        File.WriteAllText(_certificateFile, made.ExportCertificatePem());
        _listener.Start();
        _serving = ServeAsync();
    }

    /// <summary>The response to the next requests: a full HTTP/1.1 response without its Connection header.</summary>
    internal Func<string, string> Answer { get; set; } = static path => Json(Document("https://claude.ai" + path));

    /// <summary>The head of every request that reached the site, and of every tunnel to another host that was asked for.</summary>
    internal ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>The environment that makes a host ask this site for claude.ai.</summary>
    internal Dictionary<string, string?> Environment => new()
    {
        ["HTTPS_PROXY"] = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}",
        ["HTTP_PROXY"] = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}",
        ["NO_PROXY"] = null, ["no_proxy"] = null,
        ["NODE_EXTRA_CA_CERTS"] = _certificateFile
    };

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        await _serving.ConfigureAwait(false);
        _listener.Dispose();
        _certificate.Dispose();
        _stop.Dispose();
    }

    /// <summary>The document as claude.ai served it on 2026-12-22, for the id given.</summary>
    internal static string Document(string id)
    {
        return id == ClaudeCode
            ? $$"""{"client_id":"{{id}}","client_name":"Claude Code","client_uri":"https://claude.ai","redirect_uris":["http://localhost/callback","http://127.0.0.1/callback"],"grant_types":["authorization_code","refresh_token"],"response_types":["code"],"application_type":"native","token_endpoint_auth_method":"none"}"""
            : $$"""{"client_id":"{{id}}","client_name":"Claude","client_uri":"https://claude.ai","redirect_uris":["https://claude.ai/api/mcp/auth_callback"],"grant_types":["authorization_code","refresh_token","urn:ietf:params:oauth:grant-type:jwt-bearer"],"response_types":["code"],"token_endpoint_auth_method":"none"}""";
    }

    internal static string Json(string body)
    {
        return $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nCache-Control: public, max-age=300\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
    }

    private async Task ServeAsync()
    {
        var connections = new List<Task>();
        try
        {
            while (true) connections.Add(AnswerAsync(await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false)));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            await Task.WhenAll(connections).ConfigureAwait(false);
        }
    }

    private async Task AnswerAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var tunnel = client.GetStream();
                var asked = await ReadHeadAsync(tunnel).ConfigureAwait(false);
                if (!asked.StartsWith("CONNECT claude.ai:443 ", StringComparison.Ordinal))
                {
                    Requests.Enqueue(asked);
                    return;
                }

                await tunnel.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), _stop.Token).ConfigureAwait(false);
                await using var tls = new SslStream(tunnel);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token)
                    .ConfigureAwait(false);
                var request = await ReadHeadAsync(tls).ConfigureAwait(false);
                Requests.Enqueue(request);
                var response = Answer(request.Split(' ')[1]).Replace("\r\n\r\n", "\r\nConnection: close\r\n\r\n", StringComparison.Ordinal);
                await tls.WriteAsync(Encoding.UTF8.GetBytes(response), _stop.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
            {
                // nami hung up, which it does on an answer that is too long, or the test is over.
            }
        }
    }

    private async Task<string> ReadHeadAsync(Stream stream)
    {
        var head = new List<byte>();
        var next = new byte[1];
        while (!head.TakeLast(4).SequenceEqual("\r\n\r\n"u8.ToArray()) && await stream.ReadAsync(next, _stop.Token).ConfigureAwait(false) == 1)
            head.Add(next[0]);
        return Encoding.UTF8.GetString([.. head]);
    }
}
