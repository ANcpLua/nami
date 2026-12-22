using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Api.Contracts;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     Verifies OpenTelemetry GenAI conversation span aggregation in <c>sessions_search</c> and <c>sessions_get</c>:
///     <c>invoke_agent</c> / <c>chat</c> / <c>execute_tool</c> span folding, response-over-request model preference,
///     both current <c>cache_write</c> and deprecated <c>cache_creation</c> tokens, tool-call details and pagination,
///     zero double-counting with Claude Code log sessions (including subagent <c>gen_ai.conversation.id</c>),
///     dynamic traces-only freshness, <c>service</c>/<c>agent_name</c>/<c>session_id</c> filtering, and live DuckDB
///     SQL vs. frozen <see cref="Nami.Collector.Storage.TelemetrySnapshot" /> byte parity.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class GenAiSessionTests(TestContext context)
{
    private static readonly DateTimeOffset s_now =
        DateTimeOffset.Parse("2026-12-17T01:00:00Z", CultureInfo.InvariantCulture);

    private string TempDir =>
        context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");

    [TestMethod]
    public async Task SessionsSearch_AndGet_AggregatesGenAiConversationSpans()
    {
        var path = Path.Combine(TempDir, "genai-sessions.duckdb");
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(path, timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-10));
        const ulong Ms = 1_000_000UL;
        const string ConvId = "conv-agy-001";
        var traceId = 1.ToString("x32", CultureInfo.InvariantCulture);
        var rootSpanId = 1.ToString("x16", CultureInfo.InvariantCulture);
        var chat1SpanId = 2.ToString("x16", CultureInfo.InvariantCulture);
        var tool1SpanId = 3.ToString("x16", CultureInfo.InvariantCulture);
        var chat2SpanId = 4.ToString("x16", CultureInfo.InvariantCulture);
        var tool2SpanId = 5.ToString("x16", CultureInfo.InvariantCulture);
        var chat3SpanId = 6.ToString("x16", CultureInfo.InvariantCulture);
        var tool3SpanId = 7.ToString("x16", CultureInfo.InvariantCulture);
        var stepSpanId = 8.ToString("x16", CultureInfo.InvariantCulture);
        var tool4SpanId = 9.ToString("x16", CultureInfo.InvariantCulture);
        var tool5SpanId = 10.ToString("x16", CultureInfo.InvariantCulture);
        var tool6SpanId = 11.ToString("x16", CultureInfo.InvariantCulture);

        var tracesPayload = BuildTracePayload("agy",
            [
                // Root invoke_agent span (spans t0..t0+10000ms)
                MakeSpan(traceId, rootSpanId, null, "invoke_agent antigravity", 1, t0, t0 + 10_000 * Ms, 1, null,
                [
                    OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                    OtlpData.Attribute("gen_ai.operation.name", "invoke_agent")
                ]),
                // Non-GenAI internal step span extending past invoke_agent: must NOT affect duration or counts.
                MakeSpan(traceId, stepSpanId, rootSpanId, "step CORTEX_STEP_TYPE_SYSTEM_MESSAGE", 1, t0, t0 + 50_000 * Ms, 1, null,
                [
                    OtlpData.Attribute("gen_ai.conversation.id", ConvId)
                ]),
                // Chat 1: placeholder request model + real response model + current cache_write.input_tokens.
                MakeSpan(traceId, chat1SpanId, rootSpanId, "chat claude-sonnet-5-5-medium", 3, t0 + 100 * Ms, t0 + 1_200 * Ms, 1, null,
                [
                    OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                    OtlpData.Attribute("gen_ai.operation.name", "chat"),
                    OtlpData.Attribute("gen_ai.provider.name", "anthropic"),
                    OtlpData.Attribute("gen_ai.request.model", "MODEL_PLACEHOLDER_M404"),
                    OtlpData.Attribute("gen_ai.response.model", "claude-sonnet-5-5-medium"),
                    IntAttr("gen_ai.usage.input_tokens", 1200),
                    IntAttr("gen_ai.usage.output_tokens", 300),
                    IntAttr("gen_ai.usage.cache_read.input_tokens", 5000),
                    IntAttr("gen_ai.usage.cache_write.input_tokens", 400)
                ]),
                // Tool 1: explicit gen_ai.tool.name and gen_ai.tool.call.id, OK status.
                MakeSpan(traceId, tool1SpanId, rootSpanId, "execute_tool run_command", 1, t0 + 1_300 * Ms, t0 + 2_800 * Ms, 1, null,
                [
                    OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                    OtlpData.Attribute("gen_ai.operation.name", "execute_tool"),
                    OtlpData.Attribute("gen_ai.tool.name", "run_command"),
                    OtlpData.Attribute("gen_ai.tool.call.id", "call_1")
                ]),
                // Chat 2: placeholder request model + real response model + legacy cache_creation.input_tokens.
                MakeSpan(traceId, chat2SpanId, rootSpanId, "chat claude-sonnet-5-5-medium", 3, t0 + 3_000 * Ms, t0 + 4_500 * Ms, 1, null,
                [
                    OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                    OtlpData.Attribute("gen_ai.operation.name", "chat"),
                    OtlpData.Attribute("gen_ai.provider.name", "anthropic"),
                    OtlpData.Attribute("gen_ai.request.model", "MODEL_PLACEHOLDER_M404"),
                    OtlpData.Attribute("gen_ai.response.model", "claude-sonnet-5-5-medium"),
                    IntAttr("gen_ai.usage.input_tokens", 800),
                    IntAttr("gen_ai.usage.output_tokens", 250),
                    IntAttr("gen_ai.usage.cache_read.input_tokens", 6000),
                    IntAttr("gen_ai.usage.cache_creation.input_tokens", 150)
                ]),
                // Tool 2: missing gen_ai.tool.name (strips "execute_tool " prefix), ERROR status with error.type.
                MakeSpan(traceId, tool2SpanId, rootSpanId, "execute_tool read_file", 1, t0 + 4_600 * Ms, t0 + 5_100 * Ms, 2, "read failed",
                [
                    OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                    OtlpData.Attribute("gen_ai.operation.name", "execute_tool"),
                    OtlpData.Attribute("gen_ai.tool.call.id", "call_2"),
                    OtlpData.Attribute("error.type", "FileNotFound")
                ]),
                // Chat 3: no response model (falls back to request model), secondary model in models list.
                MakeSpan(traceId, chat3SpanId, rootSpanId, "chat gemini-4-neon-b", 3, t0 + 6_000 * Ms, t0 + 7_000 * Ms, 1, null,
                [
                    OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                    OtlpData.Attribute("gen_ai.operation.name", "chat"),
                    OtlpData.Attribute("gen_ai.request.model", "gemini-4-neon-b"),
                    IntAttr("gen_ai.usage.input_tokens", 100),
                    IntAttr("gen_ai.usage.output_tokens", 50)
                ]),
                // Tool 3: missing gen_ai.tool.call.id (falls back to span_id), ERROR with status_message fallback.
                MakeSpan(traceId, tool3SpanId, rootSpanId, "execute_tool edit_file", 1, t0 + 7_100 * Ms, t0 + 7_300 * Ms, 2, "permission denied",
                [
                    OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                    OtlpData.Attribute("gen_ai.operation.name", "execute_tool"),
                    OtlpData.Attribute("gen_ai.tool.name", "edit_file")
                ]),
                // Tools 4-6: additional tool calls so tool_calls spans multiple 1024-byte pages.
                MakeSpan(traceId, tool4SpanId, rootSpanId, "execute_tool write_file", 1, t0 + 7_400 * Ms, t0 + 7_500 * Ms, 1, null,
                [
                    OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                    OtlpData.Attribute("gen_ai.operation.name", "execute_tool"),
                    OtlpData.Attribute("gen_ai.tool.name", "write_file"),
                    OtlpData.Attribute("gen_ai.tool.call.id", "call_12062619417368990004")
                ]),
                MakeSpan(traceId, tool5SpanId, rootSpanId, "execute_tool grep_search", 1, t0 + 7_600 * Ms, t0 + 7_700 * Ms, 1, null,
                [
                    OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                    OtlpData.Attribute("gen_ai.operation.name", "execute_tool"),
                    OtlpData.Attribute("gen_ai.tool.name", "grep_search"),
                    OtlpData.Attribute("gen_ai.tool.call.id", "call_12062619417368990005")
                ]),
                MakeSpan(traceId, tool6SpanId, rootSpanId, "execute_tool list_dir", 1, t0 + 7_800 * Ms, t0 + 7_900 * Ms, 1, null,
                [
                    OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                    OtlpData.Attribute("gen_ai.operation.name", "execute_tool"),
                    OtlpData.Attribute("gen_ai.tool.name", "list_dir"),
                    OtlpData.Attribute("gen_ai.tool.call.id", "call_12062619417368990006")
                ])
            ]);
        await StorageTestData.SeedTraces(store, tracesPayload, context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        // 1. sessions_search (with ToolOracle byte-parity assertion).
        var search = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-60m"}""", context.CancellationToken);
        Assert.IsFalse(search.IsError, search.Content.GetRawText());
        var summary = Assert.ContainsSingle(search.Content.GetProperty("sessions").EnumerateArray().ToArray());
        Assert.AreEqual(ConvId, summary.GetProperty("session_id").GetString());
        Assert.AreEqual("claude-sonnet-5-5-medium", summary.GetProperty("model").GetString());
        Assert.AreSequenceEqual(
            ["claude-sonnet-5-5-medium", "gemini-4-neon-b"],
            summary.GetProperty("models").EnumerateArray().Select(static m => m.GetString()).ToArray());
        Assert.AreEqual(2100L, summary.GetProperty("input_tokens").GetInt64());
        Assert.AreEqual(600L, summary.GetProperty("output_tokens").GetInt64());
        Assert.AreEqual(11000L, summary.GetProperty("cache_read_tokens").GetInt64());
        Assert.AreEqual(550L, summary.GetProperty("cache_creation_tokens").GetInt64());
        Assert.AreEqual(0L, summary.GetProperty("cost_usd_micros").GetInt64());
        Assert.AreEqual(6, summary.GetProperty("tool_call_count").GetInt32());
        Assert.AreEqual(2, summary.GetProperty("tool_failure_count").GetInt32());
        Assert.AreEqual(10_000d, summary.GetProperty("duration_ms").GetDouble());

        // 2. sessions_search filtered by session_id matches gen_ai.conversation.id with byte parity.
        var bySessionId = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            $$"""{"since":"-60m","session_id":"{{ConvId}}"}""", context.CancellationToken);
        Assert.IsFalse(bySessionId.IsError, bySessionId.Content.GetRawText());
        Assert.AreEqual(ConvId,
            Assert.ContainsSingle(bySessionId.Content.GetProperty("sessions").EnumerateArray().ToArray())
                .GetProperty("session_id").GetString());

        // 3. sessions_get returns ordered tool_calls even with a narrow since window (whole session).
        var get = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
            $$"""{"session_id":"{{ConvId}}","since":"-1s"}""", context.CancellationToken);
        Assert.IsFalse(get.IsError, get.Content.GetRawText());
        var detail = get.Content.GetProperty("session");
        Assert.AreEqual(ConvId, detail.GetProperty("session_id").GetString());
        Assert.AreEqual(2100L, detail.GetProperty("input_tokens").GetInt64());
        Assert.AreEqual(10_000d, detail.GetProperty("duration_ms").GetDouble());
        var toolCalls = detail.GetProperty("tool_calls").EnumerateArray().ToArray();
        Assert.HasCount(6, toolCalls);

        Assert.AreEqual("call_1", toolCalls[0].GetProperty("tool_use_id").GetString());
        Assert.AreEqual("run_command", toolCalls[0].GetProperty("tool_name").GetString());
        Assert.IsTrue(toolCalls[0].GetProperty("success").GetBoolean());
        Assert.IsFalse(toolCalls[0].TryGetProperty("error_type", out _));
        Assert.AreEqual(1500d, toolCalls[0].GetProperty("duration_ms").GetDouble());
        Assert.AreEqual(traceId, toolCalls[0].GetProperty("trace_id").GetString());
        Assert.AreEqual(tool1SpanId, toolCalls[0].GetProperty("span_id").GetString());

        Assert.AreEqual("call_2", toolCalls[1].GetProperty("tool_use_id").GetString());
        Assert.AreEqual("read_file", toolCalls[1].GetProperty("tool_name").GetString());
        Assert.IsFalse(toolCalls[1].GetProperty("success").GetBoolean());
        Assert.AreEqual("FileNotFound", toolCalls[1].GetProperty("error_type").GetString());
        Assert.AreEqual(500d, toolCalls[1].GetProperty("duration_ms").GetDouble());

        Assert.AreEqual(tool3SpanId, toolCalls[2].GetProperty("tool_use_id").GetString());
        Assert.AreEqual("edit_file", toolCalls[2].GetProperty("tool_name").GetString());
        Assert.IsFalse(toolCalls[2].GetProperty("success").GetBoolean());
        Assert.AreEqual("permission denied", toolCalls[2].GetProperty("error_type").GetString());
        Assert.AreEqual(200d, toolCalls[2].GetProperty("duration_ms").GetDouble());

        // 4. tool_calls cursor pagination under 1024-byte budget stays byte-identical to ToolOracle.
        var pageInput = new JsonObject
        {
            ["session_id"] = ConvId,
            ["fields"] = new JsonArray("session_id", "tool_calls"),
            ["max_bytes"] = 1024
        };
        var pagedNames = new List<string>();
        var pages = 0;
        while (true)
        {
            var page = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
                pageInput.ToJsonString(), context.CancellationToken);
            Assert.IsFalse(page.IsError, page.Content.GetRawText());
            Assert.IsLessThanOrEqualTo(1024, Encoding.UTF8.GetByteCount(page.Content.GetRawText()));
            pages++;
            pagedNames.AddRange(page.Content.GetProperty("session").GetProperty("tool_calls").EnumerateArray()
                .Select(static c => c.GetProperty("tool_name").GetString()!));
            if (!page.Content.TryGetProperty("next_cursor", out var cursor)) break;
            pageInput["cursor"] = cursor.GetString();
        }

        Assert.IsGreaterThan(1, pages, "6 tool calls with trace/span IDs must span multiple 1024-byte pages.");
        Assert.AreSequenceEqual(
            ["run_command", "read_file", "edit_file", "write_file", "grep_search", "list_dir"],
            pagedNames.ToArray());
    }

    [TestMethod]
    public async Task SessionsSearch_ClaudeCodeLogsAndSpans_DoesNotDoubleCount()
    {
        var path = Path.Combine(TempDir, "genai-no-double-count.duckdb");
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(path, timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-5));
        const ulong Ms = 1_000_000UL;
        const string SessionId = "00000000-0000-4000-8000-00000000cc01";
        const string SubagentConvId = "afade000000000009";
        var traceId = 10.ToString("x32", CultureInfo.InvariantCulture);

        // Seed Claude Code api_request + tool_result logs.
        await store.InsertLogsAsync(
        [
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                LogId = "cc-log-api-1",
                SessionId = SessionId,
                TimeUnixNano = t0,
                ObservedTimeUnixNano = t0,
                SeverityNumber = 9,
                EventName = "api_request",
                Body = "\"claude_code.api_request\"",
                ServiceName = "claude-code",
                AttributesJson = """{"model":"claude-haiku-5-5","effort":"medium","input_tokens":{"type":"int","value":"10"},"output_tokens":{"type":"int","value":"20"},"cache_read_tokens":{"type":"int","value":"100"},"cache_creation_tokens":{"type":"int","value":"50"},"cost_usd_micros":{"type":"int","value":"777"}}""",
                ResourceJson = """{"service.name":"claude-code","gen_ai.agent.name":"cc-worker"}"""
            },
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                LogId = "cc-log-tool-1",
                SessionId = SessionId,
                TimeUnixNano = t0 + 500 * Ms,
                ObservedTimeUnixNano = t0 + 500 * Ms,
                SeverityNumber = 9,
                EventName = "tool_result",
                Body = "\"claude_code.tool_result\"",
                ServiceName = "claude-code",
                AttributesJson = """{"tool_use_id":"toolu_cc_1","tool_name":"Read","success":true,"duration_ms":{"type":"int","value":"42"}}""",
                ResourceJson = """{"service.name":"claude-code","gen_ai.agent.name":"cc-worker"}"""
            }
        ], context.CancellationToken);

        // Also seed Claude Code's own GenAI spans for BOTH the main session and a subagent carrying a distinct gen_ai.conversation.id.
        var spansPayload = BuildTracePayload("claude-code",
            [
                MakeSpan(traceId, 11.ToString("x16", CultureInfo.InvariantCulture), null, "claude_code.llm_request", 1,
                    t0, t0 + 400 * Ms, 1, null,
                    [
                        OtlpData.Attribute("session.id", SessionId),
                        OtlpData.Attribute("gen_ai.conversation.id", SessionId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.response.model", "claude-haiku-5-5"),
                        IntAttr("gen_ai.usage.input_tokens", 160),
                        IntAttr("gen_ai.usage.output_tokens", 20),
                        IntAttr("gen_ai.usage.cache_read.input_tokens", 100),
                        IntAttr("gen_ai.usage.cache_write.input_tokens", 50)
                    ]),
                MakeSpan(traceId, 12.ToString("x16", CultureInfo.InvariantCulture), null, "claude_code.tool", 1,
                    t0 + 410 * Ms, t0 + 500 * Ms, 1, null,
                    [
                        OtlpData.Attribute("session.id", SessionId),
                        OtlpData.Attribute("gen_ai.conversation.id", SessionId),
                        OtlpData.Attribute("gen_ai.operation.name", "execute_tool"),
                        OtlpData.Attribute("gen_ai.tool.name", "Read"),
                        OtlpData.Attribute("gen_ai.tool.call.id", "toolu_cc_1")
                    ]),
                // Subagent span: parent session.id + distinct gen_ai.conversation.id equal to agent_id.
                MakeSpan(traceId, 13.ToString("x16", CultureInfo.InvariantCulture), null, "claude_code.llm_request", 1,
                    t0 + 600 * Ms, t0 + 900 * Ms, 1, null,
                    [
                        OtlpData.Attribute("session.id", SessionId),
                        OtlpData.Attribute("gen_ai.conversation.id", SubagentConvId),
                        OtlpData.Attribute("agent_id", SubagentConvId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.response.model", "claude-haiku-5-5"),
                        IntAttr("gen_ai.usage.input_tokens", 999),
                        IntAttr("gen_ai.usage.output_tokens", 888)
                    ])
            ]);
        await StorageTestData.SeedTraces(store, spansPayload, context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        var search = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-60m"}""", context.CancellationToken);
        Assert.IsFalse(search.IsError, search.Content.GetRawText());
        var only = Assert.ContainsSingle(search.Content.GetProperty("sessions").EnumerateArray().ToArray(),
            "Subagent span must roll into parent session.id and not spawn a second session.");
        Assert.AreEqual(SessionId, only.GetProperty("session_id").GetString());
        Assert.AreEqual(10L, only.GetProperty("input_tokens").GetInt64());
        Assert.AreEqual(20L, only.GetProperty("output_tokens").GetInt64());
        Assert.AreEqual(100L, only.GetProperty("cache_read_tokens").GetInt64());
        Assert.AreEqual(50L, only.GetProperty("cache_creation_tokens").GetInt64());
        Assert.AreEqual(777L, only.GetProperty("cost_usd_micros").GetInt64());
        Assert.AreEqual(1, only.GetProperty("tool_call_count").GetInt32());
        Assert.AreEqual(500d, only.GetProperty("duration_ms").GetDouble());

        var get = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
            $$"""{"session_id":"{{SessionId}}"}""", context.CancellationToken);
        Assert.IsFalse(get.IsError, get.Content.GetRawText());
        Assert.AreEqual(2, get.Content.GetProperty("freshness").GetProperty("examined").GetInt32(),
            "Claude Code session detail must count only the contributing log rows, not ignored GenAI spans.");
        var detail = get.Content.GetProperty("session");
        Assert.AreEqual(10L, detail.GetProperty("input_tokens").GetInt64());
        var toolCall = Assert.ContainsSingle(detail.GetProperty("tool_calls").EnumerateArray().ToArray());
        Assert.AreEqual("toolu_cc_1", toolCall.GetProperty("tool_use_id").GetString());

        // An attribute filter matching only an ignored Claude Code span must not resurrect the log session in sessions_get.
        var spanOnlyAttr = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
            $$"""{"session_id":"{{SessionId}}","attributes":[{"key":"gen_ai.operation.name","value":"chat"}]}""",
            context.CancellationToken);
        Assert.IsTrue(spanOnlyAttr.IsError);
        Assert.AreEqual("not_found", spanOnlyAttr.Content.GetProperty("code").GetString());

        var subagentGet = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
            $$"""{"session_id":"{{SubagentConvId}}"}""", context.CancellationToken);
        Assert.IsTrue(subagentGet.IsError);
        Assert.AreEqual("not_found", subagentGet.Content.GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task SessionsSearch_GenAiConversationOnlyStore_ReportsCompleteFreshness()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-2));
        const string ConvId = "conv-traces-only-1";
        var payload = BuildTracePayload("meai-worker",
            [
                MakeSpan(20.ToString("x32", CultureInfo.InvariantCulture), 20.ToString("x16", CultureInfo.InvariantCulture),
                    null, "chat gpt-5", 3, t0, t0 + 250_000_000UL, 1, null,
                    [
                        OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.response.model", "gpt-5"),
                        IntAttr("gen_ai.usage.input_tokens", 50),
                        IntAttr("gen_ai.usage.output_tokens", 25)
                    ])
            ]);
        await StorageTestData.SeedTraces(store, payload, context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);
        var expectedWatermark = ContractJson.FormatTimestamp(snapshot.CapturedAt);

        var search = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-60m"}""", context.CancellationToken);
        Assert.IsFalse(search.IsError, search.Content.GetRawText());
        var searchFreshness = search.Content.GetProperty("freshness");
        Assert.IsTrue(searchFreshness.GetProperty("complete").GetBoolean(), searchFreshness.GetRawText());
        Assert.AreEqual(expectedWatermark, searchFreshness.GetProperty("watermark").GetString());
        Assert.IsFalse(searchFreshness.TryGetProperty("unobserved_signals", out _));
        Assert.IsFalse(searchFreshness.TryGetProperty("lagging_signals", out _));

        var get = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
            $$"""{"session_id":"{{ConvId}}"}""", context.CancellationToken);
        Assert.IsFalse(get.IsError, get.Content.GetRawText());
        var getFreshness = get.Content.GetProperty("freshness");
        Assert.IsTrue(getFreshness.GetProperty("complete").GetBoolean(), getFreshness.GetRawText());
        Assert.AreEqual(expectedWatermark, getFreshness.GetProperty("watermark").GetString());
        Assert.IsFalse(getFreshness.TryGetProperty("unobserved_signals", out _));
        Assert.IsFalse(getFreshness.TryGetProperty("lagging_signals", out _));
    }

    [TestMethod]
    public async Task SessionsSearch_FilterByServiceAndAgentName_MatchesGenAiSessions()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-5));
        const ulong Ms = 1_000_000UL;
        const string AgyConv = "conv-agy-filter";
        const string MeaiConv = "conv-meai-filter";

        // agy service: gen_ai.agent.name on resource.
        var agyPayload = BuildTracePayload("agy",
            [
                MakeSpan(30.ToString("x32", CultureInfo.InvariantCulture), 30.ToString("x16", CultureInfo.InvariantCulture),
                    null, "chat gemini-4-neon-b", 3, t0, t0 + 100 * Ms, 1, null,
                    [
                        OtlpData.Attribute("gen_ai.conversation.id", AgyConv),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.provider.name", "google"),
                        OtlpData.Attribute("gen_ai.response.model", "gemini-4-neon-b"),
                        IntAttr("gen_ai.usage.input_tokens", 10),
                        IntAttr("gen_ai.usage.output_tokens", 5)
                    ])
            ],
            extraResourceAttributes: [OtlpData.Attribute("gen_ai.agent.name", "worker-alpha")]);
        await StorageTestData.SeedTraces(store, agyPayload, context.CancellationToken);

        // meai-app service: gen_ai.agent.name on span with equal-timestamp deterministic tie-break.
        var meaiPayload = BuildTracePayload("meai-app",
            [
                MakeSpan(31.ToString("x32", CultureInfo.InvariantCulture), 32.ToString("x16", CultureInfo.InvariantCulture),
                    null, "chat claude-sonnet-5-5", 3, t0 + 200 * Ms, t0 + 300 * Ms, 1, null,
                    [
                        OtlpData.Attribute("gen_ai.conversation.id", MeaiConv),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.agent.name", "worker-zeta"),
                        OtlpData.Attribute("gen_ai.response.model", "claude-sonnet-5-5"),
                        IntAttr("gen_ai.usage.input_tokens", 20),
                        IntAttr("gen_ai.usage.output_tokens", 10)
                    ]),
                MakeSpan(31.ToString("x32", CultureInfo.InvariantCulture), 31.ToString("x16", CultureInfo.InvariantCulture),
                    null, "invoke_agent worker-beta", 1, t0 + 200 * Ms, t0 + 350 * Ms, 1, null,
                    [
                        OtlpData.Attribute("gen_ai.conversation.id", MeaiConv),
                        OtlpData.Attribute("gen_ai.operation.name", "invoke_agent"),
                        OtlpData.Attribute("gen_ai.agent.name", "worker-beta")
                    ])
            ]);
        await StorageTestData.SeedTraces(store, meaiPayload, context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        // Filter by service = agy.
        var agyOnly = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"service":"agy","since":"-60m"}""", context.CancellationToken);
        Assert.IsFalse(agyOnly.IsError, agyOnly.Content.GetRawText());
        var agyRow = Assert.ContainsSingle(agyOnly.Content.GetProperty("sessions").EnumerateArray().ToArray());
        Assert.AreEqual(AgyConv, agyRow.GetProperty("session_id").GetString());
        Assert.AreEqual("worker-alpha", agyRow.GetProperty("agent_name").GetString());

        // Filter by agent_name = worker-beta (wins tie-break over worker-zeta because span 31 < span 32).
        var betaOnly = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"agent_name":"worker-beta","since":"-60m"}""", context.CancellationToken);
        Assert.IsFalse(betaOnly.IsError, betaOnly.Content.GetRawText());
        var betaRow = Assert.ContainsSingle(betaOnly.Content.GetProperty("sessions").EnumerateArray().ToArray());
        Assert.AreEqual(MeaiConv, betaRow.GetProperty("session_id").GetString());
        Assert.AreEqual("worker-beta", betaRow.GetProperty("agent_name").GetString());

        // Mismatched service + agent_name yields 0 sessions.
        var empty = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"service":"agy","agent_name":"worker-beta","since":"-60m"}""", context.CancellationToken);
        Assert.IsFalse(empty.IsError, empty.Content.GetRawText());
        Assert.AreEqual(0, empty.Content.GetProperty("sessions").GetArrayLength());

        // Combined session_id + attribute filter matches GenAI span by gen_ai.conversation.id.
        var combined = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            $$"""{"session_id":"{{AgyConv}}","attributes":[{"key":"gen_ai.provider.name","value":"google"}],"since":"-60m"}""",
            context.CancellationToken);
        Assert.IsFalse(combined.IsError, combined.Content.GetRawText());
        Assert.AreEqual(AgyConv,
            Assert.ContainsSingle(combined.Content.GetProperty("sessions").EnumerateArray().ToArray())
                .GetProperty("session_id").GetString());

        // sessions_get with mismatched service returns not_found.
        var wrongService = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
            $$"""{"session_id":"{{AgyConv}}","service":"meai-app"}""", context.CancellationToken);
        Assert.IsTrue(wrongService.IsError);
        Assert.AreEqual("not_found", wrongService.Content.GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task SessionsSearch_AndGet_CombinesGenericHookLogsWithGenAiSpans()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-4));
        const ulong Ms = 1_000_000UL;
        const string ConvId = "conv-mixed-hook-001";

        // Generic hook log (e.g. interoception) sharing the conversation UUID as session.id without Claude Code events.
        await StorageTestData.SeedLogs(store,
            OtlpData.Logs(t0, body: "hook checked", service: "interoception", sessionId: ConvId),
            clock, context.CancellationToken);

        // agy GenAI spans carrying the same UUID in gen_ai.conversation.id.
        var agyPayload = BuildTracePayload("agy",
            [
                MakeSpan(40.ToString("x32", CultureInfo.InvariantCulture), 40.ToString("x16", CultureInfo.InvariantCulture),
                    null, "chat gemini-4-neon-b", 3, t0 + 100 * Ms, t0 + 600 * Ms, 1, null,
                    [
                        OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.response.model", "gemini-4-neon-b"),
                        IntAttr("gen_ai.usage.input_tokens", 300),
                        IntAttr("gen_ai.usage.output_tokens", 75)
                    ]),
                MakeSpan(40.ToString("x32", CultureInfo.InvariantCulture), 41.ToString("x16", CultureInfo.InvariantCulture),
                    null, "execute_tool run_command", 1, t0 + 650 * Ms, t0 + 900 * Ms, 1, null,
                    [
                        OtlpData.Attribute("gen_ai.conversation.id", ConvId),
                        OtlpData.Attribute("gen_ai.operation.name", "execute_tool"),
                        OtlpData.Attribute("gen_ai.tool.name", "run_command"),
                        OtlpData.Attribute("gen_ai.tool.call.id", "call_mixed_1")
                    ])
            ]);
        await StorageTestData.SeedTraces(store, agyPayload, context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        // Unfiltered search merges the hook log and GenAI spans into one session with real token and tool counts.
        var all = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-60m"}""", context.CancellationToken);
        Assert.IsFalse(all.IsError, all.Content.GetRawText());
        var row = Assert.ContainsSingle(all.Content.GetProperty("sessions").EnumerateArray().ToArray());
        Assert.AreEqual(ConvId, row.GetProperty("session_id").GetString());
        Assert.AreEqual("gemini-4-neon-b", row.GetProperty("model").GetString());
        Assert.AreEqual(300L, row.GetProperty("input_tokens").GetInt64());
        Assert.AreEqual(75L, row.GetProperty("output_tokens").GetInt64());
        Assert.AreEqual(1, row.GetProperty("tool_call_count").GetInt32());

        // Filtering by service = agy reports complete freshness even though agy has only traces.
        var agyOnly = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"service":"agy","since":"-60m"}""", context.CancellationToken);
        Assert.IsFalse(agyOnly.IsError, agyOnly.Content.GetRawText());
        Assert.IsTrue(agyOnly.Content.GetProperty("freshness").GetProperty("complete").GetBoolean());
        var agyRow = Assert.ContainsSingle(agyOnly.Content.GetProperty("sessions").EnumerateArray().ToArray());
        Assert.AreEqual(800d, agyRow.GetProperty("duration_ms").GetDouble());
    }

    [TestMethod]
    public async Task SessionsSearch_SpanOnlyAttributeFilter_DoesNotResurrectClaudeCodeSession()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-5));
        var tOld = TestData.Nanos(s_now.AddMinutes(-30));
        const ulong Ms = 1_000_000UL;
        const string EventNameSessionId = "00000000-0000-4000-8000-00000000cc11";
        const string BodyOnlySessionId = "00000000-0000-4000-8000-00000000cc12";
        const string AttrEventNameSessionId = "00000000-0000-4000-8000-00000000cc13";
        const string OutsideWindowSessionId = "00000000-0000-4000-8000-00000000cc14";
        const string SubagentConvId = "afade000000000011";
        var traceId = 50.ToString("x32", CultureInfo.InvariantCulture);

        // Seed Claude Code sessions using all three event encodings plus a session whose log precedes a narrow window.
        await store.InsertLogsAsync(
        [
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                LogId = "cc-filter-event-api",
                SessionId = EventNameSessionId,
                TimeUnixNano = t0,
                ObservedTimeUnixNano = t0,
                SeverityNumber = 9,
                EventName = "api_request",
                Body = "\"claude_code.api_request\"",
                ServiceName = "claude-code",
                AttributesJson = """{"model":"claude-haiku-5-5","input_tokens":{"type":"int","value":"10"},"output_tokens":{"type":"int","value":"20"},"cost_usd_micros":{"type":"int","value":"500"}}""",
                ResourceJson = """{"service.name":"claude-code"}"""
            },
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                LogId = "cc-filter-body-api",
                SessionId = BodyOnlySessionId,
                TimeUnixNano = t0 + 10 * Ms,
                ObservedTimeUnixNano = t0 + 10 * Ms,
                SeverityNumber = 9,
                EventName = null,
                Body = "\"claude_code.api_request\"",
                ServiceName = "claude-code",
                AttributesJson = """{"model":"claude-haiku-5-5","input_tokens":{"type":"int","value":"15"},"output_tokens":{"type":"int","value":"25"},"cost_usd_micros":{"type":"int","value":"600"}}""",
                ResourceJson = """{"service.name":"claude-code"}"""
            },
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                LogId = "cc-filter-attr-tool",
                SessionId = AttrEventNameSessionId,
                TimeUnixNano = t0 + 20 * Ms,
                ObservedTimeUnixNano = t0 + 20 * Ms,
                SeverityNumber = 9,
                EventName = null,
                Body = null,
                ServiceName = "claude-code",
                AttributesJson = """{"event.name":"tool_result","tool_use_id":"toolu_attr_1","tool_name":"Read","success":true}""",
                ResourceJson = """{"service.name":"claude-code"}"""
            },
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                LogId = "cc-filter-old-api",
                SessionId = OutsideWindowSessionId,
                TimeUnixNano = tOld,
                ObservedTimeUnixNano = tOld,
                SeverityNumber = 9,
                EventName = "api_request",
                Body = "\"claude_code.api_request\"",
                ServiceName = "claude-code",
                AttributesJson = """{"model":"claude-haiku-5-5","input_tokens":{"type":"int","value":"30"},"output_tokens":{"type":"int","value":"40"},"cost_usd_micros":{"type":"int","value":"900"}}""",
                ResourceJson = """{"service.name":"claude-code"}"""
            }
        ], context.CancellationToken);

        // Seed GenAI spans for every Claude Code session (including a subagent span and a recent span for the older session).
        var spansPayload = BuildTracePayload("claude-code",
            [
                MakeSpan(traceId, 51.ToString("x16", CultureInfo.InvariantCulture), null, "claude_code.llm_request", 1,
                    t0, t0 + 200 * Ms, 1, null,
                    [
                        OtlpData.Attribute("session.id", EventNameSessionId),
                        OtlpData.Attribute("gen_ai.conversation.id", EventNameSessionId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.request.model", "claude-haiku-5-5"),
                        OtlpData.Attribute("gen_ai.response.model", "claude-haiku-5-5"),
                        IntAttr("gen_ai.usage.input_tokens", 100),
                        IntAttr("gen_ai.usage.output_tokens", 20)
                    ]),
                MakeSpan(traceId, 52.ToString("x16", CultureInfo.InvariantCulture), null, "claude_code.llm_request", 1,
                    t0 + 250 * Ms, t0 + 400 * Ms, 1, null,
                    [
                        OtlpData.Attribute("session.id", EventNameSessionId),
                        OtlpData.Attribute("gen_ai.conversation.id", SubagentConvId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.request.model", "claude-haiku-5-5"),
                        IntAttr("gen_ai.usage.input_tokens", 200),
                        IntAttr("gen_ai.usage.output_tokens", 30)
                    ]),
                MakeSpan(traceId, 53.ToString("x16", CultureInfo.InvariantCulture), null, "claude_code.llm_request", 1,
                    t0 + 10 * Ms, t0 + 150 * Ms, 1, null,
                    [
                        OtlpData.Attribute("session.id", BodyOnlySessionId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.request.model", "claude-haiku-5-5"),
                        IntAttr("gen_ai.usage.input_tokens", 150),
                        IntAttr("gen_ai.usage.output_tokens", 25)
                    ]),
                MakeSpan(traceId, 54.ToString("x16", CultureInfo.InvariantCulture), null, "claude_code.llm_request", 1,
                    t0 + 20 * Ms, t0 + 160 * Ms, 1, null,
                    [
                        OtlpData.Attribute("session.id", AttrEventNameSessionId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.request.model", "claude-haiku-5-5"),
                        IntAttr("gen_ai.usage.input_tokens", 175),
                        IntAttr("gen_ai.usage.output_tokens", 35)
                    ]),
                MakeSpan(traceId, 55.ToString("x16", CultureInfo.InvariantCulture), null, "claude_code.llm_request", 1,
                    TestData.Nanos(s_now.AddMinutes(-1)), TestData.Nanos(s_now.AddMinutes(-1)) + 100 * Ms, 1, null,
                    [
                        OtlpData.Attribute("session.id", OutsideWindowSessionId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.request.model", "claude-haiku-5-5"),
                        IntAttr("gen_ai.usage.input_tokens", 300),
                        IntAttr("gen_ai.usage.output_tokens", 40)
                    ])
            ]);
        await StorageTestData.SeedTraces(store, spansPayload, context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        // Filtering by a span-only attribute must return 0 sessions and match sessions_get + ToolOracle byte-for-byte.
        var byOperation = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-60m","attributes":[{"key":"gen_ai.operation.name","value":"chat"}]}""",
            context.CancellationToken);
        Assert.IsFalse(byOperation.IsError, byOperation.Content.GetRawText());
        Assert.AreEqual(0, byOperation.Content.GetProperty("sessions").GetArrayLength(),
            "Span-only gen_ai.operation.name filter must not resurrect Claude Code log sessions.");

        var byRequestModel = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-60m","attributes":[{"key":"gen_ai.request.model","value":"claude-haiku-5-5"}]}""",
            context.CancellationToken);
        Assert.IsFalse(byRequestModel.IsError, byRequestModel.Content.GetRawText());
        Assert.AreEqual(0, byRequestModel.Content.GetProperty("sessions").GetArrayLength(),
            "Span-only gen_ai.request.model filter must not resurrect Claude Code log sessions.");

        foreach (var sessionId in new[] { EventNameSessionId, BodyOnlySessionId, AttrEventNameSessionId, OutsideWindowSessionId })
        {
            var getByOp = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
                $$"""{"session_id":"{{sessionId}}","attributes":[{"key":"gen_ai.operation.name","value":"chat"}]}""",
                context.CancellationToken);
            Assert.IsTrue(getByOp.IsError);
            Assert.AreEqual("not_found", getByOp.Content.GetProperty("code").GetString());

            var getByModel = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
                $$"""{"session_id":"{{sessionId}}","attributes":[{"key":"gen_ai.request.model","value":"claude-haiku-5-5"}]}""",
                context.CancellationToken);
            Assert.IsTrue(getByModel.IsError);
            Assert.AreEqual("not_found", getByModel.Content.GetProperty("code").GetString());
        }

        // Narrow window containing only a Claude Code session's span (while its api_request log sits earlier) must not resurrect it.
        var narrowWindow = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-2m"}""", context.CancellationToken);
        Assert.IsFalse(narrowWindow.IsError, narrowWindow.Content.GetRawText());
        Assert.AreEqual(0, narrowWindow.Content.GetProperty("sessions").GetArrayLength(),
            "A recent span of an older Claude Code log session must not resurrect it in a narrow window.");
    }

    [TestMethod]
    public async Task SessionsSearch_SpanOnlyAttributeFilter_ReturnsOnlyPureGenAiSessionWhenBothExist()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-5));
        const ulong Ms = 1_000_000UL;
        const string ClaudeSessionId = "00000000-0000-4000-8000-00000000cc21";
        const string PureGenAiConvId = "conv-pure-genai-021";

        await store.InsertLogsAsync(
        [
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                LogId = "cc-mixed-api-1",
                SessionId = ClaudeSessionId,
                TimeUnixNano = t0,
                ObservedTimeUnixNano = t0,
                SeverityNumber = 9,
                EventName = "api_request",
                Body = "\"claude_code.api_request\"",
                ServiceName = "claude-code",
                AttributesJson = """{"model":"claude-haiku-5-5","input_tokens":{"type":"int","value":"12"},"output_tokens":{"type":"int","value":"24"},"cost_usd_micros":{"type":"int","value":"888"}}""",
                ResourceJson = """{"service.name":"claude-code"}"""
            }
        ], context.CancellationToken);

        var claudeSpans = BuildTracePayload("claude-code",
            [
                MakeSpan(60.ToString("x32", CultureInfo.InvariantCulture), 60.ToString("x16", CultureInfo.InvariantCulture),
                    null, "claude_code.llm_request", 1, t0, t0 + 300 * Ms, 1, null,
                    [
                        OtlpData.Attribute("session.id", ClaudeSessionId),
                        OtlpData.Attribute("gen_ai.conversation.id", ClaudeSessionId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.request.model", "claude-haiku-5-5"),
                        OtlpData.Attribute("gen_ai.response.model", "claude-haiku-5-5"),
                        IntAttr("gen_ai.usage.input_tokens", 120),
                        IntAttr("gen_ai.usage.output_tokens", 24)
                    ])
            ]);
        await StorageTestData.SeedTraces(store, claudeSpans, context.CancellationToken);

        var genAiSpans = BuildTracePayload("agy",
            [
                MakeSpan(61.ToString("x32", CultureInfo.InvariantCulture), 61.ToString("x16", CultureInfo.InvariantCulture),
                    null, "chat claude-haiku-5-5", 3, t0 + 100 * Ms, t0 + 700 * Ms, 1, null,
                    [
                        OtlpData.Attribute("gen_ai.conversation.id", PureGenAiConvId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.request.model", "claude-haiku-5-5"),
                        OtlpData.Attribute("gen_ai.response.model", "claude-haiku-5-5"),
                        IntAttr("gen_ai.usage.input_tokens", 400),
                        IntAttr("gen_ai.usage.output_tokens", 120)
                    ])
            ]);
        await StorageTestData.SeedTraces(store, genAiSpans, context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        var byOperation = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-60m","attributes":[{"key":"gen_ai.operation.name","value":"chat"}]}""",
            context.CancellationToken);
        Assert.IsFalse(byOperation.IsError, byOperation.Content.GetRawText());
        var onlyByOp = Assert.ContainsSingle(byOperation.Content.GetProperty("sessions").EnumerateArray().ToArray());
        Assert.AreEqual(PureGenAiConvId, onlyByOp.GetProperty("session_id").GetString());
        Assert.AreEqual(400L, onlyByOp.GetProperty("input_tokens").GetInt64());
        Assert.AreEqual(120L, onlyByOp.GetProperty("output_tokens").GetInt64());

        var byRequestModel = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-60m","attributes":[{"key":"gen_ai.request.model","value":"claude-haiku-5-5"}]}""",
            context.CancellationToken);
        Assert.IsFalse(byRequestModel.IsError, byRequestModel.Content.GetRawText());
        var onlyByModel = Assert.ContainsSingle(byRequestModel.Content.GetProperty("sessions").EnumerateArray().ToArray());
        Assert.AreEqual(PureGenAiConvId, onlyByModel.GetProperty("session_id").GetString());

        // sessions_get agrees for both sessions under the same span-only filters.
        var pureGet = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
            $$"""{"session_id":"{{PureGenAiConvId}}","attributes":[{"key":"gen_ai.operation.name","value":"chat"}]}""",
            context.CancellationToken);
        Assert.IsFalse(pureGet.IsError, pureGet.Content.GetRawText());
        Assert.AreEqual(PureGenAiConvId, pureGet.Content.GetProperty("session").GetProperty("session_id").GetString());

        var claudeGet = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
            $$"""{"session_id":"{{ClaudeSessionId}}","attributes":[{"key":"gen_ai.operation.name","value":"chat"}]}""",
            context.CancellationToken);
        Assert.IsTrue(claudeGet.IsError);
        Assert.AreEqual("not_found", claudeGet.Content.GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task SessionsSearch_AndGet_NameTelemetrySourceAndUnobservedFields()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-5));
        const ulong Ms = 1_000_000UL;
        const string ClaudeId = "cc-source-001";
        const string EarlierClaudeId = "cc-source-earlier";
        const string GenAiId = "conv-source-genai";
        const string BareId = "bare-source-001";
        const string LogsOnlyClaudeId = "cc-source-logs-only";
        const string EarlierGenAiId = "conv-source-earlier";

        await store.InsertLogsAsync(
        [
            ClaudeApiRequest("src-api-1", ClaudeId, t0),
            // Its Claude Code event lies 50 minutes back, outside a 10-minute window; a hook log and a GenAI span
            // in the window still belong to a Claude Code session.
            ClaudeApiRequest("src-api-2", EarlierClaudeId, TestData.Nanos(s_now.AddMinutes(-50))),
            // Same, without any span: only the hook log below is in the window.
            ClaudeApiRequest("src-api-3", LogsOnlyClaudeId, TestData.Nanos(s_now.AddMinutes(-50)))
        ], context.CancellationToken);
        await StorageTestData.SeedLogs(store,
            OtlpData.Logs(t0 + 150 * Ms, body: "hook checked", service: "interoception", sessionId: LogsOnlyClaudeId),
            clock, context.CancellationToken);
        // A GenAI session whose spans lie 50 minutes back, with a hook log in the window.
        await StorageTestData.SeedLogs(store,
            OtlpData.Logs(t0 + 250 * Ms, body: "hook checked", service: "interoception", sessionId: EarlierGenAiId),
            clock, context.CancellationToken);
        await StorageTestData.SeedLogs(store,
            OtlpData.Logs(t0 + 100 * Ms, body: "hook checked", service: "interoception", sessionId: EarlierClaudeId),
            clock, context.CancellationToken);
        await StorageTestData.SeedLogs(store,
            OtlpData.Logs(t0 + 200 * Ms, body: "hook checked", service: "interoception", sessionId: BareId),
            clock, context.CancellationToken);

        var traceId = 70.ToString("x32", CultureInfo.InvariantCulture);
        await StorageTestData.SeedTraces(store, BuildTracePayload("agy",
            [
                MakeSpan(traceId, 71.ToString("x16", CultureInfo.InvariantCulture), null, "chat gemini-4-neon-b", 3,
                    t0 + 300 * Ms, t0 + 600 * Ms, 1, null,
                    [
                        OtlpData.Attribute("gen_ai.conversation.id", GenAiId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.response.model", "gemini-4-neon-b"),
                        IntAttr("gen_ai.usage.input_tokens", 40),
                        IntAttr("gen_ai.usage.output_tokens", 8)
                    ]),
                MakeSpan(traceId, 72.ToString("x16", CultureInfo.InvariantCulture), null, "chat claude-haiku-5-5", 3,
                    t0 + 300 * Ms, t0 + 600 * Ms, 1, null,
                    [
                        OtlpData.Attribute("gen_ai.conversation.id", EarlierClaudeId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.response.model", "claude-haiku-5-5"),
                        IntAttr("gen_ai.usage.input_tokens", 999)
                    ]),
                MakeSpan(traceId, 73.ToString("x16", CultureInfo.InvariantCulture), null, "chat gemini-4-neon-b", 3,
                    TestData.Nanos(s_now.AddMinutes(-50)), TestData.Nanos(s_now.AddMinutes(-49)), 1, null,
                    [
                        OtlpData.Attribute("gen_ai.conversation.id", EarlierGenAiId),
                        OtlpData.Attribute("gen_ai.operation.name", "chat"),
                        OtlpData.Attribute("gen_ai.response.model", "gemini-4-neon-b"),
                        IntAttr("gen_ai.usage.input_tokens", 5)
                    ])
            ]), context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        string[] genAiUnobserved = ["effort", "efforts", "cost_usd_micros", "command", "commits", "test_claims"];
        string[] bareUnobserved =
        [
            "model", "models", "effort", "efforts", "input_tokens", "output_tokens", "cache_read_tokens",
            "cache_creation_tokens", "cost_usd_micros", "tool_call_count", "tool_failure_count", "tool_calls",
            "command", "commits", "test_claims"
        ];
        var expected = new Dictionary<string, (string Source, string[] Unobserved)>(StringComparer.Ordinal)
        {
            [ClaudeId] = ("claude_code_logs", []),
            [EarlierClaudeId] = ("claude_code_logs", []),
            [LogsOnlyClaudeId] = ("claude_code_logs", []),
            [GenAiId] = ("genai_spans", genAiUnobserved),
            [EarlierGenAiId] = ("genai_spans", genAiUnobserved),
            [BareId] = ("bare_logs", bareUnobserved)
        };
        // In the 10-minute window only hook logs of the three earlier sessions remain: they keep the whole session's
        // source, but nothing read there observes a model, token, cost or tool field.
        var expectedInWindow = new Dictionary<string, (string Source, string[] Unobserved)>(expected, StringComparer.Ordinal)
        {
            [EarlierClaudeId] = ("claude_code_logs", bareUnobserved),
            [LogsOnlyClaudeId] = ("claude_code_logs", bareUnobserved),
            [EarlierGenAiId] = ("genai_spans", bareUnobserved)
        };

        var search = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-10m"}""", context.CancellationToken);
        Assert.IsFalse(search.IsError, search.Content.GetRawText());
        var rows = search.Content.GetProperty("sessions").EnumerateArray()
            .ToDictionary(static row => row.GetProperty("session_id").GetString()!, StringComparer.Ordinal);
        Assert.HasCount(expectedInWindow.Count, rows);
        foreach (var (id, (source, unobserved)) in expectedInWindow)
        {
            Assert.AreEqual(source, rows[id].GetProperty("telemetry_source").GetString(), id);
            Assert.AreSequenceEqual(unobserved, Names(rows[id].GetProperty("unobserved_fields")), id);
        }

        // A service filter that leaves only the hook logs does not change a session's source, and lists every field
        // the hook logs do not observe.
        var hooksOnly = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-10m","service":"interoception"}""", context.CancellationToken);
        Assert.IsFalse(hooksOnly.IsError, hooksOnly.Content.GetRawText());
        var hookRows = hooksOnly.Content.GetProperty("sessions").EnumerateArray()
            .ToDictionary(static row => row.GetProperty("session_id").GetString()!, StringComparer.Ordinal);
        Assert.AreSequenceEqual(
            [BareId, EarlierClaudeId, LogsOnlyClaudeId, EarlierGenAiId],
            hookRows.Keys.Order(StringComparer.Ordinal).ToArray());
        foreach (var (id, row) in hookRows)
        {
            Assert.AreEqual(expected[id].Source, row.GetProperty("telemetry_source").GetString(), id);
            Assert.AreSequenceEqual(bareUnobserved, Names(row.GetProperty("unobserved_fields")), id);
        }

        // A filter that keeps the session's own GenAI spans keeps the set its source does not observe.
        var spansKept = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            $$"""{"since":"-10m","service":"agy","session_id":"{{GenAiId}}"}""", context.CancellationToken);
        Assert.IsFalse(spansKept.IsError, spansKept.Content.GetRawText());
        Assert.AreSequenceEqual(genAiUnobserved, Names(Assert.ContainsSingle(
            spansKept.Content.GetProperty("sessions").EnumerateArray().ToArray()).GetProperty("unobserved_fields")));

        // The out-of-window Claude Code session keeps its GenAI span out: no double count under a Claude Code label.
        Assert.AreEqual(0L, rows[EarlierClaudeId].GetProperty("input_tokens").GetInt64());
        Assert.AreEqual(777L, rows[ClaudeId].GetProperty("cost_usd_micros").GetInt64());

        foreach (var (id, (source, unobserved)) in expected)
        {
            var get = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
                $$"""{"session_id":"{{id}}"}""", context.CancellationToken);
            Assert.IsFalse(get.IsError, get.Content.GetRawText());
            var detail = get.Content.GetProperty("session");
            Assert.AreEqual(source, detail.GetProperty("telemetry_source").GetString(), id);
            Assert.AreSequenceEqual(unobserved, Names(detail.GetProperty("unobserved_fields")), id);
        }

        // A projection returns exactly the requested members, the new ones included.
        var projected = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            $$"""{"since":"-10m","session_id":"{{GenAiId}}","fields":["telemetry_source","unobserved_fields"]}""",
            context.CancellationToken);
        Assert.IsFalse(projected.IsError, projected.Content.GetRawText());
        var only = Assert.ContainsSingle(projected.Content.GetProperty("sessions").EnumerateArray().ToArray());
        Assert.AreSequenceEqual(["telemetry_source", "unobserved_fields"],
            only.EnumerateObject().Select(static p => p.Name).ToArray());
        Assert.AreEqual("genai_spans", only.GetProperty("telemetry_source").GetString());

        static string[] Names(JsonElement array) =>
            array.EnumerateArray().Select(static e => e.GetString()!).ToArray();
    }

    [TestMethod]
    public async Task SessionsSearch_AndGet_BashResultsWithoutToolDetails_ListCommandsCommitsAndTestClaimsUnobserved()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-5));
        const ulong Ms = 1_000_000UL;
        const string WithoutDetailsId = "cc-details-off";
        const string WithDetailsId = "cc-details-on";
        const string NoBashId = "cc-details-no-bash";

        // Claude Code sends tool_parameters (full_command, git_commit_id) only with OTEL_LOG_TOOL_DETAILS=1.
        await store.InsertLogsAsync(
        [
            ClaudeApiRequest("det-api-1", WithoutDetailsId, t0),
            ClaudeToolResult("det-tool-1", WithoutDetailsId, t0 + 10 * Ms, "Bash", null),
            ClaudeToolResult("det-tool-2", WithoutDetailsId, t0 + 20 * Ms, "Read", null),
            ClaudeApiRequest("det-api-2", WithDetailsId, t0),
            ClaudeToolResult("det-tool-3", WithDetailsId, t0 + 10 * Ms, "Bash", """{"full_command":"ls -la"}"""),
            ClaudeToolResult("det-tool-4", WithDetailsId, t0 + 20 * Ms, "Bash", null),
            ClaudeApiRequest("det-api-3", NoBashId, t0),
            ClaudeToolResult("det-tool-5", NoBashId, t0 + 10 * Ms, "Read", null)
        ], context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        string[] toolDetails = ["command", "commits", "test_claims"];
        var expected = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            [WithoutDetailsId] = toolDetails,
            [WithDetailsId] = [],
            [NoBashId] = []
        };

        var search = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-10m"}""", context.CancellationToken);
        Assert.IsFalse(search.IsError, search.Content.GetRawText());
        var rows = search.Content.GetProperty("sessions").EnumerateArray()
            .ToDictionary(static row => row.GetProperty("session_id").GetString()!, StringComparer.Ordinal);
        Assert.HasCount(expected.Count, rows);
        foreach (var (id, unobserved) in expected)
        {
            Assert.AreEqual("claude_code_logs", rows[id].GetProperty("telemetry_source").GetString(), id);
            Assert.AreSequenceEqual(unobserved, Names(rows[id].GetProperty("unobserved_fields")), id);

            var get = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
                $$"""{"session_id":"{{id}}"}""", context.CancellationToken);
            Assert.IsFalse(get.IsError, get.Content.GetRawText());
            var detail = get.Content.GetProperty("session");
            Assert.AreEqual("claude_code_logs", detail.GetProperty("telemetry_source").GetString(), id);
            Assert.AreSequenceEqual(unobserved, Names(detail.GetProperty("unobserved_fields")), id);
        }

        var withDetails = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
            $$"""{"session_id":"{{WithDetailsId}}","fields":["tool_calls"]}""", context.CancellationToken);
        Assert.AreEqual("ls -la", Assert.ContainsSingle(withDetails.Content.GetProperty("session").GetProperty("tool_calls")
            .EnumerateArray().Where(static call => call.TryGetProperty("command", out _)).ToArray()).GetProperty("command").GetString());

        static string[] Names(JsonElement array) =>
            array.EnumerateArray().Select(static e => e.GetString()!).ToArray();
    }

    [TestMethod]
    public async Task SessionsGet_AndTracesGet_FilterExcludesAnExistingId_NotFoundNamesTheFilter()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-5));
        const string HookSessionId = "bare-filtered-001";
        const string Unknown = "bare-unknown-001";
        var traceId = 90.ToString("x32", CultureInfo.InvariantCulture);
        await StorageTestData.SeedLogs(store,
            OtlpData.Logs(t0, body: "hook checked", service: "interoception", sessionId: HookSessionId),
            clock, context.CancellationToken);
        await StorageTestData.SeedTraces(store, BuildTracePayload("agy",
            [
                MakeSpan(traceId, 90.ToString("x16", CultureInfo.InvariantCulture), null, "chat gemini-4-neon-b", 3,
                    t0, t0 + 1_000_000UL, 1, null, [OtlpData.Attribute("gen_ai.operation.name", "chat")])
            ]), context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        const string Attribute = """[{"key":"env","value":"prod"}]""";
        foreach (var (tool, arguments, field, resourceType, message) in new[]
                 {
                     ("sessions_get", $$"""{"session_id":"{{HookSessionId}}","service":"agy"}""", "session_id", "session",
                         $"No retained session_id matches {HookSessionId} under service=agy; retry without service."),
                     ("sessions_get", $$"""{"session_id":"{{HookSessionId}}","attributes":{{Attribute}}}""", "session_id",
                         "session",
                         $"No retained session_id matches {HookSessionId} under the attributes filter; retry without attributes."),
                     ("sessions_get", $$"""{"session_id":"{{HookSessionId}}","service":"agy","attributes":{{Attribute}}}""",
                         "session_id", "session",
                         $"No retained session_id matches {HookSessionId} under service=agy and the attributes filter; retry without service and attributes."),
                     ("sessions_get", $$"""{"session_id":"{{Unknown}}","service":"agy"}""", "session_id", "session",
                         $"No retained session_id matches {Unknown} in this project."),
                     ("traces_get", $$"""{"trace_id":"{{traceId}}","service":"interoception"}""", "trace_id", "trace",
                         $"No retained trace_id matches {traceId} under service=interoception; retry without service."),
                     ("traces_get", $$"""{"trace_id":"{{traceId}}","session_id":"{{HookSessionId}}"}""", "trace_id", "trace",
                         $"No retained trace_id matches {traceId} under session_id={HookSessionId}; retry without session_id."),
                     ("traces_get", $$"""{"trace_id":"{{traceId}}","attributes":[{"key":"session.id","value":"{{HookSessionId}}"}]}""",
                         "trace_id", "trace",
                         $"No retained trace_id matches {traceId} under the attributes filter; retry without attributes."),
                     ("traces_get",
                         $$"""{"trace_id":"{{traceId}}","session_id":"{{HookSessionId}}","attributes":[{"key":"session.id","value":"other"}]}""",
                         "trace_id", "trace",
                         $"No retained trace_id matches {traceId} under session_id={HookSessionId} and the attributes filter; retry without session_id and attributes.")
                 })
        {
            var refusal = await ToolOracle.AnswerAsync(store, tool, snapshot, arguments, context.CancellationToken);
            Assert.IsTrue(refusal.IsError, arguments);
            Assert.AreEqual("not_found", refusal.Content.GetProperty("code").GetString(), arguments);
            Assert.AreEqual(field, refusal.Content.GetProperty("field").GetString(), arguments);
            Assert.AreEqual(resourceType, refusal.Content.GetProperty("resource_type").GetString(), arguments);
            Assert.AreEqual(message, refusal.Content.GetProperty("message").GetString(), arguments);
            Assert.IsNull(ContractJson.Validate("Common.ToolError", refusal.Content), arguments);
        }
    }

    [TestMethod]
    public async Task SessionsSearch_LaggingServiceWatermark_KeepsWholeSessionTelemetrySourceParityWithSessionsGet()
    {
        var clock = new FakeTimeProvider(s_now.AddMinutes(-5));
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        const string ClaudeLagId = "cc-lag-watermark-001";
        const string GenAiLagId = "genai-lag-watermark-001";
        var hookTime = TestData.Nanos(s_now.AddMinutes(-6));

        // heavy writes hook logs at -6m while clock is -5m, so heavy's logs watermark stops at -5m.
        await StorageTestData.SeedLogs(store,
            OtlpData.Logs(hookTime, body: "heavy hook cc", service: "heavy", sessionId: ClaudeLagId),
            clock, context.CancellationToken);
        await StorageTestData.SeedLogs(store,
            OtlpData.Logs(hookTime, body: "heavy hook genai", service: "heavy", sessionId: GenAiLagId),
            clock, context.CancellationToken);

        // Advance clock to now: claude-code and agy emit their structured events at -2m (after heavy's -5m watermark).
        clock.Advance(TimeSpan.FromMinutes(5));
        var laterTime = TestData.Nanos(s_now.AddMinutes(-2));
        await store.InsertLogsAsync([ClaudeApiRequest("lag-api-1", ClaudeLagId, laterTime)],
            context.CancellationToken);
        await StorageTestData.SeedLogs(store,
            OtlpData.Logs(laterTime, body: "cc keepalive", service: "claude-code", sessionId: ClaudeLagId),
            clock, context.CancellationToken);
        await StorageTestData.SeedTraces(store, BuildTracePayload("agy",
        [
            MakeSpan(95.ToString("x32", CultureInfo.InvariantCulture), 95.ToString("x16", CultureInfo.InvariantCulture),
                null, "chat gemini-4-neon", 3, laterTime, laterTime + 1_000_000UL, 1, null,
                [
                    OtlpData.Attribute("gen_ai.operation.name", "chat"),
                    OtlpData.Attribute("gen_ai.conversation.id", GenAiLagId),
                    OtlpData.Attribute("gen_ai.response.model", "gemini-4-neon")
                ])
        ]), context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        var heavySearch = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            """{"since":"-15m","service":"heavy"}""", context.CancellationToken);
        Assert.IsFalse(heavySearch.IsError, heavySearch.Content.GetRawText());
        var rows = heavySearch.Content.GetProperty("sessions").EnumerateArray()
            .ToDictionary(static row => row.GetProperty("session_id").GetString()!, StringComparer.Ordinal);
        Assert.HasCount(2, rows);
        Assert.AreEqual("claude_code_logs", rows[ClaudeLagId].GetProperty("telemetry_source").GetString());
        Assert.AreEqual("genai_spans", rows[GenAiLagId].GetProperty("telemetry_source").GetString());

        // Both rows keep whole-session source parity with unfiltered sessions_get, while marking all 15 fields unobserved.
        foreach (var (id, expectedSource) in new[] { (ClaudeLagId, "claude_code_logs"), (GenAiLagId, "genai_spans") })
        {
            Assert.HasCount(15, rows[id].GetProperty("unobserved_fields").EnumerateArray().ToArray(), id);
            var detail = await ToolOracle.AnswerAsync(store, "sessions_get", snapshot,
                $$"""{"session_id":"{{id}}"}""", context.CancellationToken);
            Assert.IsFalse(detail.IsError, detail.Content.GetRawText());
            Assert.AreEqual(expectedSource,
                detail.Content.GetProperty("session").GetProperty("telemetry_source").GetString(), id);
        }
    }

    private static LogStorageRow ClaudeToolResult(string logId, string sessionId, ulong time, string toolName,
        string? toolParameters)
    {
        var attributes = new JsonObject
        {
            ["tool_use_id"] = "toolu_" + logId,
            ["tool_name"] = toolName,
            ["success"] = "true",
            ["duration_ms"] = "5"
        };
        if (toolParameters is not null)
            attributes["tool_parameters"] = toolParameters;
        return new LogStorageRow
        {
            ProjectId = ProjectScope.DefaultProjectId,
            LogId = logId,
            SessionId = sessionId,
            TimeUnixNano = time,
            ObservedTimeUnixNano = time,
            SeverityNumber = 9,
            EventName = "tool_result",
            Body = "\"claude_code.tool_result\"",
            ServiceName = "claude-code",
            AttributesJson = attributes.ToJsonString(),
            ResourceJson = """{"service.name":"claude-code"}"""
        };
    }

    private static LogStorageRow ClaudeApiRequest(string logId, string sessionId, ulong time) => new()
    {
        ProjectId = ProjectScope.DefaultProjectId,
        LogId = logId,
        SessionId = sessionId,
        TimeUnixNano = time,
        ObservedTimeUnixNano = time,
        SeverityNumber = 9,
        EventName = "api_request",
        Body = "\"claude_code.api_request\"",
        ServiceName = "claude-code",
        AttributesJson = """{"model":"claude-haiku-5-5","effort":"medium","input_tokens":{"type":"int","value":"10"},"output_tokens":{"type":"int","value":"20"},"cost_usd_micros":{"type":"int","value":"777"}}""",
        ResourceJson = """{"service.name":"claude-code"}"""
    };

    private static JsonObject IntAttr(string key, long value) => new()
    {
        ["key"] = key,
        ["value"] = new JsonObject { ["intValue"] = value.ToString(CultureInfo.InvariantCulture) }
    };

    private static JsonObject MakeSpan(
        string traceId,
        string spanId,
        string? parentSpanId,
        string name,
        int kind,
        ulong startNano,
        ulong endNano,
        int statusCode,
        string? statusMessage,
        JsonObject[] attributes)
    {
        var status = new JsonObject { ["code"] = statusCode };
        if (statusMessage is not null) status["message"] = statusMessage;
        var span = new JsonObject
        {
            ["traceId"] = traceId,
            ["spanId"] = spanId,
            ["name"] = name,
            ["kind"] = kind,
            ["startTimeUnixNano"] = startNano.ToString(CultureInfo.InvariantCulture),
            ["endTimeUnixNano"] = endNano.ToString(CultureInfo.InvariantCulture),
            ["status"] = status,
            ["attributes"] = new JsonArray(attributes.Select(static a => (JsonNode)a).ToArray())
        };
        if (parentSpanId is not null) span["parentSpanId"] = parentSpanId;
        return span;
    }

    private static string BuildTracePayload(
        string service,
        JsonObject[] spans,
        JsonObject[]? extraResourceAttributes = null)
    {
        var resourceAttrs = new JsonArray(
            OtlpData.Attribute("nami.project.id", ProjectScope.DefaultProjectId),
            OtlpData.Attribute("service.name", service));
        if (extraResourceAttributes is not null)
        {
            foreach (var attr in extraResourceAttributes)
                resourceAttrs.Add((JsonNode)attr);
        }

        return new JsonObject
        {
            ["resourceSpans"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject { ["attributes"] = resourceAttrs },
                ["scopeSpans"] = new JsonArray(new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = "genai-tests" },
                    ["spans"] = new JsonArray(spans.Select(static s => (JsonNode)s).ToArray())
                })
            })
        }.ToJsonString();
    }
}
