using System.ClientModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;
using OpenAI;
using OpenAI.Chat;

// An application as its developer writes it: a model that may call a tool, and the tool on an MCP server.
// Nothing in this file names telemetry. The reference to nami in the project file is all there is.

if (args is ["--tool-server"])
{
    // The same program is its own MCP server, started by the client below over stdio.
    var options = new McpServerOptions { ToolCollection = [McpServerTool.Create(new Forecast())] };
    await using var transport = new StdioServerTransport("forecast");
    await using var server = McpServer.Create(transport, options);
    await server.RunAsync();
    return;
}

var endpoint = new Uri(Environment.GetEnvironmentVariable("SAMPLE_MODEL_ENDPOINT") ?? "http://127.0.0.1:11434/v1");
var model = Environment.GetEnvironmentVariable("SAMPLE_MODEL") ?? "local-model";
var key = Environment.GetEnvironmentVariable("SAMPLE_MODEL_KEY") ?? "local";

await using var mcp = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
{
    Name = "forecast",
    Command = Environment.ProcessPath!,
    Arguments = ["--tool-server"]
}));
var tools = await mcp.ListToolsAsync();

using var chat = new ChatClient(model, new ApiKeyCredential(key), new OpenAIClientOptions { Endpoint = endpoint })
    .AsIChatClient()
    .AsBuilder()
    .UseFunctionInvocation()
    .Build();
var answer = await chat.GetResponseAsync("What is the weather in Wien?", new ChatOptions { Tools = [.. tools] });
Console.WriteLine(answer.Text);

/// <summary>The one tool of the server: a forecast that is always the same.</summary>
internal sealed class Forecast : AIFunction
{
    public override string Name => "get_forecast";

    public override string Description => "The weather forecast for a city.";

    public override JsonElement JsonSchema { get; } = JsonDocument.Parse(
        """{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}""").RootElement;

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
        new($"Sunny in {arguments["city"]}, 4 °C.");
}
