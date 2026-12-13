using System.Diagnostics;
using System.Diagnostics.Metrics;
using Anthropic;
using Anthropic.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nami.SemanticConventions;
using Nami.SkillsAndOrchestrators.Orchestrators;
using Nami.SkillsAndOrchestrators.Skills;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

const string SourceName = "Nami.SkillsAndOrchestrators";
const string AnthropicSdkSource = "com.anthropic.sdk.csharp*";
const string DefaultModel = "claude-sonnet-5-5";
const string OtlpApiKeyHeader = "x-otlp-api-key";
const string ProjectHeader = "x-nami-project";
const long NamiDefaultMaxAttributeBytes = 256 * 1024;

var otlpBaseUri = new Uri(Environment.GetEnvironmentVariable("NAMI_OTLP_ENDPOINT") ?? "http://127.0.0.1:4318");
var namiIngestKey = Environment.GetEnvironmentVariable("NAMI_OTLP_API_KEY");
var projectId = Environment.GetEnvironmentVariable("NAMI_PROJECT_ID") ?? "skills-and-orchestrators";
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
var orchestratorCounter = meter.CreateCounter<int>("nami.orchestrator.operations");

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

var scopedClient = anthropicClient.WithOptions(options => options with
{
    OpenTelemetryRequest = new() { ConversationId = $"orchestrators-{projectId}" },
});

using var chatClient = scopedClient
    .AsIChatClient(defaultModelId: model, thinkingMode: AnthropicThinkingMode.Adaptive)
    .AsBuilder()
    .ConfigureOptions(options => options.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium })
    .Build();

var skillOptions = new AgentSkillsProviderOptions
{
    DisableLoadSkillApproval = true,
    DisableReadSkillResourceApproval = true,
    DisableRunSkillScriptApproval = true,
};

using var scrubSkills = new AgentSkillsProvider([NamiSkills.CreateScrubLeakAuditSkill()], skillOptions);
using var latencySkills = new AgentSkillsProvider([NamiSkills.CreateLatencyRegressionSkill()], skillOptions);

AIAgent CreateAgent(string name, string instructions, AIContextProvider? provider = null) =>
    new ChatClientAgent(chatClient, new ChatClientAgentOptions
    {
        Name = name,
        ChatOptions = new ChatOptions { Instructions = instructions, MaxOutputTokens = 1024 },
        AIContextProviders = provider is null ? [] : [provider],
    })
        .AsBuilder()
        .UseLogging(loggerFactory)
        .Build();

var triageAgent = CreateAgent("NamiTriageAgent", "Route alerts to either 'scrub-leak' or 'latency-regression'.");
var scrubAuditor = CreateAgent("NamiScrubAuditor", "Load the 'scrub-leak-audit' skill and audit for unredacted PII/secrets.", scrubSkills);
var latencyAuditor = CreateAgent("NamiLatencyAuditor", "Load the 'latency-regression' skill and isolate P95 bottlenecks.", latencySkills);
var synthesizer = CreateAgent("NamiAuditSynthesizer", "Merge specialist audit reports into one concise prioritized summary.");

var handoff = new TriageHandoffOrchestrator(
    triageAgent,
    new Dictionary<string, AIAgent>(StringComparer.Ordinal)
    {
        ["scrub-leak"] = scrubAuditor,
        ["latency-regression"] = latencyAuditor,
    },
    activitySource,
    orchestratorCounter);

var parallelAudit = new ParallelAuditOrchestrator(
    [scrubAuditor, latencyAuditor],
    synthesizer,
    activitySource,
    orchestratorCounter);

Console.WriteLine(await handoff.RunAsync("Checkout P95 jumped from 120ms to 2500ms after deploy."));
Console.WriteLine(await parallelAudit.RunAsync("Run full nightly observability audit on project 'default'."));

await host.StopAsync();
