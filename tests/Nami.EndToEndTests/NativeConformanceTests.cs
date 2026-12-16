using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Nami.Api.Contracts;
using Nami.Tests.Infrastructure;

namespace Nami.EndToEndTests;

[TestClass]
[TestCategory("EndToEnd")]
public sealed class NativeConformanceTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task NativeHost_OtlpAndStdio_PreservesAllToolsAndSnapshotsAcrossRestart()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        string snapshotId;
        string stableResult;
        await using (var host = await McpHarness.StartAsync(TestData.HostBinary, true, directory,
                         context.CancellationToken))
        {
            var nanos = TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-3));
            foreach (var signal in new[] { "traces", "logs", "metrics" })
            {
                var json = signal switch
                {
                    "traces" => OtlpData.Traces(nanos),
                    "logs" => OtlpData.Logs(nanos, sessionId: "session-native-1"),
                    _ => OtlpData.Metrics(nanos)
                };
                using var response = await host.SendJsonAsync(signal, json, context.CancellationToken);
                Assert.IsTrue(response.IsSuccessStatusCode, $"OTLP {signal}: {response.StatusCode}");
            }

            var tools = await host.Client.ListToolsAsync(cancellationToken: context.CancellationToken);
            Assert.HasCount(ContractTypes.Tools.Count, tools);
            foreach (var tool in tools)
            {
                var input = tool.Name switch
                {
                    "traces_get" => new JsonObject { ["trace_id"] = 1.ToString("x32", CultureInfo.InvariantCulture) }
                        .ToJsonString(),
                    "logs_search" => "{\"query\":\"order\"}",
                    "sessions_get" => "{\"session_id\":\"session-native-1\"}",
                    "instrumentation_status" => "{\"service\":\"checkout\"}",
                    _ => "{}"
                };
                var result = await host.CallAsync(tool.Name, input, context.CancellationToken);
                Assert.AreNotEqual(true, result.IsError, tool.Name);
                var content = Structured(result);
                Assert.IsTrue(content.TryGetProperty("freshness", out var freshness), tool.Name);
                Assert.IsTrue(freshness.GetProperty("complete").GetBoolean(), tool.Name);
                Assert.HasCount(2, result.Content);
                using var textContent =
                    JsonDocument.Parse(Assert.IsExactInstanceOfType<TextContentBlock>(result.Content[1]).Text);
                Assert.IsTrue(JsonElement.DeepEquals(content, textContent.RootElement),
                    "Text and structuredContent must contain exactly the same JSON value.");
                switch (tool.Name)
                {
                    case "traces_get": Assert.AreEqual(1, content.GetProperty("trace").GetProperty("span_count").GetInt32()); break;
                    case "logs_search": Assert.AreEqual(1, content.GetProperty("records").GetArrayLength()); break;
                    case "conventions_check": Assert.AreEqual(2, content.GetProperty("specifications").GetArrayLength()); break;
                    case "sessions_search": Assert.AreEqual(1, content.GetProperty("sessions").GetArrayLength()); break;
                    case "sessions_get": Assert.AreEqual("session-native-1", content.GetProperty("session").GetProperty("session_id").GetString()); break;
                    case "instrumentation_status": Assert.AreEqual("checkout", content.GetProperty("coverage").GetProperty("service").GetString()); break;
                }
            }

            var first = Structured(await host.CallAsync("logs_search", "{\"query\":\"order\"}",
                context.CancellationToken));
            snapshotId = first.GetProperty("snapshot_id").GetString() ??
                         throw new InvalidOperationException("Snapshot ID absent");
            stableResult = first.GetRawText();
            var replay = Structured(await host.CallAsync("logs_search", Replay(snapshotId), context.CancellationToken));
            Assert.AreEqual(stableResult, replay.GetRawText());
        }

        await using var restarted =
            await McpHarness.StartAsync(TestData.HostBinary, true, directory, context.CancellationToken);
        var persisted = await restarted.CallAsync("logs_search", Replay(snapshotId), context.CancellationToken);
        Assert.AreNotEqual(true, persisted.IsError);
        Assert.AreEqual(stableResult, Structured(persisted).GetRawText());
    }

    [TestMethod]
    public async Task NativeHost_ResourceEntityIdentity_RoundTripsTheReference()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host =
            await McpHarness.StartAsync(TestData.HostBinary, true, directory, context.CancellationToken);
        var payload = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-3))))!;
        payload["resourceSpans"]![0]!["resource"]!["entityRefs"] = new JsonArray(new JsonObject
        {
            ["type"] = "service",
            ["idKeys"] = new JsonArray("service.name")
        });
        using var response = await host.SendJsonAsync("traces", payload.ToJsonString(), context.CancellationToken);
        Assert.IsTrue(response.IsSuccessStatusCode,
            await response.Content.ReadAsStringAsync(context.CancellationToken));
        var result = Structured(await host.CallAsync("traces_get",
            "{\"trace_id\":\"00000000000000000000000000000001\"}", context.CancellationToken));
        var references = result.GetProperty("trace").GetProperty("root_span").GetProperty("resource")
            .GetProperty("entity_refs");
        Assert.AreEqual(1, references.GetArrayLength());
        Assert.AreEqual("service", references[0].GetProperty("type").GetString());
        Assert.AreEqual("service.name", references[0].GetProperty("id_keys")[0].GetString());
    }

    private static string Replay(string id)
    {
        return new JsonObject { ["query"] = "order", ["snapshot_id"] = id }.ToJsonString();
    }

    private static JsonElement Structured(CallToolResult result)
    {
        return (object?)result.StructuredContent is JsonElement content
            ? content
            : throw new InvalidOperationException("Missing structured result");
    }
}
