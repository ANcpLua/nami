using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Nami.Tests;
using Nami.Tests.Infrastructure;

namespace Nami.EndToEndTests;

/// <summary>
///     The vertical slice of docs/specs/instrumentation.md: the sample application
///     (<c>samples/Nami.Uninstrumented</c>), which holds no line of instrumentation and references only the packed
///     <c>Nami.Instrumentation</c> package, is published with NativeAOT and run against the published nami. Its model
///     call and its MCP tool call come back through <c>traces_get</c> as one trace. The model is a local endpoint
///     that speaks the chat-completions format; no call leaves the machine.
/// </summary>
[TestClass]
[TestCategory("EndToEnd")]
public sealed class UninstrumentedApplicationTests(TestContext context)
{
    private const string Model = "Experimental.Microsoft.Extensions.AI";

    private const string ToolCall =
        """{"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"local-model","choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"get_forecast","arguments":"{\"city\":\"Wien\"}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":11,"completion_tokens":5,"total_tokens":16}}""";

    private const string Answer =
        """{"id":"chatcmpl-2","object":"chat.completion","created":1,"model":"local-model","choices":[{"index":0,"message":{"role":"assistant","content":"It is sunny in Wien."},"finish_reason":"stop"}],"usage":{"prompt_tokens":20,"completion_tokens":6,"total_tokens":26}}""";

    private static readonly string[] s_application = ["Nami.Uninstrumented"];

    [TestMethod]
    [Timeout(480_000, CooperativeCancellation = true)]
    public async Task UninstrumentedNativeApplication_ModelCallAndMcpToolCall_ComeBackFromNamiAsOneTrace()
    {
        var cancellationToken = context.CancellationToken;
        var configuration = typeof(UninstrumentedApplicationTests).Assembly
            .GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration.ToLowerInvariant();
        var packageFeed = Path.Combine(ProcessRunner.RepositoryRoot, "artifacts", "package", configuration);
        var expectedPackage = Path.Combine(packageFeed, $"Nami.Instrumentation.{BuildVersion.ProductVersion}.nupkg");
        Assert.IsTrue(File.Exists(expectedPackage), $"Expected packed package '{expectedPackage}'.");

        var workDir = Path.Combine(Environment.GetEnvironmentVariable("NAMI_FIXTURE_WORK_ROOT")
                                   ?? Path.GetTempPath(), "nami-sample-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "fixture-global.json"),
                Path.Combine(workDir, "global.json"), true);
            var nugetConfig = Path.Combine(workDir, "NuGet.Config");
            new FixtureProjectDefinition("Nami.Uninstrumented", "net11.0")
                .AddPackageSource(packageFeed)
                .ToNuGetConfigDocument()
                .Save(nugetConfig);

            var publishDir = Path.Combine(workDir, "native");
            var sampleProject = Path.Combine(ProcessRunner.RepositoryRoot, "samples", "Nami.Uninstrumented",
                "Nami.Uninstrumented.csproj");
            var buildStart = new ProcessStartInfo(ChildProcess.DotnetHost) { WorkingDirectory = workDir };
            foreach (var argument in new[]
                     {
                         "publish", sampleProject,
                         "--configuration", "Release",
                         "--runtime", RuntimeInformation.RuntimeIdentifier,
                         "-m:1", "-nodeReuse:false", "-p:UseSharedCompilation=false",
                         "-p:PublishAot=true",
                         "-p:TreatWarningsAsErrors=true",
                         "-p:ArtifactsPath=" + Path.Combine(workDir, "artifacts") + Path.DirectorySeparatorChar,
                         "-p:RestoreConfigFile=" + nugetConfig,
                         "--output", publishDir
                     })
                buildStart.ArgumentList.Add(argument);

            foreach (var key in buildStart.Environment.Keys.Where(key => key is "CI" or "DOTNET_ENVIRONMENT"
                             || key.StartsWith("GITHUB", StringComparison.Ordinal)
                             || key.StartsWith("RUNNER_", StringComparison.Ordinal)
                             || key.StartsWith("VSTEST", StringComparison.OrdinalIgnoreCase))
                         .ToArray())
                buildStart.Environment[key] = "";
            buildStart.Environment["NUGET_PACKAGES"] = Path.Combine(workDir, ".nuget", "packages");
            buildStart.Environment["NUGET_HTTP_CACHE_PATH"] = Path.Combine(workDir, ".nuget", "http");
            buildStart.Environment["NUGET_SCRATCH"] = Path.Combine(workDir, ".nuget", "scratch");
            buildStart.Environment["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(workDir, ".nuget", "plugins");

            // Release publish treats warnings as errors: a trim, AOT or pack-consumption warning fails the publish.
            var build = await ChildProcess.RunAsync(buildStart, "publishing samples/Nami.Uninstrumented", cancellationToken);
            Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

            var traceParents = new ConcurrentQueue<string>();
            var modelBuilder = LoopbackHost.CreateBuilder();
            modelBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            var model = modelBuilder.Build();
            model.MapPost("/v1/chat/completions", async http =>
            {
                using var request = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                traceParents.Enqueue(http.Request.Headers.TraceParent.ToString());
                var toolAnswered = request.RootElement.GetProperty("messages").EnumerateArray()
                    .Any(static message => message.GetProperty("role").GetString() == "tool");
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync(toolAnswered ? Answer : ToolCall, http.RequestAborted);
            });
            await model.StartAsync(cancellationToken);
            try
            {
                await using var nami = await McpHarness.StartAsync(TestData.HostBinary, false, context.TestTempDirectory!,
                    cancellationToken);
                var start = new ProcessStartInfo(Path.Combine(publishDir, "Nami.Uninstrumented"));
                start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = $"http://127.0.0.1:{nami.OtlpPort}";
                start.Environment["SAMPLE_MODEL_ENDPOINT"] = model.Urls.First() + "/v1";

                var run = await ChildProcess.RunAsync(start, "the uninstrumented application", cancellationToken);

                Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
                Assert.AreEqual("It is sunny in Wien.", run.Output.Trim());
                var traceIds = traceParents.Select(static header => header.Split('-')[1]).Distinct().ToArray();
                Assert.HasCount(1, traceIds, "Both model calls belong to one trace: " + string.Join(", ", traceParents));

                // The tool server is a second process that exports when it ends; ask until its span has arrived.
                var trace = await ReadTraceAsync(nami, traceIds[0], "tools/call get_forecast", cancellationToken);
                var spans = trace.GetProperty("spans").EnumerateArray().ToArray();
                var listing = string.Join('\n', spans.Select(static span => $"{Scope(span)} | {Name(span)} | parent {Parent(span)}"));
                Assert.AreSequenceEqual(s_application,
                    trace.GetProperty("services").EnumerateArray().Select(static service => service.GetString()).ToArray(), listing);
                var root = spans.Single(static span => Parent(span) is null);
                Assert.AreEqual("orchestrate_tools", Name(root), listing);
                // One owner per operation: two model calls, two chat spans, both from Microsoft.Extensions.AI.
                var chats = spans.Where(static span => Name(span) == "chat local-model").ToArray();
                Assert.HasCount(2, chats, listing);
                Assert.IsTrue(chats.All(chat => Scope(chat) == Model && Parent(chat) == Id(root)), listing);
                var requests = spans.Where(static span => Scope(span) == "System.Net.Http").ToArray();
                Assert.HasCount(2, requests, listing);
                Assert.IsTrue(requests.All(request => chats.Any(chat => Id(chat) == Parent(request))), listing);
                // The tool: executed for the model, called over MCP, answered by the server process.
                var tool = spans.Single(static span => Name(span) == "execute_tool get_forecast");
                Assert.AreEqual(Model, Scope(tool), listing);
                Assert.AreEqual(Id(root), Parent(tool), listing);
                // The MCP client adds its attributes to that span and opens none of its own.
                Assert.Contains(static attribute =>
                    attribute.GetProperty("key").GetString() == "mcp.method.name" &&
                    attribute.GetProperty("value").GetString() == "tools/call",
                    tool.GetProperty("attributes").EnumerateArray(), listing);
                var served = spans.Single(static span => Name(span) == "tools/call get_forecast");
                Assert.AreEqual("Experimental.ModelContextProtocol", Scope(served), listing);
                Assert.AreEqual(Id(tool), Parent(served), listing);
                // nami listens and exports; no span is its own.
                Assert.DoesNotContain(static span => Scope(span)!.StartsWith("Nami", StringComparison.OrdinalIgnoreCase), spans, listing);
            }
            finally
            {
                await model.StopAndDisposeAsync(CancellationToken.None);
            }
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, true);
        }
    }

    private static async Task<JsonElement> ReadTraceAsync(McpHarness nami, string traceId, string lastSpan,
        CancellationToken cancellationToken)
    {
        var deadline = TimeProvider.System.GetUtcNow() + TimeSpan.FromSeconds(30);
        var last = "";
        while (TimeProvider.System.GetUtcNow() < deadline)
        {
            var result = await nami.CallAsync("traces_get", $$"""{"trace_id":"{{traceId}}","max_bytes":262144}""",
                cancellationToken);
            if ((object?)result.StructuredContent is JsonElement content)
            {
                last = content.GetRawText();
                if (result.IsError != true && content.TryGetProperty("trace", out var trace) &&
                    trace.GetProperty("spans").EnumerateArray().Any(span => Name(span) == lastSpan))
                    return trace.Clone();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }

        throw new AssertFailedException($"nami did not return the span {lastSpan} of trace {traceId} in 30 seconds: {last}");
    }

    private static string? Name(JsonElement span) => span.GetProperty("name").GetString();

    private static string? Id(JsonElement span) => span.GetProperty("span_id").GetString();

    private static string? Scope(JsonElement span) => span.GetProperty("instrumentation_scope").GetProperty("name").GetString();

    private static string? Parent(JsonElement span) =>
        span.TryGetProperty("parent_span_id", out var parent) && parent.ValueKind == JsonValueKind.String ? parent.GetString() : null;
}
