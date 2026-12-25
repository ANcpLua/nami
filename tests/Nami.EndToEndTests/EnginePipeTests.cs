using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Engine;
using Nami.Tests;
using Nami.Tests.Infrastructure;

namespace Nami.EndToEndTests;

/// <summary>
///     The published engine's private protocol over its real standard input and output, fed the frames
///     <c>src/nami.mcp/src/engine.ts</c> writes. The claims and the counterexamples these tests reproduce are in
///     <c>eng/proofs/NamiProofs/HostEngine</c> (<c>Spec.lean</c>, <c>Proofs/Engine.lean</c>, <c>Proofs/System.lean</c>).
/// </summary>
[TestClass]
[TestCategory("EndToEnd")]
public sealed class EnginePipeTests(TestContext context)
{
    private static string Call(string id, string tool = "sources_status", string input = "{}", string? revision = null) =>
        $"{{\"id\":\"{id}\",\"revision\":\"{revision ?? ContractRevision.Value}\",\"method\":\"call\",\"name\":\"{tool}\"," +
        $"\"input\":{input},\"credential\":null,\"traceparent\":null,\"tracestate\":null}}\n";

    private static string Health(string id) =>
        $"{{\"id\":\"{id}\",\"revision\":\"{ContractRevision.Value}\",\"method\":\"health\"}}\n";

    private static string Cancel(string id) =>
        $"{{\"id\":\"{id}\",\"revision\":\"{ContractRevision.Value}\",\"method\":\"cancel\"}}\n";

    private string Directory => context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task EngineProtocol_MalformedFrame_DoesNotCancelInFlightCalls()
    {
        // P14: one read with a valid call, a line that is not JSON, and a valid call. Proofs/Engine.lean proves
        // badFrameNotFatal and badFrameKeepsOtherCalls for the engine as it is; Mutants.lean refutes both for the
        // engine at 843383e (mutant_badFrameNotFatal, mutant_badFrameKeepsOtherCalls).
        await using var engine = await EngineProcess.StartAsync(Directory, context.CancellationToken);
        await engine.WriteAsync(Call("1") + "not-json\n" + Call("2"), context.CancellationToken);
        var replies = await engine.ReadRepliesAsync(["1", "2"], TimeSpan.FromSeconds(20), context.CancellationToken);
        Assert.IsTrue(replies.ContainsKey("1") && replies.ContainsKey("2"),
            $"Both calls around the invalid frame must be answered; answered [{string.Join(", ", replies.Keys)}]; {await engine.DescribeAsync()}");
        await engine.AssertServesAsync("3", context.CancellationToken);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task EngineProtocol_WrongRevision_RefusesThatCallBeforeDispatch_AndKeepsServing()
    {
        await using var engine = await EngineProcess.StartAsync(Directory, context.CancellationToken);
        await engine.WriteAsync(Call("1", revision: "sha256:0") + Call("2"), context.CancellationToken);
        var replies = await engine.ReadRepliesAsync(["1", "2"], TimeSpan.FromSeconds(20), context.CancellationToken);
        Assert.IsTrue(replies.TryGetValue("1", out var refused),
            $"A frame with a wrong revision must be refused for that id; answered [{string.Join(", ", replies.Keys)}]; {await engine.DescribeAsync()}");
        Assert.IsTrue(refused.GetProperty("is_error").GetBoolean(), "The refusal must be an error reply.");
        Assert.IsTrue(replies.TryGetValue("2", out var next) && !next.GetProperty("is_error").GetBoolean(),
            "The call after the refused frame must be answered.");
        await engine.AssertServesAsync("3", context.CancellationToken);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task EngineProtocol_DuplicateId_RefusedWithoutEndingOthers()
    {
        await using var engine = await EngineProcess.StartAsync(Directory, context.CancellationToken);
        await engine.WriteAsync(Call("1") + Call("1") + Call("2"), context.CancellationToken);
        var replies = await engine.ReadRepliesAsync(["1", "2"], TimeSpan.FromSeconds(20), context.CancellationToken);
        Assert.IsTrue(replies.ContainsKey("1") && replies.ContainsKey("2"),
            $"A duplicate id must not end the other calls; answered [{string.Join(", ", replies.Keys)}]; {await engine.DescribeAsync()}");
        await engine.AssertServesAsync("3", context.CancellationToken);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task EngineProtocol_FragmentedAndCoalescedReads_KeepRequestIdentity()
    {
        // Spec.ReadsKeepFrameIdentity (proved): frames cut across writes, also inside a two-byte character,
        // and several frames in one write. Each reply proves the engine read up to that frame, so the rest
        // of the same write waits in its buffer as a partial frame.
        await using var engine = await EngineProcess.StartAsync(Directory, context.CancellationToken);
        var a = Encoding.UTF8.GetBytes(Health("a"));
        var b = Encoding.UTF8.GetBytes(Call("b", input: "{\"cursor\":\"grüße\"}"));
        var c = Encoding.UTF8.GetBytes(Call("c"));
        var d = Encoding.UTF8.GetBytes(Health("d"));
        var inside = Array.IndexOf(b, (byte)0xC3) + 1; // between the two bytes of "ü"
        Assert.IsGreaterThan(0, inside);
        await engine.WriteAsync([.. a, .. b[..inside]], context.CancellationToken);
        var first = await engine.ReadRepliesAsync(["a"], TimeSpan.FromSeconds(20), context.CancellationToken);
        await engine.WriteAsync([.. b[inside..], .. c, .. d[..7]], context.CancellationToken);
        var second = await engine.ReadRepliesAsync(["b", "c"], TimeSpan.FromSeconds(20), context.CancellationToken);
        await engine.WriteAsync(d[7..], context.CancellationToken);
        var third = await engine.ReadRepliesAsync(["d"], TimeSpan.FromSeconds(20), context.CancellationToken);
        var answered = first.Concat(second).Concat(third).ToDictionary();
        string[] ids = ["a", "b", "c", "d"];
        Assert.AreSequenceEqual(ids, [.. answered.Keys.Order(StringComparer.Ordinal)], await engine.DescribeAsync());
        Assert.IsFalse(answered["a"].GetProperty("is_error").GetBoolean());
        Assert.AreEqual("invalid_argument", answered["b"].GetProperty("result").GetProperty("code").GetString(),
            "The cursor must arrive intact and be judged as a cursor.");
        Assert.IsFalse(answered["c"].GetProperty("is_error").GetBoolean());
        Assert.IsFalse(answered["d"].GetProperty("is_error").GetBoolean());
        Assert.AreEqual(0, await engine.EndInputAndWaitAsync(TimeSpan.FromSeconds(30), context.CancellationToken),
            "End of input must end the engine cleanly.");
    }

    [TestMethod]
    [Timeout(180000, CooperativeCancellation = true)]
    public async Task EngineProtocol_CancelThenNewCalls_WithinTheHostLimit_KeepServing()
    {
        // Proofs/System.lean, correctHostNeverEndsTheEngine: engine.ts frees a slot when its caller aborts
        // (abort in Engine.request) and allows 32 waiting requests (ENGINE_LIMITS.max_pending). The engine frees
        // its slot when it reads the cancel frame (EngineProtocol.Accept), although a tool's work ignores
        // cancellation once it builds its answer (NamiToolService) and so goes on; a call at a full table is refused for
        // its id and the read loop goes on. At 843383e the slot stayed taken until the cancelled task had ended
        // and a call at a full table ended the engine (Mutants.lean, mutant_correctHost). The test sends what
        // engine.ts sends: a slow call, its cancel, then 32 new calls, and none of them may be refused
        // (Design.fixed_noRefusal): today a full table refuses a call instead of ending the engine.
        //
        // Only a cancel that meets the slow call still running tests the freed slot. Then that call never answers:
        // EngineProtocol.Reply writes only for an entry still pending. A slow call that finished first answers
        // before any reply of the burst, since the engine writes replies in turn. On 2026-12-09 the slow call
        // finished first in 3 of 19 runs on macOS, which the old precondition failed; such an attempt tests
        // nothing and is repeated with new ids. A wrong outcome fails at once.
        await using var engine = await EngineProcess.StartAsync(Directory, context.CancellationToken);
        const string Trace = "00000000000000000000000000000001";
        await engine.SeedTraceAsync(Trace, 20_000, context.CancellationToken);
        var slowInput = $"{{\"trace_id\":\"{Trace}\",\"max_bytes\":4096}}";
        const int Attempts = 5;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            var (slow, fast) = ($"slow{attempt}", $"fast{attempt}");
            // DuckDB work runs on one writer: the fast call's snapshot starts only after the slow call's is done.
            // When the fast call answers, the slow call has left its snapshot and reads or builds its answer.
            await engine.WriteAsync(Call(slow, "traces_get", slowInput) + Call(fast), context.CancellationToken);
            var setup = await engine.ReadRepliesAsync([fast], TimeSpan.FromSeconds(120), context.CancellationToken);
            Assert.IsTrue(setup.ContainsKey(fast), await engine.DescribeAsync());
            if (setup.ContainsKey(slow)) continue;

            var expected = Enumerable.Range(attempt * 100, 32).Select(static id => id.ToString(CultureInfo.InvariantCulture)).ToArray();
            var burst = new StringBuilder(Cancel(slow));
            foreach (var id in expected) burst.Append(Call(id));
            await engine.WriteAsync(burst.ToString(), context.CancellationToken);
            var replies = await engine.ReadRepliesAsync(expected, TimeSpan.FromSeconds(120), context.CancellationToken);
            var answered = expected.Count(replies.ContainsKey);
            Assert.AreEqual(32, answered,
                $"All 32 new calls are within the host's limit and must be answered; answered {answered}; {await engine.DescribeAsync()}");
            var refused = expected.Where(id => replies[id].GetProperty("is_error").GetBoolean() &&
                                               replies[id].GetProperty("result").GetProperty("code").GetString() == "collector_unavailable");
            Assert.IsEmpty(refused, "The cancel must free its slot when it is read, so no call within the host's limit is refused.");
            await engine.AssertServesAsync($"health{attempt}", context.CancellationToken);
            if (!replies.ContainsKey(slow)) return;
        }

        Assert.Fail($"In {Attempts} attempts the slow call always finished before its cancel was read, so no attempt " +
                    "tested a freed slot; seed a larger trace.");
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task EngineProtocol_ConcurrentDistinguishableCalls_CorrelateEveryResponseToItsRequestId()
    {
        await using var engine = await EngineProcess.StartAsync(Directory, context.CancellationToken);
        var now = TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-10));
        string[] services = ["svc-alpha", "svc-beta", "svc-gamma", "svc-delta", "svc-epsilon", "grüße-svc"];
        for (var i = 0; i < services.Length; i++)
        {
            await engine.SendOtlpJsonAsync("traces", OtlpData.Traces(now, offset: i, service: services[i],
                operation: "op-" + services[i]), context.CancellationToken);
            await engine.SendOtlpJsonAsync("logs", OtlpData.Logs(now, body: $"pipe-log-{i:D2}", service: services[i]),
                context.CancellationToken);
        }

        // First verify a multi-byte UTF-8 service name split across two writes arrives intact and resolves to itself.
        var utf8Call = Encoding.UTF8.GetBytes(Call("utf8", "sources_status", """{"service":"grüße-svc"}"""));
        var splitIndex = Array.IndexOf(utf8Call, (byte)0xC3) + 1;
        Assert.IsGreaterThan(0, splitIndex);
        await engine.WriteAsync(utf8Call[..splitIndex], context.CancellationToken);
        await engine.WriteAsync(utf8Call[splitIndex..], context.CancellationToken);
        var utf8Replies = await engine.ReadRepliesStrictAsync(["utf8"], TimeSpan.FromSeconds(20), context.CancellationToken);
        var utf8Service = Assert.ContainsSingle(utf8Replies["utf8"].GetProperty("result").GetProperty("services").EnumerateArray().ToArray());
        Assert.AreEqual("grüße-svc", utf8Service.GetProperty("service").GetString());

        // Now send a coalesced burst of 14 distinguishable concurrent calls (sources_status, logs_search, traces_get,
        // and two distinct missing trace_ids) and verify each request id receives its own matching payload once.
        var burst = new StringBuilder();
        var expectedIds = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var id = $"src-{i}";
            expectedIds.Add(id);
            burst.Append(Call(id, "sources_status", $$"""{"service":"{{services[i]}}"}"""));
        }

        for (var i = 0; i < 4; i++)
        {
            var id = $"log-{i}";
            expectedIds.Add(id);
            burst.Append(Call(id, "logs_search", $$"""{"query":"pipe-log-{{i:D2}}"}"""));
        }

        for (var i = 0; i < 4; i++)
        {
            var id = $"trc-{i}";
            var traceId = (i + 1).ToString("x32", CultureInfo.InvariantCulture);
            expectedIds.Add(id);
            burst.Append(Call(id, "traces_get", $$"""{"trace_id":"{{traceId}}"}"""));
        }

        const string MissingA = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeee01";
        const string MissingB = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeee02";
        expectedIds.Add("miss-a");
        expectedIds.Add("miss-b");
        burst.Append(Call("miss-a", "traces_get", $$"""{"trace_id":"{{MissingA}}"}"""));
        burst.Append(Call("miss-b", "traces_get", $$"""{"trace_id":"{{MissingB}}"}"""));

        await engine.WriteAsync(burst.ToString(), context.CancellationToken);
        var replies = await engine.ReadRepliesStrictAsync(expectedIds, TimeSpan.FromSeconds(30), context.CancellationToken);
        Assert.AreSequenceEqual(expectedIds.Order(StringComparer.Ordinal).ToArray(),
            replies.Keys.Order(StringComparer.Ordinal).ToArray(), await engine.DescribeAsync());

        for (var i = 0; i < 4; i++)
        {
            var reply = replies[$"src-{i}"];
            Assert.IsFalse(reply.GetProperty("is_error").GetBoolean(), $"src-{i}: " + reply.GetRawText());
            var svc = Assert.ContainsSingle(reply.GetProperty("result").GetProperty("services").EnumerateArray().ToArray());
            Assert.AreEqual(services[i], svc.GetProperty("service").GetString(), $"src-{i}");
        }

        for (var i = 0; i < 4; i++)
        {
            var reply = replies[$"log-{i}"];
            Assert.IsFalse(reply.GetProperty("is_error").GetBoolean(), $"log-{i}: " + reply.GetRawText());
            var rec = Assert.ContainsSingle(reply.GetProperty("result").GetProperty("records").EnumerateArray().ToArray());
            Assert.AreEqual($"pipe-log-{i:D2}", rec.GetProperty("body").GetString(), $"log-{i}");
            Assert.AreEqual(services[i], rec.GetProperty("service").GetString(), $"log-{i}");
        }

        for (var i = 0; i < 4; i++)
        {
            var reply = replies[$"trc-{i}"];
            Assert.IsFalse(reply.GetProperty("is_error").GetBoolean(), $"trc-{i}: " + reply.GetRawText());
            var trace = reply.GetProperty("result").GetProperty("trace");
            Assert.AreEqual((i + 1).ToString("x32", CultureInfo.InvariantCulture), trace.GetProperty("trace_id").GetString(), $"trc-{i}");
            Assert.AreEqual(services[i], trace.GetProperty("root_span").GetProperty("service").GetString(), $"trc-{i}");
        }

        foreach (var (id, missingId) in new[] { ("miss-a", MissingA), ("miss-b", MissingB) })
        {
            var reply = replies[id];
            Assert.IsTrue(reply.GetProperty("is_error").GetBoolean(), id);
            Assert.AreEqual("not_found", reply.GetProperty("result").GetProperty("code").GetString(), id);
            Assert.AreEqual(missingId, reply.GetProperty("result").GetProperty("resource_id").GetString(), id);
        }

        Assert.AreEqual(0, await engine.EndInputAndWaitAsync(TimeSpan.FromSeconds(30), context.CancellationToken));
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task EngineProtocol_ExactFrameBoundary_AcceptsLimitAndDropsOneByteOver()
    {
        await using var engine = await EngineProcess.StartAsync(Directory, context.CancellationToken);

        static string PaddedCall(string id, int exactFrameBytes)
        {
            const string Marker = "\"input\":{}";
            var template = Call(id);
            var baseBytes = Encoding.UTF8.GetByteCount(template) - 1;
            var pad = exactFrameBytes - baseBytes;
            Assert.IsGreaterThan(0, pad);
            var frame = template.Replace(Marker, "\"input\":{" + new string(' ', pad) + "}", StringComparison.Ordinal);
            Assert.AreEqual(exactFrameBytes + 1, Encoding.UTF8.GetByteCount(frame));
            return frame;
        }

        var exact = PaddedCall("exact", EngineLimits.MaxFrameBytesDefault);
        var over = PaddedCall("over", EngineLimits.MaxFrameBytesDefault + 1);
        await engine.WriteAsync(exact + over + Call("after"), context.CancellationToken);

        var replies = await engine.ReadRepliesStrictAsync(["exact", "after"], TimeSpan.FromSeconds(30), context.CancellationToken);
        Assert.IsTrue(replies.TryGetValue("exact", out var exactReply) && !exactReply.GetProperty("is_error").GetBoolean(),
            "A frame of exactly MaxFrameBytesDefault bytes must be accepted: " + await engine.DescribeAsync());
        Assert.IsTrue(replies.TryGetValue("after", out var afterReply) && !afterReply.GetProperty("is_error").GetBoolean(),
            "A call after a one-byte-over frame must still succeed: " + await engine.DescribeAsync());
        Assert.IsFalse(replies.ContainsKey("over"), "A frame one byte over MaxFrameBytesDefault must be dropped.");

        Assert.AreEqual(0, await engine.EndInputAndWaitAsync(TimeSpan.FromSeconds(30), context.CancellationToken));
        var droppedLines = (await engine.DrainErrorsAsync(TimeSpan.FromSeconds(10), context.CancellationToken))
            .Where(static line => line.Contains("dropped a frame longer than the frame limit", StringComparison.Ordinal))
            .ToArray();
        Assert.HasCount(1, droppedLines, "Exactly one stderr diagnostic line must report the dropped oversize frame.");
    }

    /// <summary>The published engine started with <c>--engine</c>, as engine.ts starts it.</summary>
    private sealed class EngineProcess : IAsyncDisposable
    {
        private readonly ConcurrentQueue<string> _errors = new();
        private readonly HttpClient _http = new();
        private readonly int _otlpPort;
        private readonly OwnedProcess _process;
        private readonly Task _stderr;
        private Task<string?>? _line;

        private EngineProcess(OwnedProcess process, int otlpPort)
        {
            _process = process;
            _otlpPort = otlpPort;
            _stderr = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync(CancellationToken.None) is { } line) _errors.Enqueue(line);
            });
        }

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            // The ownership host keeps the engine's pipes open; disposing it ends both and every descendant.
            await _process.DisposeAsync();
            try
            {
                await _stderr.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                // A descendant kept the pipe open past its owner; the test's verdict stands without the rest.
            }
        }

        internal static async Task<EngineProcess> StartAsync(string directory, CancellationToken cancellationToken)
        {
            System.IO.Directory.CreateDirectory(directory);
            var otlpPort = LoopbackPort.Next();
            var start = new ProcessStartInfo(TestData.HostBinary)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = directory, StandardOutputEncoding = new UTF8Encoding(false)
            };
            start.ArgumentList.Add("--engine");
            start.Environment["NAMI_DATA_PATH"] = Path.Combine(directory, "nami.duckdb");
            start.Environment["NAMI_OTLP_PORT"] = otlpPort.ToString(CultureInfo.InvariantCulture);
            start.Environment["NAMI_GRPC_PORT"] = LoopbackPort.Next().ToString(CultureInfo.InvariantCulture);
            start.Environment["NAMI_PORT"] = LoopbackPort.Next().ToString(CultureInfo.InvariantCulture);
            start.Environment["NAMI_OTLP_AUTH_MODE"] = "Unsecured";
            start.Environment["DOTNET_ENVIRONMENT"] = "Development";
            var engine = new EngineProcess(await OwnedProcess.StartAsync(start, cancellationToken), otlpPort);
            try
            {
                var ready = await engine.ReadFrameAsync(TimeSpan.FromSeconds(60), cancellationToken)
                            ?? throw new InvalidOperationException("The engine ended before it was ready: " + await engine.DescribeAsync());
                Assert.AreEqual("ready", ready.GetProperty("id").GetString());
                return engine;
            }
            catch
            {
                await engine.DisposeAsync();
                throw;
            }
        }

        internal async Task WriteAsync(string frames, CancellationToken cancellationToken)
        {
            await WriteAsync(Encoding.UTF8.GetBytes(frames), cancellationToken);
        }

        /// <summary>One write on the engine's standard input.</summary>
        internal async Task WriteAsync(byte[] bytes, CancellationToken cancellationToken)
        {
            var stream = _process.StandardInput.BaseStream;
            await stream.WriteAsync(bytes, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        /// <summary>The next reply frame; null once the engine has exited and its output is drained, or at the deadline.</summary>
        private async Task<JsonElement?> ReadFrameAsync(TimeSpan deadline, CancellationToken cancellationToken)
        {
            // The ownership host keeps the output pipe open after the engine exits, so its exit, not the
            // end of the output, ends the reading. A read in progress stays for the next call.
            _line ??= _process.StandardOutput.ReadLineAsync(CancellationToken.None).AsTask();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(deadline);
            var exited = _process.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(_line, exited) != _line)
            {
                try
                {
                    await exited;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                // Lines the engine wrote before it exited are already in the pipe.
                if (await Task.WhenAny(_line, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken)) != _line) return null;
            }

            var line = await _line;
            _line = null;
            if (line is null) return null;
            using var document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }

        /// <summary>Replies by id until every expected id answered, the output ended, or the deadline passed.</summary>
        internal async Task<Dictionary<string, JsonElement>> ReadRepliesAsync(IReadOnlyCollection<string> expected,
            TimeSpan deadline, CancellationToken cancellationToken)
        {
            var replies = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var until = TimeProvider.System.GetTimestamp() + (long)(deadline.TotalSeconds * TimeProvider.System.TimestampFrequency);
            while (!expected.All(replies.ContainsKey))
            {
                var left = TimeProvider.System.GetElapsedTime(TimeProvider.System.GetTimestamp(), until);
                if (TimeProvider.System.GetTimestamp() >= until) break;
                JsonElement? frame;
                try
                {
                    frame = await ReadFrameAsync(left, cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (frame is not { } reply) break;
                replies.TryAdd(reply.GetProperty("id").GetString()!, reply);
            }

            return replies;
        }

        /// <summary>Replies by id, failing immediately if any id is answered more than once.</summary>
        internal async Task<Dictionary<string, JsonElement>> ReadRepliesStrictAsync(IReadOnlyCollection<string> expected,
            TimeSpan deadline, CancellationToken cancellationToken)
        {
            var replies = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var until = TimeProvider.System.GetTimestamp() + (long)(deadline.TotalSeconds * TimeProvider.System.TimestampFrequency);
            while (!expected.All(replies.ContainsKey))
            {
                var left = TimeProvider.System.GetElapsedTime(TimeProvider.System.GetTimestamp(), until);
                if (TimeProvider.System.GetTimestamp() >= until) break;
                JsonElement? frame;
                try
                {
                    frame = await ReadFrameAsync(left, cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (frame is not { } reply) break;
                var id = reply.GetProperty("id").GetString()!;
                Assert.IsTrue(replies.TryAdd(id, reply), $"Engine answered id '{id}' more than once.");
            }

            return replies;
        }

        internal async Task<string[]> DrainErrorsAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            try
            {
                await _stderr.WaitAsync(timeout, cancellationToken);
            }
            catch (TimeoutException)
            {
            }

            return [.. _errors];
        }

        internal async Task SendOtlpJsonAsync(string signal, string json, CancellationToken cancellationToken)
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync($"http://127.0.0.1:{_otlpPort}/v1/{signal}", content, cancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
        }

        internal async Task AssertServesAsync(string id, CancellationToken cancellationToken)
        {
            await WriteAsync(Health(id), cancellationToken);
            var replies = await ReadRepliesAsync([id], TimeSpan.FromSeconds(20), cancellationToken);
            Assert.IsTrue(replies.TryGetValue(id, out var reply) && !reply.GetProperty("is_error").GetBoolean(),
                "The engine must keep serving: " + await DescribeAsync());
        }

        /// <summary>Closes the engine's input and returns its exit code.</summary>
        internal async Task<int> EndInputAndWaitAsync(TimeSpan deadline, CancellationToken cancellationToken)
        {
            await _process.StandardInput.DisposeAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(deadline);
            await _process.WaitForExitAsync(timeout.Token);
            return _process.ExitCode;
        }

        internal Task<string> DescribeAsync()
        {
            if (!_process.HasExited) return Task.FromResult("the engine is running");
            return Task.FromResult($"the engine exited with code {_process.ExitCode}: {string.Join(" | ", _errors.Take(2))}");
        }

        // Inside the record bound of one export request (IngestLimits.MaxRequestRecords, 3,000 unless configured).
        private const int SpansPerRequest = 2000;

        /// <summary>One trace of <paramref name="spans" /> spans through the engine's OTLP/HTTP JSON endpoint.</summary>
        internal async Task SeedTraceAsync(string traceId, int spans, CancellationToken cancellationToken)
        {
            var now = TestData.Nanos(TimeProvider.System.GetUtcNow().AddMinutes(-1));
            for (var offset = 0; offset < spans; offset += SpansPerRequest)
            {
                var batch = new StringBuilder("{\"resourceSpans\":[{\"resource\":{\"attributes\":[{\"key\":\"service.name\",\"value\":{\"stringValue\":\"pipe\"}}]},\"scopeSpans\":[{\"scope\":{\"name\":\"pipe\"},\"spans\":[");
                for (var index = offset; index < Math.Min(spans, offset + SpansPerRequest); index++)
                {
                    if (index > offset) batch.Append(',');
                    batch.Append(CultureInfo.InvariantCulture,
                        $"{{\"traceId\":\"{traceId}\",\"spanId\":\"{index + 1:x16}\",\"name\":\"op{index % 50}\",\"kind\":2," +
                        $"\"startTimeUnixNano\":\"{now + (ulong)index}\",\"endTimeUnixNano\":\"{now + 1_000_000_000UL + (ulong)index}\"}}");
                }

                batch.Append("]}]}]}");
                using var content = new StringContent(batch.ToString(), Encoding.UTF8, "application/json");
                using var response = await _http.PostAsync($"http://127.0.0.1:{_otlpPort}/v1/traces", content, cancellationToken);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
            }
        }
    }
}
