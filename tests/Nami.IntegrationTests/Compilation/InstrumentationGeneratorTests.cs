using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Anthropic;
using Microsoft.Extensions.AI;
using Nami.Instrumentation;
using Nami.Tests.Infrastructure;
using OpenAI;

namespace Nami.IntegrationTests.Compilation;

/// <summary>
///     nami's generator in applications that hold no line of instrumentation (docs/specs/instrumentation.md): one
///     owner per model call, and a name for what is not reported. Each application is a project of its own with
///     the packages an application references, built by the pinned SDK and executed; it prints the spans a
///     listener of its own sees, so no collector takes part.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed partial class InstrumentationGeneratorTests(TestContext context)
{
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
                                           using System.Diagnostics;
                                           using System.Diagnostics.Metrics;
                                           using System.Threading.Channels;
                                           using Microsoft.Extensions.AI;

                                           Spans.Listen();
                                           switch (args[0])
                                           {
                                               case "earlier":
                                                   // A second pipeline around a built client reports its calls itself; the first client has callers of its own.
                                                   var first = new SilentModel().AsBuilder().Build();
                                                   _ = first.AsBuilder().UseOpenTelemetry().Build();
                                                   await AskAsync(first);
                                                   break;
                                               case "tool":
                                                   // A tool asks the first client while a later pipeline reports the call around it: that is a call of its own.
                                                   IChatClient asked = null!;
                                                   asked = new ToolModel().AsBuilder().UseFunctionInvocation().Build();
                                                   var tools = new ChatOptions { Tools = [AIFunctionFactory.Create(async () => (await asked.GetResponseAsync("question")).Text, "ask")] };
                                                   Console.WriteLine((await asked.AsBuilder().UseOpenTelemetry().Build().GetResponseAsync("use the tool", tools)).Text);
                                                   break;
                                               case "router":
                                                   // A client of the application over two that carry nami's layer, telling nobody what lies beneath.
                                                   await AskAsync(new Router(new SilentModel().AsBuilder().Build(), new SilentModel().AsBuilder().Build()).AsBuilder().Build());
                                                   break;
                                               case "owned-router":
                                                   // The application reports the routed call itself, in the router's own builder and in a later one.
                                                   var routed = new Router(new SilentModel().AsBuilder().Build(), new SilentModel().AsBuilder().Build());
                                                   await AskAsync(routed.AsBuilder().UseOpenTelemetry().Build());
                                                   await AskAsync(routed.AsBuilder().Build().AsBuilder().UseOpenTelemetry().Build());
                                                   break;
                                               case "own-trace":
                                                   // The tool begins a trace of its own before it asks.
                                                   IChatClient traced = null!;
                                                   traced = new ToolModel().AsBuilder().UseFunctionInvocation().Build();
                                                   var begin = new ChatOptions { Tools = [AIFunctionFactory.Create(async () => { Activity.Current = null; return (await traced.GetResponseAsync("question")).Text; }, "ask")] };
                                                   await traced.AsBuilder().UseOpenTelemetry().Build().GetResponseAsync("use the tool", begin);
                                                   break;
                                               case "hidden-tools":
                                                   // Around the model itself, outside a builder, tools run without a span: what they ask of others still shows.
                                                   var other = new SilentModel().AsBuilder().Build();
                                                   var ask = new ChatOptions { Tools = [AIFunctionFactory.Create(async () => (await other.GetResponseAsync("question")).Text, "ask")] };
                                           #pragma warning disable NAMI002 // the build names it: the model is asked twice here, in one span
                                                   await new FunctionInvokingChatClient(new ToolModel()).AsBuilder().Build().GetResponseAsync("use the tool", ask);
                                           #pragma warning restore NAMI002
                                                   break;
                                               case "worker":
                                                   // A layer keeps a worker that its first call starts: that call's mark ends with it.
                                                   var queued = new SilentModel().AsBuilder().Use(inner => new Queued(inner)).Build();
                                                   await queued.AsBuilder().UseOpenTelemetry().Build().GetResponseAsync("hello");
                                                   await AskAsync(queued);
                                                   break;
                                               case "threads":
                                                   // Many threads build from one builder that got a layer after its first Build.
                                                   var failed = 0;
                                                   for (var round = 0; round < 2_000; round++)
                                                   {
                                                       var shared = new SilentModel().AsBuilder();
                                                       shared.Build();
                                           #pragma warning disable NAMI002 // a layer after a Build, which the build names: here it counts that nothing breaks
                                                       shared.Use(inner => new Twice(inner));
                                           #pragma warning restore NAMI002
                                                       Parallel.For(0, 4, _ =>
                                                       {
                                                           if (shared.Build().GetService(typeof(OpenTelemetryChatClient)) is null) Interlocked.Increment(ref failed);
                                                       });
                                                   }

                                                   Console.WriteLine($"WITHOUT NAMI {failed}");
                                                   break;
                                               case "rebuilt":
                                                   // One builder, built again and again by an application that disposes nothing.
                                                   var builder = new SilentModel().AsBuilder();
                                                   builder.Build();
                                                   var before = GC.GetTotalMemory(true);
                                                   for (var i = 0; i < 20_000; i++) builder.Build();
                                                   Console.WriteLine($"KEPT {(GC.GetTotalMemory(true) - before) / 1024}");
                                                   GC.KeepAlive(builder);
                                                   break;
                                               case "many":
                                                   // Many clients, every second one disposed: the last one still reports what it measures.
                                                   int opened = 0, ended = 0, measured = 0;
                                                   using (var meters = new MeterListener())
                                                   {
                                                       meters.InstrumentPublished = (instrument, listener) =>
                                                       {
                                                           if (instrument.Name != "gen_ai.client.operation.duration") return;
                                                           opened++;
                                                           listener.EnableMeasurementEvents(instrument);
                                                       };
                                                       meters.MeasurementsCompleted = (_, _) => ended++;
                                                       meters.SetMeasurementEventCallback<double>((_, _, _, _) => measured++);
                                                       meters.Start();
                                                       var last = new SilentModel().AsBuilder().Build();
                                                       for (var i = 0; i < 50; i++)
                                                       {
                                                           last = new SilentModel().AsBuilder().Build();
                                                           if (i % 2 == 0) last.Dispose();
                                                       }

                                                       await AskAsync(last);
                                                       Console.WriteLine($"INSTRUMENTS opened {opened}, ended {ended}, measured {measured}");
                                                   }

                                                   break;
                                               default:
                                                   using (var chat = args[0] switch
                                                          {
                                                              "own" => Own(),
                                                              "opaque" => new SilentModel().AsBuilder().Use(inner => new Opaque(inner)).Build(),
                                                              "later" => new SilentModel().AsBuilder().Build().AsBuilder().UseOpenTelemetry().Build(),
                                                              _ => new SilentModel().AsBuilder().UseFunctionInvocation().Build()
                                                          })
                                                       await AskAsync(chat);
                                                   break;
                                           }

                                           // Two model calls: one answered at once, one streamed.
                                           static async Task AskAsync(IChatClient chat)
                                           {
                                               Console.WriteLine((await chat.GetResponseAsync("hello")).Text);
                                               await foreach (var update in chat.GetStreamingResponseAsync("hello")) Console.WriteLine(update.Text);
                                           }

                                           static IChatClient Own()
                                           {
                                               // Configured in statements: no call chain shows that the application switches it on itself.
                                               var builder = new ChatClientBuilder(new SilentModel());
                                               builder.UseOpenTelemetry();
                                               return builder.Build();
                                           }

                                           internal sealed class Twice(IChatClient inner) : DelegatingChatClient(inner)
                                           {
                                               public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
                                                   ChatOptions? options = null, CancellationToken cancellationToken = default)
                                               {
                                                   await base.GetResponseAsync(messages, options, cancellationToken);
                                                   return await base.GetResponseAsync(messages, options, cancellationToken);
                                               }
                                           }

                                           /// Asks for the tool "ask" until its result is there.
                                           internal sealed class ToolModel : DelegatingChatClient
                                           {
                                               public ToolModel() : base(new SilentModel()) { }

                                               public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
                                                   ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                                                   options?.Tools is null || messages.Any(message => message.Role == ChatRole.Tool)
                                                       ? base.GetResponseAsync(messages, options, cancellationToken)
                                                       : Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("1", "ask")])));
                                           }

                                           internal sealed class Queued(IChatClient inner) : DelegatingChatClient(inner)
                                           {
                                               private readonly Channel<(IEnumerable<ChatMessage> Messages, TaskCompletionSource<ChatResponse> Answer)> _queue =
                                                   Channel.CreateUnbounded<(IEnumerable<ChatMessage>, TaskCompletionSource<ChatResponse>)>();
                                               private Task? _worker;

                                               public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
                                                   ChatOptions? options = null, CancellationToken cancellationToken = default)
                                               {
                                                   _worker ??= Task.Run(async () =>
                                                   {
                                                       await foreach (var (asked, answer) in _queue.Reader.ReadAllAsync()) answer.SetResult(await InnerClient.GetResponseAsync(asked));
                                                   });
                                                   var response = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                                                   _queue.Writer.TryWrite((messages, response));
                                                   return response.Task;
                                               }
                                           }

                                           internal sealed class Router(IChatClient fast, IChatClient smart) : IChatClient
                                           {
                                               public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
                                                   ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                                                   fast.GetResponseAsync(messages, options, cancellationToken);

                                               public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                                                   IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                                                   CancellationToken cancellationToken = default) =>
                                                   smart.GetStreamingResponseAsync(messages, options, cancellationToken);

                                               public object? GetService(Type serviceType, object? serviceKey = null) => null;

                                               public void Dispose() { }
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
                                            using var client = new AnthropicClient
                                            {
                                                ApiKey = "fixture", HttpClient = http,
                                                OpenTelemetry = args is ["off"] ? new Anthropic.Core.OpenTelemetryOptions { Traces = false } : null
                                            };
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

    private const string OpenAiProgram = """
                                         using System.ClientModel;
                                         using System.ClientModel.Primitives;
                                         using System.Net;
                                         using System.Text;
                                         using Microsoft.Extensions.AI;
                                         using OpenAI;
                                         using OpenAI.Chat;

                                         if (args is ["off"]) AppContext.SetSwitch("OpenAI.Experimental.EnableOpenTelemetry", false);
                                         Spans.Listen();
                                         using var http = new HttpClient(new CannedOpenAi());
                                         var options = new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(http) };
                                         using var chat = new ChatClient("gpt-fixture", new ApiKeyCredential("fixture"), options).AsIChatClient().AsBuilder().Build();
                                         Console.WriteLine((await chat.GetResponseAsync("hello")).Text);

                                         internal sealed class CannedOpenAi : HttpMessageHandler
                                         {
                                             protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                                                 CancellationToken cancellationToken) =>
                                                 Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                                                 {
                                                     Content = new StringContent(
                                                         "{\"id\":\"1\",\"object\":\"chat.completion\",\"created\":1,\"model\":\"gpt-fixture\",\"choices\":[{\"index\":0," +
                                                         "\"message\":{\"role\":\"assistant\",\"content\":\"answer\"},\"finish_reason\":\"stop\"}]," +
                                                         "\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}",
                                                         Encoding.UTF8, "application/json")
                                                 });
                                         }
                                         """;

    /// <summary>A line that ends in a comment with NAMI002 is reported, every other one is not.</summary>
    private const string ShapesProgram = """
                                              using Anthropic;
                                              using Microsoft.Extensions.AI;
                                              using Microsoft.Extensions.DependencyInjection;

                                              IChatClient direct = new SilentModel(); // NAMI002 Not
                                              Console.WriteLine((await direct.GetResponseAsync("hello")).Text);

                                              /// Every client here goes into a builder, by a way the build can follow.
                                              internal sealed class Reported(AnthropicClient anthropic, bool first)
                                              {
                                                  private readonly IChatClient _field = anthropic.AsIChatClient("m");
                                                  private IChatClient? _lazy;
                                                  private IChatClient Property { get; } = new SilentModel();

                                                  public IChatClient Field() => _field.AsBuilder().Build();
                                                  public IChatClient FromProperty() => new ChatClientBuilder(Property).Build();
                                                  public IChatClient Choice() => (first ? anthropic.AsIChatClient("m") : new SilentModel()).AsBuilder().Build();
                                                  public IChatClient Lazy() => (_lazy ??= new SilentModel()).AsBuilder().Build();
                                                  public IChatClient Method() => Create().AsBuilder().Build();
                                                  public async Task<IChatClient> AsyncMethod() => (await CreateAsync().ConfigureAwait(false)).AsBuilder().Build();
                                                  public IChatClient Argument() => Wrap(new SilentModel());
                                                  public IChatClient Layer() => new Opaque(new SilentModel()).AsBuilder().Build();
                                                  public IChatClient Factory() => new ChatClientBuilder(_ => new SilentModel()).Build();
                                                  public void Container(IServiceCollection services) => services.AddSingleton<IChatClient>(_ => new SilentModel().AsBuilder().Build());

                                                  public IChatClient? Local()
                                                  {
                                                      IChatClient? inner = first ? anthropic.AsIChatClient("m") : null;
                                                      var chat = inner?.AsBuilder().Build();
                                                      if (chat is null) inner?.Dispose();
                                                      return chat;
                                                  }

                                                  public async Task Silenced()
                                                  {
                                              #pragma warning disable NAMI002
                                                      await new SilentModel().GetResponseAsync("hello");
                                              #pragma warning restore NAMI002
                                                  }

                                                  public static async Task Reassigned()
                                                  {
                                                      IChatClient chat = new SilentModel();
                                                      chat = chat.AsBuilder().UseFunctionInvocation().Build();
                                                      await chat.GetResponseAsync("hello");
                                                      await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => chat.GetResponseAsync("hello")));
                                                  }

                                                  public static async Task CalledAfter()
                                                  {
                                                      IChatClient chat = new SilentModel();
                                                      chat = chat.AsBuilder().Build();
                                                      await AskAsync();
                                                      async Task AskAsync() => await chat.GetResponseAsync("hello");
                                                  }
                                                  public static IChatClient Contract(IMaker maker, Base step) => step.Run(maker.Make()).AsBuilder().Build();
                                                  public static IChatClient OwnInner() => new Canned().AsBuilder().Build();
                                                  public static IChatClient Contract(Base step) => step.Run(new SilentModel());
                                                  public IChatClient Record() => new Settings(new SilentModel()).Client.AsBuilder().Build();
                                                  public IChatClient RecordMethodBuild() => RecordWithCalledProperty.Wrap(new SilentModel());
                                                  public static IChatClient DeferredLambda(ChatClientBuilder builder)
                                                  {
                                                      Func<IChatClient> make = () => builder.Build();
                                                      builder.UseFunctionInvocation();
                                                      return make();
                                                  }
                                                  public static IChatClient DeferredLocalFunction(ChatClientBuilder builder)
                                                  {
                                                      IChatClient Make() => builder.Build();
                                                      builder.UseFunctionInvocation();
                                                      return Make();
                                                  }
                                                  public static IChatClient ReassignedBuilder()
                                                  {
                                                      var builder = new SilentModel().AsBuilder();
                                                      _ = builder.Build();
                                                      builder = new SilentModel().AsBuilder();
                                                      builder.UseFunctionInvocation();
                                                      return builder.Build();
                                                  }
                                                  public static IChatClient Late(ChatClientBuilder builder, bool plain)
                                                  {
                                                      if (plain) return builder.Build();
                                                      builder.UseFunctionInvocation();
                                                      return builder.Build();
                                                  }
                                                  private static IChatClient Create() => new SilentModel();
                                                  private static IChatClient Wrap(IChatClient inner) => inner.AsBuilder().Build();

                                                  private static async Task<IChatClient> CreateAsync()
                                                  {
                                                      await Task.Yield();
                                                      return new SilentModel();
                                                  }
                                              }

                                              internal sealed class Unreported(AnthropicClient anthropic)
                                              {
                                                  private readonly IChatClient _both = new SilentModel(); // NAMI002 Not

                                                  public async Task Both()
                                                  {
                                                      _both.AsBuilder().Build();
                                                      await _both.GetResponseAsync("hello");
                                                  }

                                                  public Task Library() => anthropic.AsIChatClient("m").GetResponseAsync("hello"); // NAMI002 Not
                                                  public Task Argument() => Call(new SilentModel()); // NAMI002 Not
                                                  public Task Layer() => new Opaque(new SilentModel()).GetResponseAsync("hello"); // NAMI002 Not
                                                  public void Registered(IServiceCollection services) => services.AddChatClient(new SilentModel()); // NAMI002 Not
                                                  public void ByType(IServiceCollection services) => services.AddSingleton<IChatClient, SilentModel>(); // NAMI002 Perhaps not
                                                  public Func<IServiceProvider?, IChatClient> Reference(ChatClientBuilder builder) => builder.Build; // NAMI002 Not
                                                  public void Elsewhere(List<IChatClient> clients) => clients.Add(new SilentModel()); // NAMI002 Perhaps not
                                                  private static Task Call(IChatClient inner) => inner.GetResponseAsync("hello");
                                                  public Task OwnInner() => new Canned().GetResponseAsync("hello"); // NAMI002 Not
                                                  public void ByOwnType(IServiceCollection services) => services.AddSingleton<SilentModel>(); // NAMI002 Perhaps not
                                                  public void ByTypeOf(IServiceCollection services) => services.AddSingleton(typeof(IChatClient), typeof(SilentModel)); // NAMI002 Perhaps not
                                                  public static void Out(out IChatClient made) => made = new SilentModel(); // NAMI002 Perhaps not
                                                  public void Indexed(Dictionary<string, IChatClient> clients) => clients["m"] = new SilentModel(); // NAMI002 Perhaps not
                                                  private static IChatClient Make() => new SilentModel(); // NAMI002 Perhaps not

                                                  public static Func<IChatClient> Delegate()
                                                  {
                                                      Make().AsBuilder().Build();
                                                      return Make;
                                                  }

                                                  public static Task Created(IServiceProvider services) =>
                                                      ActivatorUtilities.CreateInstance<SilentModel>(services).GetResponseAsync("hello"); // NAMI002 Perhaps not
                                                  public static Task Generic() => New<SilentModel>().GetResponseAsync("hello"); // NAMI002 Perhaps not
                                                  public static Task Beneath(IChatClient built) => built.GetService<SilentModel>()!.GetResponseAsync("hello"); // NAMI002 Perhaps not
                                                  public static IChatClient OwnTools() => new FunctionInvokingChatClient(new SilentModel()).AsBuilder().Build(); // NAMI002 Perhaps not
                                                  public static void Described(IServiceCollection services) =>
                                                      services.Add(new ServiceDescriptor(typeof(IChatClient), typeof(SilentModel), ServiceLifetime.Singleton)); // NAMI002 Perhaps not
                                                  private static T New<T>() where T : new() => new();

                                                  public static async Task CalledFirst()
                                                  {
                                                      IChatClient chat = new SilentModel(); // NAMI002 Perhaps not
                                                      await AskAsync();
                                                      chat = chat.AsBuilder().Build();
                                                      await AskAsync();
                                                      async Task AskAsync() => await chat.GetResponseAsync("hello");
                                                  }

                                                  public static async Task ByReference()
                                                  {
                                                      IChatClient chat = new SilentModel(); // NAMI002 Perhaps not
                                                      Wrap(ref chat);
                                                      await chat.GetResponseAsync("hello");
                                                  }

                                                  private static void Wrap(ref IChatClient inner) => inner = inner.AsBuilder().Build();
                                                  public static async Task Sometimes(bool build)
                                                  {
                                                      IChatClient chat = new SilentModel(); // NAMI002 Perhaps not
                                                      if (build) chat = chat.AsBuilder().Build();
                                                      await chat.GetResponseAsync("hello");
                                                  }

                                                  public static async Task AsObject()
                                                  {
                                                      object any = new SilentModel(); // NAMI002 Perhaps not
                                                      if (any is IChatClient chat) await chat.GetResponseAsync("hello");
                                                  }

                                                  public static IChatClient LateLayer(ChatClientBuilder builder)
                                                  {
                                                      builder.Build();
                                                      builder.UseFunctionInvocation(); // NAMI002 Perhaps not
                                                      return builder.Build();
                                                  }

                                                  public static IChatClient LateLayerSelfAssigned(ChatClientBuilder builder)
                                                  {
                                                      builder.Build();
                                                      builder = builder.UseFunctionInvocation(); // NAMI002 Perhaps not
                                                      return builder.Build();
                                                  }

                                                  public static Func<IChatClient> LateLayerInLambda(ChatClientBuilder builder) => () =>
                                                  {
                                                      builder.Build();
                                                      builder.UseFunctionInvocation(); // NAMI002 Perhaps not
                                                      return builder.Build();
                                                  };

                                                  public Task RecordMethodCall() => Settings.Ask(new SilentModel()); // NAMI002 Not
                                              }

                                              /// Keeps a builder and adds to it in members that may be called in any order.
                                              internal sealed class KeepsBuilder
                                              {
                                                  private readonly ChatClientBuilder _builder = new SilentModel().AsBuilder();
                                                  public KeepsBuilder WithTools() { _builder.UseFunctionInvocation(); return this; }
                                                  public IChatClient Build() => _builder.Build();
                                              }

                                              /// A provider's client with calls of its own beside the chat, as a library brings it.
                                              internal static class LocalModel
                                              {
                                                  public static Task<IChatClient> PullAsync(AnthropicClient anthropic)
                                                  {
                                                      var client = anthropic.AsIChatClient("m");
                                                      Console.WriteLine(client.GetHashCode());
                                                      return Task.FromResult(client.AsBuilder().Build());
                                                  }

                                                  public static string? Other(IChatClient built) => built.GetService<SilentModel>()?.ToString();

                                                  public static IChatClient Defaults(ChatClientBuilder builder)
                                                  {
                                                      AddDefaults(builder);
                                                      builder.UseFunctionInvocation();
                                                      return builder.Build();
                                                  }

                                                  public static IChatClient Either(ChatClientBuilder builder, bool tools)
                                                  {
                                                      IChatClient client;
                                                      if (!tools) client = builder.Build(); else client = builder.UseFunctionInvocation().Build();
                                                      return client;
                                                  }

                                                  public static IChatClient BuiltByHelper(ChatClientBuilder builder)
                                                  {
                                                      Finish(builder);
                                                      builder.UseFunctionInvocation(); // NAMI002 Perhaps not
                                                      return builder.Build();
                                                  }

                                                  public static async Task SameName(Unrelated unrelated)
                                                  {
                                                      await unrelated.AskAsync();
                                                      IChatClient chat = new SilentModel();
                                                      chat = chat.AsBuilder().Build();
                                                      await AskAsync();
                                                      async Task AskAsync() => await chat.GetResponseAsync("hello");
                                                  }

                                                  private static void AddDefaults(ChatClientBuilder builder) => builder.UseLogging();
                                                  private static void Finish(ChatClientBuilder builder) => builder.Build();
                                              }

                                              internal sealed class Unrelated
                                              {
                                                  public Task AskAsync() => Task.CompletedTask;
                                              }
                                              internal sealed class Opaque(IChatClient inner) : DelegatingChatClient(inner);
                                              internal sealed class Canned() : DelegatingChatClient(new SilentModel());

                                              internal interface IMaker
                                              {
                                                  IChatClient Make();
                                              }

                                              internal sealed class Maker : IMaker
                                              {
                                                  public IChatClient Make() => new SilentModel();
                                              }

                                              internal abstract class Base
                                              {
                                                  public abstract IChatClient Run(IChatClient inner);
                                              }

                                              internal sealed class Derived : Base
                                              {
                                                  public override IChatClient Run(IChatClient inner) => inner.AsBuilder().Build();
                                              }

                                              internal sealed record Settings(IChatClient Client)
                                              {
                                                  public static Task Ask(IChatClient Client) => Client.GetResponseAsync("hello");
                                              }

                                              internal sealed record RecordWithCalledProperty(IChatClient Client)
                                              {
                                                  public Task CallProperty() => Client.GetResponseAsync("hello");
                                                  public static IChatClient Wrap(IChatClient Client) => Client.AsBuilder().Build();
                                              }
                                              """;

    internal static string PackageFeed =>
        Path.Combine(ProcessRunner.RepositoryRoot, "artifacts", "package",
            typeof(InstrumentationGeneratorTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration.ToLowerInvariant());

    internal static string GeneratorPath => Path.Combine(AppContext.BaseDirectory, "Nami.Instrumentation.Generators.dll");

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task ChatClient_BuiltByTheApplication_HasOneChatSpanPerModelCall_UnderNativeAot()
    {
        await using var project = new FixtureProject("OneOwner");
        // Overwriting InterceptorsNamespaces in the project file must not drop nami's generated namespace:
        // the package imports its targets after the project body.
        Application(project, OneOwnerProgram).WithProperty("InterceptorsNamespaces", "Own.Generated")
            .AddSource("SilentModel.cs", SilentModel);

        var build = await project.PublishAsync(true, context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        // Every mode makes two model calls, one answered at once and one streamed.
        // The application switched nothing on: nami's interceptor does, once.
        var plain = await RunAsync(build.NativePath, "plain");
        Assert.AreEqual(2, Count(plain, ChatSpan), plain);
        // The application switched it on itself: its telemetry reports and nami's steps aside, so there is no second span.
        var own = await RunAsync(build.NativePath, "own");
        Assert.AreEqual(2, Count(own, ChatSpan), own);
        // A layer of the application hides what lies beneath: nami's telemetry stays on, the call is not lost.
        var opaque = await RunAsync(build.NativePath, "opaque");
        Assert.AreEqual(2, Count(opaque, ChatSpan), opaque);
        // The application switches it on in a second builder around the built client: still one span.
        var later = await RunAsync(build.NativePath, "later");
        Assert.AreEqual(2, Count(later, ChatSpan), later);
        // That second builder changes nothing for those who call the first client.
        var earlier = await RunAsync(build.NativePath, "earlier");
        Assert.AreEqual(2, Count(earlier, ChatSpan), earlier);
        // Two owners, two calls: the application's span around the whole call, nami's for what the tool asks.
        var tool = await RunAsync(build.NativePath, "tool");
        Assert.AreEqual(2, Count(tool, ChatSpan), tool);
        // The outer layer reports, the ones the router hides stay silent: one span for each of the two calls.
        var router = await RunAsync(build.NativePath, "router");
        Assert.AreEqual(2, Count(router, "SPAN Experimental.Microsoft.Extensions.AI|chat"), router);
        // The application's layer reports the routed call, in either place, and every layer of nami is silent.
        var ownedRouter = await RunAsync(build.NativePath, "owned-router");
        Assert.AreEqual(4, Count(ownedRouter, "SPAN Experimental.Microsoft.Extensions.AI|chat"), ownedRouter);
        // A tool's call is found by its place in the trace, and one outside the trace is no part of the call either.
        var ownTrace = await RunAsync(build.NativePath, "own-trace");
        Assert.AreEqual(2, Count(ownTrace, ChatSpan), ownTrace);
        var hiddenTools = await RunAsync(build.NativePath, "hidden-tools");
        Assert.AreEqual(2, Count(hiddenTools, ChatSpan), hiddenTools);
        // One call through the later pipeline and two of the first client, through a worker the first of them started.
        var worker = await RunAsync(build.NativePath, "worker");
        Assert.AreEqual(3, Count(worker, ChatSpan), worker);
        // Without nami concurrent Builds only read the builder; with it no thread fails or misses the layer.
        Assert.Contains("WITHOUT NAMI 0", await RunAsync(build.NativePath, "threads"));
        // Building costs the application nothing that stays: 1 KiB on 2026-12-16, 47 MiB before that day's fix.
        var rebuilt = await RunAsync(build.NativePath, "rebuilt");
        var kept = int.Parse(rebuilt.Split("KEPT ")[1], CultureInfo.InvariantCulture);
        Assert.IsLessThan(1024, kept, rebuilt);
        // All clients share one meter, which no Dispose ends: ending one ends the metrics of all others in the SDK.
        var many = await RunAsync(build.NativePath, "many");
        Assert.Contains("INSTRUMENTS opened 1, ended 0, measured 2", many);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task ChatClient_OverAnthropic_LeavesTheModelCallToAnthropic_UnderTheJit()
    {
        const string AnthropicSpan = "SPAN com.anthropic.sdk.csharp|anthropic.messages.create";
        const string MicrosoftSpan = "SPAN Experimental.Microsoft.Extensions.AI|chat";
        // Anthropic 13.21.0 makes no call under NativeAOT (the specification has the error), so this application runs under the JIT.
        await using var project = new FixtureProject("AnthropicOwner");
        Application(project, AnthropicProgram)
            .WithProperty("JsonSerializerIsReflectionEnabledByDefault", "true")
            .AddPackageReference("Anthropic", PackageVersion(typeof(AnthropicClient)));

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        var reports = await RunAsync("");
        Assert.AreEqual(1, Count(reports, AnthropicSpan), reports);
        Assert.AreEqual(0, Count(reports, MicrosoftSpan), reports);
        // With Anthropic's traces turned off the call has no owner, and nami gives it one.
        var silent = await RunAsync("off");
        Assert.AreEqual(0, Count(silent, AnthropicSpan), silent);
        Assert.AreEqual(1, Count(silent, MicrosoftSpan), silent);

        async Task<string> RunAsync(string mode)
        {
            var run = await ChildProcess.RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath, mode]),
                "the Anthropic application", context.CancellationToken);
            Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
            return run.Output;
        }
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task ChatClient_OverOpenAi_LeavesTheModelCallToOpenAi_WhenOpenAiReportsIt()
    {
        const string Variable = "OPENAI_EXPERIMENTAL_ENABLE_OPEN_TELEMETRY";
        await using var project = new FixtureProject("OpenAiOwner");
        Application(project, OpenAiProgram).WithProperty("JsonSerializerIsReflectionEnabledByDefault", "true")
            .AddPackageReference("Microsoft.Extensions.AI.OpenAI", PackageVersion(typeof(ChatClientBuilder)))
            .AddPackageReference("OpenAI", PackageVersion(typeof(OpenAIClient)));

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        // One owner whatever is set: OpenAI 2.15.0 reads its switch first, its variable without one, in any case.
        Assert.AreEqual("Experimental.Microsoft.Extensions.AI", await OwnerAsync("", null));
        Assert.AreEqual("OpenAI.ChatClient", await OwnerAsync("", "tRUE"));
        Assert.AreEqual("Experimental.Microsoft.Extensions.AI", await OwnerAsync("off", "true"));

        async Task<string> OwnerAsync(string mode, string? variable)
        {
            var start = new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath, mode]) { Environment = { [Variable] = variable } };
            var run = await ChildProcess.RunAsync(start, "the OpenAI application", context.CancellationToken);
            Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
            return run.Output.Split('\n').Single(static line => line.StartsWith("SPAN ", StringComparison.Ordinal))["SPAN ".Length..].Split('|')[0];
        }
    }

    /// <summary>A line that ends in a comment with NAMI002 is reported, every other one is not.</summary>
    private const string OpenAiDirectProgram = """
                                               using System.ClientModel;
                                               using Microsoft.Extensions.AI;
                                               using OpenAI.Chat;

                                               var client = new ChatClient("gpt-fixture", new ApiKeyCredential("fixture"));
                                               using var wrapped = client.AsIChatClient().AsBuilder().Build();
                                               if (args is ["call"]) await Calls.Direct(client);
                                               if (args is ["call"]) await wrapped.GetResponseAsync("hello");

                                               internal static class Calls
                                               {
                                                   public static async Task Direct(ChatClient client)
                                                   {
                                                       var message = new UserChatMessage("hello");
                                                       _ = client.CompleteChat(message); // NAMI002 Perhaps not
                                                       _ = await client.CompleteChatAsync(message); // NAMI002 Perhaps not
                                                       foreach (var update in client.CompleteChatStreaming(message)) Console.Write(update.CompletionId); // NAMI002 Perhaps not
                                                       await foreach (var update in client.CompleteChatStreamingAsync(message)) Console.Write(update.CompletionId); // NAMI002 Perhaps not
                                                       Func<OpenAI.Chat.ChatMessage[], ClientResult<ChatCompletion>> later = client.CompleteChat; // NAMI002 Perhaps not
                                                       Console.WriteLine(nameof(ChatClient.CompleteChat) + later.Method.Name);
                                                       _ = new Derived().CompleteChat(message); // NAMI002 Perhaps not
                                                   }
                                               }

                                               internal sealed class Derived() : ChatClient("gpt-fixture", new ApiKeyCredential("fixture"))
                                               {
                                                   public override ClientResult<ChatCompletion> CompleteChat(OpenAI.Chat.ChatMessage[] messages) =>
                                                       base.CompleteChat(messages); // NAMI002 Perhaps not
                                               }

                                               /// The application's own client over OpenAI goes into a builder: its call is reported.
                                               internal sealed class Adapter(ChatClient chat) : IChatClient
                                               {
                                                   public async Task<ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                                                       new(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, (await chat.CompleteChatAsync([new UserChatMessage("hello")], cancellationToken: cancellationToken)).Value.Content[0].Text));
                                                   public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                                                       throw new NotSupportedException();
                                                   public object? GetService(Type serviceType, object? serviceKey = null) => null;
                                                   public void Dispose() { }
                                                   public static IChatClient Built(ChatClient chat) => new Adapter(chat).AsBuilder().Build();
                                               }
                                               """;

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task OpenAiChatClient_CalledDirectly_IsNamed_AndThroughABuilderIsNot()
    {
        await using var project = new FixtureProject("OpenAiDirect");
        Application(project, OpenAiDirectProgram)
            .AddPackageReference("Microsoft.Extensions.AI.OpenAI", PackageVersion(typeof(ChatClientBuilder)))
            .AddPackageReference("OpenAI", PackageVersion(typeof(OpenAIClient)))
            .WithProperty("TreatWarningsAsErrors", "false");

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        AssertReportedShapes(OpenAiDirectProgram, build.Output);
        Assert.Contains("Perhaps not reported by nami: the model call CompleteChatAsync made on OpenAI's ChatClient directly.", build.Output);
        Assert.Contains("OpenAI.Experimental.EnableOpenTelemetry", build.Output);
        Assert.Contains("AsIChatClient().AsBuilder().Build()", build.Output);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task OpenAiChatClient_InsideStaticHelperOrNestedTypeOfChatClient_IsNamed()
    {
        const string NestedAndStaticProgram = """
                                              using System.ClientModel;
                                              using Microsoft.Extensions.AI;
                                              using OpenAI.Chat;

                                              var client = new ChatClient("gpt-fixture", new ApiKeyCredential("fixture"));
                                              _ = Adapter.Built(client);
                                              if (args is ["call"]) Adapter.StaticBypass(client);
                                              if (args is ["call"]) new Adapter.NestedBypass(client).Run();
                                              _ = new Adapter.NestedAdapter(client).AsBuilder().Build();

                                              internal sealed class Adapter(ChatClient chat) : IChatClient
                                              {
                                                  // Instance member of an IChatClient: suppressed because the adapter itself is tracked.
                                                  public async Task<ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                                                      new(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, (await chat.CompleteChatAsync([new UserChatMessage("hello")], cancellationToken: cancellationToken)).Value.Content[0].Text));
                                                  public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                                                      throw new NotSupportedException();
                                                  public object? GetService(Type serviceType, object? serviceKey = null) => null;
                                                  public void Dispose() { }
                                                  public static IChatClient Built(ChatClient chat) => new Adapter(chat).AsBuilder().Build();

                                                  // Static helper inside an IChatClient does not run through IChatClient: must be reported.
                                                  public static void StaticBypass(ChatClient direct) => _ = direct.CompleteChat(new UserChatMessage("hello")); // NAMI002 Perhaps not

                                                  // Nested type that does not implement IChatClient: must be reported.
                                                  public sealed class NestedBypass(ChatClient direct)
                                                  {
                                                      public void Run() => _ = direct.CompleteChat(new UserChatMessage("hello")); // NAMI002 Perhaps not
                                                  }

                                                  // Nested type that implements IChatClient itself: its instance members stay suppressed.
                                                  public sealed class NestedAdapter(ChatClient direct) : IChatClient
                                                  {
                                                      public async Task<ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                                                          new(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, (await direct.CompleteChatAsync([new UserChatMessage("hello")], cancellationToken: cancellationToken)).Value.Content[0].Text));
                                                      public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                                                          throw new NotSupportedException();
                                                      public object? GetService(Type serviceType, object? serviceKey = null) => null;
                                                      public void Dispose() { }
                                                  }
                                              }
                                              """;

        await using var project = new FixtureProject("OpenAiInsideChatClient");
        Application(project, NestedAndStaticProgram)
            .AddPackageReference("Microsoft.Extensions.AI.OpenAI", PackageVersion(typeof(ChatClientBuilder)))
            .AddPackageReference("OpenAI", PackageVersion(typeof(OpenAIClient)))
            .WithProperty("TreatWarningsAsErrors", "false");

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        AssertReportedShapes(NestedAndStaticProgram, build.Output);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task ChatClientGate_ClearsAsyncLocalTarget_WhenTelemetryThrowsBeforeConsuming()
    {
        const string StaleTargetProgram = """
                                          using Microsoft.Extensions.AI;

                                          using var chat = new SilentModel().AsBuilder().Build();
                                          var sharedTelemetry = chat.GetService<OpenTelemetryChatClient>()!;

                                          // Passing null messages causes OpenTelemetryChatClient to throw ArgumentNullException
                                          // before consuming NamiTelemetry.Target; the gate must clear the AsyncLocal slot.
                                          try { await chat.GetResponseAsync((IEnumerable<ChatMessage>)null!); }
                                          catch (ArgumentNullException) { }

                                          try
                                          {
                                              await sharedTelemetry.GetResponseAsync("leaked");
                                              throw new Exception("Expected InvalidOperationException: NamiTelemetry.Target leaked after GetResponseAsync threw.");
                                          }
                                          catch (InvalidOperationException ex) when (ex.Message.Contains("belongs to nami", StringComparison.Ordinal)) { }

                                          try
                                          {
                                              await foreach (var _ in chat.GetStreamingResponseAsync((IEnumerable<ChatMessage>)null!)) { }
                                          }
                                          catch (ArgumentNullException) { }

                                          try
                                          {
                                              await foreach (var _ in sharedTelemetry.GetStreamingResponseAsync("leaked")) { }
                                              throw new Exception("Expected InvalidOperationException: NamiTelemetry.Target leaked after GetStreamingResponseAsync threw.");
                                          }
                                          catch (InvalidOperationException ex) when (ex.Message.Contains("belongs to nami", StringComparison.Ordinal)) { }

                                          // Subsequent valid calls still succeed and emit one span each.
                                          Spans.Listen();
                                          Console.WriteLine((await chat.GetResponseAsync("hello")).Text);
                                          await foreach (var update in chat.GetStreamingResponseAsync("hello")) Console.WriteLine(update.Text);
                                          """;

        await using var project = new FixtureProject("ChatStaleTarget");
        Application(project, StaleTargetProgram).AddSource("SilentModel.cs", SilentModel);
        var build = await project.BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        var run = await ChildProcess.RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath]),
            "chat stale target application", context.CancellationToken);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        Assert.AreEqual(2, Count(run.Output, ChatSpan), run.Output);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task ChatClient_BuiltInAnotherProject_HasOneOwnerAcrossBoth()
    {
        // nami's layers are generated into each project; the two know each other through nami's library alone.
        await using var library = new FixtureProject("Clients");
        WithNami(library).WithProperty("OutputType", "Library").AddSource("SilentModel.cs", SilentModel)
            .AddSource("Clients.cs", "using Microsoft.Extensions.AI;\npublic static class Clients { public static IChatClient Create() => new SilentModel().AsBuilder().Build(); }");
        var clients = await library.BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, clients.ExitCode, clients.Output + clients.Error);
        await using var project = new FixtureProject("TwoProjects");
        Application(project, """
                             using Microsoft.Extensions.AI;

                             Spans.Listen();
                             using var chat = Clients.Create().AsBuilder().UseOpenTelemetry().Build();
                             Console.WriteLine((await chat.GetResponseAsync("hello")).Text);
                             """).AddAssemblyReference(clients.AssemblyPath);

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        var run = await ChildProcess.RunAsync(new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath]), "the application",
            context.CancellationToken);
        Assert.AreEqual(0, run.ExitCode, run.Output + run.Error);
        Assert.AreEqual(1, Count(run.Output, ChatSpan), run.Output);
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
        await using var project = new FixtureProject("Shapes");
        Application(project, ShapesProgram).AddSource("SilentModel.cs", SilentModel)
            .AddPackageReference("Anthropic", PackageVersion(typeof(AnthropicClient)))
            .WithProperty("TreatWarningsAsErrors", "false")
            .AddAssemblyReference(untried.AssemblyPath);

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        AssertReportedShapes(ShapesProgram, build.Output);
        Assert.Contains("Program.cs(5,22): warning NAMI002: Not reported by nami: model calls made on this SilentModel.",
            build.Output);
        Assert.Contains(
            "warning NAMI001: A2A 9.9.9 has not been tried with nami (tried: 1.0.0-preview4 on 2026-12-16)", build.Output);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task Analyzer_Pr39Findings_AreReportedWithoutFalsePositives()
    {
        const string Program = """
                               using System;
                               using System.Threading.Tasks;
                               using Microsoft.Extensions.AI;

                               _ = Cases.FluentBuiltByHelper(new SilentModel().AsBuilder());
                               _ = Cases.LateLayerByHelper(new SilentModel().AsBuilder());
                               _ = Cases.BuiltAgainByHelper(new SilentModel().AsBuilder());
                               _ = Cases.OwnDisposeMethodGroup();
                               await Cases.NamedArgumentAndInitializer();

                               internal static class Cases
                               {
                                   public static IChatClient FluentBuiltByHelper(ChatClientBuilder builder)
                                   {
                                       BuildAndReturn(builder);
                                       builder.UseFunctionInvocation(); // NAMI002 Perhaps not
                                       return builder.Build();
                                   }

                                   public static IChatClient LateLayerByHelper(ChatClientBuilder builder)
                                   {
                                       builder.Build();
                                       AddDefaults(builder); // NAMI002 Perhaps not
                                       return builder.Build();
                                   }

                                   public static IChatClient BuiltAgainByHelper(ChatClientBuilder builder)
                                   {
                                       builder.Build();
                                       Finish(builder);
                                       Inspect(builder);
                                       return builder.Build();
                                   }

                                   public static Action OwnDisposeMethodGroup()
                                   {
                                       var chat = new SilentModel();
                                       Action dispose = chat.Dispose;
                                       Func<Type, object?, object?> getService = chat.GetService;
                                       _ = getService;
                                       _ = chat.AsBuilder().Build();
                                       return dispose;
                                   }

                                   public static async Task NamedArgumentAndInitializer()
                                   {
                                       Take(AskAsync: 1);
                                       _ = new { AskAsync = 2 };
                                       _ = new Holder { AskAsync = 3 };
                                       IChatClient chat = new SilentModel();
                                       chat = chat.AsBuilder().Build();
                                       await AskAsync();
                                       async Task AskAsync() => await chat.GetResponseAsync("hello");
                                   }

                                   private static ChatClientBuilder BuildAndReturn(ChatClientBuilder builder)
                                   {
                                       builder.Build();
                                       return builder;
                                   }

                                   private static void AddDefaults(ChatClientBuilder builder) => builder.UseLogging();
                                   private static void Finish(ChatClientBuilder builder) => builder.Build();
                                   private static void Inspect(ChatClientBuilder builder) => Console.WriteLine(builder.GetHashCode());
                                   private static void Take(int AskAsync) => Console.WriteLine(AskAsync);

                                   private sealed class Holder
                                   {
                                       public int AskAsync { get; set; }
                                   }
                               }
                               """;

        await using var project = new FixtureProject("Pr39Findings");
        Application(project, Program).AddSource("SilentModel.cs", SilentModel)
            .WithProperty("TreatWarningsAsErrors", "false");

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        AssertReportedShapes(Program, build.Output);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task LateLayer_ThroughAGenericOrAnInterfaceMethod_IsReported()
    {
        const string Program = """
                               using Microsoft.Extensions.AI;

                               _ = Cases.Generic(new SilentModel().AsBuilder());
                               _ = Cases.Interface(new SilentModel().AsBuilder(), new Tools());
                               _ = Cases.BuiltByGenericHelper(new SilentModel().AsBuilder());

                               internal interface ILayer
                               {
                                   static void Look(ChatClientBuilder builder) => System.Console.WriteLine(builder.GetHashCode());
                                   static ChatClientBuilder Same(ChatClientBuilder builder) => builder;
                                   ChatClientBuilder Apply(ChatClientBuilder builder);
                               }

                               internal sealed class Tools : ILayer
                               {
                                   public ChatClientBuilder Apply(ChatClientBuilder builder) => builder.UseFunctionInvocation();
                               }

                               internal static class Cases
                               {
                                   public static IChatClient Generic(ChatClientBuilder builder)
                                   {
                                       builder.Build();
                                       Add<int>(builder); // NAMI002 Perhaps not
                                       return builder.Build();
                                   }

                                   public static IChatClient Interface(ChatClientBuilder builder, ILayer layer)
                                   {
                                       builder.Build();
                                       ILayer.Look(builder);
                                       ILayer.Same(builder);
                                       layer.Apply(builder); // NAMI002 Perhaps not
                                       return builder.Build();
                                   }

                                   public static IChatClient BuiltByGenericHelper(ChatClientBuilder builder)
                                   {
                                       Finish<int>(builder);
                                       builder.UseFunctionInvocation(); // NAMI002 Perhaps not
                                       return builder.Build();
                                   }

                                   private static ChatClientBuilder Add<T>(ChatClientBuilder builder) => builder.UseFunctionInvocation();
                                   private static void Finish<T>(ChatClientBuilder builder) => builder.Build();
                               }
                               """;

        await using var project = new FixtureProject("LateLayerDispatch");
        Application(project, Program).AddSource("SilentModel.cs", SilentModel)
            .WithProperty("TreatWarningsAsErrors", "false");

        var build = await project.BuildAsync(context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        AssertReportedShapes(Program, build.Output);
    }

    private static void AssertReportedShapes(string program, string output)
    {
        var expected = program.Split('\n').Index().Where(static line => line.Item.Contains("// NAMI002", StringComparison.Ordinal))
            .Select(static line => $"{line.Index + 1} {line.Item.Split("// NAMI002 ")[1]}").ToArray();
        var reported = ReportedShape().Matches(output).Select(static match => $"{match.Groups[1]} {match.Groups[2]}")
            .Distinct().OrderBy(static line => int.Parse(line.Split(' ')[0], CultureInfo.InvariantCulture)).ToArray();
        Assert.AreSequenceEqual(expected, reported, output);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task MismatchedGeneratorAndLibraryAbi_StopsTheBuild_AndNamesBoth()
    {
        var generatorVersion = PackageVersion(typeof(NamiInstrumentation));

        // A library whose ABI version is newer than the generator targets stops the build even when warnings stay warnings.
        await using var newerLibrary = new FixtureProject("Nami.Instrumentation");
        newerLibrary.WithProperty("OutputType", "Library").WithProperty("Version", "0.2.0")
            .AddSource("Runtime.cs", """
                [assembly: System.Reflection.AssemblyMetadata("Nami.Instrumentation.AbiVersion", "4")]
                namespace Nami.Instrumentation;
                public static class NamiInstrumentation
                {
                    public static void Start(string serviceName, string serviceVersion) { }
                }
                """);
        var newer = await newerLibrary.BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, newer.ExitCode, newer.Output + newer.Error);

        await using var newerConsumer = new FixtureProject("AbiNewerConsumer");
        newerConsumer.WithProperty("TreatWarningsAsErrors", "false")
            .AddAssemblyReference(newer.AssemblyPath)
            .AddAnalyzerReference(GeneratorPath)
            .AddPackageReference("Microsoft.Extensions.AI", PackageVersion(typeof(ChatClientBuilder)))
            .AddSource("SilentModel.cs", SilentModel)
            .AddSource("Program.cs", """
                using Microsoft.Extensions.AI;
                _ = new SilentModel().AsBuilder().Build();
                """);
        var newerBuild = await newerConsumer.BuildAsync(context.CancellationToken);
        Assert.AreNotEqual(0, newerBuild.ExitCode, newerBuild.Output + newerBuild.Error);
        Assert.Contains(
            $"error NAMI004: Nami.Instrumentation.Generators {generatorVersion} (ABI 3) does not match Nami.Instrumentation 0.2.0 (ABI 4).",
            newerBuild.Output);
        Assert.DoesNotContain("NAMI002", newerBuild.Output);
        Assert.DoesNotContain("CS0117", newerBuild.Output);

        // A library without ABI metadata stops the build too, also in a class library with analyzers turned off.
        await using var unversionedLibrary = new FixtureProject("Nami.Instrumentation");
        unversionedLibrary.WithProperty("OutputType", "Library").WithProperty("Version", "0.0.1")
            .AddSource("Runtime.cs", """
                namespace Nami.Instrumentation;
                public static class NamiInstrumentation
                {
                    public static void Start(string serviceName, string serviceVersion) { }
                }
                """);
        var unversioned = await unversionedLibrary.BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, unversioned.ExitCode, unversioned.Output + unversioned.Error);

        await using var unversionedConsumer = new FixtureProject("AbiUnversionedConsumer");
        unversionedConsumer.WithProperty("OutputType", "Library")
            .WithProperty("TreatWarningsAsErrors", "false")
            .WithProperty("RunAnalyzers", "false")
            .AddAssemblyReference(unversioned.AssemblyPath)
            .AddAnalyzerReference(GeneratorPath)
            .AddSource("Marker.cs", "public static class Marker;");
        var unversionedBuild = await unversionedConsumer.BuildAsync(context.CancellationToken);
        Assert.AreNotEqual(0, unversionedBuild.ExitCode, unversionedBuild.Output + unversionedBuild.Error);
        Assert.Contains(
            $"error NAMI004: Nami.Instrumentation.Generators {generatorVersion} (ABI 3) does not match Nami.Instrumentation 0.0.1 (no ABI version).",
            unversionedBuild.Output);

        // Even when a future ABI renames NamiInstrumentation, the assembly name and ABI metadata still stop the build.
        await using var renamedLibrary = new FixtureProject("Nami.Instrumentation");
        renamedLibrary.WithProperty("OutputType", "Library").WithProperty("Version", "2.0.0")
            .AddSource("Runtime.cs", """
                [assembly: System.Reflection.AssemblyMetadata("Nami.Instrumentation.AbiVersion", "4")]
                namespace Nami.Instrumentation;
                public static class RenamedRuntime;
                """);
        var renamed = await renamedLibrary.BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, renamed.ExitCode, renamed.Output + renamed.Error);

        await using var renamedConsumer = new FixtureProject("AbiRenamedConsumer");
        renamedConsumer.WithProperty("TreatWarningsAsErrors", "false")
            .AddAssemblyReference(renamed.AssemblyPath)
            .AddAnalyzerReference(GeneratorPath)
            .AddSource("Program.cs", "Console.WriteLine(typeof(Nami.Instrumentation.RenamedRuntime).Name);");
        var renamedBuild = await renamedConsumer.BuildAsync(context.CancellationToken);
        Assert.AreNotEqual(0, renamedBuild.ExitCode, renamedBuild.Output + renamedBuild.Error);
        Assert.Contains(
            $"error NAMI004: Nami.Instrumentation.Generators {generatorVersion} (ABI 3) does not match Nami.Instrumentation 2.0.0 (ABI 4).",
            renamedBuild.Output);
    }

    [GeneratedRegex(@"Program\.cs\((\d+),\d+\): warning NAMI002: (Not|Perhaps not) reported")]
    private static partial Regex ReportedShape();

    private static FixtureProject Application(FixtureProject project, string program) =>
        WithNami(project).AddSource("Spans.cs", Spans).AddSource("Program.cs", program);

    /// <summary>What nami's package gives a project.</summary>
    internal static FixtureProject WithNamiPackage(FixtureProject project) =>
        project.AddPackageSource(PackageFeed)
            .AddPackageReference("Nami.Instrumentation", PackageVersion(typeof(NamiInstrumentation)));

    /// <summary>What nami's package gives a chat-client fixture; the export stays off, since the fixtures print their spans.</summary>
    private static FixtureProject WithNami(FixtureProject project) =>
        WithNamiPackage(project)
            .WithProperty("NamiExport", "false")
            .AddPackageReference("Microsoft.Extensions.AI", PackageVersion(typeof(ChatClientBuilder)));

    /// <summary>The version this test project resolved, which is the repository's pin.</summary>
    internal static string PackageVersion(Type type) =>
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
