using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Nami.Tests;
using Nami.Tests.Infrastructure;

namespace Nami.EndToEndTests;

/// <summary>
///     Starts the TypeScript MCP server under Bun and connects through stdio or HTTP using the .NET MCP client SDK.
///     The client SDK is a test dependency used to exercise MCP initialization, tool discovery, and tool calls
///     against the production TypeScript server, verifying interoperability between the two SDKs.
/// </summary>
internal sealed class McpHarness : IAsyncDisposable
{
    private McpClient? _client;
    private OwnedProcess? _process;
    private Task<string>? _stderr;
    private Task<string>? _stdout;
    private HttpClientTransport? _transport;

    private McpHarness()
    {
    }

    internal McpClient Client => _client ?? throw new InvalidOperationException("MCP startup has not completed.");
    internal HttpClient Http { get; } = new();
    internal int HttpPort { get; private set; }

    /// <summary>The ready manifest the host wrote; only a harness started with <c>readyManifest</c> has one.</summary>
    internal JsonElement ReadyManifest { get; private set; }

    /// <summary>Where the host writes its ready manifest; null unless the harness was started with <c>readyManifest</c>.</summary>
    internal string? ReadyFile { get; private set; }

    /// <summary>The Bun host's process id; only the HTTP harness owns the host process.</summary>
    internal int HostProcessId =>
        _process?.Id ?? throw new InvalidOperationException("The stdio harness does not own the host process.");

    internal int HostExitCode =>
        _process?.ExitCode ?? throw new InvalidOperationException("The stdio harness does not own the host process.");

    /// <summary>Waits for the host process to end by itself; false when it still runs at the deadline.</summary>
    internal async Task<bool> WaitForHostExitAsync(TimeSpan deadline, CancellationToken cancellationToken)
    {
        var process = _process ?? throw new InvalidOperationException("The stdio harness does not own the host process.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(deadline);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
    internal int OtlpPort { get; private set; }
    internal int GrpcPort { get; private set; }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null) await _client.DisposeAsync().ConfigureAwait(false);
        if (_transport is not null) await _transport.DisposeAsync().ConfigureAwait(false);
        if (_process is not null)
        {
            if (!_process.HasExited)
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    await _process.TerminateAsync(shutdown.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    await _process.KillAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }

            await _process.KillAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_stderr is not null) await _stderr.ConfigureAwait(false);
                if (_stdout is not null) await _stdout.ConfigureAwait(false);
            }
            finally
            {
                await _process.DisposeAsync().ConfigureAwait(false);
            }
        }

        Http.Dispose();
    }

    /// <summary>
    ///     A host that exports its own telemetry to itself, which nami does only on an OTLP port it was given
    ///     (NamiSelfTelemetry.cs). Another process can take the port between the probe and the engine's bind; then
    ///     the host ends with "address already in use", and the next attempt takes another port.
    /// </summary>
    internal static async Task<McpHarness> StartSelfObservedAsync(string binary, string directory,
        CancellationToken cancellationToken, string keys, string readKey)
    {
        for (var attempt = 1;; attempt++)
        {
            var port = LoopbackPort.Next();
            try
            {
                return await StartAsync(binary, false, Path.Combine(directory, "attempt-" + attempt.ToString(CultureInfo.InvariantCulture)),
                    cancellationToken, keys, readKey, new Dictionary<string, string?>
                    {
                        ["NAMI_OTLP_PORT"] = port.ToString(CultureInfo.InvariantCulture)
                    }).ConfigureAwait(false);
            }
            catch (InvalidOperationException error) when (attempt < 5 &&
                error.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
            {
            }
        }
    }

    /// <param name="environment">Further engine settings, such as <c>NAMI_RETENTION_DAYS</c>; they override the defaults.</param>
    /// <param name="readyManifest">
    ///     The three listeners get port 0, the host writes its ready manifest and the harness takes the ports from that
    ///     file. A harness that picked free ports itself lost one to another test's host before its own had started:
    ///     "address already in use" in run 49620063298, 2026-12-15. False only for a test of a host without the file.
    /// </param>
    internal static async Task<McpHarness> StartAsync(string binary, bool stdio, string directory,
        CancellationToken cancellationToken, string? keys = null, string? readKey = null,
        IReadOnlyDictionary<string, string?>? environment = null, bool readyManifest = true)
    {
        Directory.CreateDirectory(directory);
        var env = new Dictionary<string, string?>
        {
            ["NAMI_PORT"] = "0",
            ["NAMI_OTLP_PORT"] = "0",
            ["NAMI_GRPC_PORT"] = "0",
            ["NAMI_DATA_PATH"] = Path.Combine(directory, "nami.duckdb"),
            ["NAMI_OTLP_AUTH_MODE"] = keys is null ? "Unsecured" : "ApiKey",
            ["NAMI_OTLP_PROJECT_KEYS"] = keys,
            ["DOTNET_ENVIRONMENT"] = "Development"
        };
        if (readyManifest) env["NAMI_READY_FILE"] = Path.Combine(directory, "ready.json");
        foreach (var pair in environment ?? new Dictionary<string, string?>())
            env[pair.Key] = pair.Value;
        var command = Path.Combine(ProcessRunner.RepositoryRoot, "artifacts", "publish", "nami-mcp");
        var args = new List<string>
        {
            "--engine", binary
        };
        if (stdio) args.Add("--stdio");
        var options = new McpClientOptions
            { ProtocolVersion = "2026-07-28", InitializationTimeout = TimeSpan.FromSeconds(30) };
        if (stdio)
        {
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Command = command, Arguments = args, WorkingDirectory = directory,
                EnvironmentVariables = env, ShutdownTimeout = TimeSpan.FromSeconds(5)
            });
            var fixture = new McpHarness();
            try
            {
                fixture._client = await McpClient.CreateAsync(transport, options, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                // MCP startup follows the engine-ready handshake; stdio has no HTTP health listener.
                if (readyManifest) await fixture.ReadManifestAsync(env["NAMI_READY_FILE"]!, cancellationToken).ConfigureAwait(false);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        var start = new ProcessStartInfo(command)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = directory
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var pair in env) start.Environment[pair.Key] = pair.Value;
        var host = new McpHarness();
        try
        {
            host._process = await OwnedProcess.StartAsync(start, cancellationToken).ConfigureAwait(false);
            host._stderr = host._process.StandardError.ReadToEndAsync(CancellationToken.None);
            host._stdout = host._process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            if (readyManifest) await host.ReadManifestAsync(env["NAMI_READY_FILE"]!, cancellationToken).ConfigureAwait(false);
            await host.WaitForHealthAsync(cancellationToken).ConfigureAwait(false);
            var headers = readKey is null ? null : new Dictionary<string, string> { ["x-otlp-api-key"] = readKey };
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri($"http://127.0.0.1:{host.HttpPort}/mcp"), AdditionalHeaders = headers
            });
            host._transport = transport;
            host._client = await McpClient.CreateAsync(transport, options, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return host;
        }
        catch
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Waits until the host has renamed its ready manifest into place, then takes the three ports from it.</summary>
    private async Task ReadManifestAsync(string path, CancellationToken cancellationToken)
    {
        ReadyFile = path;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            while (!File.Exists(path))
            {
                if (_process?.HasExited == true)
                {
                    var exitCode = _process.ExitCode;
                    await _process.KillAsync(linked.Token).ConfigureAwait(false);
                    var error = await _stderr!.WaitAsync(linked.Token).ConfigureAwait(false);
                    throw new InvalidOperationException($"Nami exited ({exitCode}): {error}");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException error) when (timeout.IsCancellationRequested &&
                                                       !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Nami did not write its ready manifest.", error);
        }

        // The host renames the finished file into place, so the first read sees all of it.
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
        ReadyManifest = document.RootElement.Clone();
        // With --stdio the host has no MCP listener, and the manifest says null.
        if (ReadyManifest.GetProperty("mcp").GetString() is { } mcp) HttpPort = new Uri(mcp).Port;
        OtlpPort = new Uri(ReadyManifest.GetProperty("otlp_http").GetString()!).Port;
        GrpcPort = new Uri(ReadyManifest.GetProperty("otlp_grpc").GetString()!).Port;
    }

    private async Task WaitForHealthAsync(CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        Exception? lastRequestError = null;
        try
        {
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (_process?.HasExited == true)
                {
                    var exitCode = _process.ExitCode;
                    // The ownership host keeps the output pipes open after the child exits.
                    // Terminate it before draining, otherwise startup and cleanup wait on each other.
                    await _process.KillAsync(linked.Token).ConfigureAwait(false);
                    var error = await _stderr!.WaitAsync(linked.Token).ConfigureAwait(false);
                    throw new InvalidOperationException($"Nami exited ({exitCode}): {error}");
                }
                try
                {
                    using var response = await Http.GetAsync($"http://127.0.0.1:{HttpPort}/health", linked.Token)
                        .ConfigureAwait(false);
                    if (response.IsSuccessStatusCode) return;
                }
                catch (HttpRequestException error)
                {
                    lastRequestError = error;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, linked.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException error) when (timeout.IsCancellationRequested &&
                                                       !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Nami health endpoint did not become ready.", lastRequestError ?? error);
        }
    }

    internal ValueTask<CallToolResult> CallAsync(string name, string json, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(json);
        return Client.CallToolAsync(new CallToolRequestParams
        {
            Name = name, Arguments = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())
        }, cancellationToken);
    }

    internal async Task<HttpResponseMessage> SendJsonAsync(string signal, string json,
        CancellationToken cancellationToken, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{OtlpPort}/v1/{signal}");
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (key is not null) request.Headers.Add("x-otlp-api-key", key);
        return await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}

internal static class ToolAnswers
{
    /// <summary>
    ///     The JSON object of a tool call's answer: the structured content of a result, and the second text of an error.
    ///     An error with structured content fails the test, because that would have to match the tool's output schema.
    /// </summary>
    internal static JsonElement Content(CallToolResult result)
    {
        if (result.IsError != true)
        {
            return (object?)result.StructuredContent is JsonElement json
                ? json
                : throw new InvalidOperationException("No structured content");
        }

        Assert.IsNull((object?)result.StructuredContent, "An error must not carry structured content.");
        Assert.HasCount(2, result.Content);
        using var error = JsonDocument.Parse(Assert.IsExactInstanceOfType<TextContentBlock>(result.Content[1]).Text);
        return error.RootElement.Clone();
    }
}
