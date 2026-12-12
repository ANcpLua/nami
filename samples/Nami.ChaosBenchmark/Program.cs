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
using Nami.ChaosBenchmark;
using Nami.SemanticConventions;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

const string SourceName = "Nami.ChaosBenchmark";
const string AnthropicSdkSource = "com.anthropic.sdk.csharp*";
const string DefaultModel = "claude-sonnet-4-6";

var otlpBaseUri = new Uri(Environment.GetEnvironmentVariable("NAMI_OTLP_ENDPOINT") ?? "http://127.0.0.1:4318");
var namiApiKey = Environment.GetEnvironmentVariable("NAMI_API_KEY");
var model = Environment.GetEnvironmentVariable("ANTHROPIC_MODEL") ?? DefaultModel;

var builder = Host.CreateApplicationBuilder(args);

var resource = ResourceBuilder.CreateDefault()
    .AddService(SourceName, serviceVersion: "0.1.0")
    .AddAttributes([new KeyValuePair<string, object>(NamiAttributes.ProjectId, "chaos-benchmark")]);

static void ConfigureOtlp(OtlpExporterOptions options, Uri baseUri, string path, string? apiKey)
{
    options.Protocol = OtlpExportProtocol.HttpProtobuf;
    options.Endpoint = new Uri(baseUri, path);
    if (!string.IsNullOrWhiteSpace(apiKey))
    {
        options.Headers = $"x-nami-api-key={apiKey}";
    }
}

// AOT-safe telemetry: Nami.SemanticConventions + ActivitySource/Meter; OTLP exporter is the single OTel package exception.
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .SetResourceBuilder(resource)
        .AddSource(SourceName)
        .AddSource(AnthropicSdkSource)
        .AddOtlpExporter(options => ConfigureOtlp(options, otlpBaseUri, "/v1/traces", namiApiKey)))
    .WithMetrics(metrics => metrics
        .SetResourceBuilder(resource)
        .AddMeter(SourceName)
        .AddOtlpExporter(options => ConfigureOtlp(options, otlpBaseUri, "/v1/metrics", namiApiKey)));

builder.Logging.AddOpenTelemetry(logging =>
{
    logging.SetResourceBuilder(resource);
    logging.IncludeFormattedMessage = true;
    logging.IncludeScopes = true;
    logging.AddOtlpExporter(options => ConfigureOtlp(options, otlpBaseUri, "/v1/logs", namiApiKey));
});

using var host = builder.Build();
await host.StartAsync();

var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
var meterFactory = host.Services.GetRequiredService<IMeterFactory>();

using var activitySource = new ActivitySource(SourceName);
using var meter = meterFactory.Create(SourceName);
var toolCallCounter = meter.CreateCounter<int>(Metrics.GenAiInvokeAgentToolCalls.Name);
var toolLoopTracker = new ToolLoopTracker(activitySource, toolCallCounter);

// Official Anthropic SDK with native OTel content capture (claude-api/opentelemetry.md) + Sonnet medium effort.
using var anthropicClient = new AnthropicClient
{
    OpenTelemetry = new() { Traces = new() { ContentMode = OpenTelemetryContentMode.Content } },
};

using var chatClient = anthropicClient
    .AsIChatClient(defaultModelId: model)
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
        MaxOutputTokens = 1024,
    },
})
    .AsBuilder()
    .UseLogging(loggerFactory)
    .UseOpenTelemetry(SourceName)
    .Use(toolLoopTracker.TrackToolCallAsync)
    .Build();

var evaluator = new RootCauseEvaluator();

foreach (var scenario in ChaosScenarios.All)
{
    toolLoopTracker.Reset();
    await scenario.InjectAsync(activitySource, CancellationToken.None);

    var prompt = $"Investigate chaos scenario '{scenario.Id}' in project 'chaos-benchmark' and state the root cause.";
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
