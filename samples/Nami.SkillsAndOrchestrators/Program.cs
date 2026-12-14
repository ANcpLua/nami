using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nami.Samples.Common;
using Nami.SkillsAndOrchestrators.Orchestrators;
using Nami.SkillsAndOrchestrators.Skills;

const string SourceName = "Nami.SkillsAndOrchestrators";

var sampleOptions = NamiSampleOptions.FromEnvironment("skills-and-orchestrators");
var builder = Host.CreateApplicationBuilder(args);
builder.AddNamiSampleTelemetry(SourceName, sampleOptions);

using var host = builder.Build();
await host.StartAsync();

var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
var logger = loggerFactory.CreateLogger(SourceName);
var meterFactory = host.Services.GetRequiredService<IMeterFactory>();

using var activitySource = new ActivitySource(SourceName);
using var meter = meterFactory.Create(SourceName);
var handoffCounter = meter.CreateCounter<int>("nami.orchestrator.handoffs");
var fanOutCounter = meter.CreateCounter<int>("nami.orchestrator.fanout_workers");

await using var mcp = await NamiMcpSession.ConnectAsync(sampleOptions, "nami-skills-and-orchestrators");
using var anthropicClient = NamiAnthropicFactory.CreateClient();
using var chatClient = NamiAnthropicFactory.CreateChatClient(
    anthropicClient,
    sampleOptions,
    $"orchestrators-{sampleOptions.ResourceProjectId}");

var skillOptions = new AgentSkillsProviderOptions
{
    DisableLoadSkillApproval = true, DisableReadSkillResourceApproval = true, DisableRunSkillScriptApproval = true
};

using var scrubSkills = new AgentSkillsProvider([NamiSkills.CreateScrubLeakAuditSkill()], skillOptions);
using var latencySkills = new AgentSkillsProvider([NamiSkills.CreateLatencyRegressionSkill()], skillOptions);

AIAgent CreateAgent(
    string name,
    string instructions,
    IList<AITool>? tools = null,
    AIContextProvider? provider = null) =>
    new ChatClientAgent(chatClient,
            new ChatClientAgentOptions
            {
                Name = name,
                ChatOptions =
                    new ChatOptions { Instructions = instructions, Tools = tools, MaxOutputTokens = 1024 },
                AIContextProviders = provider is null ? [] : [provider]
            })
        .AsBuilder()
        .UseOpenTelemetry()
        .UseLogging(loggerFactory)
        .Build();

var triageAgent = CreateAgent("NamiTriageAgent", "Route alerts to either 'scrub-leak' or 'latency-regression'.");
var scrubAuditor = CreateAgent("NamiScrubAuditor",
    "Load the 'scrub-leak-audit' skill and audit nami traces for unredacted PII/secrets.", mcp.Tools, scrubSkills);
var latencyAuditor = CreateAgent("NamiLatencyAuditor",
    "Load the 'latency-regression' skill and isolate P95 bottlenecks in nami traces.", mcp.Tools, latencySkills);
var synthesizer = CreateAgent("NamiAuditSynthesizer",
    "Merge specialist audit reports into one concise prioritized summary.");

var handoff = new TriageHandoffOrchestrator(
    triageAgent,
    new Dictionary<string, AIAgent>(StringComparer.Ordinal)
    {
        ["scrub-leak"] = scrubAuditor, ["latency-regression"] = latencyAuditor
    },
    activitySource,
    handoffCounter);

var parallelAudit = new ParallelAuditOrchestrator(
    [scrubAuditor, latencyAuditor],
    synthesizer,
    activitySource,
    fanOutCounter);

var handoffReport = await handoff.RunAsync("Checkout P95 jumped from 120ms to 2500ms after deploy.");
OrchestratorLog.ReportCompleted(logger, "handoff", handoffReport);

var parallelReport =
    await parallelAudit.RunAsync(
        $"Run full nightly observability audit on project '{sampleOptions.ResourceProjectId}'.");
OrchestratorLog.ReportCompleted(logger, "parallel-audit", parallelReport);

host.ForceFlushTelemetry();
await host.StopAsync();

internal static partial class OrchestratorLog
{
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Information,
        Message = "Orchestrator {Kind} completed: {Report}")]
    public static partial void ReportCompleted(ILogger logger, string kind, string report);
}
