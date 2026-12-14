using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nami.HarnessHillclimber;
using Nami.Samples.Common;

const string SourceName = "Nami.HarnessHillclimber";

var sampleOptions = NamiSampleOptions.FromEnvironment("harness-hillclimber");
var artifactsDir = Environment.GetEnvironmentVariable("HILLCLIMB_ARTIFACTS_DIR")
                   ?? Path.Combine(Path.GetTempPath(), "nami-hillclimb");

var builder = Host.CreateApplicationBuilder(args);
builder.AddNamiSampleTelemetry(SourceName, sampleOptions);

using var host = builder.Build();
await host.StartAsync();

var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
var logger = loggerFactory.CreateLogger(SourceName);
var meterFactory = host.Services.GetRequiredService<IMeterFactory>();

using var activitySource = new ActivitySource(SourceName);
using var meter = meterFactory.Create(SourceName);
var antiPatternCounter = meter.CreateCounter<int>("nami.hillclimb.antipatterns");
var antiPatternTracker = new TraceAntiPatternTracker(activitySource, antiPatternCounter);

await using var mcp = await NamiMcpSession.ConnectAsync(sampleOptions, "nami-harness-hillclimber");
using var anthropicClient = NamiAnthropicFactory.CreateClient();

// Progressive-disclosure skills modeled on AgentFrameworkBook's HandoffMigratedToSkills.
var traceAnalyzerSkill = new AgentInlineSkill(
    "trace-analyzer",
    $"Inspect {NamiSampleOptions.AnthropicSdkSource} and MAF spans in nami for cache misses, duplicate tool calls, and unnecessary handoffs.",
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
    Never weaken required guardrails. Wrap the exact replacement instructions inside <instructions>...</instructions>.
    """);

using var skills = new AgentSkillsProvider([traceAnalyzerSkill, promptCutterSkill],
    new AgentSkillsProviderOptions
    {
        DisableLoadSkillApproval = true,
        DisableReadSkillResourceApproval = true,
        DisableRunSkillScriptApproval = true
    });

var evaluator = new HillclimbEvaluator();
var evalCases = new (string CaseId, string Prompt, string ExpectedSignal)[]
{
    ("cache-miss-audit",
        $"Analyze recent {NamiSampleOptions.AnthropicSdkSource} traces for cache misses and propose one prompt fix inside <instructions>...</instructions>.",
        "cache"),
    ("duplicate-tool-audit",
        "Analyze recent MAF traces for duplicate tool calls and propose one skill tightening inside <instructions>...</instructions>.",
        "tool")
};

async Task<(List<HillclimbCaseRecord> Rows, HillclimbRoundSummary Summary)> RunEvalRoundAsync(
    int version,
    string instructions,
    string changeDescription)
{
    using var chatClient = NamiAnthropicFactory.CreateChatClient(
        anthropicClient,
        sampleOptions,
        $"hillclimb-v{version}");

    var agent = new ChatClientAgent(chatClient,
            new ChatClientAgentOptions
            {
                Name = "NamiHarnessHillclimber",
                ChatOptions = new ChatOptions
                {
                    Instructions = instructions, Tools = mcp.Tools, MaxOutputTokens = 1536
                },
                AIContextProviders = [skills]
            })
        .AsBuilder()
        .UseOpenTelemetry()
        .UseLogging(loggerFactory)
        .Use(antiPatternTracker.TrackAntiPatternAsync)
        .Build();

    var rows = new List<HillclimbCaseRecord>(evalCases.Length);
    foreach (var evalCase in evalCases)
    {
        antiPatternTracker.Reset();
        var response = await agent.RunAsync(evalCase.Prompt);
        var inputTokens = response.Usage?.InputTokenCount ?? 0;
        var outputTokens = response.Usage?.OutputTokenCount ?? 0;
        var cacheReadTokens = response.Usage?.CachedInputTokenCount ?? 0;
        var totalTokens = response.Usage?.TotalTokenCount ?? inputTokens + outputTokens;

        var evalResult = await evaluator.EvaluateAsync(
            [new ChatMessage(ChatRole.User, evalCase.Prompt)],
            new ChatResponse(new ChatMessage(ChatRole.Assistant, response.Text)),
            additionalContext:
            [new HillclimbEvalContext(evalCase.ExpectedSignal, antiPatternTracker.DuplicateCalls, totalTokens)]);

        var quality = evalResult.Get<NumericMetric>(HillclimbEvaluator.QualityMetric).Value ?? 0.0;
        rows.Add(new HillclimbCaseRecord(
            evalCase.CaseId,
            sampleOptions.Model,
            inputTokens,
            outputTokens,
            cacheReadTokens,
            quality,
            antiPatternTracker.DuplicateCalls,
            response.Text));
    }

    var totalCacheReads = rows.Sum(static row => row.CacheReadTokens);
    // In Anthropic 13.20.0 (AnthropicClientExtensions.ToUsageDetails), InputTokenCount already includes
    // cache_read_input_tokens and cache_creation_input_tokens; do not add CacheReadTokens a second time.
    var totalPromptTokens = rows.Sum(static row => row.InputTokens);
    var cacheHitRate = totalPromptTokens > 0 ? (double)totalCacheReads / totalPromptTokens : 0.0;

    var summary = new HillclimbRoundSummary(
        version,
        changeDescription,
        rows.Average(static row => row.QualityScore),
        rows.Average(static row => row.InputTokens + row.OutputTokens),
        cacheHitRate,
        version == 0);

    return (rows, summary);
}

const string BaselineInstructions = """
                                    You are a nightly harness hillclimber operating on nami OpenTelemetry traces.
                                    Load 'trace-analyzer' first to find anti-patterns, then load 'prompt-cutter' to propose one measurable improvement.
                                    """;

const string FallbackCandidateInstructions = """
                                             Inspect nami OpenTelemetry traces via 'trace-analyzer' and return one concise, evidence-backed edit via 'prompt-cutter'.
                                             Avoid repeating identical tool calls.
                                             """;

var (v0Rows, baseline) = await RunEvalRoundAsync(0, BaselineInstructions, "baseline");
host.ForceFlushTelemetry();
await HillclimbGate.WriteRoundResultsAsync(Path.Combine(artifactsDir, "v0"), v0Rows, baseline, CancellationToken.None);

string candidateInstructions;
string changeDescription;
if (HillclimbGate.TryExtractCandidateInstructions(v0Rows.Select(static row => row.Transcript), out var extracted))
{
    candidateInstructions = extracted;
    changeDescription = "apply prompt-cutter proposal from v0";
}
else
{
    HillclimbLog.CandidateExtractionFallback(logger);
    candidateInstructions = FallbackCandidateInstructions;
    changeDescription = "fallback: tighten instructions and warn against duplicate tool calls";
}

var (v1Rows, rawCandidate) = await RunEvalRoundAsync(1, candidateInstructions, changeDescription);
var accepted = HillclimbGate.ShouldAccept(baseline, rawCandidate);
var candidate = rawCandidate with { Accepted = accepted };
await HillclimbGate.WriteRoundResultsAsync(Path.Combine(artifactsDir, "v1"), v1Rows, candidate, CancellationToken.None);

HillclimbLog.RoundCompleted(logger, baseline.Version, baseline.MeanQuality, baseline.MeanTokens, baseline.CacheHitRate,
    baseline.Accepted);
HillclimbLog.RoundCompleted(logger, candidate.Version, candidate.MeanQuality, candidate.MeanTokens,
    candidate.CacheHitRate, candidate.Accepted);

host.ForceFlushTelemetry();
await host.StopAsync();

internal static partial class HillclimbLog
{
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message =
            "No <instructions> block found in v0 prompt-cutter output; falling back to default tightened prompt.")]
    public static partial void CandidateExtractionFallback(ILogger logger);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Information,
        Message =
            "Hillclimb v{Version}: quality={Quality:F2} meanTokens={MeanTokens:F0} cacheHitRate={CacheHitRate:P1} accepted={Accepted}")]
    public static partial void RoundCompleted(
        ILogger logger,
        int version,
        double quality,
        double meanTokens,
        double cacheHitRate,
        bool accepted);
}
