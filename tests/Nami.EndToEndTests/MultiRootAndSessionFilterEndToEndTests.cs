using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Nami.Tests.Infrastructure;

namespace Nami.EndToEndTests;

/// <summary>
///     Verifies MCP headline disclosure for multi-root traces (<c>root_count</c>) and <c>session_id</c> filtering of
///     GenAI conversation sessions over the published native engine and TypeScript MCP host.
/// </summary>
[TestClass]
public sealed class MultiRootAndSessionFilterEndToEndTests(TestContext context)
{
    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task MultiRootTraceAndGenAiSessionIdFilter_SurfaceClearlyOverMcpHost()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);

        var now = TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-10));
        const ulong Millisecond = 1_000_000UL;
        const string ConvId = "e2e-conv-f4-001";
        var multiTraceId = 401.ToString("x32", CultureInfo.InvariantCulture);

        var tracePayload = new JsonObject
        {
            ["resourceSpans"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject
                {
                    ["attributes"] = new JsonArray(OtlpData.Attribute("service.name", "agy"))
                },
                ["scopeSpans"] = new JsonArray(new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = "agy.test" },
                    ["spans"] = new JsonArray(
                        SpanNode(multiTraceId, 1.ToString("x16", CultureInfo.InvariantCulture),
                            "step CORTEX_STEP_TYPE_GIT_COMMIT", now, now + 5 * Millisecond, ConvId),
                        SpanNode(multiTraceId, 2.ToString("x16", CultureInfo.InvariantCulture),
                            "step CORTEX_STEP_TYPE_GIT_COMMIT", now + 2000 * Millisecond, now + 2005 * Millisecond, ConvId),
                        SpanNode(multiTraceId, 3.ToString("x16", CultureInfo.InvariantCulture),
                            "step CORTEX_STEP_TYPE_GIT_COMMIT", now + 4000 * Millisecond, now + 4005 * Millisecond, ConvId))
                })
            })
        };
        using (var resp = await host.SendJsonAsync("traces", tracePayload.ToJsonString(), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        // traces_slowest pivots by gen_ai.conversation.id via session_id and prints root_count=3 in the headline.
        var slowest = await host.CallAsync("traces_slowest",
            $$"""{"service":"agy","session_id":"{{ConvId}}","since":"-1h"}""", context.CancellationToken);
        var slowestHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(slowest.Content[0]).Text;
        Assert.AreNotEqual(true, slowest.IsError, slowestHeadline);
        Assert.Contains("root_count=3", slowestHeadline);

        var slowestJson = JsonDocument.Parse(Assert.IsExactInstanceOfType<TextContentBlock>(slowest.Content[1]).Text);
        var row = Assert.ContainsSingle(slowestJson.RootElement.GetProperty("traces").EnumerateArray().ToArray());
        Assert.AreEqual(multiTraceId, row.GetProperty("trace_id").GetString());
        Assert.AreEqual(3L, row.GetProperty("root_count").GetInt64());

        // traces_get announces multiple roots in its headline and preserves root_count in JSON.
        var traceGet = await host.CallAsync("traces_get",
            $$"""{"trace_id":"{{multiTraceId}}","session_id":"{{ConvId}}"}""", context.CancellationToken);
        var getHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(traceGet.Content[0]).Text;
        Assert.AreNotEqual(true, traceGet.IsError, getHeadline);
        Assert.Contains("multiple roots (3 parentless spans share this trace_id);", getHeadline);

        // instrumentation_status matches the GenAI conversation via session_id.
        var instr = await host.CallAsync("instrumentation_status",
            $$"""{"service":"agy","session_id":"{{ConvId}}","since":"-1h"}""", context.CancellationToken);
        var instrHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(instr.Content[0]).Text;
        Assert.AreNotEqual(true, instr.IsError, instrHeadline);
        Assert.Contains("1 observed scope", instrHeadline);
        Assert.Contains("traces=active", instrHeadline);
    }

    private static JsonObject SpanNode(string traceId, string spanId, string name, ulong startNano, ulong endNano,
        string convId) =>
        new()
        {
            ["traceId"] = traceId,
            ["spanId"] = spanId,
            ["name"] = name,
            ["kind"] = 1,
            ["startTimeUnixNano"] = startNano.ToString(CultureInfo.InvariantCulture),
            ["endTimeUnixNano"] = endNano.ToString(CultureInfo.InvariantCulture),
            ["status"] = new JsonObject { ["code"] = 1 },
            ["attributes"] = new JsonArray(
                OtlpData.Attribute("gen_ai.operation.name", "invoke_agent"),
                OtlpData.Attribute("gen_ai.conversation.id", convId))
        };
}
