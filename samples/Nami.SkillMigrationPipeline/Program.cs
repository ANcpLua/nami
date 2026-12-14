using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nami.Samples.Common;
using Nami.SkillMigrationPipeline;

const string SourceName = "Nami.SkillMigrationPipeline";

var sampleOptions = NamiSampleOptions.FromEnvironment("skill-migration-pipeline");
var builder = Host.CreateApplicationBuilder(args);
builder.AddNamiSampleTelemetry(SourceName, sampleOptions);

using var host = builder.Build();
await host.StartAsync();

var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
var logger = loggerFactory.CreateLogger(SourceName);
var meterFactory = host.Services.GetRequiredService<IMeterFactory>();

using var activitySource = new ActivitySource(SourceName);
using var meter = meterFactory.Create(SourceName);
var stepCounter = meter.CreateCounter<int>("nami.migration.steps");
var stepTracker = new MigrationStepTracker(activitySource, stepCounter);

using var anthropicClient = NamiAnthropicFactory.CreateClient();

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
        "Read target files and apply minimal source edits required by the verified RefTrace API diff.",
        """
        Using only the verified API diff from 'api-diff', inspect files with ReadRepoFileAsync
        and apply exact minimal edits with ReplaceInRepoFileAsync. Then load 'build-and-test-gate' to verify.
        """)
    .AddScript("ReadRepoFileAsync", MigrationScripts.ReadRepoFileAsync)
    .AddScript("ReplaceInRepoFileAsync", MigrationScripts.ReplaceInRepoFileAsync);

var verifyGateSkill = new AgentInlineSkill(
        "build-and-test-gate",
        "Verify a migrated project with dotnet build and dotnet test, recording any failures in OTel.",
        """
        Run RunBuildGateAsync first; if it succeeds (exit=0), run RunTestGateAsync.
        Report the exact compiler diagnostics or test failures if either fails.
        """)
    .AddScript("RunBuildGateAsync", MigrationScripts.RunBuildGateAsync)
    .AddScript("RunTestGateAsync", MigrationScripts.RunTestGateAsync);

using var skills = new AgentSkillsProvider([apiDiffSkill, patchSkill, verifyGateSkill],
    new AgentSkillsProviderOptions
    {
        DisableLoadSkillApproval = true,
        DisableReadSkillResourceApproval = true,
        DisableRunSkillScriptApproval = true
    });

var targets = new (string RepoPath, string Target, string PackageId, string SinceVersion)[]
{
    (Environment.CurrentDirectory, "nami.slnx", "OpenTelemetry", "1.20.0")
};

foreach (var target in targets)
{
    using var runActivity = activitySource.StartActivity($"Migrate {target.PackageId}", ActivityKind.Internal);
    runActivity?.SetTag("migration.package_id", target.PackageId);
    runActivity?.SetTag("migration.since_version", target.SinceVersion);

    using var chatClient = NamiAnthropicFactory.CreateChatClient(
        anthropicClient,
        sampleOptions,
        $"migration-{target.PackageId}");

    var migrationAgent = new ChatClientAgent(chatClient, new ChatClientAgentOptions
        {
            Name = "NamiSkillMigrationAgent",
            ChatOptions = new ChatOptions
            {
                Instructions = """
                               You are a skill-driven .NET package migration and verification agent.
                               For each migration target, execute skills in order:
                               1. Load 'api-diff' to inspect real package API changes via RefTrace.
                               2. Load 'patch' to inspect files and apply minimal fixes.
                               3. Load 'build-and-test-gate' to verify build and tests.
                               """,
                MaxOutputTokens = 2048
            },
            AIContextProviders = [skills]
        })
        .AsBuilder()
        .UseOpenTelemetry()
        .UseLogging(loggerFactory)
        .Use(stepTracker.TrackStepAsync)
        .Build();

    var prompt =
        $"Migrate {target.PackageId} (since {target.SinceVersion}) in repo '{target.RepoPath}' targeting '{target.Target}'.";
    var response = await migrationAgent.RunAsync(prompt);
    MigrationLog.TargetCompleted(logger, target.PackageId, response.Text);
}

host.ForceFlushTelemetry();
await host.StopAsync();

internal static partial class MigrationLog
{
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Information,
        Message = "Migration target {PackageId} completed: {Summary}")]
    public static partial void TargetCompleted(ILogger logger, string packageId, string summary);
}
