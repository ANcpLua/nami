using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace Nami.Samples.Common;

internal sealed class NamiMcpSession : IAsyncDisposable
{
    private static readonly NamiMcpSession s_empty = new();

    private readonly HttpClientTransport? _transport;
    private McpClient? _client;

    private NamiMcpSession() => Tools = Array.Empty<AITool>();

    private NamiMcpSession(HttpClientTransportOptions transportOptions)
    {
        _transport = new HttpClientTransport(transportOptions);
        Tools = Array.Empty<AITool>();
    }

    public IList<AITool> Tools { get; private set; }

    public static async Task<NamiMcpSession> ConnectAsync(
        NamiSampleOptions options,
        string clientName,
        CancellationToken cancellationToken = default)
    {
        if (options.McpEndpoint is null)
        {
            return s_empty;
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
            session._client = await McpClient.CreateAsync(session._transport!, cancellationToken: cancellationToken);
            AITool[] tools = [.. await session._client.ListToolsAsync(cancellationToken: cancellationToken)];
            session.Tools = tools;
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
}
