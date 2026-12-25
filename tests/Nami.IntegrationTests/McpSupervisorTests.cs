using System.Text.Json;
using System.Text.Json.Nodes;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
public sealed class McpSupervisorTests(TestContext context)
{
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task OversizedMcpInput_RefusesOnlyThatRequest()
    {
        using var result = await RunAsync("oversize");
        var observed = result.RootElement;
        Assert.AreEqual("invalid_argument", observed.GetProperty("refusalCode").GetString());
        Assert.IsFalse(observed.GetProperty("pendingIsError").GetBoolean(), "The call held during the refusal must still succeed.");
        Assert.IsFalse(observed.GetProperty("subsequentIsError").GetBoolean(), "A call after the refusal must succeed.");
        Assert.AreEqual("fixture-snapshot", observed.GetProperty("subsequentSnapshot").GetString());
        Assert.IsGreaterThan(0, observed.GetProperty("childBefore").GetInt32());
        Assert.AreEqual(observed.GetProperty("childBefore").GetInt32(), observed.GetProperty("childAfter").GetInt32(),
            "The refusal must not restart the engine.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Backpressure_CancellationSettlesWithoutUnhandledRejection()
    {
        using var result = await RunAsync("backpressure");
        var observed = result.RootElement;
        Assert.AreEqual("rejected", observed.GetProperty("settled").GetString(),
            "Cancellation must settle without waiting for pipe drain.");
        Assert.AreEqual(0, observed.GetProperty("unhandledRejections").GetInt32());
        Assert.IsTrue(observed.GetProperty("cancelForwarded").GetBoolean(), "The engine must receive the cancel command.");
        Assert.IsFalse(observed.GetProperty("subsequentIsError").GetBoolean(), "A call after the cancellation must succeed.");
        Assert.IsGreaterThan(0, observed.GetProperty("child").GetInt32());
        Assert.AreEqual(observed.GetProperty("child").GetInt32(), observed.GetProperty("subsequentChild").GetInt32(),
            "The cancellation must not restart the engine.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task FailedEngine_CloseReapsSigtermResistantChild()
    {
        using var result = await RunAsync("failure");
        var observed = result.RootElement;
        Assert.IsTrue(observed.GetProperty("termReceived").GetBoolean(), "Shutdown must send SIGTERM first.");
        Assert.IsFalse(observed.GetProperty("childRunningAfterClose").GetBoolean(),
            "Shutdown must await termination of a SIGTERM-resistant child.");
        Assert.IsTrue(observed.GetProperty("sameShutdown").GetBoolean(), "Concurrent shutdown calls must share completion.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Http_ClosedStdin_RemainsAvailableUntilSignal()
    {
        using var result = await RunAsync("http");
        var observed = result.RootElement;
        Assert.AreEqual("alive", observed.GetProperty("afterEof").GetString(), "Closed stdin must not stop the HTTP host.");
        Assert.AreEqual(200, observed.GetProperty("healthStatus").GetInt32());
        Assert.AreEqual(200, observed.GetProperty("toolStatus").GetInt32());
        Assert.IsTrue(observed.GetProperty("toolReturnedSnapshot").GetBoolean(), "The tool call must return the engine's result.");
        Assert.AreEqual(0, observed.GetProperty("exitCodeAfterSignal").GetInt32());
        Assert.IsFalse(observed.GetProperty("childRunningAfterSignal").GetBoolean(), "SIGTERM must also end the engine.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Stdio_Eof_ShutsDownOwnedEngine()
    {
        using var result = await RunAsync("stdio");
        var observed = result.RootElement;
        Assert.AreEqual(0, observed.GetProperty("exitCodeOnEof").GetInt32());
        Assert.IsFalse(observed.GetProperty("childRunningAfterExit").GetBoolean(), "End of input must also end the engine.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Health_EngineGone_Returns503()
    {
        // P04 "engine gone": the engine has failed and the host has not exited yet. The fixture
        // engine writes one line that is not JSON and ignores SIGTERM, so the host waits for it.
        using var result = await RunAsync("gone");
        var observed = result.RootElement;
        Assert.AreEqual(200, observed.GetProperty("healthBefore").GetInt32());
        Assert.IsTrue(observed.GetProperty("engineFailed").GetBoolean(), "The host must stop the failed engine.");
        Assert.AreEqual(503, observed.GetProperty("healthStatus").GetInt32(),
            "GET /health between the engine's failure and the host's exit must answer 503.");
        Assert.AreEqual("unhealthy", observed.GetProperty("healthReportStatus").GetString());
        var exit = observed.GetProperty("hostExit");
        Assert.AreEqual(JsonValueKind.Number, exit.ValueKind, "The host must exit after its engine failed; it was still " + exit);
        Assert.AreNotEqual(0, exit.GetInt32(), "The host must exit non-zero when its engine failed.");
        Assert.IsTrue(observed.GetProperty("childGone").GetBoolean(), "No engine process may be left behind.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Host_EngineKilledMidCall_AnswersTheCallThenExitsNonZero()
    {
        // P04 over the fixture engine: the host must not end before the call its engine's death failed is answered.
        using var result = await RunAsync("killed");
        var observed = result.RootElement;
        Assert.IsTrue(observed.GetProperty("waiting").GetBoolean(), "Precondition: the call waits in the engine.");
        Assert.AreEqual(JsonValueKind.Null, observed.GetProperty("transportError").ValueKind,
            "The waiting call must get an answer, not a closed connection.");
        Assert.IsTrue(observed.GetProperty("isError").GetBoolean());
        Assert.AreEqual("collector_unavailable", observed.GetProperty("code").GetString());
        Assert.IsTrue(observed.GetProperty("retryable").GetBoolean());
        var exit = observed.GetProperty("hostExit");
        Assert.AreEqual(JsonValueKind.Number, exit.ValueKind, "The host must exit after its engine died; it was still " + exit);
        Assert.AreNotEqual(0, exit.GetInt32());
        Assert.IsTrue(observed.GetProperty("childGone").GetBoolean());
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Host_SecondSigtermWhileClosing_EndsByItselfAndTakesTheEngineWithIt()
    {
        // The engine ignores SIGTERM and the end of its input, so the first SIGTERM leaves the host waiting
        // for it. A second one used to find no handler: the host died of the signal and its engine lived on.
        using var result = await RunAsync("twice");
        var observed = result.RootElement;
        Assert.IsTrue(observed.GetProperty("closingBegan").GetBoolean(), "The first SIGTERM must stop the listener.");
        Assert.AreEqual(JsonValueKind.Null, observed.GetProperty("hostSignal").ValueKind,
            "The host must end by itself, so that its exit listener runs; it died of " + observed.GetProperty("hostSignal"));
        Assert.AreEqual(JsonValueKind.Number, observed.GetProperty("hostExit").ValueKind,
            "The second SIGTERM must end the host at once; it was still " + observed.GetProperty("hostExit"));
        Assert.AreNotEqual(0, observed.GetProperty("hostExit").GetInt32(), "A forced end is not a clean exit.");
        Assert.IsTrue(observed.GetProperty("childGone").GetBoolean(), "No engine process may be left behind.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Health_EngineReportsError_Returns503()
    {
        using var result = await RunAsync("unhealthy");
        var observed = result.RootElement;
        Assert.AreEqual(503, observed.GetProperty("healthStatus").GetInt32());
        Assert.AreEqual("unhealthy", observed.GetProperty("healthReportStatus").GetString());
        Assert.AreEqual(0, observed.GetProperty("exitCodeAfterSignal").GetInt32());
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Health_FullEngineQueue_AnswersWithAHealthReport()
    {
        // 32 tool calls wait in a healthy engine (ENGINE_LIMITS.max_pending). /health must still answer
        // with a health report, not with the host's own queue limit as an unhandled error.
        using var result = await RunAsync("busy");
        var observed = result.RootElement;
        Assert.IsTrue(observed.GetProperty("allWaiting").GetBoolean(), "The fixture must hold 32 calls.");
        var status = observed.GetProperty("healthStatus").GetInt32();
        Assert.IsTrue(status is 200 or 503, $"GET /health answered {status} while 32 calls were waiting.");
        Assert.IsTrue(observed.GetProperty("healthReportStatus").GetString() is "healthy" or "degraded" or "unhealthy",
            "The answer must be a health report.");
        Assert.AreEqual(32, observed.GetProperty("callsSucceeded").GetInt32());
        Assert.AreEqual(0, observed.GetProperty("exitCodeAfterSignal").GetInt32(), "A clean shutdown must exit 0.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Health_HammeredWhileItsEngineAnswerWaits_LeavesAll32SlotsToToolCalls()
    {
        // /health needs no key, and every request to it used to take one of the 32 slots tool calls wait in:
        // 32 open health requests refused every call. Now 64 of them wait on one engine health request, more
        // keep arriving, and that one request gives its slot to a call that would otherwise find the table full.
        using var result = await RunAsync("health-slots");
        var observed = result.RootElement;
        Assert.IsTrue(observed.GetProperty("healthReachedEngine").GetBoolean(), "Precondition: a health request waits in the engine.");
        Assert.AreEqual(1, observed.GetProperty("healthFrames").GetInt32(),
            "64 waiting requests to /health are one health request in the engine.");
        Assert.IsTrue(observed.GetProperty("callsForwarded").GetBoolean(),
            $"All 32 calls must reach the engine while /health is hammered; {observed.GetProperty("callFrames")} did.");
        Assert.AreEqual(32, observed.GetProperty("callsSucceeded").GetInt32());
        Assert.AreEqual(observed.GetProperty("probes").GetInt32(), observed.GetProperty("probesAnswered").GetInt32(),
            "Every request to /health is answered: 200 with the engine's report, or 503 with the host's own.");
        Assert.AreEqual(200, observed.GetProperty("healthAfter").GetInt32(), "Once the calls are answered, /health reports the engine again.");
        Assert.AreEqual(0, observed.GetProperty("exitCodeAfterSignal").GetInt32());
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Health_HammeredWithoutAKey_StillServesTheCallWithAKey()
    {
        // ApiKey mode: 64 requests to /health without a key wait for the engine's answer. A call without a key is
        // refused as before, and the call with a read key is answered while every one of them still waits; it
        // used to be answered collector_unavailable.
        using var result = await RunAsync("health-key");
        var observed = result.RootElement;
        Assert.IsTrue(observed.GetProperty("healthReachedEngine").GetBoolean(), "Precondition: a health request waits in the engine.");
        Assert.AreEqual(1, observed.GetProperty("healthFrames").GetInt32(),
            "64 waiting requests to /health are one health request in the engine.");
        Assert.AreEqual(401, observed.GetProperty("withoutKeyStatus").GetInt32());
        Assert.IsFalse(observed.GetProperty("withKeyIsError").GetBoolean(),
            "The call with a key must be served; it was answered " + observed.GetProperty("withKeyCode"));
        Assert.AreEqual("fixture-snapshot", observed.GetProperty("withKeySnapshot").GetString());
        Assert.AreEqual(0, observed.GetProperty("probesAnsweredBeforeTheCall").GetInt32(),
            "Precondition: the health requests were still waiting when the call was answered.");
        Assert.AreEqual(64, observed.GetProperty("probesHealthy").GetInt32(), "Each waiting request gets the engine's one answer.");
        Assert.AreEqual(0, observed.GetProperty("exitCodeAfterSignal").GetInt32());
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Host_CancelMidCall_CompletesTheWaitingCall()
    {
        // 32 calls wait; the caller of one goes away. The host must end that waiting call: forward a
        // cancel and free its slot, so a 33rd call reaches the engine instead of the host's limit.
        using var result = await RunAsync("cancel");
        var observed = result.RootElement;
        Assert.IsTrue(observed.GetProperty("allWaiting").GetBoolean(), "The fixture must hold 32 calls.");
        Assert.AreEqual("AbortError", observed.GetProperty("abortedCaller").GetString());
        Assert.IsTrue(observed.GetProperty("cancelForwarded").GetBoolean(), "The engine must receive the cancel.");
        Assert.IsTrue(observed.GetProperty("nextForwarded").GetBoolean(),
            "The cancelled call's slot must be free for the next call.");
        Assert.IsFalse(observed.GetProperty("nextIsError").GetBoolean());
        Assert.AreEqual(31, observed.GetProperty("othersSucceeded").GetInt32());
        Assert.AreEqual(0, observed.GetProperty("exitCodeAfterSignal").GetInt32());
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task TraceContext_OnlyW3cFormsReachTheEngine_AndACallWithoutOneStillRuns()
    {
        // H1: an agent's _meta trace context was forwarded as it came, and a lone surrogate in it ended the engine.
        const string Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        using var result = await RunAsync("trace");
        var seen = result.RootElement;
        foreach (var call in seen.EnumerateObject())
        {
            Assert.IsFalse(call.Value.GetProperty("isError").GetBoolean(), call.Name + ": a trace context never fails a call.");
            Assert.IsTrue(call.Value.GetProperty("forwarded").GetBoolean(), call.Name + ": the call must reach the engine.");
        }

        Assert.AreEqual(Trace, seen.GetProperty("valid").GetProperty("traceparent").GetString());
        Assert.AreEqual("vendor=value, tenant@system=1", seen.GetProperty("valid").GetProperty("tracestate").GetString());
        // A later version is forwarded as the fields every version shares.
        Assert.AreEqual("01" + Trace[2..], seen.GetProperty("laterVersion").GetProperty("traceparent").GetString());
        string[] noParent =
        [
            "loneSurrogate", "upperCase", "zeroTraceId", "zeroParentId", "versionFf", "trailingOnVersion00", "notText",
            "stateWithoutParent"
        ];
        foreach (var name in noParent)
        {
            Assert.AreEqual(JsonValueKind.Null, seen.GetProperty(name).GetProperty("traceparent").ValueKind,
                name + ": a traceparent that is not in W3C form must not be forwarded.");
            Assert.AreEqual(JsonValueKind.Null, seen.GetProperty(name).GetProperty("tracestate").ValueKind,
                name + ": a tracestate travels only with its traceparent.");
        }

        string[] noState = ["stateWithSurrogate", "stateWithoutValue", "stateWithRepeatedKey", "laterVersion"];
        foreach (var name in noState.Take(3))
            Assert.AreEqual(Trace, seen.GetProperty(name).GetProperty("traceparent").GetString(), name);
        foreach (var name in noState)
            Assert.AreEqual(JsonValueKind.Null, seen.GetProperty(name).GetProperty("tracestate").ValueKind,
                name + ": a tracestate that is not a well-formed list must not be forwarded.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task SchemaRefusal_AnsweredByTheHostWithFieldAllowedAndHint_AndNeverForwarded()
    {
        // H2: arguments the input schema refused were forwarded as they came; 70 levels of nesting ended the engine.
        using var result = await RunAsync("refusal");
        var seen = result.RootElement;
        string[] accepted = ["service", "session_id", "attributes", "since", "fields", "max_bytes", "snapshot_id", "cursor"];
        (string Case, string Field, string Message, string Hint, bool Allowed)[] expected =
        [
            ("unknownNestedDeep", "nested", "nested is not accepted here; accepted: " + string.Join(", ", accepted),
                "Replace the argument with one of the accepted arguments or drop it.", true),
            ("belowMinimum", "max_bytes", "max_bytes must be >= 1024", Description("max_bytes"), false),
            ("wrongItemType", "fields[1]", "fields[1] must be string", Description("fields"), false),
            ("tooLong", "service", "service must NOT have more than 256 characters", Description("service"), false),
            ("nameWithSurrogate", "\uFFFD", "\uFFFD is not accepted here; accepted: " + string.Join(", ", accepted),
                "Replace the argument with one of the accepted arguments or drop it.", true)
        ];
        foreach (var (name, field, message, hint, allowed) in expected)
        {
            var refusal = seen.GetProperty(name);
            Assert.IsTrue(refusal.GetProperty("isError").GetBoolean(), name);
            Assert.IsFalse(refusal.GetProperty("forwarded").GetBoolean(), name + ": refused arguments must not reach the engine.");
            Assert.AreEqual("invalid_argument", refusal.GetProperty("code").GetString(), name);
            Assert.IsFalse(refusal.GetProperty("retryable").GetBoolean(), name);
            Assert.AreEqual(field, refusal.GetProperty("field").GetString(), name);
            Assert.AreEqual(message, refusal.GetProperty("message").GetString(), name);
            Assert.AreEqual(hint, refusal.GetProperty("hint").GetString(), name);
            if (allowed)
                Assert.AreSequenceEqual(accepted,
                    refusal.GetProperty("allowed").EnumerateArray().Select(static value => value.GetString()).ToArray(), name);
            else
                Assert.AreEqual(JsonValueKind.Null, refusal.GetProperty("allowed").ValueKind, name);
            Assert.AreEqual(2, refusal.GetProperty("parts").GetInt32(), name + ": a headline and the JSON text.");
            Assert.IsTrue(refusal.GetProperty("textIsStructured").GetBoolean(), name + ": the text part must be the structured content.");
            Assert.IsFalse(refusal.GetProperty("loneSurrogate").GetBoolean(), name + ": the refusal must be valid Unicode.");
        }

        Assert.IsFalse(seen.GetProperty("laterIsError").GetBoolean(), "A valid call after the refusals must succeed.");
        Assert.IsTrue(seen.GetProperty("laterForwarded").GetBoolean());
        Assert.AreEqual(1, seen.GetProperty("framesInAll").GetInt32(), "Only the valid call may have reached the engine.");

        // The hint is the contract's own description of the argument, which says what a valid value is.
        static string Description(string argument) => JsonNode.Parse(File.ReadAllText(
                Path.Combine(ProcessRunner.RepositoryRoot, "contracts/json-schema/sources_status.input.json")))!
            ["properties"]![argument]!["description"]!.GetValue<string>();
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Headline_CutInsideAnAstralCharacter_StaysValidUnicode()
    {
        // H8: the headline cut each value at 96 UTF-16 units, which can end in half of a character.
        using var result = await RunAsync("headline");
        var seen = result.RootElement;
        Assert.IsFalse(seen.GetProperty("isError").GetBoolean());
        Assert.IsTrue(seen.GetProperty("cutAfterIt").GetBoolean(), "Precondition: the value is longer than the cut.");
        Assert.IsFalse(seen.GetProperty("loneSurrogate").GetBoolean(), "The headline must not end a value in a lone surrogate.");
        Assert.IsTrue(seen.GetProperty("keepsTheCharacter").GetBoolean(), "The 96th character is kept whole.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task EventStreamCall_EngineAnswersAfterFifteenSeconds_ReturnsItsResult()
    {
        // H5: Bun closed a connection after 10 silent seconds, so a 2025-11-25 call that ran longer ended as an
        // empty 200 and its engine call was cancelled.
        using var result = await RunAsync("slow");
        var observed = result.RootElement;
        Assert.AreEqual(200, observed.GetProperty("status").GetInt32());
        Assert.IsGreaterThanOrEqualTo(15, observed.GetProperty("seconds").GetInt32(), "Precondition: the call outlasts the old idle timeout.");
        Assert.AreEqual("fixture-snapshot", observed.GetProperty("snapshot").GetString(), "The call must return the engine's result.");
        Assert.IsFalse(observed.GetProperty("isError").GetBoolean());
        Assert.IsGreaterThanOrEqualTo(2, observed.GetProperty("keepAlives").GetInt32(),
            "The stream must carry a keep-alive more often than every 10 seconds.");
        // A 2026-07-28 call is one JSON body and was not cut before either; it must stay so.
        Assert.AreEqual(200, observed.GetProperty("jsonStatus").GetInt32());
        Assert.AreEqual("fixture-snapshot", observed.GetProperty("jsonSnapshot").GetString());
        Assert.AreEqual(0, observed.GetProperty("exitCodeAfterSignal").GetInt32());
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task MalformedHostHeader_RefusedAsJsonRpc_WithoutAnErrorPage()
    {
        // H6: the URL was read before the Host check, and a Host that is no host made that throw: Bun answered 500
        // with its development page, 50 KB of source lines, paths and a stack, to a caller without a credential.
        using var result = await RunAsync("badhost");
        var seen = result.RootElement;
        string[] cases = ["space", "openBracket", "portOutOfRange", "foreign"];
        foreach (var name in cases)
        {
            var answer = seen.GetProperty(name);
            var status = answer.GetProperty("status").GetInt32();
            Assert.IsTrue(status is 400 or 403, $"{name}: a Host that is not allowed is refused, not a failure; got {status}.");
            Assert.AreEqual("application/json", answer.GetProperty("contentType").GetString(), name);
            Assert.IsNotNull(answer.GetProperty("rpcCode").GetString(), name + ": the body must be a JSON-RPC error.");
            Assert.IsLessThan(1024, answer.GetProperty("bytes").GetInt32(), name);
            Assert.IsFalse(answer.GetProperty("disclosesSource").GetBoolean(), name + ": no page, path or stack.");
        }

        Assert.AreEqual(200, seen.GetProperty("healthAfter").GetInt32(), "The host must keep serving.");
        Assert.AreEqual(0, seen.GetProperty("exitCodeAfterSignal").GetInt32());
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Stdio_InApiKeyMode_RefusedAtStartWithItsReason()
    {
        // H11: stdio carries no credential, so in ApiKey mode every call over it was answered "unauthorized".
        using var result = await RunAsync("stdio-apikey");
        var observed = result.RootElement;
        var exit = observed.GetProperty("hostExit");
        Assert.AreEqual(JsonValueKind.Number, exit.ValueKind, "The host must refuse to start; it was still " + exit);
        Assert.AreNotEqual(0, exit.GetInt32());
        Assert.IsFalse(observed.GetProperty("engineStarted").GetBoolean(), "The refusal comes before the engine starts.");
        Assert.IsTrue(observed.GetProperty("namesTheTransport").GetBoolean(), "The reason must name --stdio.");
        Assert.IsTrue(observed.GetProperty("namesTheMode").GetBoolean(), "The reason must name the mode.");
        Assert.IsTrue(observed.GetProperty("namesTheWayOut").GetBoolean(), "The reason must say what works instead.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Stdio_WithOnlyTheDevelopmentEnvironment_RefusedAsApiKeyMode()
    {
        // The environment name alone never turns Unsecured on: the mode is ApiKey until NAMI_OTLP_AUTH_MODE says otherwise.
        using var result = await RunAsync("stdio-development");
        var observed = result.RootElement;
        var exit = observed.GetProperty("hostExit");
        Assert.AreEqual(JsonValueKind.Number, exit.ValueKind, "The host must refuse to start; it was still " + exit);
        Assert.AreNotEqual(0, exit.GetInt32());
        Assert.IsFalse(observed.GetProperty("engineStarted").GetBoolean(), "The refusal comes before the engine starts.");
        Assert.IsTrue(observed.GetProperty("namesTheMode").GetBoolean(), "The reason must name the mode in force.");
        Assert.IsTrue(observed.GetProperty("namesTheWayOut").GetBoolean(), "The reason must say how to ask for Unsecured.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    [DataRow("unsecured-http", ArgumentsDisplayName = "Streamable HTTP on every interface, as the image binds")]
    [DataRow("unsecured-http-ipv6", ArgumentsDisplayName = "Streamable HTTP on every IPv6 interface")]
    [DataRow("unsecured-http-nic", ArgumentsDisplayName = "Streamable HTTP on one network interface")]
    [DataRow("unsecured-stdio", ArgumentsDisplayName = "Stdio, with the engine's OTLP listeners on every interface")]
    public async Task Unsecured_OnAnAddressThatIsNotLoopback_RefusedAtStartWithWhatToSet(string scenario)
    {
        using var result = await RunAsync(scenario);
        var observed = result.RootElement;
        var exit = observed.GetProperty("hostExit");
        Assert.AreEqual(JsonValueKind.Number, exit.ValueKind, "The host must refuse to start; it was still " + exit);
        Assert.AreNotEqual(0, exit.GetInt32());
        Assert.IsFalse(observed.GetProperty("engineStarted").GetBoolean(), "The refusal comes before the engine starts.");
        Assert.IsTrue(observed.GetProperty("namesTheAddress").GetBoolean(), "The reason must name the address it refuses.");
        Assert.IsTrue(observed.GetProperty("namesLoopback").GetBoolean(), "The reason must say how to stay Unsecured.");
        Assert.IsTrue(observed.GetProperty("namesKeys").GetBoolean(), "The reason must say how to listen elsewhere.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Stdio_LineThatIsNotJson_AnsweredWithParseErrorAndIdNull()
    {
        // JSON-RPC 2.0, section 5.1: input that is not JSON is answered with -32700, and the id of that answer is null.
        using var result = await RunAsync("stdio-parse");
        var observed = result.RootElement;
        Assert.IsTrue(observed.GetProperty("initializeAnswered").GetBoolean(), "The host must keep serving after the line.");
        Assert.AreEqual(1, observed.GetProperty("refusals").GetInt32(), "One line that is not JSON gets one answer; empty lines get none.");
        Assert.AreEqual(-32700, observed.GetProperty("refusalCode").GetInt32());
        Assert.AreEqual("2.0", observed.GetProperty("refusalVersion").GetString());
        Assert.IsTrue(observed.GetProperty("refusalIdIsNull").GetBoolean(), "The answer must carry \"id\": null.");
        Assert.IsTrue(observed.GetProperty("refusalBeforeInitialize").GetBoolean(), "Answers keep the order of their lines.");
        Assert.AreEqual(2, observed.GetProperty("frames").GetInt32(), "The parse error and the initialize result, nothing else.");
        Assert.AreEqual(0, observed.GetProperty("unreadableFrames").GetInt32(), "Standard output carries whole JSON frames only.");
        Assert.IsTrue(observed.GetProperty("diagnosticNamesTheCode").GetBoolean(), "Standard error must say what was refused.");
        Assert.AreEqual(1, observed.GetProperty("diagnosticLines").GetInt32(), "One diagnostic line for one refused line.");
        Assert.IsFalse(observed.GetProperty("echoesTheLine").GetBoolean(), "Neither the answer nor the diagnostic repeats the line.");
        Assert.AreEqual(0, observed.GetProperty("exitCodeOnEof").GetInt32());
        Assert.IsFalse(observed.GetProperty("childRunningAfterExit").GetBoolean(), "End of input must also end the engine.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Stdio_LinesSplitAcrossChunks_EachMessageOnceAndTheBoundStillCloses()
    {
        using var result = await RunAsync("stdio-lines");
        var observed = result.RootElement;
        Assert.IsTrue(observed.GetProperty("bothReceived").GetBoolean(), "Both messages must reach the transport.");
        var received = observed.GetProperty("received");
        Assert.AreEqual(2, received.GetArrayLength());
        Assert.AreEqual(7, received[0].GetInt32());
        Assert.AreEqual(8, received[1].GetInt32());
        Assert.AreEqual(1, observed.GetProperty("answers").GetInt32(), "The split line that is not JSON gets one answer.");
        Assert.AreEqual(-32700, observed.GetProperty("answerCode").GetInt32());
        Assert.IsTrue(observed.GetProperty("answerIdIsNull").GetBoolean());
        Assert.AreEqual(1, observed.GetProperty("reports").GetInt32());
        Assert.AreEqual(0, observed.GetProperty("failuresBefore").GetInt32(), "A refused line is no transport failure.");
        Assert.IsTrue(observed.GetProperty("closedBeyondBound").GetBoolean(),
            "A line without an end must still close the transport at its bound instead of growing in memory.");
        Assert.IsTrue(observed.GetProperty("boundReported").GetBoolean());
        Assert.AreEqual(1, observed.GetProperty("answersAfterBound").GetInt32(), "The line beyond the bound gets no parse error.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Port_NotInDecimalDigits_RefusedAtStartWithOneLineNamingTheVariable()
    {
        // Audit row 8: Number() took "" and " " as 0, "0x10" as 16 and "1e3" as 1000.
        using var result = await RunAsync("bad-port");
        foreach (var value in result.RootElement.EnumerateObject())
        {
            var exit = value.Value.GetProperty("hostExit");
            Assert.AreEqual(JsonValueKind.Number, exit.ValueKind, value.Name + ": the host must refuse to start; it was still " + exit);
            Assert.AreNotEqual(0, exit.GetInt32(), value.Name);
            Assert.IsFalse(value.Value.GetProperty("engineStarted").GetBoolean(), value.Name + ": the refusal comes before the engine starts.");
            Assert.IsTrue(value.Value.GetProperty("oneLine").GetBoolean(), value.Name + ": the reason is one line.");
            Assert.IsTrue(value.Value.GetProperty("namesTheVariable").GetBoolean(), value.Name + ": the reason names the variable at fault.");
            Assert.IsFalse(value.Value.GetProperty("disclosesSource").GetBoolean(), value.Name + ": the reason shows no source excerpt.");
        }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ProjectKeys_BlankMeansNone_MalformedRefusedWithOneLine()
    {
        // Audit row 7: a blank value, which the engine reads as no keys, ended the host with a raw SyntaxError.
        using var result = await RunAsync("blank-keys");
        var blank = result.RootElement.GetProperty("blank");
        Assert.AreEqual("alive", blank.GetProperty("hostExit").GetString(), "A blank value means no keys, as in ProjectKeysParser.");
        string[] refusedCases = ["malformed", "nullValue", "arrayValue"];
        foreach (var name in refusedCases)
        {
            var refused = result.RootElement.GetProperty(name);
            var exit = refused.GetProperty("hostExit");
            Assert.AreEqual(JsonValueKind.Number, exit.ValueKind, name + ": must stop the host; it was still " + exit);
            Assert.AreNotEqual(0, exit.GetInt32(), name);
            Assert.IsFalse(refused.GetProperty("engineStarted").GetBoolean(), name + ": the refusal comes before the engine starts.");
            Assert.IsTrue(refused.GetProperty("oneLine").GetBoolean(), name + ": the reason is one line.");
            Assert.IsTrue(refused.GetProperty("namesTheVariable").GetBoolean(), name + ": the reason names NAMI_OTLP_PROJECT_KEYS.");
            Assert.IsFalse(refused.GetProperty("disclosesSource").GetBoolean(), name + ": the reason shows no source excerpt.");
        }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ReadyManifest_LiveOwnerNotDeletedBySecondProcess_DeadAndOwnRemoved()
    {
        using var result = await RunAsync("ready-manifest");
        var observed = result.RootElement;
        Assert.IsTrue(observed.GetProperty("pidRecorded").GetBoolean(),
            "writeReadyManifest must record the owning process PID.");
        Assert.AreEqual(0, observed.GetProperty("contenderExit").GetInt32());
        Assert.IsTrue(observed.GetProperty("preservedAfterContender").GetBoolean(),
            "A second process must not unlink a ready manifest owned by a live process.");
        Assert.IsTrue(observed.GetProperty("removedByOwner").GetBoolean(),
            "The owning process must remove its own ready manifest on shutdown.");
        Assert.AreEqual(0, observed.GetProperty("cleanerExit").GetInt32());
        Assert.IsTrue(observed.GetProperty("staleRemoved").GetBoolean(),
            "A stale ready manifest referencing a dead PID must be cleaned up.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task OversizedEngineResponse_ThrowsTypedEngineError_AndServerMapsUnavailable()
    {
        using var result = await RunAsync("oversize-response");
        var observed = result.RootElement;
        Assert.IsTrue(observed.GetProperty("lineIsEngineError").GetBoolean(), "Oversized complete frame must throw EngineError.");
        Assert.AreEqual("collector_unavailable", observed.GetProperty("lineCode").GetString());
        Assert.AreEqual("Engine response exceeds its bound.", observed.GetProperty("lineMessage").GetString());
        Assert.IsTrue(observed.GetProperty("streamIsEngineError").GetBoolean(), "Oversized partial stream must throw EngineError.");
        Assert.AreEqual("collector_unavailable", observed.GetProperty("streamCode").GetString());
        Assert.AreEqual("Engine response exceeds its bound.", observed.GetProperty("streamMessage").GetString());
        Assert.IsTrue(observed.GetProperty("serverIsError").GetBoolean());
        Assert.AreEqual("collector_unavailable", observed.GetProperty("serverCode").GetString());
        Assert.IsTrue(observed.GetProperty("serverRetryable").GetBoolean());
        Assert.AreEqual("Engine response exceeds its bound.", observed.GetProperty("serverMessage").GetString());
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ChunkedEngineResponse_ReassemblesLargeMultibytePayloadIntact()
    {
        using var result = await RunAsync("chunked-response");
        var observed = result.RootElement;
        Assert.IsFalse(observed.GetProperty("isError").GetBoolean());
        Assert.AreEqual(400_009, observed.GetProperty("length").GetInt32());
        Assert.IsTrue(observed.GetProperty("startsWithUmlaut").GetBoolean(), "Split UTF-8 sequence must decode intact.");
        Assert.IsTrue(observed.GetProperty("containsMidUmlaut").GetBoolean());
        Assert.IsTrue(observed.GetProperty("healthOk").GetBoolean(), "Subsequent requests keep working after chunked frame.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ContractMismatch_BadRevisionReply_ReturnsMismatchWithoutLeakingPayloadAndExitsHost()
    {
        using var result = await RunContractScenarioAsync("bad-revision");
        var observed = result.RootElement;
        Assert.AreEqual(200, observed.GetProperty("httpStatus").GetInt32());
        Assert.IsTrue(observed.GetProperty("isError").GetBoolean());
        Assert.IsFalse(observed.GetProperty("hasStructuredContent").GetBoolean(),
            "An error answer must not carry structuredContent.");
        Assert.AreEqual("collector_contract_mismatch", observed.GetProperty("code").GetString());
        Assert.IsFalse(observed.GetProperty("retryable").GetBoolean());
        Assert.IsFalse(observed.GetProperty("leakedPayload").GetBoolean(),
            "The unvalidated payload from a mismatched revision must never reach the MCP client.");
        var exit = observed.GetProperty("hostExit");
        Assert.AreEqual(JsonValueKind.Number, exit.ValueKind, "The host must exit after a revision mismatch; it was still " + exit);
        Assert.AreNotEqual(0, exit.GetInt32(), "A revision mismatch must exit non-zero.");
        Assert.IsTrue(observed.GetProperty("childGone").GetBoolean(), "No engine process may be left behind.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ContractMismatch_OutOfSchemaToolReply_ReturnsMismatchWithoutLeakingPayload()
    {
        using var result = await RunContractScenarioAsync("bad-schema");
        var observed = result.RootElement;
        foreach (var name in new[] { "badSuccess", "badError" })
        {
            var entry = observed.GetProperty(name);
            Assert.AreEqual(200, entry.GetProperty("httpStatus").GetInt32(), name);
            Assert.IsTrue(entry.GetProperty("isError").GetBoolean(), name);
            Assert.IsFalse(entry.GetProperty("hasStructuredContent").GetBoolean(),
                name + ": an error answer must not carry structuredContent.");
            Assert.AreEqual("collector_contract_mismatch", entry.GetProperty("code").GetString(), name);
            Assert.IsFalse(entry.GetProperty("retryable").GetBoolean(), name);
            Assert.IsFalse(entry.GetProperty("leakedPayload").GetBoolean(),
                name + ": unvalidated engine payload must never reach the MCP client.");
        }

        var after = observed.GetProperty("validAfter");
        Assert.IsFalse(after.GetProperty("isError").GetBoolean(),
            "A valid reply after an out-of-schema tool reply must still succeed.");
        Assert.AreEqual("fixture-snapshot", after.GetProperty("snapshot").GetString());
        Assert.AreEqual(0, observed.GetProperty("exitCodeAfterSignal").GetInt32());
        Assert.IsTrue(observed.GetProperty("childGone").GetBoolean());
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ContractMismatch_OutOfSchemaProjectReply_RejectsWithContractMismatch()
    {
        using var result = await RunContractScenarioAsync("bad-project-schema");
        var observed = result.RootElement;
        foreach (var name in new[] { "badId", "badRole" })
        {
            var entry = observed.GetProperty(name);
            Assert.IsTrue(entry.GetProperty("isEngineError").GetBoolean(), name);
            Assert.AreEqual("collector_contract_mismatch", entry.GetProperty("code").GetString(), name);
            Assert.IsFalse(entry.GetProperty("leakedPayload").GetBoolean(),
                name + ": unvalidated project payload must never leak in the error.");
        }

        Assert.IsFalse(observed.GetProperty("healthAfterIsError").GetBoolean(),
            "The engine must stay responsive after a single out-of-schema project reply.");
        Assert.IsTrue(observed.GetProperty("childGone").GetBoolean());
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    [DataRow("oversize-framed", ArgumentsDisplayName = "Newline-terminated reply exceeding max_frame_bytes")]
    [DataRow("oversize-unterminated", ArgumentsDisplayName = "Unterminated reply exceeding max_frame_bytes")]
    public async Task OversizeEngineReply_FailsPendingCallCleanlyWithoutLeakingPayloadAndExitsHost(string scenario)
    {
        using var result = await RunContractScenarioAsync(scenario);
        var observed = result.RootElement;
        Assert.AreEqual(200, observed.GetProperty("httpStatus").GetInt32());
        Assert.IsTrue(observed.GetProperty("isError").GetBoolean());
        Assert.IsFalse(observed.GetProperty("hasStructuredContent").GetBoolean(),
            "An error answer must not carry structuredContent.");
        Assert.AreEqual("collector_unavailable", observed.GetProperty("code").GetString());
        Assert.IsTrue(observed.GetProperty("retryable").GetBoolean());
        Assert.IsFalse(observed.GetProperty("leakedPayload").GetBoolean(),
            "The oversize frame payload must never reach the MCP client.");
        Assert.IsLessThan(2048, observed.GetProperty("bodyBytes").GetInt32(),
            "The error response must stay compact.");
        var exit = observed.GetProperty("hostExit");
        Assert.AreEqual(JsonValueKind.Number, exit.ValueKind, "The host must exit after an oversize engine reply; it was still " + exit);
        Assert.AreNotEqual(0, exit.GetInt32(), "An oversize engine reply must exit non-zero.");
        Assert.IsTrue(observed.GetProperty("childGone").GetBoolean(), "No engine process may be left behind.");
    }

    private async Task<JsonDocument> RunContractScenarioAsync(string scenario)
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory.");
        var scriptPath = Path.Combine(directory, "d2-d3-contract-scenario.ts");
        await File.WriteAllTextAsync(scriptPath, ContractScenarioScript, context.CancellationToken);
        var result = await ProcessRunner.RunAsync("bun",
            [scriptPath, scenario, directory, ProcessRunner.RepositoryRoot],
            ProcessRunner.RepositoryRoot, context.CancellationToken);
        Assert.AreEqual(0, result.ExitCode, result.Output + result.Error);
        return JsonDocument.Parse(result.Output);
    }

    private const string ContractScenarioScript = """
        import { existsSync, readFileSync } from "node:fs";
        import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
        import { join } from "node:path";
        import { pathToFileURL } from "node:url";

        const [scenario, scratch, repoRoot] = process.argv.slice(2) as [string, string, string];
        const { Engine, EngineError } = await import(pathToFileURL(join(repoRoot, "src/nami.mcp/src/engine.ts")).href);
        await mkdir(scratch, { recursive: true });
        const state = await mkdtemp(join(scratch, "d2-"));
        const sleep = (ms: number) => new Promise(resolve => setTimeout(resolve, ms));
        const quote = (text: string) => "'" + text.replaceAll("'", "'\\''") + "'";
        const running = (pid: number) => { try { process.kill(pid, 0); return true; } catch { return false; } };
        const gone = (child: number) => {
          if (existsSync(`/proc/${child}/stat`)) {
            try { return readFileSync(`/proc/${child}/stat`, "utf8").split(") ")[1]?.startsWith("Z") ?? true; }
            catch { return true; }
          }
          return !running(child);
        };
        const pid = async () => JSON.parse(await readFile(join(state, "engine.json"), "utf8")).pid as number;
        async function until(check: () => boolean | Promise<boolean>) {
          for (let attempt = 0; attempt < 200; attempt++) {
            if (await check()) return;
            await sleep(25);
          }
          throw new Error("Fixture condition did not complete within five seconds.");
        }
        const observed = (check: () => boolean | Promise<boolean>) => until(check).then(() => true, () => false);
        const exitWithin = (exited: Promise<number>, ms: number) =>
          Promise.race([exited, new Promise<"alive">(resolve => { setTimeout(() => resolve("alive"), ms).unref(); })]);

        async function launcher(mode: string) {
          const path = join(state, "engine");
          const fixture = join(repoRoot, "tests/Nami.IntegrationTests/Fixtures/mcp-engine.ts");
          await writeFile(path, `#!/bin/sh\nexec ${quote(process.execPath)} ${quote(fixture)} ${quote(mode)} ${quote(state)} "$@"\n`, { mode: 0o700 });
          return path;
        }

        let hostProcess: ReturnType<typeof Bun.spawn> | undefined;
        let engine: InstanceType<typeof Engine> | undefined;

        async function startHost(mode: string) {
          const reservation = Bun.serve({ hostname: "127.0.0.1", port: 0, fetch: () => new Response() });
          const port = reservation.port;
          await reservation.stop(true);
          const args = [process.execPath, join(repoRoot, "src/nami.mcp/src/main.ts"), "--engine", await launcher(mode)];
          hostProcess = Bun.spawn(args, { stdin: "pipe", stdout: "pipe", stderr: "pipe", env: {
            ...process.env, DOTNET_ENVIRONMENT: "Development", NAMI_OTLP_AUTH_MODE: "Unsecured", NAMI_OTLP_PROJECT_KEYS: "{}",
            NAMI_BIND_ADDRESS: "127.0.0.1", NAMI_PORT: String(port), NAMI_PUBLIC_URL: "", RAILWAY_PUBLIC_DOMAIN: ""
          } });
          const url = `http://127.0.0.1:${port}`;
          await until(() => existsSync(join(state, "engine.json")));
          await until(async () => {
            try { return (await fetch(url + "/health", { signal: AbortSignal.timeout(200) })).ok; }
            catch { return false; }
          });
          return { url, exited: hostProcess.exited, child: await pid() };
        }

        async function callSources(url: string, argumentsObj: Record<string, unknown> = {}) {
          const response = await fetch(url + "/mcp", {
            method: "POST",
            headers: { "Content-Type": "application/json", Accept: "application/json, text/event-stream", "MCP-Protocol-Version": "2025-11-25" },
            body: JSON.stringify({ jsonrpc: "2.0", id: 1, method: "tools/call", params: { name: "sources_status", arguments: argumentsObj } })
          });
          const body = await response.text();
          const data = body.split("\n").find(line => line.startsWith("data: "));
          const parsed = JSON.parse(data ? data.slice(6) : body).result;
          const payload = parsed?.isError === true ? JSON.parse(parsed.content[1].text) : parsed?.structuredContent;
          return {
            httpStatus: response.status,
            body,
            bodyBytes: Buffer.byteLength(body),
            isError: parsed?.isError === true,
            hasStructuredContent: parsed?.structuredContent !== undefined,
            code: payload?.code ?? null,
            retryable: payload?.retryable ?? null,
            snapshot: payload?.snapshot_id ?? null
          };
        }

        try {
          if (scenario === "bad-revision") {
            const host = await startHost("bad-revision");
            const answer = await callSources(host.url);
            const hostExit = await exitWithin(host.exited, 10_000);
            const childGone = await observed(() => gone(host.child));
            console.log(JSON.stringify({
              httpStatus: answer.httpStatus,
              isError: answer.isError,
              hasStructuredContent: answer.hasStructuredContent,
              code: answer.code,
              retryable: answer.retryable,
              leakedPayload: answer.body.includes("UNVALIDATED_LEAK_BAD_REVISION") || answer.body.includes("sha256:0000"),
              hostExit,
              childGone
            }));
          } else if (scenario === "bad-schema") {
            const host = await startHost("bad-schema");
            const badSuccess = await callSources(host.url, {});
            const badError = await callSources(host.url, { service: "bad-error" });
            const validAfter = await callSources(host.url, { service: "valid-after" });
            hostProcess!.kill("SIGTERM");
            const exitCodeAfterSignal = await host.exited;
            const childGone = await observed(() => gone(host.child));
            console.log(JSON.stringify({
              badSuccess: {
                httpStatus: badSuccess.httpStatus,
                isError: badSuccess.isError,
                hasStructuredContent: badSuccess.hasStructuredContent,
                code: badSuccess.code,
                retryable: badSuccess.retryable,
                leakedPayload: badSuccess.body.includes("UNVALIDATED_LEAK_BAD_SCHEMA") || badSuccess.body.includes("DO_NOT_LEAK_THIS_PAYLOAD")
              },
              badError: {
                httpStatus: badError.httpStatus,
                isError: badError.isError,
                hasStructuredContent: badError.hasStructuredContent,
                code: badError.code,
                retryable: badError.retryable,
                leakedPayload: badError.body.includes("UNVALIDATED_LEAK_BAD_ERROR_SCHEMA")
              },
              validAfter: {
                isError: validAfter.isError,
                snapshot: validAfter.snapshot
              },
              exitCodeAfterSignal,
              childGone
            }));
          } else if (scenario === "bad-project-schema") {
            engine = new Engine(await launcher("bad-project-schema"));
            await engine.ready;
            const child = await pid();
            const probe = async (keyHash: string, sentinel: string) => {
              try {
                await engine!.project({ method: "find_project", keyHash });
                return { isEngineError: false, code: null, leakedPayload: true };
              } catch (error) {
                const message = error instanceof Error ? error.message : String(error);
                return {
                  isEngineError: error instanceof EngineError,
                  code: error instanceof EngineError ? error.code : null,
                  leakedPayload: message.includes(sentinel)
                };
              }
            };
            const badId = await probe("bad-id", "UNVALIDATED_LEAK_BAD_PROJECT_ID");
            const badRole = await probe("bad-role", "UNVALIDATED_LEAK_BAD_PROJECT_ROLE");
            const healthAfter = await engine.health();
            await engine.close();
            engine = undefined;
            const childGone = await observed(() => gone(child));
            console.log(JSON.stringify({ badId, badRole, healthAfterIsError: healthAfter.isError, childGone }));
          } else if (scenario === "oversize-framed" || scenario === "oversize-unterminated") {
            const host = await startHost("oversize-reply");
            const args = scenario === "oversize-unterminated" ? { service: "unterminated" } : {};
            const answer = await callSources(host.url, args);
            const hostExit = await exitWithin(host.exited, 10_000);
            const childGone = await observed(() => gone(host.child));
            console.log(JSON.stringify({
              httpStatus: answer.httpStatus,
              isError: answer.isError,
              hasStructuredContent: answer.hasStructuredContent,
              code: answer.code,
              retryable: answer.retryable,
              leakedPayload: answer.body.includes("UNVALIDATED_LEAK_OVERSIZE"),
              hasTypedBoundMessage: answer.body.includes("Engine response exceeds its bound."),
              bodyBytes: answer.bodyBytes,
              hostExit,
              childGone
            }));
          } else {
            throw new Error("Unknown contract scenario: " + scenario);
          }
        } finally {
          if (hostProcess) {
            if (hostProcess.exitCode === null) hostProcess.kill("SIGKILL");
            await hostProcess.exited;
          }
          await engine?.close();
          if (existsSync(join(state, "engine.json"))) {
            const child = await pid();
            if (running(child)) process.kill(child, "SIGKILL");
          }
          await rm(state, { recursive: true, force: true });
        }
        """;

    private async Task<JsonDocument> RunAsync(string scenario)
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory.");
        var result = await ProcessRunner.RunAsync("bun",
            [Path.Combine(ProcessRunner.RepositoryRoot, "tests/Nami.IntegrationTests/Fixtures/mcp-supervisor.ts"), scenario, directory],
            ProcessRunner.RepositoryRoot, context.CancellationToken);
        Assert.AreEqual(0, result.ExitCode, result.Output + result.Error);
        return JsonDocument.Parse(result.Output);
    }
}
