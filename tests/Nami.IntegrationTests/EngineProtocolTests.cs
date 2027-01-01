using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using DuckDB.NET.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Engine;
using Nami.ApiKeys;
using Nami.Collector.Storage;
using Nami.Hosting;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

/// <summary>
///     The engine's frame reader over in-memory pipes, fed the frames <c>engine.ts</c> writes. The host forwards an
///     agent's tool arguments and <c>_meta</c> trace context unchanged, so whatever an agent can send must leave the
///     engine answering: a request it cannot decode is refused alone.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class EngineProtocolTests(TestContext context)
{
    private static readonly DateTimeOffset s_now = DateTimeOffset.Parse("2026-11-16T00:00:00Z", CultureInfo.InvariantCulture);

    // JSON.stringify(EngineCommandJson.toJson(request)) + "\n", as engine.ts encodes a call.
    private static string Call(string id, string tool = "sources_status", string input = "{}", string traceparent = "null",
        string tracestate = "null", string? revision = null, string? credential = null) =>
        $"{{\"id\":\"{id}\",\"revision\":\"{revision ?? ContractRevision.Value}\",\"method\":\"call\",\"name\":\"{tool}\"," +
        $"\"input\":{input},\"credential\":{(credential is null ? "null" : $"\"{credential}\"")},\"traceparent\":{traceparent},\"tracestate\":{tracestate}}}\n";

    private static string Health(string id) =>
        $"{{\"id\":\"{id}\",\"revision\":\"{ContractRevision.Value}\",\"method\":\"health\"}}\n";

    private static string Cancel(string id, string? revision = null) =>
        $"{{\"id\":\"{id}\",\"revision\":\"{revision ?? ContractRevision.Value}\",\"method\":\"cancel\"}}\n";

    /// <summary>
    ///     Ledger N56. The tool name of a call is the caller's text. nami's own span and its duration metric carry it
    ///     only when it is the name of one of nami's tools; any other name is "_OTHER" and the span is named by the
    ///     method alone.
    /// </summary>
    [TestMethod]
    [DoNotParallelize]
    public async Task ToolCall_ANameThatIsNoneOfNamisTools_ReachesNoSpanNameAndNoTagOfNamisOwnTelemetry()
    {
        const string received = "zqt-received-ZQT900X000ZZZZZZ";
        var spans = new System.Collections.Concurrent.ConcurrentQueue<(string Name, string Tags)>();
        using var activities = new System.Diagnostics.ActivityListener();
        activities.ShouldListenTo = static source => source.Name == "nami";
        activities.Sample = static (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
            System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded;
        activities.ActivityStopped = activity => spans.Enqueue((activity.DisplayName + "|" + activity.OperationName,
            string.Join(";", activity.TagObjects.Select(static tag => tag.Key + "=" + tag.Value))));
        System.Diagnostics.ActivitySource.AddActivityListener(activities);
        var measured = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var meters = new System.Diagnostics.Metrics.MeterListener();
        meters.InstrumentPublished = static (instrument, own) =>
        {
            if (instrument.Meter.Name == "nami") own.EnableMeasurementEvents(instrument);
        };
        meters.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            measured.Enqueue(string.Join(";", tags.ToArray().Select(static tag => tag.Key + "=" + tag.Value))));
        meters.Start();

        await WithEngineAsync(async exchange =>
        {
            var unknown = await exchange(Call("1", received));
            Assert.IsTrue(unknown.GetProperty("is_error").GetBoolean());
            var known = await exchange(Call("2"));
            Assert.IsFalse(known.GetProperty("is_error").GetBoolean());
        });

        var all = spans.ToArray();
        Assert.Contains(static span => span.Name == "tools/call|tools/call" && span.Tags.Contains("gen_ai.tool.name=_OTHER", StringComparison.Ordinal), all,
            "No span for the unknown tool: " + string.Join(" / ", all));
        Assert.Contains(static span => span.Name.StartsWith("tools/call sources_status|", StringComparison.Ordinal) &&
                                       span.Tags.Contains("gen_ai.tool.name=sources_status", StringComparison.Ordinal), all,
            "One of nami's own tools keeps its name: " + string.Join(" / ", all));
        Assert.DoesNotContain(static span => (span.Name + span.Tags).Contains("ZQT900X000ZZZZZZ", StringComparison.Ordinal), all,
            "A received name in a span: " + string.Join(" / ", all));
        Assert.Contains(static tags => tags.Contains("gen_ai.tool.name=_OTHER", StringComparison.Ordinal), measured);
        Assert.DoesNotContain(static tags => tags.Contains("ZQT900X000ZZZZZZ", StringComparison.Ordinal), measured);
    }

    [TestMethod]
    [DataRow(62, ArgumentsDisplayName = "Inside the reader's default depth")]
    [DataRow(63, ArgumentsDisplayName = "One level past the default depth")]
    [DataRow(4000, ArgumentsDisplayName = "Far past the default depth")]
    public Task HostFrame_ArgumentsNestedPastTheReaderDepth_RefusedAloneAndTheEngineKeepsServing(int depth) =>
        WithEngineAsync(async exchange =>
        {
            // Arguments the MCP's schema refused are forwarded unchanged, so the engine can return its own refusal.
            var arguments = $"{{\"fields\":{new string('[', depth)}{new string(']', depth)}}}";
            var reply = await exchange(Call("1", "sources_status", arguments));
            Assert.AreEqual("1", reply.GetProperty("id").GetString());
            Assert.IsTrue(reply.GetProperty("is_error").GetBoolean());
            Assert.AreEqual("invalid_argument", reply.GetProperty("result").GetProperty("code").GetString());

            var health = await exchange(Health("2"));
            Assert.IsFalse(health.GetProperty("is_error").GetBoolean());
        });

    [TestMethod]
    [DataRow("\"\\ud800\"", "null", true, ArgumentsDisplayName = "Traceparent with a lone high surrogate")]
    [DataRow("\"00-\\udfff-01\"", "null", true, ArgumentsDisplayName = "Traceparent with a lone low surrogate")]
    [DataRow("null", "\"a=\\ud800\"", true, ArgumentsDisplayName = "Tracestate with a lone surrogate")]
    [DataRow("\"\\ud83d\\ude00\"", "null", false, ArgumentsDisplayName = "Traceparent with a surrogate pair")]
    public Task HostFrame_TraceContextWithAnUnpairedSurrogate_RefusedAloneAndTheEngineKeepsServing(string traceparent,
        string tracestate, bool refused) =>
        WithEngineAsync(async exchange =>
        {
            // JSON.stringify writes an unpaired surrogate of an agent's _meta trace context as an escape.
            var reply = await exchange(Call("1", "sources_status", "{}", traceparent, tracestate));
            Assert.AreEqual("1", reply.GetProperty("id").GetString());
            Assert.AreEqual(refused, reply.GetProperty("is_error").GetBoolean(), reply.GetRawText());
            if (refused)
                Assert.AreEqual("invalid_argument", reply.GetProperty("result").GetProperty("code").GetString());

            var health = await exchange(Health("2"));
            Assert.IsFalse(health.GetProperty("is_error").GetBoolean());
        });

    [TestMethod]
    public Task HostFrame_ArgumentNamedWithAnUnpairedSurrogate_RefusedAloneAndTheEngineKeepsServing() =>
        WithEngineAsync(async exchange =>
        {
            // The MCP's schema refuses the unknown member and forwards the arguments for the engine's refusal.
            var reply = await exchange(Call("1", "sources_status", "{\"\\udc00\":1}"));
            Assert.IsTrue(reply.GetProperty("is_error").GetBoolean());
            Assert.AreEqual("invalid_argument", reply.GetProperty("result").GetProperty("code").GetString());

            var health = await exchange(Health("2"));
            Assert.IsFalse(health.GetProperty("is_error").GetBoolean());
        });

    [TestMethod]
    public Task HostFrame_ArgumentValueWithAnUnpairedSurrogate_RefusedAsAnInvalidArgument() =>
        WithEngineAsync(async exchange =>
        {
            // The MCP's schema accepts this string, so the tool's own contract check is the one that sees it.
            var reply = await exchange(Call("1", "sources_status", "{\"service\":\"a\\ud800\"}"));
            Assert.IsTrue(reply.GetProperty("is_error").GetBoolean());
            Assert.AreEqual("invalid_argument", reply.GetProperty("result").GetProperty("code").GetString(),
                reply.GetRawText());
            Assert.AreEqual("service", reply.GetProperty("result").GetProperty("field").GetString());
        });

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public Task Slots_CancelAtTheLimitThenNewCalls_AllAcceptedAndTheCancelledCallIsNotAnswered() =>
        WithHeldEngineAsync(async engine =>
        {
            // eng/proofs Design.traceA: the host frees a slot when its caller goes away (engine.ts, abort) and fills
            // it at once. 32 calls wait, one is cancelled, and a 33rd arrives in the same write as the cancel.
            var first = Enumerable.Range(1, 32).Select(static id => id.ToString(CultureInfo.InvariantCulture)).ToArray();
            await engine.Session.WriteAsync(string.Concat(first.Select(static id => Call(id))), context.CancellationToken);
            await engine.Store.ArrivedAsync(2, context.CancellationToken);
            await engine.Session.WriteAsync(Cancel("1") + Call("33"), context.CancellationToken);
            // The line for the frame that is no request is written once the engine has read every frame before it.
            await engine.Session.WriteAsync(Cancel("2") + Health("h") + "not-json\n", context.CancellationToken);
            await engine.DroppedAsync(1, context.CancellationToken);
            engine.Store.Open();
            var replies = await engine.RepliesAsync(32, context.CancellationToken);
            string[] expected = [.. first.Skip(2), "33", "h"];
            Assert.AreSequenceEqual(expected.Order(StringComparer.Ordinal).ToArray(),
                replies.Keys.Order(StringComparer.Ordinal).ToArray(), engine.Describe());
            Assert.IsTrue(replies.Values.All(static reply => !reply.GetProperty("is_error").GetBoolean()),
                "No call within the host's limit may be refused.");
            Assert.IsNull(await engine.Session.ReadLineAsync(TimeSpan.FromMilliseconds(300), context.CancellationToken),
                "A cancelled call is not answered: the host stopped waiting when it wrote the cancel.");
        });

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public Task Slots_ReplyReadBeforeItsWriteReturned_TheNextCallIsAccepted() =>
        WithHeldEngineAsync(async engine =>
        {
            // eng/proofs Design.traceB: the host frees a slot when it reads the reply and fills it at once, while
            // the engine's write of that reply has not returned. The entry must be gone before the reply is written.
            var first = Enumerable.Range(1, 32).Select(static id => id.ToString(CultureInfo.InvariantCulture)).ToArray();
            await engine.Session.WriteAsync(string.Concat(first.Select(static id => Call(id))), context.CancellationToken);
            await engine.Store.ArrivedAsync(2, context.CancellationToken);
            engine.HoldReplies();
            engine.Store.Open();
            var one = await engine.RepliesAsync(1, context.CancellationToken);
            Assert.HasCount(1, one, engine.Describe());
            // The reply's write returns only after the engine has read call 33: the line for the frame behind it
            // says so. An engine that ends at call 33 never writes that line.
            await engine.Session.WriteAsync(Call("33") + "not-json\n", context.CancellationToken);
            await engine.DroppedAsync(1, context.CancellationToken);
            engine.ReleaseReplies();
            var rest = await engine.RepliesAsync(32, context.CancellationToken);
            Assert.HasCount(32, rest, engine.Describe());
            Assert.IsTrue(rest.ContainsKey("33"), engine.Describe());
            Assert.IsFalse(rest["33"].GetProperty("is_error").GetBoolean(),
                "The call that fills the slot of a reply the host has read must be accepted: " + rest["33"].GetRawText());
            Assert.IsTrue(rest.Values.All(static reply => !reply.GetProperty("is_error").GetBoolean()));
        });

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public Task Refusal_CallPastThePendingLimit_RefusedForItsIdAndTheOthersFinish() =>
        WithHeldEngineAsync(async engine =>
        {
            var first = Enumerable.Range(1, 32).Select(static id => id.ToString(CultureInfo.InvariantCulture)).ToArray();
            await engine.Session.WriteAsync(string.Concat(first.Select(static id => Call(id))) + Call("33"),
                context.CancellationToken);
            var refusal = (await engine.RepliesAsync(1, context.CancellationToken)).GetValueOrDefault("33");
            Assert.AreEqual(JsonValueKind.Object, refusal.ValueKind, engine.Describe());
            Assert.IsTrue(refusal.GetProperty("is_error").GetBoolean());
            Assert.AreEqual("collector_unavailable", refusal.GetProperty("result").GetProperty("code").GetString());
            Assert.IsTrue(refusal.GetProperty("result").GetProperty("retryable").GetBoolean(),
                "A full engine is a state that passes: the refusal must say the call can be repeated.");
            engine.Store.Open();
            var replies = await engine.RepliesAsync(32, context.CancellationToken);
            Assert.AreSequenceEqual(first.Order(StringComparer.Ordinal).ToArray(),
                replies.Keys.Order(StringComparer.Ordinal).ToArray(), engine.Describe());
            Assert.IsTrue(replies.Values.All(static reply => !reply.GetProperty("is_error").GetBoolean()));
        });

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public Task Refusal_DuplicateId_RefusedForThatIdAndTheFirstCallFinishes() =>
        WithHeldEngineAsync(async engine =>
        {
            await engine.Session.WriteAsync(Call("1") + Call("1") + Call("2"), context.CancellationToken);
            var refusal = (await engine.RepliesAsync(1, context.CancellationToken)).GetValueOrDefault("1");
            Assert.AreEqual(JsonValueKind.Object, refusal.ValueKind, engine.Describe());
            Assert.IsTrue(refusal.GetProperty("is_error").GetBoolean());
            Assert.AreEqual("invalid_argument", refusal.GetProperty("result").GetProperty("code").GetString());
            Assert.AreEqual("id", refusal.GetProperty("result").GetProperty("field").GetString());
            engine.Store.Open();
            var replies = await engine.RepliesAsync(2, context.CancellationToken);
            Assert.IsTrue(replies.ContainsKey("1") && replies.ContainsKey("2"), engine.Describe());
            Assert.IsTrue(replies.Values.All(static reply => !reply.GetProperty("is_error").GetBoolean()),
                "The first call with the id and the call after the duplicate must both finish.");
        });

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public Task Refusal_WrongRevision_RefusedBeforeDispatchAndTheEngineKeepsServing() =>
        WithHeldEngineAsync(async engine =>
        {
            await engine.Session.WriteAsync(Call("1") + Call("2", revision: "sha256:0") + Cancel("1", "sha256:0"),
                context.CancellationToken);
            var refusal = (await engine.RepliesAsync(1, context.CancellationToken)).GetValueOrDefault("2");
            Assert.AreEqual(JsonValueKind.Object, refusal.ValueKind, engine.Describe());
            Assert.IsTrue(refusal.GetProperty("is_error").GetBoolean());
            Assert.AreEqual("collector_contract_mismatch", refusal.GetProperty("result").GetProperty("code").GetString());
            await engine.Store.ArrivedAsync(1, context.CancellationToken);
            await engine.DroppedAsync(1, context.CancellationToken);
            engine.Store.Open();
            var replies = await engine.RepliesAsync(1, context.CancellationToken);
            Assert.IsTrue(replies.TryGetValue("1", out var served) && !served.GetProperty("is_error").GetBoolean(),
                "A cancel that names another revision is not obeyed, and the call before the refusal finishes: " +
                engine.Describe());
            Assert.AreEqual(1, engine.Store.Arrived, "The refused call must not reach the store.");
            string[] dropped = ["nami engine: dropped a cancel frame for another contract revision."];
            Assert.AreSequenceEqual(dropped, engine.Diagnostics);
        });

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public Task BadFrames_NotJsonWithoutIdAndOversize_DroppedWithOneLineEachAndCallsInFlightFinish() =>
        WithHeldEngineAsync(async engine =>
        {
            // P14: a frame that cannot be parsed or is too large is dropped up to the next newline, with one line on
            // standard error; all other running calls finish.
            var oversize = "{\"id\":\"big\",\"pad\":\"" + new string('x', EngineLimits.MaxFrameBytesDefault + 4096) + "\"}\n";
            await engine.Session.WriteAsync(Call("1") + "not-json\n" + "{\"id\":7}\n" + oversize + Call("2"),
                context.CancellationToken);
            await engine.Store.ArrivedAsync(2, context.CancellationToken);
            engine.Store.Open();
            var replies = await engine.RepliesAsync(2, context.CancellationToken);
            Assert.IsTrue(replies.ContainsKey("1") && replies.ContainsKey("2"), engine.Describe());
            Assert.IsTrue(replies.Values.All(static reply => !reply.GetProperty("is_error").GetBoolean()));
            string[] dropped =
            [
                "nami engine: dropped a frame that is not an engine request.",
                "nami engine: dropped a frame that is not an engine request.",
                "nami engine: dropped a frame longer than the frame limit."
            ];
            Assert.AreSequenceEqual(dropped, engine.Diagnostics);
            await engine.Session.CloseInputAsync();
            await engine.Session.Run.WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);
        });

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ConcurrentCalls_WithDistinctQueries_CorrelateEachResponseToItsOwnRequestId()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var inner = new DuckDbStore(":memory:", timeProvider: clock);
        var timestamp = TestData.Nanos(s_now.AddSeconds(-10));
        for (var i = 0; i < 12; i++)
        {
            var service = $"svc-{i:D2}";
            await StorageTestData.SeedTraces(inner, OtlpData.Traces(timestamp, offset: i, service: service,
                operation: $"op-{service}"), context.CancellationToken);
            await StorageTestData.SeedLogs(inner, OtlpData.Logs(timestamp, body: $"payload-marker-{i:D2}",
                service: service), clock, context.CancellationToken);
        }

        await using var store = new HeldStore(inner);
        await using var provider = new ServiceCollection()
            .AddSingleton<INamiStore>(store)
            .AddSingleton(Options.Create(new OtlpApiKeyOptions()))
            .AddSingleton<NamiToolService>()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .BuildServiceProvider();
        await using var diagnostics = new Lines();
        await using var session = new EngineSession(provider, diagnostics);
        Assert.IsNotNull(await session.ReadLineAsync(TimeSpan.FromSeconds(30), context.CancellationToken),
            "The engine did not report ready.");

        var burst = new StringBuilder();
        for (var i = 0; i < 4; i++)
            burst.Append(Call($"src-{i}", "sources_status", $$"""{"service":"svc-{{i:D2}}"}"""));
        for (var i = 4; i < 8; i++)
            burst.Append(Call($"log-{i}", "logs_search", $$"""{"query":"payload-marker-{{i:D2}}"}"""));
        for (var i = 8; i < 12; i++)
        {
            var traceId = (i + 1).ToString("x32", CultureInfo.InvariantCulture);
            burst.Append(Call($"trc-{i}", "traces_get", $$"""{"trace_id":"{{traceId}}"}"""));
        }

        const string MissingA = "ffffffffffffffffffffffffffffff01";
        const string MissingB = "ffffffffffffffffffffffffffffff02";
        burst.Append(Call("miss-a", "traces_get", $$"""{"trace_id":"{{MissingA}}"}"""));
        burst.Append(Call("miss-b", "traces_get", $$"""{"trace_id":"{{MissingB}}"}"""));

        await session.WriteAsync(burst.ToString(), context.CancellationToken);
        // Wait until all worker slots are occupied concurrently before releasing.
        await store.ArrivedAsync(EngineLimits.WorkersDefault, context.CancellationToken);
        store.Open();

        var replies = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        for (var count = 0; count < 14; count++)
        {
            var line = await session.ReadLineAsync(TimeSpan.FromSeconds(20), context.CancellationToken);
            Assert.IsNotNull(line, $"Expected 14 replies; received {count}.");
            using var doc = JsonDocument.Parse(line);
            var id = doc.RootElement.GetProperty("id").GetString()!;
            Assert.IsTrue(replies.TryAdd(id, doc.RootElement.Clone()), $"Duplicate reply received for id '{id}'.");
        }

        Assert.IsNull(await session.ReadLineAsync(TimeSpan.FromMilliseconds(200), context.CancellationToken),
            "No extra reply may follow the 14 requests.");

        for (var i = 0; i < 4; i++)
        {
            var reply = replies[$"src-{i}"];
            Assert.IsFalse(reply.GetProperty("is_error").GetBoolean(), $"src-{i}: " + reply.GetRawText());
            var service = Assert.ContainsSingle(reply.GetProperty("result").GetProperty("services").EnumerateArray().ToArray());
            Assert.AreEqual($"svc-{i:D2}", service.GetProperty("service").GetString(), $"src-{i}");
        }

        for (var i = 4; i < 8; i++)
        {
            var reply = replies[$"log-{i}"];
            Assert.IsFalse(reply.GetProperty("is_error").GetBoolean(), $"log-{i}: " + reply.GetRawText());
            var record = Assert.ContainsSingle(reply.GetProperty("result").GetProperty("records").EnumerateArray().ToArray());
            Assert.AreEqual($"payload-marker-{i:D2}", record.GetProperty("body").GetString(), $"log-{i}");
            Assert.AreEqual($"svc-{i:D2}", record.GetProperty("service").GetString(), $"log-{i}");
        }

        for (var i = 8; i < 12; i++)
        {
            var reply = replies[$"trc-{i}"];
            Assert.IsFalse(reply.GetProperty("is_error").GetBoolean(), $"trc-{i}: " + reply.GetRawText());
            var trace = reply.GetProperty("result").GetProperty("trace");
            Assert.AreEqual((i + 1).ToString("x32", CultureInfo.InvariantCulture), trace.GetProperty("trace_id").GetString(), $"trc-{i}");
            Assert.AreEqual($"svc-{i:D2}", trace.GetProperty("root_span").GetProperty("service").GetString(), $"trc-{i}");
        }

        foreach (var (id, missingId) in new[] { ("miss-a", MissingA), ("miss-b", MissingB) })
        {
            var reply = replies[id];
            Assert.IsTrue(reply.GetProperty("is_error").GetBoolean(), id);
            Assert.AreEqual("not_found", reply.GetProperty("result").GetProperty("code").GetString(), id);
            Assert.AreEqual(missingId, reply.GetProperty("result").GetProperty("resource_id").GetString(), id);
        }

        Assert.IsEmpty(diagnostics.Written());
        await session.CloseInputAsync();
        await session.Run.WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public Task FrameBoundary_ExactMaxFrameBytesAccepted_OneByteOverDroppedWithOneDiagnostic() =>
        WithHeldEngineAsync(async engine =>
        {
            // Pad valid JSON with ASCII spaces inside the input object to hit the exact UTF-8 byte boundary.
            static string PaddedCall(string id, int exactFrameBytes)
            {
                const string Marker = "\"input\":{}";
                var template = Call(id);
                var baseBytes = Encoding.UTF8.GetByteCount(template) - 1; // exclude trailing '\n'
                var pad = exactFrameBytes - baseBytes;
                Assert.IsGreaterThan(0, pad, "Template already exceeds target length.");
                var frame = template.Replace(Marker, "\"input\":{" + new string(' ', pad) + "}", StringComparison.Ordinal);
                Assert.AreEqual(exactFrameBytes + 1, Encoding.UTF8.GetByteCount(frame));
                return frame;
            }

            var exactFrame = PaddedCall("exact", EngineLimits.MaxFrameBytesDefault);
            var oneOverFrame = PaddedCall("one-over", EngineLimits.MaxFrameBytesDefault + 1);
            var exactSplitFrame = PaddedCall("exact-split", EngineLimits.MaxFrameBytesDefault);
            var splitBody = exactSplitFrame[..^1];

            await engine.Session.WriteAsync(Call("inflight"), context.CancellationToken);
            await engine.Store.ArrivedAsync(1, context.CancellationToken);

            // Deliver exact-limit frame, one-byte-over frame, a split exact-limit frame (body without '\n', then '\n'),
            // and a trailing healthy call while "inflight" is active.
            await engine.Session.WriteAsync(exactFrame + oneOverFrame + splitBody, context.CancellationToken);
            await engine.DroppedAsync(1, context.CancellationToken);
            await engine.Session.WriteAsync("\n" + Call("after"), context.CancellationToken);
            await engine.Store.ArrivedAsync(4, context.CancellationToken);

            engine.Store.Open();
            var replies = await engine.RepliesAsync(4, context.CancellationToken);
            string[] expected = ["after", "exact", "exact-split", "inflight"];
            Assert.AreSequenceEqual(expected, [.. replies.Keys.Order(StringComparer.Ordinal)], engine.Describe());
            Assert.IsTrue(replies.Values.All(static reply => !reply.GetProperty("is_error").GetBoolean()),
                "Exact-limit and surrounding calls must all succeed.");
            Assert.AreEqual(4, engine.Store.Arrived, "The one-byte-over frame must never be dispatched.");
            Assert.IsNull(await engine.Session.ReadLineAsync(TimeSpan.FromMilliseconds(200), context.CancellationToken),
                "The dropped one-byte-over frame must receive no reply.");
            string[] dropped = ["nami engine: dropped a frame longer than the frame limit."];
            Assert.AreSequenceEqual(dropped, engine.Diagnostics);
            await engine.Session.CloseInputAsync();
            await engine.Session.Run.WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);
        });

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SlowPeer_PausedStdoutAppliesBackpressureAndRecoversWhenPeerResumes()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await using var provider = new ServiceCollection()
            .AddSingleton<INamiStore>(store)
            .AddSingleton(Options.Create(new OtlpApiKeyOptions()))
            .AddSingleton<NamiToolService>()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .BuildServiceProvider();
        await using var diagnostics = new Lines();
        var toEngine = new Pipe();
        // Tight pause threshold forces PipeWriter backpressure once a handful of replies sit unread.
        var fromEngine = new Pipe(new PipeOptions(pauseWriterThreshold: 4096, resumeWriterThreshold: 2048));
        await using var input = toEngine.Reader.AsStream();
        await using var output = fromEngine.Writer.AsStream();
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        var run = Task.Run(() => EngineProtocol.RunAsync(provider, stopping.Token, input, output, diagnostics,
            TimeSpan.FromSeconds(10)), context.CancellationToken);

        var pending = new List<byte>();
        async Task<string?> ReadLineAsync(TimeSpan timeout)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            deadline.CancelAfter(timeout);
            while (true)
            {
                var newline = pending.IndexOf((byte)'\n');
                if (newline >= 0)
                {
                    var line = Encoding.UTF8.GetString([.. pending.GetRange(0, newline)]);
                    pending.RemoveRange(0, newline + 1);
                    return line;
                }

                var read = await fromEngine.Reader.ReadAsync(deadline.Token);
                pending.AddRange(read.Buffer.ToArray());
                fromEngine.Reader.AdvanceTo(read.Buffer.End);
                if (read.IsCompleted && pending.IndexOf((byte)'\n') < 0) return null;
            }
        }

        try
        {
            Assert.IsNotNull(await ReadLineAsync(TimeSpan.FromSeconds(20)), "Engine did not report ready.");

            // Pause reading stdout while 32 calls complete (~7 KiB > 4096-byte pause threshold).
            var ids = Enumerable.Range(1, EngineLimits.MaxPendingDefault)
                .Select(static id => id.ToString(CultureInfo.InvariantCulture)).ToArray();
            await toEngine.Writer.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(ids.Select(static id => Call(id)))),
                context.CancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(250), context.CancellationToken);
            Assert.IsFalse(run.IsCompleted, "A temporarily paused peer must experience backpressure without crashing the engine.");

            // Resume reading stdout: all 32 replies drain cleanly.
            var replies = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var _ in ids)
            {
                var line = await ReadLineAsync(TimeSpan.FromSeconds(20));
                Assert.IsNotNull(line);
                using var doc = JsonDocument.Parse(line);
                Assert.IsTrue(replies.TryAdd(doc.RootElement.GetProperty("id").GetString()!, doc.RootElement.Clone()));
            }

            Assert.AreSequenceEqual(ids.Order(StringComparer.Ordinal).ToArray(),
                replies.Keys.Order(StringComparer.Ordinal).ToArray());
            Assert.IsTrue(replies.Values.All(static reply => !reply.GetProperty("is_error").GetBoolean()));

            // Engine stays healthy after backpressure clears.
            await toEngine.Writer.WriteAsync(Encoding.UTF8.GetBytes(Health("after")), context.CancellationToken);
            var healthLine = await ReadLineAsync(TimeSpan.FromSeconds(20));
            Assert.IsNotNull(healthLine);
            using var health = JsonDocument.Parse(healthLine);
            Assert.AreEqual("after", health.RootElement.GetProperty("id").GetString());
            Assert.IsFalse(health.RootElement.GetProperty("is_error").GetBoolean());
            Assert.IsEmpty(diagnostics.Written());

            await toEngine.Writer.CompleteAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);
        }
        finally
        {
            await stopping.CancelAsync();
            await toEngine.Writer.CompleteAsync();
            await fromEngine.Reader.CompleteAsync();
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    [DataRow(false, ArgumentsDisplayName = "Stalled on Execute reply")]
    [DataRow(true, ArgumentsDisplayName = "Stalled on Accept refusal")]
    public async Task SlowPeer_StalledStdout_WaitsLogsOnceAndDeliversIntactWhenHostResumes(bool stallOnRefusal)
    {
        var clock = new FakeTimeProvider(s_now);
        await using var inner = new DuckDbStore(":memory:", timeProvider: clock);
        await using var store = new HeldStore(inner);
        await using var provider = new ServiceCollection()
            .AddSingleton<INamiStore>(store)
            .AddSingleton(Options.Create(new OtlpApiKeyOptions()))
            .AddSingleton<NamiToolService>()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .BuildServiceProvider();
        await using var diagnostics = new Lines();
        var toEngine = new Pipe();
        await using var input = toEngine.Reader.AsStream();
        await using var stalledOutput = new StallingOutputStream();
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);

        var run = Task.Run(() => EngineProtocol.RunAsync(provider, stopping.Token, input, stalledOutput, diagnostics,
            TimeSpan.FromMilliseconds(200)), context.CancellationToken);

        try
        {
            await stalledOutput.ReadyWritten.WaitAsync(TimeSpan.FromSeconds(20), context.CancellationToken);
            stalledOutput.StallNextWrites();

            if (stallOnRefusal)
            {
                // Hold one call in flight while a refusal writes directly from Accept onto the stalled pipe.
                await toEngine.Writer.WriteAsync(Encoding.UTF8.GetBytes(Call("inflight") + Call("bad", revision: "sha256:0")),
                    context.CancellationToken);
                await store.ArrivedAsync(1, context.CancellationToken);
                store.Open();
            }
            else
            {
                store.Open();
                await toEngine.Writer.WriteAsync(Encoding.UTF8.GetBytes(Call("1")), context.CancellationToken);
            }

            // Wait for the stall warning after writeTimeout: engine must stay alive so OTLP ingest continues.
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (diagnostics.Written().Length == 0 && deadline.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(20, context.CancellationToken);

            string[] expectedDiagnostics =
            [
                "nami engine: the host has not read stdout for 0.2 s; replies wait."
            ];
            Assert.AreSequenceEqual(expectedDiagnostics, diagnostics.Written());
            await Task.Delay(TimeSpan.FromMilliseconds(150), context.CancellationToken);
            Assert.IsFalse(run.IsCompleted, "Stalled stdout must wait without stopping the engine or OTLP ingest.");

            // Host resumes reading: every waiting reply arrives whole and uncorrupted, and a new call succeeds.
            stalledOutput.Release();
            await toEngine.Writer.WriteAsync(Encoding.UTF8.GetBytes(Call("after-stall")), context.CancellationToken);

            var expectedIds = stallOnRefusal
                ? new[] { "ready", "bad", "inflight", "after-stall" }
                : new[] { "ready", "1", "after-stall" };
            deadline.Restart();
            while (stalledOutput.Lines().Length < expectedIds.Length && deadline.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(20, context.CancellationToken);

            var replies = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var line in stalledOutput.Lines())
            {
                using var doc = JsonDocument.Parse(line);
                Assert.IsTrue(replies.TryAdd(doc.RootElement.GetProperty("id").GetString()!, doc.RootElement.Clone()),
                    "Duplicate or torn JSON frame: " + line);
            }

            Assert.AreSequenceEqual(expectedIds.Order(StringComparer.Ordinal).ToArray(),
                replies.Keys.Order(StringComparer.Ordinal).ToArray());
            if (stallOnRefusal)
            {
                Assert.IsTrue(replies["bad"].GetProperty("is_error").GetBoolean());
                Assert.IsFalse(replies["inflight"].GetProperty("is_error").GetBoolean());
            }
            else
            {
                Assert.IsFalse(replies["1"].GetProperty("is_error").GetBoolean());
            }

            Assert.IsFalse(replies["after-stall"].GetProperty("is_error").GetBoolean());
            Assert.AreSequenceEqual(expectedDiagnostics, diagnostics.Written());

            // Closing stdin terminates EngineProtocol cleanly with no exception.
            await toEngine.Writer.CompleteAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);
        }
        finally
        {
            store.Open();
            stalledOutput.Release();
            await stopping.CancelAsync();
            await toEngine.Writer.CompleteAsync();
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SlowPeer_PermanentlyBlockedStdout_ShutsDownBoundedlyWhenStoppingCancels()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await using var provider = new ServiceCollection()
            .AddSingleton<INamiStore>(store)
            .AddSingleton(Options.Create(new OtlpApiKeyOptions()))
            .AddSingleton<NamiToolService>()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .BuildServiceProvider();
        await using var diagnostics = new Lines();
        var toEngine = new Pipe();
        await using var input = toEngine.Reader.AsStream();
        // Simulate an uninterruptible POSIX pipe write(2) that ignores CancellationToken while blocked.
        await using var blockedOutput = new StallingOutputStream(ignoreCancellation: true);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);

        var run = Task.Run(() => EngineProtocol.RunAsync(provider, stopping.Token, input, blockedOutput, diagnostics,
            TimeSpan.FromMilliseconds(200)), context.CancellationToken);

        try
        {
            await blockedOutput.ReadyWritten.WaitAsync(TimeSpan.FromSeconds(20), context.CancellationToken);
            blockedOutput.StallNextWrites();
            await toEngine.Writer.WriteAsync(Encoding.UTF8.GetBytes(Call("stuck")), context.CancellationToken);

            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (diagnostics.Written().Length == 0 && deadline.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(20, context.CancellationToken);
            Assert.HasCount(1, diagnostics.Written());

            // Stopping the engine while stdout is still blocked must complete boundedly without hanging DisposeAsync.
            await stopping.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), context.CancellationToken);
        }
        finally
        {
            blockedOutput.Release();
            await stopping.CancelAsync();
            await toEngine.Writer.CompleteAsync();
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedTurn_CancelledInExecutionQueueAndUnauthorizedCall_DoNotDecrementQuota()
    {
        const string OperatorReadKey = "operator-read-key";
        const string HostedReadKey = "hosted-read-key";
        const string HostedIngestKey = "hosted-ingest-key";

        var clock = new FakeTimeProvider(s_now);
        await using var inner = new DuckDbStore(":memory:", timeProvider: clock, hosted: new HostedOptions { Mode = "on" });
        var (project, refusal) = await inner.CreateProjectAsync(
            HostedProjects.Hash(HostedReadKey), HostedProjects.Hash(HostedIngestKey), ct: context.CancellationToken);
        Assert.IsNull(refusal);
        Assert.IsNotNull(project);

        await using var store = new HeldStore(inner);
        var apiKeyOptions = new OtlpApiKeyOptions
        {
            AuthMode = OtlpApiKeyOptions.ApiKeyMode,
            Keys = [new ProjectApiKey("operator", OperatorReadKey, ApiKeyRoles.Read)]
        };
        await using var provider = new ServiceCollection()
            .AddSingleton<INamiStore>(store)
            .AddSingleton(Options.Create(apiKeyOptions))
            .AddSingleton<NamiToolService>()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .BuildServiceProvider();
        await using var diagnostics = new Lines();
        await using var session = new EngineSession(provider, diagnostics);
        Assert.IsNotNull(await session.ReadLineAsync(TimeSpan.FromSeconds(30), context.CancellationToken),
            "The engine did not report ready.");

        // 1. Unauthorized call (hosted ingest key lacks Read role): must return unauthorized without charging quota.
        await session.WriteAsync(Call("unauth", credential: HostedIngestKey), context.CancellationToken);
        var unauthLine = await session.ReadLineAsync(TimeSpan.FromSeconds(20), context.CancellationToken);
        Assert.IsNotNull(unauthLine);
        using (var doc = JsonDocument.Parse(unauthLine))
        {
            Assert.AreEqual("unauth", doc.RootElement.GetProperty("id").GetString());
            Assert.IsTrue(doc.RootElement.GetProperty("is_error").GetBoolean());
            Assert.AreEqual("unauthorized", doc.RootElement.GetProperty("result").GetProperty("code").GetString());
        }

        Assert.AreEqual(HostedLimits.CallUnits, project.Count.Calls.Left, 1e-9,
            "An unauthorized call rejected before execution must not decrement hosted project quota.");

        // 2. Fill all worker slots with held operator calls so the hosted call enters HostedTurn and blocks on _execution.
        var workerIds = Enumerable.Range(1, EngineLimits.WorkersDefault)
            .Select(static i => $"op-{i}")
            .ToArray();
        await session.WriteAsync(string.Concat(workerIds.Select(static id => Call(id, credential: OperatorReadKey))),
            context.CancellationToken);
        await store.ArrivedAsync(EngineLimits.WorkersDefault, context.CancellationToken);

        await session.WriteAsync(Call("hosted-queued", credential: HostedReadKey), context.CancellationToken);

        // Wait deterministically until "hosted-queued" holds projects.Answering (meaning it is waiting on _execution).
        var projects = inner.Projects!;
        var enteredQueue = false;
        var probeDeadline = TimeProvider.System.GetTimestamp() + 10 * TimeProvider.System.TimestampFrequency;
        while (!enteredQueue && TimeProvider.System.GetTimestamp() < probeDeadline)
        {
            using var probeCts = new CancellationTokenSource();
            var probe = projects.Answering.EnterAsync(probeCts.Token);
            if (probe.IsCompleted)
            {
                if (await probe) projects.Answering.Leave();
                await Task.Delay(5, context.CancellationToken);
            }
            else
            {
                enteredQueue = true;
                await probeCts.CancelAsync();
                try { await probe; } catch (OperationCanceledException) { }
            }
        }

        Assert.IsTrue(enteredQueue, "Hosted call did not acquire HostedTurn before blocking on _execution.");

        // Cancel the hosted call while it is waiting in _execution.
        await session.WriteAsync(Cancel("hosted-queued"), context.CancellationToken);

        // Wait until the cancelled turn releases projects.Answering.
        Assert.IsTrue(await projects.Answering.EnterAsync(context.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken));
        projects.Answering.Leave();

        store.Open();
        for (var i = 0; i < workerIds.Length; i++)
            Assert.IsNotNull(await session.ReadLineAsync(TimeSpan.FromSeconds(20), context.CancellationToken));

        Assert.AreEqual(HostedLimits.CallUnits, project.Count.Calls.Left, 1e-9,
            "A hosted call cancelled while waiting in _execution must not decrement quota.");

        // 3. A subsequent real hosted call succeeds (semaphores not leaked) and DOES decrement quota.
        await session.WriteAsync(Call("hosted-ok", credential: HostedReadKey), context.CancellationToken);
        var okLine = await session.ReadLineAsync(TimeSpan.FromSeconds(20), context.CancellationToken);
        Assert.IsNotNull(okLine);
        using (var doc = JsonDocument.Parse(okLine))
        {
            Assert.AreEqual("hosted-ok", doc.RootElement.GetProperty("id").GetString());
            Assert.IsFalse(doc.RootElement.GetProperty("is_error").GetBoolean(), okLine);
        }

        await session.CloseInputAsync();
        await session.Run.WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);

        Assert.IsLessThan(HostedLimits.CallUnits, project.Count.Calls.Left,
            "An executed hosted call must charge call quota.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task EngineProtocol_UsesInjectedTimeProvider_ForHealthDurationAndWriteTimeout()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var inner = new DuckDbStore(":memory:", timeProvider: clock);
        await using var store = new SteppingStatsStore(inner, clock, TimeSpan.FromMilliseconds(125));
        await using var provider = new ServiceCollection()
            .AddSingleton<INamiStore>(store)
            .AddSingleton(Options.Create(new OtlpApiKeyOptions()))
            .AddSingleton<NamiToolService>()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .BuildServiceProvider();
        await using var diagnostics = new Lines();
        var toEngine = new Pipe();
        await using var input = toEngine.Reader.AsStream();
        // Far longer than this test waits, so the system clock cannot end it. Half of it passes inside the stalled write:
        // a timeout that starts only after the write has started does not end with the second half.
        var writeTimeout = TimeSpan.FromMinutes(5);
        await using var stalledOutput = new StallingOutputStream(onStall: () => clock.Advance(writeTimeout / 2));
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);

        var run = Task.Run(() => EngineProtocol.RunAsync(provider, stopping.Token, input, stalledOutput, diagnostics,
            writeTimeout, clock), context.CancellationToken);

        try
        {
            await stalledOutput.ReadyWritten.WaitAsync(TimeSpan.FromSeconds(20), context.CancellationToken);
            using (var readyDoc = JsonDocument.Parse(Assert.ContainsSingle(stalledOutput.Lines())))
            {
                var result = readyDoc.RootElement.GetProperty("result");
                Assert.AreEqual(125.0, result.GetProperty("total_duration_ms").GetDouble(), 1e-6);
                Assert.AreEqual(125.0, result.GetProperty("entries").GetProperty("duckdb").GetProperty("duration_ms").GetDouble(), 1e-6);
            }

            stalledOutput.StallNextWrites();
            await toEngine.Writer.WriteAsync(Encoding.UTF8.GetBytes(Call("1")), context.CancellationToken);

            // Wait until the write hits the stalled output, then advance the fake clock to trigger writeTimeout.
            await stalledOutput.StallEntered.WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);
            Assert.IsEmpty(diagnostics.Written(), "Write timeout must not fire before the injected TimeProvider has passed it.");

            clock.Advance(writeTimeout / 2);
            var deadline = TimeProvider.System.GetTimestamp() + 10 * TimeProvider.System.TimestampFrequency;
            while (diagnostics.Written().Length == 0 && TimeProvider.System.GetTimestamp() < deadline)
                await Task.Delay(10, context.CancellationToken);

            string[] expected = ["nami engine: the host has not read stdout for 300 s; replies wait."];
            Assert.AreSequenceEqual(expected, diagnostics.Written());

            stalledOutput.Release();
            await toEngine.Writer.CompleteAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);
        }
        finally
        {
            stalledOutput.Release();
            await stopping.CancelAsync();
            await toEngine.Writer.CompleteAsync();
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Health_WriterStoppedAfterFailure_ReportsUnhealthyWithErrorAndWithoutExceptionText()
    {
        const string SecretFailureText = "Injected writer failure detail that must never reach /health.";
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        var clock = new FakeTimeProvider(s_now);
        var expected = new InvalidOperationException(SecretFailureText);
        await using var owned = new FailedWriterStore(
            Path.Combine(directory, "stopped-writer-health.duckdb"), clock, expected);
        var store = owned.Store;

        var refusal = await Assert.ThrowsExactlyAsync<NamiStoreUnavailableException>(() =>
            StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(s_now)), context.CancellationToken));
        Assert.AreSame(expected, refusal.InnerException);

        await using var provider = new ServiceCollection()
            .AddSingleton<INamiStore>(store)
            .AddSingleton(Options.Create(new OtlpApiKeyOptions()))
            .AddSingleton<NamiToolService>()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .BuildServiceProvider();
        await using var session = new EngineSession(provider);
        Assert.IsNotNull(await session.ReadLineAsync(TimeSpan.FromSeconds(30), context.CancellationToken),
            "The engine did not report ready.");

        await session.WriteAsync(Health("1"), context.CancellationToken);
        var line = await session.ReadLineAsync(TimeSpan.FromSeconds(30), context.CancellationToken);
        Assert.IsNotNull(line);

        using var reply = JsonDocument.Parse(line);
        Assert.AreEqual("1", reply.RootElement.GetProperty("id").GetString());
        Assert.IsTrue(reply.RootElement.GetProperty("is_error").GetBoolean(), line);
        var result = reply.RootElement.GetProperty("result");
        Assert.IsNull(ContractJson.Validate("Health.HealthReport", result), line);
        Assert.AreEqual("unhealthy", result.GetProperty("status").GetString(), line);
        var duckdb = result.GetProperty("entries").GetProperty("duckdb");
        Assert.AreEqual("unhealthy", duckdb.GetProperty("status").GetString(), line);
        Assert.AreEqual("DuckDB writer stopped after a failure; the store accepts no writes",
            duckdb.GetProperty("description").GetString(), line);
        Assert.DoesNotContain(SecretFailureText, line);
    }

    /// <summary>Serves one engine over pipes for the test body, which exchanges frames for replies.</summary>
    private async Task WithEngineAsync(Func<Func<string, Task<JsonElement>>, Task> body)
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await using var provider = new ServiceCollection()
            .AddSingleton<INamiStore>(store)
            .AddSingleton(Options.Create(new OtlpApiKeyOptions()))
            .AddSingleton<NamiToolService>()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .BuildServiceProvider();
        await using var session = new EngineSession(provider);
        Assert.IsNotNull(await session.ReadLineAsync(TimeSpan.FromSeconds(30), context.CancellationToken),
            "The engine did not report ready.");
        await body(async frame =>
        {
            await session.WriteAsync(frame, new Random(1), context.CancellationToken);
            var line = await session.ReadLineAsync(TimeSpan.FromSeconds(30), context.CancellationToken);
            if (line is null)
            {
                Assert.IsTrue(session.Run.IsCompleted, "The engine neither answered nor stopped.");
                Assert.Fail("The engine stopped instead of answering: " + session.Run.Exception?.InnerException);
            }

            using var reply = JsonDocument.Parse(line);
            return reply.RootElement.Clone();
        });
    }

    /// <summary>
    ///     Serves one engine whose tool calls wait at the store until the test opens it, so the test decides which
    ///     calls are in flight when the next frame arrives.
    /// </summary>
    private async Task WithHeldEngineAsync(Func<HeldEngine, Task> body)
    {
        var clock = new FakeTimeProvider(s_now);
        await using var inner = new DuckDbStore(":memory:", timeProvider: clock);
        await using var store = new HeldStore(inner);
        await using var provider = new ServiceCollection()
            .AddSingleton<INamiStore>(store)
            .AddSingleton(Options.Create(new OtlpApiKeyOptions()))
            .AddSingleton<NamiToolService>()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .BuildServiceProvider();
        using var diagnostics = new Lines();
        var engine = new HeldEngine(store, diagnostics);
        await using var session = new EngineSession(provider, diagnostics, engine.ReplyGate);
        engine.Session = session;
        Assert.IsNotNull(await session.ReadLineAsync(TimeSpan.FromSeconds(30), context.CancellationToken),
            "The engine did not report ready.");
        try
        {
            await body(engine);
        }
        finally
        {
            // Whatever the test judged, nothing may stay held when the session is disposed.
            store.Open();
            engine.ReleaseReplies();
        }
    }

    private sealed class FailedWriterStore(string path, TimeProvider clock, Exception failure) : IAsyncDisposable
    {
        internal DuckDbStore Store { get; } = DuckDbStore.CreateForTesting(
            static connectionString => new DuckDBConnection(connectionString),
            path,
            maxConcurrentReads: 1,
            timeProvider: clock,
            beforeWriterLoop: _ => ValueTask.FromException(failure));

        public async ValueTask DisposeAsync() =>
            await Store.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>A store whose reads for a tool wait until the test opens it, and do not end early when cancelled.</summary>
    private sealed class HeldStore(INamiStore inner) : INamiStore
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        /// <summary>The reads for a tool that have started.</summary>
        internal int Arrived => Volatile.Read(ref _arrived);

        public HostedProjects? Projects => inner.Projects;

        public ValueTask<ProjectKey?> OpenProjectAsync(string keyHash) => inner.OpenProjectAsync(keyHash);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task<AnalyticalResult> QueryAnalyticsAsync(string projectId, string? snapshotId, AnalyticalQuery query,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _arrived);
            // This wait stands for a tool's work that goes on after its call was cancelled.
            await _open.Task;
            return await inner.QueryAnalyticsAsync(projectId, snapshotId, query, CancellationToken.None);
        }

        public ValueTask EnqueueAsync(SpanBatch batch, CancellationToken ct = default) => inner.EnqueueAsync(batch, ct);

        public Task InsertLogsAsync(IReadOnlyList<LogStorageRow> logs, CancellationToken ct = default) =>
            inner.InsertLogsAsync(logs, ct);

        public Task InsertMetricsAsync(IReadOnlyList<MetricSeriesRow> series,
            IReadOnlyList<MetricObservationRow> observations, CancellationToken ct = default) =>
            inner.InsertMetricsAsync(series, observations, ct);

        public Task<(long Logs, long Spans, long MetricPoints, long MetricSeries)> DeleteExpiredAsync(
            ulong cutoffUnixNano, CancellationToken ct = default) => inner.DeleteExpiredAsync(cutoffUnixNano, ct);

        public StorageFileMetrics GetStorageFileMetrics() => inner.GetStorageFileMetrics();

        public Task<StorageStats> GetStorageStatsAsync(string projectId, CancellationToken ct = default) =>
            inner.GetStorageStatsAsync(projectId, ct);

        internal void Open() => _open.TrySetResult();

        internal async Task ArrivedAsync(int count, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            while (Arrived < count) await Task.Delay(10, deadline.Token);
        }
    }

    /// <summary>The lines the engine writes to its diagnostics stream, which is standard error in production.</summary>
    private sealed class Lines() : TextWriter(CultureInfo.InvariantCulture)
    {
        private readonly Lock _gate = new();
        private readonly List<string> _written = [];

        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value)
        {
            lock (_gate) _written.Add(value ?? "");
        }

        internal string[] Written()
        {
            lock (_gate) return [.. _written];
        }
    }

    private sealed class SteppingStatsStore(INamiStore inner, FakeTimeProvider clock, TimeSpan step) : INamiStore
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<AnalyticalResult> QueryAnalyticsAsync(string projectId, string? snapshotId, AnalyticalQuery query, CancellationToken ct = default) =>
            inner.QueryAnalyticsAsync(projectId, snapshotId, query, ct);
        public ValueTask EnqueueAsync(SpanBatch batch, CancellationToken ct = default) => inner.EnqueueAsync(batch, ct);
        public Task InsertLogsAsync(IReadOnlyList<LogStorageRow> logs, CancellationToken ct = default) => inner.InsertLogsAsync(logs, ct);
        public Task InsertMetricsAsync(IReadOnlyList<MetricSeriesRow> series, IReadOnlyList<MetricObservationRow> observations, CancellationToken ct = default) =>
            inner.InsertMetricsAsync(series, observations, ct);
        public Task<(long Logs, long Spans, long MetricPoints, long MetricSeries)> DeleteExpiredAsync(ulong cutoffUnixNano, CancellationToken ct = default) =>
            inner.DeleteExpiredAsync(cutoffUnixNano, ct);
        public StorageFileMetrics GetStorageFileMetrics() => inner.GetStorageFileMetrics();
        public Task<StorageStats> GetStorageStatsAsync(string projectId, CancellationToken ct = default)
        {
            clock.Advance(step);
            return inner.GetStorageStatsAsync(projectId, ct);
        }
    }

    /// <summary>
    ///     An output stream that passes the ready frame through, then blocks subsequent writes until released, capturing
    ///     every written line. <paramref name="onStall" /> runs inside a write that blocks.
    /// </summary>
    private sealed class StallingOutputStream(bool ignoreCancellation = false, Action? onStall = null) : Stream
    {
        private readonly Lock _gate = new();
        private readonly MemoryStream _captured = new();
        private readonly TaskCompletionSource _readyWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stallEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _disposed;
        private volatile bool _stall;

        internal Task ReadyWritten => _readyWritten.Task;
        internal Task StallEntered => _stallEntered.Task;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        internal void StallNextWrites() => _stall = true;
        internal void Release() => _release.TrySetResult();

        internal string[] Lines()
        {
            string text;
            lock (_gate) text = Encoding.UTF8.GetString(_captured.GetBuffer(), 0, (int)_captured.Length);
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_stall)
            {
                onStall?.Invoke();
                _stallEntered.TrySetResult();
                if (ignoreCancellation)
                    await _release.Task;
                else
                    await _release.Task.WaitAsync(cancellationToken);
            }

            lock (_gate)
            {
                if (_disposed) return;
                _captured.Write(buffer.Span);
            }

            if (!_stall && buffer.Span.Contains((byte)'\n')) _readyWritten.TrySetResult();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_gate)
                {
                    _disposed = true;
                    _captured.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class HeldEngine(HeldStore store, Lines diagnostics)
    {
        private readonly Lock _gate = new();
        private TaskCompletionSource _replies = Completed();

        internal HeldStore Store => store;
        internal EngineSession Session { get; set; } = null!;

        /// <summary>The lines the engine wrote to its diagnostics stream so far.</summary>
        internal string[] Diagnostics => diagnostics.Written();

        /// <summary>
        ///     Waits until the engine has dropped <paramref name="count" /> frames, which it does in the order it reads
        ///     them: every frame written before the dropped one has then been read. Returns when the engine stops or
        ///     20 seconds pass, too; the assertions that follow judge that.
        /// </summary>
        internal async Task DroppedAsync(int count, CancellationToken ct)
        {
            var until = TimeProvider.System.GetTimestamp() + 20 * TimeProvider.System.TimestampFrequency;
            while (Diagnostics.Length < count && !Session.Run.IsCompleted && TimeProvider.System.GetTimestamp() < until)
                await Task.Delay(10, ct);
        }

        private static TaskCompletionSource Completed()
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.SetResult();
            return source;
        }

        internal Task ReplyGate()
        {
            lock (_gate) return _replies.Task;
        }

        /// <summary>From now on a reply's write does not return, though its bytes can be read.</summary>
        internal void HoldReplies()
        {
            lock (_gate) _replies = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal void ReleaseReplies()
        {
            lock (_gate) _replies.TrySetResult();
        }

        internal string Describe() =>
            Session.Run.IsCompleted
                ? "the engine stopped: " + (Session.Run.Exception?.InnerException?.Message ?? Session.Run.Status.ToString())
                : "the engine is running";

        /// <summary>The next <paramref name="count" /> replies by id; fewer when the engine stops or stays silent.</summary>
        internal async Task<Dictionary<string, JsonElement>> RepliesAsync(int count, CancellationToken ct)
        {
            var replies = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            while (replies.Count < count && await Session.ReadLineAsync(TimeSpan.FromSeconds(20), ct) is { } line)
            {
                using var reply = JsonDocument.Parse(line);
                // A refusal of a duplicate id and the first call's reply share the id: keep the first seen.
                replies.TryAdd(reply.RootElement.GetProperty("id").GetString()!, reply.RootElement.Clone());
            }

            return replies;
        }
    }
}
