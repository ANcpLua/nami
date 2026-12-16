using System.Reflection;
using Anthropic;
using Microsoft.Extensions.AI;

namespace Nami.IntegrationTests.Compilation;

/// <summary>
///     nami's generator in applications that hold no line of instrumentation (docs/specs/instrumentation.md): one
///     owner per model call, and a name for what is not reported. Each application is a project of its own with
///     the packages an application references, built by the pinned SDK and executed; it prints the spans a
///     listener of its own sees, so no collector takes part.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed class InstrumentationGeneratorTests(TestContext context)
{
    private const string InterceptorsNamespace = "Nami.Instrumentation.Generated";
    private const string ChatSpan = "SPAN Experimental.Microsoft.Extensions.AI|chat silent-model";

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
                                                 Console.WriteLine($"SPAN {activity.Source.Name}|{activity.DisplayName}")
                                         };
                                         ActivitySource.AddActivityListener(s_listener);
                                     }
                                 }
                                 """;

    private const string SilentModel = """
                                       using System.Runtime.CompilerServices;
                                       using Microsoft.Extensions.AI;

                                       /// A chat client that reports nothing, as most providers' clients do.
                                       internal sealed class SilentModel : IChatClient
                                       {
                                           public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
                                               ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                                               Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "answer"))
                                                   { ModelId = "silent-model" });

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
                                       """;

    private const string OneOwnerProgram = """
                                           using Microsoft.Extensions.AI;

                                           Spans.Listen();
                                           using var chat = args[0] switch
                                           {
                                               "own" => Own(),
                                               "opaque" => new SilentModel().AsBuilder().Use(inner => new Opaque(inner)).Build(),
                                               "later" => new SilentModel().AsBuilder().Build().AsBuilder().UseOpenTelemetry().Build(),
                                               _ => new SilentModel().AsBuilder().UseFunctionInvocation().Build()
                                           };
                                           Console.WriteLine((await chat.GetResponseAsync("hello")).Text);

                                           static IChatClient Own()
                                           {
                                               // Configured in statements: no call chain shows that the application switches it on itself.
                                               var builder = new ChatClientBuilder(new SilentModel());
                                               builder.UseOpenTelemetry();
                                               return builder.Build();
                                           }

                                           /// A layer of the application that answers no question about what lies beneath it.
                                           internal sealed class Opaque(IChatClient inner) : IChatClient
                                           {
                                               public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
                                                   ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                                                   inner.GetResponseAsync(messages, options, cancellationToken);

                                               public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                                                   IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                                                   CancellationToken cancellationToken = default) =>
                                                   inner.GetStreamingResponseAsync(messages, options, cancellationToken);

                                               public object? GetService(Type serviceType, object? serviceKey = null) => null;

                                               public void Dispose() => inner.Dispose();
                                           }
                                           """;

    private const string AnthropicProgram = """
                                            using System.Net;
                                            using System.Text;
                                            using Anthropic;
                                            using Microsoft.Extensions.AI;

                                            Spans.Listen();
                                            using var http = new HttpClient(new CannedAnthropic());
                                            using var client = new AnthropicClient { ApiKey = "fixture", HttpClient = http };
                                            using var chat = client.AsIChatClient("claude-fixture").AsBuilder().Build();
                                            Console.WriteLine((await chat.GetResponseAsync("hello")).Text);

                                            internal sealed class CannedAnthropic : HttpMessageHandler
                                            {
                                                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                                                    CancellationToken cancellationToken) =>
                                                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                                                    {
                                                        Content = new StringContent(
                                                            "{\"id\":\"msg_01\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"claude-fixture\"," +
                                                            "\"content\":[{\"type\":\"text\",\"text\":\"answer\"}],\"stop_reason\":\"end_turn\"," +
                                                            "\"stop_sequence\":null,\"usage\":{\"input_tokens\":5,\"output_tokens\":3}}",
                                                            Encoding.UTF8, "application/json")
                                                    });
                                            }
                                            """;

    private const string UnsupportedProgram = """
                                              using Microsoft.Extensions.AI;

                                              IChatClient direct = new SilentModel();
                                              Console.WriteLine((await direct.GetResponseAsync("hello")).Text);
                                              """;

    private static string GeneratorPath => Path.Combine(AppContext.BaseDirectory, "Nami.Instrumentation.Generators.dll");

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task ChatClient_BuiltByTheApplication_HasOneChatSpanPerModelCall_UnderNativeAot()
    {
        await using var project = new FixtureProject("OneOwner");
        Application(project, OneOwnerProgram).AddSource("SilentModel.cs", SilentModel);

        var build = await project.PublishAsync(true, context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        // The application switched nothing on: nami's interceptor does, once.
        var plain = await RunAsync(build.NativePath, "plain");
        Assert.AreEqual(1, Count(plain, ChatSpan), plain);
        // The application switched it on itself: its telemetry reports and nami's steps aside, so there is no second span.
        var own = await RunAsync(build.NativePath, "own");
        Assert.AreEqual(1, Count(own, ChatSpan), own);
        // A layer of the application hides what lies beneath: nami's telemetry stays on, the call is not lost.
        var opaque = await RunAsync(build.NativePath, "opaque");
        Assert.AreEqual(1, Count(opaque, ChatSpan), opaque);
        // The application switches it on in a second builder around the built client: still one span.
        var later = await RunAsync(build.NativePath, "later");
        Assert.AreEqual(1, Count(later, ChatSpan), later);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task ChatClient_OverAnthropic_LeavesTheModelCallToAnthropic_UnderTheJit()
    {
        // Anthropic 13.21.0 makes no call under NativeAOT (the specification has the error), so this application runs under the JIT.
        await using var project = new FixtureProject("AnthropicOwner");
        Application(project, AnthropicProgram)
            .WithProperty("JsonSerializerIsReflectionEnabledByDefault", "true")
            .AddPackageReference("Anthropic", PackageVersion(typeof(AnthropicClient)));

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        var start = new ProcessStartInfo(ChildProcess.DotnetHost);
        start.ArgumentList.Add(build.AssemblyPath);
        var run = await ChildProcess.RunAsync(start, "the Anthropic application", context.CancellationToken);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        Assert.AreEqual(1, Count(run.Output, "SPAN com.anthropic.sdk.csharp|anthropic.messages.create"), run.Output);
        Assert.AreEqual(0, Count(run.Output, "SPAN Experimental.Microsoft.Extensions.AI|chat"), run.Output);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task UnsupportedShapeAndUntriedVersion_AreNamedByTheBuild()
    {
        // A library under the name of one nami has tried, in a version it has not.
        await using var library = new FixtureProject("A2A");
        library.WithProperty("OutputType", "Library").WithProperty("Version", "9.9.9")
            .AddSource("Marker.cs", "public static class Marker;");
        var untried = await library.BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, untried.ExitCode, untried.Output + untried.Error);
        await using var project = new FixtureProject("Unsupported");
        Application(project, UnsupportedProgram).AddSource("SilentModel.cs", SilentModel)
            .WithProperty("TreatWarningsAsErrors", "false")
            .AddAssemblyReference(untried.AssemblyPath);

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        Assert.Contains("Program.cs(3,22): warning NAMI002: Not reported by nami: model calls made on this SilentModel.",
            build.Output);
        Assert.Contains(
            "warning NAMI001: A2A 9.9.9 has not been tried with nami (tried: 1.0.0-preview4 on 2026-12-16)", build.Output);
    }

    private static FixtureProject Application(FixtureProject project, string program) =>
        project.WithProperty("InterceptorsNamespaces", InterceptorsNamespace)
            .AddPackageReference("Microsoft.Extensions.AI", PackageVersion(typeof(ChatClientBuilder)))
            .AddAnalyzerReference(GeneratorPath)
            .AddSource("Spans.cs", Spans)
            .AddSource("Program.cs", program);

    /// <summary>The version this test project resolved, which is the repository's pin.</summary>
    private static string PackageVersion(Type type) =>
        type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    private async Task<string> RunAsync(string binary, string mode)
    {
        var start = new ProcessStartInfo(binary);
        start.ArgumentList.Add(mode);
        var run = await ChildProcess.RunAsync(start, $"the native application ({mode})", context.CancellationToken);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        return run.Output;
    }

    private static int Count(string output, string line) =>
        output.Split('\n').Count(candidate => candidate.StartsWith(line, StringComparison.Ordinal));
}
