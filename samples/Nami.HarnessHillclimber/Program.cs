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
using Nami.HarnessHillclimber;
using Nami.SemanticConventions;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

const string SourceName = "Nami.HarnessHillclimber";
const string AnthropicSdkSource = "com.anthropic.sdk.csharp*";
const string DefaultModel = "claude-sonnet-4-6";

var otlpBaseUri = new Uri(Environment.GetEnvironmentVariable("NAMI_OTLP_ENDPOINT") ?? "http://127.0.0.1:4318");
var namiApiKey = Environment.GetEnvironmentVariable("NAMI_API_KEY");
var model = Environment.GetEnvironmentVariable("ANTHROPIC_MODEL") ?? DefaultModel;
var artifactsDir = Environment.GetEnvironmentVariable("HILLCLIMB_ARTIFACTS_DIR") ?? Path.Combine(Path.GetTempPath(), "nami-hillclimb");

var builder = Host.CreateApplicationBuilder(args);

var resource = ResourceBuilder.CreateDefault()
    .AddService(SourceName, serviceVersion: "0.1.0")
    .AddAttributes([new KeyValuePair<string, object>(NamiAttributes.ProjectId, "harness-hillclimber")]);

static void ConfigureOtlp(OtlpExporterOptions options, Uri baseUri, string path, string? apiKey)
{
    options.Protocol = OtlpExportProtocol.HttpProtobuf;
    options.Endpoint = new Uri(baseUri, path);
    if (!string.IsNullOrWhiteSpace(apiKey))
    {
        options.Headers = $"x-nami-api-key={apiKey}";
    }
}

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
var antiPatternCounter = meter.CreateCounter<int>(Metrics.GenAiInvokeAgentToolCalls.Name);
var antiPatternTracker = new TraceAntiPatternTracker(activitySource, antiPatternCounter);

using var anthropicClient = new AnthropicClient
{
    OpenTelemetry = new() { Traces = new() { ContentMode = OpenTelemetryContentMode.Content } },
};

using var chatClient = anthropicClient
    .AsIChatClient(defaultModelId: model)
    .AsBuilder()
    .ConfigureOptions(options => options.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium })
    .Build();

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

var hillclimberAgent = new ChatClientAgent(chatClient, new ChatClientAgentOptions
{
    Name = "NamiHarnessHillclimber",
    ChatOptions = new ChatOptions
    {
        Instructions = """
            You are a nightly harness hillclimber operating on nami OpenTelemetry traces.
            Load 'trace-analyzer' first to find anti-patterns, then load 'prompt-cutter' to propose one measurable improvement.
            """,
        MaxOutputTokens = 1536,
    },
    AIContextProviders = [skills],
})
    .AsBuilder()
    .UseLogging(loggerFactory)
    .UseOpenTelemetry(SourceName)
    .Use(antiPatternTracker.TrackAntiPatternAsync)
    .Build();

var evaluator = new HillclimbEvaluator();
var evalCases = new (string CaseId, string Prompt, string ExpectedSignal)[]
{
    ("cache-miss-audit", "Analyze recent com.anthropic.sdk.csharp* traces for cache misses and propose one prompt fix.", "cache"),
    ("duplicate-tool-audit", "Analyze recent MAF traces for duplicate tool calls and propose one skill tightening.", "tool"),
};

var rows = new List<HillclimbCaseRecord>();
foreach (var evalCase in evalCases)
{
    antiPatternTracker.Reset();
    var response = await hillclimberAgent.RunAsync(evalCase.Prompt);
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

var baseline = new HillclimbRoundSummary(
    Version: 0,
    ChangeDescription: "baseline",
    MeanQuality: rows.Average(r => r.QualityScore),
    MeanTokens: rows.Average(r => r.InputTokens + r.OutputTokens),
    CacheHitRate: 0.0,
    Accepted: true);

await HillclimbGate.WriteRoundResultsAsync(Path.Combine(artifactsDir, "v0"), rows, baseline, CancellationToken.None);
Console.WriteLine($"v0 baseline: quality={baseline.MeanQuality:F2} meanTokens={baseline.MeanTokens:F0}");

await host.StopAsync();
