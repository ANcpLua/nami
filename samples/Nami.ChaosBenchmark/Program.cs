using System.Diagnostics;
using System.Diagnostics.Metrics;
using Anthropic;
using Anthropic.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using Nami.ChaosBenchmark;
using Nami.SemanticConventions;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

const string SourceName = "Nami.ChaosBenchmark";
const string AnthropicSdkSource = "com.anthropic.sdk.csharp*";
const string DefaultModel = "claude-sonnet-5-5";
const string OtlpApiKeyHeader = "x-otlp-api-key";
const string ProjectHeader = "x-nami-project";
const long NamiDefaultMaxAttributeBytes = 256 * 1024;

var otlpBaseUri = new Uri(Environment.GetEnvironmentVariable("NAMI_OTLP_ENDPOINT") ?? "http://127.0.0.1:4318");
var mcpEndpoint = Environment.GetEnvironmentVariable("NAMI_MCP_ENDPOINT");
var namiIngestKey = Environment.GetEnvironmentVariable("NAMI_OTLP_API_KEY");
var namiReadKey = Environment.GetEnvironmentVariable("NAMI_MCP_API_KEY") ?? namiIngestKey;
var projectId = Environment.GetEnvironmentVariable("NAMI_PROJECT_ID") ?? "chaos-benchmark";
var model = Environment.GetEnvironmentVariable("ANTHROPIC_MODEL") ?? DefaultModel;

var builder = Host.CreateApplicationBuilder(args);

var resource = ResourceBuilder.CreateDefault()
    .AddService(SourceName, serviceVersion: "0.1.0")
    .AddAttributes([new KeyValuePair<string, object>(NamiAttributes.ProjectId, projectId)]);

static void ConfigureOtlp(OtlpExporterOptions options, Uri baseUri, string path, string? apiKey, string project)
{
    options.Protocol = OtlpExportProtocol.HttpProtobuf;
    options.Endpoint = new Uri(baseUri, path);
    var headers = new List<string>();
    if (!string.IsNullOrWhiteSpace(apiKey))
    {
        headers.Add($"{OtlpApiKeyHeader}={apiKey}");
    }

    if (!string.IsNullOrWhiteSpace(project))
    {
        headers.Add($"{ProjectHeader}={project}");
    }

    if (headers.Count > 0)
    {
        options.Headers = string.Join(",", headers);
    }
}

// AOT-safe telemetry: Nami.SemanticConventions + ActivitySource/Meter; OTLP exporter is the single OTel package exception.
// Anthropic SDK emits LLM spans under com.anthropic.sdk.csharp*; SourceName carries chaos + ToolLoopTracker spans without duplicate LLM spans.
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .SetResourceBuilder(resource)
        .AddSource(SourceName)
        .AddSource(AnthropicSdkSource)
        .AddOtlpExporter(options => ConfigureOtlp(options, otlpBaseUri, "/v1/traces", namiIngestKey, projectId)))
    .WithMetrics(metrics => metrics
        .SetResourceBuilder(resource)
        .AddMeter(SourceName)
        .AddOtlpExporter(options => ConfigureOtlp(options, otlpBaseUri, "/v1/metrics", namiIngestKey, projectId)));

builder.Logging.AddOpenTelemetry(logging =>
{
    logging.SetResourceBuilder(resource);
    logging.IncludeFormattedMessage = true;
    logging.IncludeScopes = true;
    logging.AddOtlpExporter(options => ConfigureOtlp(options, otlpBaseUri, "/v1/logs", namiIngestKey, projectId));
});

using var host = builder.Build();
await host.StartAsync();

var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
var meterFactory = host.Services.GetRequiredService<IMeterFactory>();

using var activitySource = new ActivitySource(SourceName);
using var meter = meterFactory.Create(SourceName);
var toolCallCounter = meter.CreateCounter<int>(Metrics.GenAiInvokeAgentToolCalls.Name);
var toolLoopTracker = new ToolLoopTracker(activitySource, toolCallCounter);

// Attach nami's 6 live read-only MCP tools when NAMI_MCP_ENDPOINT is configured.
HttpClientTransport? mcpTransport = null;
McpClient? mcpClient = null;
IList<AITool> mcpTools = [];
if (!string.IsNullOrWhiteSpace(mcpEndpoint))
{
    var transportOptions = new HttpClientTransportOptions
    {
        Endpoint = new Uri(mcpEndpoint),
        Name = "nami-chaos-benchmark",
    };
    if (!string.IsNullOrWhiteSpace(namiReadKey))
    {
        transportOptions.AdditionalHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [OtlpApiKeyHeader] = namiReadKey,
        };
    }

    mcpTransport = new HttpClientTransport(transportOptions);
    mcpClient = await McpClient.CreateAsync(mcpTransport);
    mcpTools = [.. await mcpClient.ListToolsAsync()];
}

await using var mcpTransportScope = mcpTransport;
await using var mcpScope = mcpClient;

// Official Anthropic SDK with native OTel content capture aligned to nami's 256 KiB attribute bound (IngestLimits.DefaultMaxValueUtf8Bytes).
using var anthropicClient = new AnthropicClient
{
    OpenTelemetry = new()
    {
        Traces = new()
        {
            ContentMode = OpenTelemetryContentMode.Content,
            MaxContentBytes = NamiDefaultMaxAttributeBytes,
        },
    },
};

var evaluator = new RootCauseEvaluator();

foreach (var scenario in ChaosScenarios.All)
{
    toolLoopTracker.Reset();
    await scenario.InjectAsync(activitySource, CancellationToken.None);

    var scopedClient = anthropicClient.WithOptions(options => options with
    {
        OpenTelemetryRequest = new() { ConversationId = $"chaos-{scenario.Id}" },
    });

    using var chatClient = scopedClient
        .AsIChatClient(defaultModelId: model, thinkingMode: AnthropicThinkingMode.Adaptive)
        .AsBuilder()
        .ConfigureOptions(options => options.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium })
        .Build();

    var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions
    {
        Name = "NamiChaosInvestigator",
        ChatOptions = new ChatOptions
        {
            Instructions = """
                You are an observability investigator for nami.
                Use only nami's 6 read-only MCP tools to inspect the injected telemetry for the given scenario
                and identify the exact root cause concisely.
                """,
            Tools = mcpTools,
            MaxOutputTokens = 1024,
        },
    })
        .AsBuilder()
        .UseLogging(loggerFactory)
        .Use(toolLoopTracker.TrackToolCallAsync)
        .Build();

    var prompt = $"Investigate chaos scenario '{scenario.Id}' in project '{projectId}' and state the root cause.";
    var response = await agent.RunAsync(prompt);

    var totalTokens = response.Usage?.TotalTokenCount ?? 0;
    var evalResult = await evaluator.EvaluateAsync(
        [new ChatMessage(ChatRole.User, prompt)],
        new ChatResponse(new ChatMessage(ChatRole.Assistant, response.Text)),
        additionalContext: [new ChaosEvalContext(scenario.Id, scenario.ExpectedRootCauseKeyword, toolLoopTracker.TotalToolCalls, totalTokens)]);

    var hit = evalResult.Get<BooleanMetric>(RootCauseEvaluator.RootCauseHitMetric).Value;
    Console.WriteLine($"[{scenario.Id}] hit={hit} toolCalls={toolLoopTracker.TotalToolCalls} loops={toolLoopTracker.RepeatedToolLoops} tokens={totalTokens}");
}

await host.StopAsync();
