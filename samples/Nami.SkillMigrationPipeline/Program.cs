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
using Nami.SkillMigrationPipeline;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

const string SourceName = "Nami.SkillMigrationPipeline";
const string AnthropicSdkSource = "com.anthropic.sdk.csharp*";
const string DefaultModel = "claude-sonnet-4-6";

var otlpBaseUri = new Uri(Environment.GetEnvironmentVariable("NAMI_OTLP_ENDPOINT") ?? "http://127.0.0.1:4318");
var namiApiKey = Environment.GetEnvironmentVariable("NAMI_API_KEY");
var model = Environment.GetEnvironmentVariable("ANTHROPIC_MODEL") ?? DefaultModel;

var builder = Host.CreateApplicationBuilder(args);

var resource = ResourceBuilder.CreateDefault()
    .AddService(SourceName, serviceVersion: "0.1.0")
    .AddAttributes([new KeyValuePair<string, object>(NamiAttributes.ProjectId, "skill-migration-pipeline")]);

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
var stepCounter = meter.CreateCounter<int>(Metrics.GenAiInvokeAgentToolCalls.Name);
var stepTracker = new MigrationStepTracker(activitySource, stepCounter);

using var anthropicClient = new AnthropicClient
{
    OpenTelemetry = new() { Traces = new() { ContentMode = OpenTelemetryContentMode.Content } },
};

using var chatClient = anthropicClient
    .AsIChatClient(defaultModelId: model)
    .AsBuilder()
    .ConfigureOptions(options => options.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium })
    .Build();

// Focused progressive-disclosure skills modeled on AgentFrameworkBook's HandoffMigratedToSkills.
var apiDiffSkill = new AgentInlineSkill(
    "api-diff",
    "Inspect breaking public API changes for a NuGet package using RefTrace.",
    """
    Run RunRefTraceApiDiffAsync for the target package and previous version.
    Summarize removed, renamed, or signature-changed public members, then load 'patch'.
    """)
    .AddScript("RunRefTraceApiDiffAsync", MigrationScripts.RunRefTraceApiDiffAsync);

var patchSkill = new AgentInlineSkill(
    "patch",
    "Plan minimal source edits required by the verified RefTrace API diff.",
    """
    Using only the verified API diff from 'api-diff', produce minimal, exact C# edits
    without guessing member names. Then load 'build-and-test-gate' to verify.
    """);

var verifyGateSkill = new AgentInlineSkill(
    "build-and-test-gate",
    "Verify a migrated project with dotnet build and dotnet test, recording any failures in OTel.",
    """
    Run RunBuildGateAsync first; if it succeeds, run RunTestGateAsync.
    Report the exact compiler diagnostics or test failures if either fails.
    """)
    .AddScript("RunBuildGateAsync", MigrationScripts.RunBuildGateAsync)
    .AddScript("RunTestGateAsync", MigrationScripts.RunTestGateAsync);

using var skills = new AgentSkillsProvider([apiDiffSkill, patchSkill, verifyGateSkill], new AgentSkillsProviderOptions
{
    DisableLoadSkillApproval = true,
    DisableReadSkillResourceApproval = true,
    DisableRunSkillScriptApproval = true,
});

var migrationAgent = new ChatClientAgent(chatClient, new ChatClientAgentOptions
{
    Name = "NamiSkillMigrationAgent",
    ChatOptions = new ChatOptions
    {
        Instructions = """
            You are a skill-driven .NET package migration and verification agent.
            For each migration target, execute skills in order:
            1. Load 'api-diff' to inspect real package API changes via RefTrace.
            2. Load 'patch' to prepare minimal fixes.
            3. Load 'build-and-test-gate' to verify build and tests.
            """,
        MaxOutputTokens = 2048,
    },
    AIContextProviders = [skills],
})
    .AsBuilder()
    .UseLogging(loggerFactory)
    .UseOpenTelemetry(SourceName)
    .Use(stepTracker.TrackStepAsync)
    .Build();

var targets = new (string RepoPath, string Target, string PackageId, string SinceVersion)[]
{
    (Environment.CurrentDirectory, "nami.slnx", "OpenTelemetry", "1.20.0"),
};

foreach (var target in targets)
{
    using var runActivity = activitySource.StartActivity($"Migrate {target.PackageId}", ActivityKind.Internal);
    runActivity?.SetTag("migration.package_id", target.PackageId);
    runActivity?.SetTag("migration.since_version", target.SinceVersion);

    var prompt = $"Migrate {target.PackageId} (since {target.SinceVersion}) in repo '{target.RepoPath}' targeting '{target.Target}'.";
    var response = await migrationAgent.RunAsync(prompt);
    Console.WriteLine($"[{target.PackageId}] {response.Text}");
}

await host.StopAsync();
