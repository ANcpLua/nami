using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace Nami.Samples.Common;

internal sealed class NamiMcpSession : IAsyncDisposable
{
    private readonly HttpClientTransport? _transport;
    private McpClient? _client;

    private NamiMcpSession(HttpClientTransportOptions? transportOptions) =>
        _transport = transportOptions is null ? null : new HttpClientTransport(transportOptions);

    public IList<AITool> Tools { get; private set; } = [];

    public static async Task<NamiMcpSession> ConnectAsync(
        NamiSampleOptions options,
        string clientName,
        CancellationToken cancellationToken = default)
    {
        if (options.McpEndpoint is null)
        {
            return new NamiMcpSession(null);
        }

        var transportOptions = new HttpClientTransportOptions { Endpoint = options.McpEndpoint, Name = clientName };

        if (options.McpApiKey is not null)
        {
            transportOptions.AdditionalHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [NamiSampleOptions.OtlpApiKeyHeader] = options.McpApiKey
            };
        }

        var session = new NamiMcpSession(transportOptions);
        try
        {
            await session.InitializeAsync(cancellationToken);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }

        if (_transport is not null)
        {
            await _transport.DisposeAsync();
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_transport is null)
        {
            return;
        }

        _client = await McpClient.CreateAsync(_transport, cancellationToken: cancellationToken);
        Tools = [.. await _client.ListToolsAsync(cancellationToken: cancellationToken)];
    }
}
