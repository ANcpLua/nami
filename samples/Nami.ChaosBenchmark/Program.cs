using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nami.ChaosBenchmark;
using Nami.Samples.Common;
using Nami.SemanticConventions;

const string SourceName = "Nami.ChaosBenchmark";

var sampleOptions = NamiSampleOptions.FromEnvironment("chaos-benchmark");
var builder = Host.CreateApplicationBuilder(args);
builder.AddNamiSampleTelemetry(SourceName, sampleOptions);

using var host = builder.Build();
await host.StartAsync();

var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
var logger = loggerFactory.CreateLogger(SourceName);
var meterFactory = host.Services.GetRequiredService<IMeterFactory>();

using var activitySource = new ActivitySource(SourceName);
using var meter = meterFactory.Create(SourceName);
var toolCallCounter = meter.CreateCounter<int>(Metrics.GenAiInvokeAgentToolCalls.Name);
var toolLoopTracker = new ToolLoopTracker(activitySource, toolCallCounter);

await using var mcp = await NamiMcpSession.ConnectAsync(sampleOptions, "nami-chaos-benchmark");
using var anthropicClient = NamiAnthropicFactory.CreateClient();

var evaluator = new RootCauseEvaluator();

foreach (var scenario in ChaosScenarios.All)
{
    toolLoopTracker.Reset();
    await scenario.InjectAsync(activitySource, CancellationToken.None);

    // Flush exported chaos spans into nami before the investigator queries them via MCP.
    host.ForceFlushTelemetry();

    using var chatClient = NamiAnthropicFactory.CreateChatClient(
        anthropicClient,
        sampleOptions,
        $"chaos-{scenario.Id}");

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
                Tools = mcp.Tools,
                MaxOutputTokens = 1024
            }
        })
        .AsBuilder()
        .UseOpenTelemetry()
        .UseLogging(loggerFactory)
        .Use(toolLoopTracker.TrackToolCallAsync)
        .Build();

    var prompt =
        "Investigate the most recently ingested chaos telemetry trace in nami and identify the exact failing operation, affected resource/attribute, and root cause using concrete span evidence.";
    var response = await agent.RunAsync(prompt);

    var totalTokens = response.Usage?.TotalTokenCount ?? 0;
    var evalResult = await evaluator.EvaluateAsync(
        [new ChatMessage(ChatRole.User, prompt)],
        new ChatResponse(new ChatMessage(ChatRole.Assistant, response.Text)),
        additionalContext:
        [
            new ChaosEvalContext(scenario.Id, scenario.ExpectedRootCauseKeyword, toolLoopTracker.TotalToolCalls,
                totalTokens)
        ]);

    var hit = evalResult.Get<BooleanMetric>(RootCauseEvaluator.RootCauseHitMetric).Value ?? false;
    ChaosLog.ScenarioCompleted(logger, scenario.Id, hit, toolLoopTracker.TotalToolCalls,
        toolLoopTracker.RepeatedToolLoops, totalTokens);
}

host.ForceFlushTelemetry();
await host.StopAsync();

internal static partial class ChaosLog
{
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Information,
        Message =
            "Chaos scenario {ScenarioId} completed: hit={Hit} toolCalls={ToolCalls} loops={Loops} tokens={Tokens}")]
    public static partial void ScenarioCompleted(
        ILogger logger,
        string scenarioId,
        bool hit,
        int toolCalls,
        int loops,
        long tokens);
}
