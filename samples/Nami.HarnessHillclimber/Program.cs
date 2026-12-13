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
using Nami.HarnessHillclimber;
using Nami.SemanticConventions;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

const string SourceName = "Nami.HarnessHillclimber";
const string AnthropicSdkSource = "com.anthropic.sdk.csharp*";
const string DefaultModel = "claude-sonnet-5-5";
const string OtlpApiKeyHeader = "x-otlp-api-key";
const string ProjectHeader = "x-nami-project";
const long NamiDefaultMaxAttributeBytes = 256 * 1024;

var otlpBaseUri = new Uri(Environment.GetEnvironmentVariable("NAMI_OTLP_ENDPOINT") ?? "http://127.0.0.1:4318");
var mcpEndpoint = Environment.GetEnvironmentVariable("NAMI_MCP_ENDPOINT");
var namiIngestKey = Environment.GetEnvironmentVariable("NAMI_OTLP_API_KEY");
var namiReadKey = Environment.GetEnvironmentVariable("NAMI_MCP_API_KEY") ?? namiIngestKey;
var projectId = Environment.GetEnvironmentVariable("NAMI_PROJECT_ID") ?? "harness-hillclimber";
var model = Environment.GetEnvironmentVariable("ANTHROPIC_MODEL") ?? DefaultModel;
var artifactsDir = Environment.GetEnvironmentVariable("HILLCLIMB_ARTIFACTS_DIR") ?? Path.Combine(Path.GetTempPath(), "nami-hillclimb");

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
var antiPatternCounter = meter.CreateCounter<int>("nami.hillclimb.antipatterns");
var antiPatternTracker = new TraceAntiPatternTracker(activitySource, antiPatternCounter);

HttpClientTransport? mcpTransport = null;
McpClient? mcpClient = null;
IList<AITool> mcpTools = [];
if (!string.IsNullOrWhiteSpace(mcpEndpoint))
{
    var transportOptions = new HttpClientTransportOptions
    {
        Endpoint = new Uri(mcpEndpoint),
        Name = "nami-harness-hillclimber",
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

// Progressive-disclosure skills modeled on AgentFrameworkBook's HandoffMigratedToSkills.
var traceAnalyzerSkill = new AgentInlineSkill(
    "trace-analyzer",
    "Inspect com.anthropic.sdk.csharp* and MAF spans in nami for cache misses, duplicate tool calls, and unnecessary handoffs.",
    """
    Query nami for recent GenAI traces.
    Identify concrete anti-patterns: cache misses, repeated identical tool calls, or redundant handoffs.
    Return a concise, evidence-backed list of findings.
    """);

var promptCutterSkill = new AgentInlineSkill(
    "prompt-cutter",
    "Propose one targeted cut to a skill or system prompt per hillclimb round.",
    """
    Follow the hillclimb skill discipline: make one focused edit per round so its effect is attributable.
    Never weaken required guardrails. Output the exact replacement instructions.
    """);

using var skills = new AgentSkillsProvider([traceAnalyzerSkill, promptCutterSkill], new AgentSkillsProviderOptions
{
    DisableLoadSkillApproval = true,
    DisableReadSkillResourceApproval = true,
    DisableRunSkillScriptApproval = true,
});

var evaluator = new HillclimbEvaluator();
var evalCases = new (string CaseId, string Prompt, string ExpectedSignal)[]
{
    ("cache-miss-audit", "Analyze recent com.anthropic.sdk.csharp* traces for cache misses and propose one prompt fix.", "cache"),
    ("duplicate-tool-audit", "Analyze recent MAF traces for duplicate tool calls and propose one skill tightening.", "tool"),
};

async Task<(List<HillclimbCaseRecord> Rows, HillclimbRoundSummary Summary)> RunEvalRoundAsync(
    int version,
    string instructions,
    string changeDescription)
{
    var scopedClient = anthropicClient.WithOptions(options => options with
    {
        OpenTelemetryRequest = new() { ConversationId = $"hillclimb-v{version}" },
    });

    using var chatClient = scopedClient
        .AsIChatClient(defaultModelId: model, thinkingMode: AnthropicThinkingMode.Adaptive)
        .AsBuilder()
        .ConfigureOptions(options => options.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium })
        .Build();

    var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions
    {
        Name = "NamiHarnessHillclimber",
        ChatOptions = new ChatOptions
        {
            Instructions = instructions,
            Tools = mcpTools,
            MaxOutputTokens = 1536,
        },
        AIContextProviders = [skills],
    })
        .AsBuilder()
        .UseLogging(loggerFactory)
        .Use(antiPatternTracker.TrackAntiPatternAsync)
        .Build();

    var rows = new List<HillclimbCaseRecord>();
    foreach (var evalCase in evalCases)
    {
        antiPatternTracker.Reset();
        var response = await agent.RunAsync(evalCase.Prompt);
        var totalTokens = response.Usage?.TotalTokenCount ?? 0;

        var evalResult = await evaluator.EvaluateAsync(
            [new ChatMessage(ChatRole.User, evalCase.Prompt)],
            new ChatResponse(new ChatMessage(ChatRole.Assistant, response.Text)),
            additionalContext: [new HillclimbEvalContext(evalCase.ExpectedSignal, antiPatternTracker.DuplicateCalls, totalTokens)]);

        var quality = evalResult.Get<NumericMetric>(HillclimbEvaluator.QualityMetric).Value ?? 0.0;
        rows.Add(new HillclimbCaseRecord(
            evalCase.CaseId,
            model,
            response.Usage?.InputTokenCount ?? 0,
            response.Usage?.OutputTokenCount ?? 0,
            CacheReadTokens: 0,
            quality,
            antiPatternTracker.DuplicateCalls,
            response.Text));
    }

    var summary = new HillclimbRoundSummary(
        Version: version,
        ChangeDescription: changeDescription,
        MeanQuality: rows.Average(r => r.QualityScore),
        MeanTokens: rows.Average(r => r.InputTokens + r.OutputTokens),
        CacheHitRate: 0.0,
        Accepted: version == 0);

    return (rows, summary);
}

const string BaselineInstructions = """
    You are a nightly harness hillclimber operating on nami OpenTelemetry traces.
    Load 'trace-analyzer' first to find anti-patterns, then load 'prompt-cutter' to propose one measurable improvement.
    """;

var (v0Rows, baseline) = await RunEvalRoundAsync(0, BaselineInstructions, "baseline");
await HillclimbGate.WriteRoundResultsAsync(Path.Combine(artifactsDir, "v0"), v0Rows, baseline, CancellationToken.None);

const string CandidateInstructions = """
    Inspect nami OpenTelemetry traces via 'trace-analyzer' and return one concise, evidence-backed edit via 'prompt-cutter'.
    Avoid repeating identical tool calls.
    """;

var (v1Rows, rawCandidate) = await RunEvalRoundAsync(1, CandidateInstructions, "tighten instructions and warn against duplicate tool calls");
var accepted = HillclimbGate.ShouldAccept(baseline, rawCandidate);
var candidate = rawCandidate with { Accepted = accepted };
await HillclimbGate.WriteRoundResultsAsync(Path.Combine(artifactsDir, "v1"), v1Rows, candidate, CancellationToken.None);

Console.WriteLine($"v0 baseline: quality={baseline.MeanQuality:F2} meanTokens={baseline.MeanTokens:F0}");
Console.WriteLine($"v1 candidate: quality={candidate.MeanQuality:F2} meanTokens={candidate.MeanTokens:F0} accepted={candidate.Accepted}");

await host.StopAsync();
