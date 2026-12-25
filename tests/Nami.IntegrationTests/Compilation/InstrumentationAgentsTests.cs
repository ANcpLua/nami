using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Nami.IntegrationTests.Compilation;

/// <summary>
///     Microsoft.Agents.AI's own invoke_agent span, switched on by nami where the application runs an agent
///     (docs/specs/instrumentation.md): one span per run, over the chat and tool spans of that run, whichever way the
///     agent was made, none of its own where the application switched it on, and no memory kept per agent.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed partial class InstrumentationAgentsTests(TestContext context)
{
    private const string InvokeAgent = "Experimental.Microsoft.Agents.AI|invoke_agent planner(";

    /// <summary>Prints each span with its own id and its parent's, so a test can read the tree.</summary>
    private const string Spans = """
                                 using System.Diagnostics;

                                 internal static class Spans
                                 {
                                     private static ActivityListener? s_listener;

                                     public static void Listen()
                                     {
                                         s_listener = new ActivityListener
                                         {
                                             ShouldListenTo = static _ => true,
                                             Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                                                 ActivitySamplingResult.AllDataAndRecorded,
                                             ActivityStopped = static activity =>
                                                 Console.WriteLine($"SPAN {activity.Source.Name}|{activity.DisplayName}|{activity.SpanId}|{activity.ParentSpanId}")
                                         };
                                         ActivitySource.AddActivityListener(s_listener);
                                     }
                                 }
                                 """;

    /// <summary>A model that asks for the forecast once, then answers; and the forecast as a tool without reflection.</summary>
    private const string Model = """"
                                 using System.Runtime.CompilerServices;
                                 using System.Text.Json;
                                 using Microsoft.Agents.AI;
                                 using Microsoft.Extensions.AI;

                                 internal sealed class ToolModel(string tool) : IChatClient
                                 {
                                     public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
                                         ChatOptions? options = null, CancellationToken cancellationToken = default)
                                     {
                                         var answered = messages.SelectMany(static m => m.Contents).OfType<FunctionResultContent>().Any();
                                         var reply = answered || tool.Length == 0
                                             ? new ChatMessage(ChatRole.Assistant, "Sunny.")
                                             : new ChatMessage(ChatRole.Assistant,
                                                 [new FunctionCallContent("call-1", tool, new Dictionary<string, object?> { ["city"] = "Paris" })]);
                                         return Task.FromResult(new ChatResponse(reply) { ModelId = "silent-model" });
                                     }

                                     public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                                         IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                                         [EnumeratorCancellation] CancellationToken cancellationToken = default)
                                     {
                                         var response = await GetResponseAsync(messages, options, cancellationToken);
                                         foreach (var update in response.ToChatResponseUpdates()) yield return update;
                                     }

                                     public object? GetService(Type serviceType, object? serviceKey = null) =>
                                         serviceType == typeof(ChatClientMetadata)
                                             ? new ChatClientMetadata("fixture", null, "silent-model")
                                             : serviceType.IsInstanceOfType(this) ? this : null;

                                     public void Dispose() { }
                                 }

                                 /// A tool without reflection; with an agent it asks that agent.
                                 internal sealed class Forecast(string name, AIAgent? forecaster = null) : AIFunction
                                 {
                                     public override string Name => name;

                                     public override JsonElement JsonSchema { get; } = JsonDocument.Parse(
                                         """{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}""").RootElement;

                                     protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
                                         forecaster is null
                                             ? $"Sunny in {arguments["city"]}."
                                             : (await forecaster.RunAsync($"Forecast for {arguments["city"]}?", cancellationToken: cancellationToken)).Text;
                                 }

                                 /// A layer of the application's own that hands each run to the agent it wraps.
                                 internal sealed class Wrapper(AIAgent inner) : DelegatingAIAgent(inner)
                                 {
                                     protected override Task<AgentResponse> RunCoreAsync(IEnumerable<ChatMessage> messages, AgentSession? session = null,
                                         AgentRunOptions? options = null, CancellationToken cancellationToken = default) =>
                                         InnerAgent.RunAsync(messages, session, options, cancellationToken);
                                 }
                                 """";

    private const string NativeProgram = """
                                         using Microsoft.Agents.AI;
                                         using Microsoft.Extensions.AI;

                                         Spans.Listen();
                                         // nami's chat client gate reports the model calls; the agent's run is what nami switches on here.
                                         IChatClient chat = new ToolModel("get_forecast").AsBuilder().Build();
                                         AITool[] tools = [new Forecast("get_forecast")];
                                         switch (args[0])
                                         {
                                             case "zero":
                                                 await chat.AsAIAgent(name: "planner", tools: tools).RunAsync("weather?");
                                                 break;
                                             case "stream":
                                                 await foreach (var _ in chat.AsAIAgent(name: "planner", tools: tools).RunStreamingAsync("weather?")) { }
                                                 break;
                                             case "new":
                                                 // ChatClientAgent's own overload, with its options.
                                                 await new ChatClientAgent(chat, name: "planner", tools: tools).RunAsync("weather?", null, new ChatClientAgentRunOptions());
                                                 break;
                                             case "own":
                                                 // The application switches it on itself: its span is the one.
                                                 await chat.AsAIAgent(name: "planner", tools: tools).AsBuilder().UseOpenTelemetry().Build().RunAsync("weather?");
                                                 break;
                                             case "wrapper":
                                                 // The layer runs the agent it wraps from the application's code: still one run.
                                                 await new Wrapper(chat.AsAIAgent(name: "planner", tools: tools)).RunAsync("weather?");
                                                 break;
                                             case "subagent":
                                                 // A tool asks another agent: a run of its own beneath the tool.
                                                 var forecaster = new ToolModel("").AsBuilder().Build().AsAIAgent(name: "forecaster");
                                                 await new ToolModel("get_forecast").AsBuilder().Build()
                                                     .AsAIAgent(name: "planner", tools: [new Forecast("get_forecast", forecaster)]).RunAsync("weather?");
                                                 break;
                                             case "two-streams":
                                                 // Both streams are made before either is enumerated: each runs its own agent.
                                                 var first = chat.AsAIAgent(name: "planner", tools: tools).RunStreamingAsync("weather?");
                                                 var second = chat.AsAIAgent(name: "writer", tools: tools).RunStreamingAsync("weather?");
                                                 await foreach (var _ in first) { }
                                                 await foreach (var _ in second) { }
                                                 break;
                                             case "parallel":
                                                 // Four threads run their own agents at once; each run has its own span.
                                                 await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
                                                 {
                                                     for (var i = 0; i < 25; i++) await chat.AsAIAgent(name: "planner", tools: tools).RunAsync("weather?");
                                                 })));
                                                 break;
                                         }

                                         Console.WriteLine("done");
                                         """;

    private const string JitProgram = """
                                      using System.Linq.Expressions;
                                      using Microsoft.Agents.AI;
                                      using Microsoft.Extensions.AI;

                                      IChatClient chat = new ToolModel("").AsBuilder().Build();
                                      var agent = chat.AsAIAgent(name: "planner");
                                      Func<string, AgentSession?, AgentRunOptions?, CancellationToken, Task<AgentResponse>> later = agent.RunAsync;
                                      Expression<Func<Task<AgentResponse>>> tree = () => agent.RunAsync("x", null, null, default);
                                      Expression<Func<ChatClientBuilder, IChatClient>> built = builder => builder.Build(null);
                                      _ = nameof(agent.RunAsync);
                                      switch (args[0])
                                      {
                                          case "memory":
                                              await chat.AsAIAgent(name: "warm").RunAsync("x");
                                              GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                                              var before = GC.GetTotalMemory(true);
                                              for (var i = 0; i < 20_000; i++) await chat.AsAIAgent(name: $"agent{i}").RunAsync("x");
                                              GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                                              Console.WriteLine($"KEPT {(GC.GetTotalMemory(true) - before) / 1024}");
                                              break;
                                          case "structured":
                                              Spans.Listen();
                                              var forecast = await new SilentJson().AsBuilder().Build().AsAIAgent(name: "planner").RunAsync<Weather>("weather?");
                                              Console.WriteLine($"CITY {forecast.Result.City}");
                                              break;
                                      }

                                      internal sealed record Weather(string City);

                                      internal sealed class SilentJson : IChatClient
                                      {
                                          public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                                              CancellationToken cancellationToken = default) =>
                                              Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"City\":\"Paris\"}")) { ModelId = "silent-model" });

                                          public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
                                              ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

                                          public object? GetService(Type serviceType, object? serviceKey = null) =>
                                              serviceType.IsInstanceOfType(this) ? this : null;

                                          public void Dispose() { }
                                      }
                                      """;

    private const string ExportProgram = """
                                         using System.Runtime.CompilerServices;
                                         using Microsoft.Agents.AI;
                                         using Microsoft.Extensions.AI;

                                         IChatClient chat = new UsageModel().AsBuilder().Build();
                                         if (args is ["own"])
                                         {
                                             // The application's own OpenTelemetryAgent: its metrics are its own business.
                                             await chat.AsAIAgent(name: "planner").AsBuilder().UseOpenTelemetry().Build().RunAsync("hi");
                                         }
                                         else
                                         {
                                             await chat.AsAIAgent(name: "planner").RunAsync("hi");
                                             await foreach (var _ in chat.AsAIAgent(name: "planner").RunStreamingAsync("hi")) { }
                                         }
                                         Console.WriteLine("done");

                                         internal sealed class UsageModel : IChatClient
                                         {
                                             public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                                                 CancellationToken cancellationToken = default) =>
                                                 Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
                                                     { ModelId = "silent-model", Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 3 } });

                                             public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
                                                 ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
                                             {
                                                 foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                                                     yield return update;
                                             }

                                             public object? GetService(Type serviceType, object? serviceKey = null) =>
                                                 serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fixture", null, "silent-model") : null;

                                             public void Dispose() { }
                                         }
                                         """;

    // In JitProgram: the run taken as a delegate, the run in an expression tree and the Build in one.
    private static readonly int[] s_unreachedLines = [7, 8, 9];

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task AgentRuns_GetOneInvokeAgentSpan_OverTheirChatAndToolSpans_UnderNativeAot()
    {
        await using var project = new FixtureProject("Agents");
        var build = await Application(project, NativeProgram).PublishAsync(true, context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.DoesNotContain("NAMI002", build.Output);
        Assert.DoesNotContain("NAMI001", build.Output);

        foreach (var mode in new[] { "zero", "stream", "new", "own", "wrapper" })
        {
            var spans = await RunAsync(build.NativePath, mode);
            var agent = Assert.ContainsSingle(static span => span.Name.StartsWith(InvokeAgent, StringComparison.Ordinal), spans, mode);
            Assert.HasCount(2, spans.Where(static span => span.Name == "Experimental.Microsoft.Extensions.AI|chat silent-model"), mode);
            Assert.ContainsSingle(static span => span.Name.EndsWith("|execute_tool get_forecast", StringComparison.Ordinal), spans, mode);
            // The agent's run is the one root: every other span of it lies beneath.
            Assert.AreEqual(agent, Assert.ContainsSingle(static span => span.Parent == "0000000000000000", spans, mode));
            Assert.IsTrue(spans.All(span => span == agent || IsBeneath(span, agent, spans)), mode);
        }

        var subagent = await RunAsync(build.NativePath, "subagent");
        var planner = Assert.ContainsSingle(static span => span.Name.StartsWith(InvokeAgent, StringComparison.Ordinal), subagent);
        var tool = Assert.ContainsSingle(static span => span.Name.EndsWith("|execute_tool get_forecast", StringComparison.Ordinal), subagent);
        var forecasting = Assert.ContainsSingle(static span => span.Name.StartsWith("Experimental.Microsoft.Agents.AI|invoke_agent forecaster(", StringComparison.Ordinal), subagent);
        Assert.IsTrue(IsBeneath(tool, planner, subagent));
        Assert.IsTrue(IsBeneath(forecasting, tool, subagent));

        var streams = await RunAsync(build.NativePath, "two-streams");
        Assert.ContainsSingle(static span => span.Name.StartsWith(InvokeAgent, StringComparison.Ordinal), streams);
        Assert.ContainsSingle(static span => span.Name.StartsWith("Experimental.Microsoft.Agents.AI|invoke_agent writer(", StringComparison.Ordinal), streams);

        var parallel = await RunAsync(build.NativePath, "parallel");
        Assert.HasCount(100, parallel.Where(static span => span.Name.StartsWith(InvokeAgent, StringComparison.Ordinal)));
        Assert.HasCount(200, parallel.Where(static span => span.Name == "Experimental.Microsoft.Extensions.AI|chat silent-model"));
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task AgentRuns_KeepNoMemoryPerAgent_AndTheRunsNamiCannotReachAreNamed()
    {
        await using var project = new FixtureProject("AgentsJit");
        var build = await Application(project, JitProgram)
            .WithProperty("TreatWarningsAsErrors", "false")
            .WithProperty("JsonSerializerIsReflectionEnabledByDefault", "true")
            .WithProperty("EmitCompilerGeneratedFiles", "true")
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.AreSequenceEqual(s_unreachedLines, Reached(build.Output), build.Output);
        // The calls the build names get no interceptor; the ones in the switch do.
        var generated = string.Concat(Directory.EnumerateFiles(project.DirectoryPath, "Nami*.g.cs", SearchOption.AllDirectories)
            .Select(File.ReadAllText));
        Assert.Contains("RunAsyncWithNami", generated);
        foreach (var line in s_unreachedLines) Assert.DoesNotContain($"Program.cs({line},", generated);

        var memory = await ChildProcess.RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath, "memory"]),
            "the application (memory)", context.CancellationToken);
        Assert.AreEqual(0, memory.ExitCode, memory.Output + memory.Error);
        // 20,000 agents, each run once: a telemetry agent of the library's per agent kept 84 MiB (2026-12-17).
        Assert.IsLessThan(1024, long.Parse(Regex.Match(memory.Output, @"KEPT (-?\d+)").Groups[1].Value, CultureInfo.InvariantCulture), memory.Output);

        var structured = await ChildProcess.RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath, "structured"]),
            "the application (structured)", context.CancellationToken);
        Assert.AreEqual(0, structured.ExitCode, structured.Output + structured.Error);
        Assert.Contains("CITY Paris", structured.Output);
        Assert.ContainsSingle(static line => line.StartsWith("SPAN " + InvokeAgent, StringComparison.Ordinal), structured.Output.Split('\n'));
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task AgentRuns_CountEachTokenOnce_InTheExportedMetrics()
    {
        await using var project = new FixtureProject("AgentsExport");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddPackageReference("Microsoft.Extensions.AI", InstrumentationGeneratorTests.PackageVersion(typeof(ChatClientBuilder)))
            .AddPackageReference("Microsoft.Agents.AI", InstrumentationGeneratorTests.PackageVersion(typeof(ChatClientAgent)))
            .AddSource("Program.cs", ExportProgram)
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        var start = new ProcessStartInfo(ChildProcess.DotnetHost, build.AssemblyPath);
        start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Endpoint;
        var run = await ChildProcess.RunAsync(start, "the application", context.CancellationToken);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);

        var scopes = collector.Metrics().SelectMany(static resource => resource.ScopeMetrics).ToArray();
        // OpenTelemetryAgent restates the chat client's metrics on its own meter, tagged chat (Microsoft.Agents.AI 1.29.0);
        // the chat call's telemetry keeps them, the agent's run keeps its span.
        Assert.DoesNotContain(static scope => scope.Scope.Name == "Experimental.Microsoft.Agents.AI" &&
                                             scope.Metrics.Any(static metric => metric.Name.StartsWith("gen_ai.client.", StringComparison.Ordinal)), scopes);
        var usage = Assert.ContainsSingle(static metric => metric.Name == "gen_ai.client.token.usage",
            scopes.Where(static scope => scope.Scope.Name == "Experimental.Microsoft.Extensions.AI").SelectMany(static scope => scope.Metrics));
        var input = Assert.ContainsSingle(static point => point.Attributes.Any(static a => a.Key == "gen_ai.token.type" && a.Value.StringValue == "input"),
            usage.Histogram.DataPoints);
        // Two model calls of 10 input tokens each.
        Assert.AreEqual(20, input.Sum);
        Assert.HasCount(2, collector.Traces().SelectMany(static resource => resource.ScopeSpans).SelectMany(static scope => scope.Spans)
            .Where(static span => span.Name.StartsWith("invoke_agent planner(", StringComparison.Ordinal)));

        // Only nami's own telemetry agent is kept out: one the application makes keeps its metrics.
        collector.Clear();
        var ownStart = new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath, "own"]);
        ownStart.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Endpoint;
        var own = await ChildProcess.RunAsync(ownStart, "the application (own)", context.CancellationToken);
        Assert.AreEqual(0, own.ExitCode, own.Output + own.Error);
        Assert.Contains(static scope => scope.Scope.Name == "Experimental.Microsoft.Agents.AI" &&
                                        scope.Metrics.Any(static metric => metric.Name == "gen_ai.client.token.usage"),
            collector.Metrics().SelectMany(static resource => resource.ScopeMetrics));
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task AgentRuns_ClearAsyncLocalTarget_WhenRunThrowsBeforeConsuming()
    {
        const string StaleAgentProgram = """
                                         using System.Runtime.CompilerServices;
                                         using Microsoft.Agents.AI;
                                         using Microsoft.Extensions.AI;

                                         Spans.Listen();
                                         IChatClient chat = new ToolModel("").AsBuilder().Build();

                                         // Synchronous throw in RunAsync("") and faulted async throw in RunAsync((IEnumerable<ChatMessage>)null!)
                                         // must not retain the failed agent in NamiAgentTarget's AsyncLocal slot.
                                         var syncRef = RunAndThrowSync(chat);
                                         var asyncRef = await RunAndThrowAsync(chat);
                                         var streamSyncRef = await StreamAndThrowSync(chat);
                                         var streamAsyncRef = await StreamAndThrowAsync(chat);

                                         GC.Collect();
                                         GC.WaitForPendingFinalizers();
                                         GC.Collect();
                                         Console.WriteLine($"ALIVE sync={syncRef.TryGetTarget(out _)} async={asyncRef.TryGetTarget(out _)} streamSync={streamSyncRef.TryGetTarget(out _)} streamAsync={streamAsyncRef.TryGetTarget(out _)}");

                                         // A subsequent run on a fresh agent still produces its own invoke_agent span.
                                         await chat.AsAIAgent(name: "planner").RunAsync("weather?");
                                         await foreach (var _ in chat.AsAIAgent(name: "writer").RunStreamingAsync("weather?")) { }
                                         Console.WriteLine("done");

                                         [MethodImpl(MethodImplOptions.NoInlining)]
                                         static WeakReference<AIAgent> RunAndThrowSync(IChatClient chat)
                                         {
                                             var agent = chat.AsAIAgent(name: "sync-fail");
                                             try { _ = agent.RunAsync(""); }
                                             catch (ArgumentException) { }
                                             return new WeakReference<AIAgent>(agent);
                                         }

                                         [MethodImpl(MethodImplOptions.NoInlining)]
                                         static async Task<WeakReference<AIAgent>> RunAndThrowAsync(IChatClient chat)
                                         {
                                             var agent = chat.AsAIAgent(name: "async-fail");
                                             try { await agent.RunAsync((IEnumerable<ChatMessage>)null!); }
                                             catch (ArgumentNullException) { }
                                             return new WeakReference<AIAgent>(agent);
                                         }

                                         [MethodImpl(MethodImplOptions.NoInlining)]
                                         static async Task<WeakReference<AIAgent>> StreamAndThrowSync(IChatClient chat)
                                         {
                                             var agent = chat.AsAIAgent(name: "stream-sync-fail");
                                             try { await foreach (var _ in agent.RunStreamingAsync("")) { } }
                                             catch (ArgumentException) { }
                                             return new WeakReference<AIAgent>(agent);
                                         }

                                         [MethodImpl(MethodImplOptions.NoInlining)]
                                         static async Task<WeakReference<AIAgent>> StreamAndThrowAsync(IChatClient chat)
                                         {
                                             var agent = chat.AsAIAgent(name: "stream-async-fail");
                                             try { await foreach (var _ in agent.RunStreamingAsync((IEnumerable<ChatMessage>)null!)) { } }
                                             catch (ArgumentNullException) { }
                                             return new WeakReference<AIAgent>(agent);
                                         }
                                         """;

        await using var project = new FixtureProject("AgentsStaleTarget");
        var build = await Application(project, StaleAgentProgram)
            .WithProperty("EmitCompilerGeneratedFiles", "true")
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        var generated = File.ReadAllText(Directory.EnumerateFiles(project.DirectoryPath, "NamiAgents.g.cs", SearchOption.AllDirectories).Single());
        Assert.Contains("NamiAgentTarget.Clear(agent);", generated);

        var run = await ChildProcess.RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath]),
            "agent stale target application", context.CancellationToken);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        Assert.Contains("ALIVE sync=False async=False streamSync=False streamAsync=False", run.Output);
        Assert.Contains("done", run.Output);
        Assert.Contains("Experimental.Microsoft.Agents.AI|invoke_agent planner(", run.Output);
        Assert.Contains("Experimental.Microsoft.Agents.AI|invoke_agent writer(", run.Output);
    }

    private static FixtureProject Application(FixtureProject project, string program) =>
        InstrumentationGeneratorTests.WithNamiPackage(project)
            .WithProperty("NamiExport", "false")
            .AddPackageReference("Microsoft.Extensions.AI", InstrumentationGeneratorTests.PackageVersion(typeof(ChatClientBuilder)))
            .AddPackageReference("Microsoft.Agents.AI", InstrumentationGeneratorTests.PackageVersion(typeof(ChatClientAgent)))
            .AddSource("Spans.cs", Spans)
            .AddSource("Model.cs", Model)
            .AddSource("Program.cs", program);

    private async Task<(string Name, string Id, string Parent)[]> RunAsync(string binary, string mode)
    {
        var run = await ChildProcess.RunAsync(new ProcessStartInfo(binary, mode), $"the native application ({mode})", context.CancellationToken);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        Assert.Contains("done", run.Output);
        return
        [
            .. run.Output.Split('\n').Where(static line => line.StartsWith("SPAN ", StringComparison.Ordinal))
                .Select(static line => line[5..].TrimEnd().Split('|'))
                .Select(static parts => ($"{parts[0]}|{parts[1]}", parts[2], parts[3]))
        ];
    }

    private static bool IsBeneath((string Name, string Id, string Parent) span, (string Name, string Id, string Parent) root,
        (string Name, string Id, string Parent)[] spans)
    {
        for (var current = span; current.Parent != "0000000000000000";)
        {
            if (current.Parent == root.Id) return true;
            current = spans.SingleOrDefault(candidate => candidate.Id == current.Parent);
            if (current.Id is null) return false;
        }

        return false;
    }

    [GeneratedRegex(@"Program\.cs\((\d+),\d+\): warning NAMI002:")]
    private static partial Regex UnreachedLines();

    private static int[] Reached(string output) =>
    [
        .. UnreachedLines().Matches(output).Select(static match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
            .Distinct().Order()
    ];
}
