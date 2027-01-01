using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Engine;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using static Nami.EndToEndTests.ToolAnswers;

namespace Nami.EndToEndTests;

[TestClass]
[TestCategory("EndToEnd")]
public sealed class HostTransportTests(TestContext context)
{
    private static readonly string[] s_toolNames =
        ["changes_recent", "conventions_check", "errors_recent", "instrumentation_status", "interfaces_status", "logs_search", "sessions_get", "sessions_search", "sources_status", "traces_get", "traces_slowest"];

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Startup_EngineCannotStart_ReportsExitAndDiagnosticsWithoutWaitingForHealthTimeout()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        var missingEngine = Path.Combine(directory, "missing-engine");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
        {
            await using var host = await McpHarness.StartAsync(missingEngine, false, directory, deadline.Token)
                .WaitAsync(deadline.Token);
        });
        Assert.StartsWith("Nami exited (", failure.Message);
        Assert.Contains(missingEngine, failure.Message);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    [DataRow("json", "traces", ArgumentsDisplayName = "Traces HTTP JSON")]
    [DataRow("protobuf", "traces", ArgumentsDisplayName = "Traces HTTP protobuf")]
    [DataRow("grpc", "traces", ArgumentsDisplayName = "Traces gRPC")]
    [DataRow("json", "logs", ArgumentsDisplayName = "Logs HTTP JSON")]
    [DataRow("protobuf", "logs", ArgumentsDisplayName = "Logs HTTP protobuf")]
    [DataRow("grpc", "logs", ArgumentsDisplayName = "Logs gRPC")]
    [DataRow("json", "metrics", ArgumentsDisplayName = "Metrics HTTP JSON")]
    [DataRow("protobuf", "metrics", ArgumentsDisplayName = "Metrics HTTP protobuf")]
    [DataRow("grpc", "metrics", ArgumentsDisplayName = "Metrics gRPC")]
    public async Task Ingest_ThreeTransports_SameRows(string transport, string signal)
    {
        var dir = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using (var host = await McpHarness.StartAsync(TestData.HostBinary, false, dir, context.CancellationToken))
        {
            var time = TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-2));
            var payload = signal switch
            {
                "traces" => OtlpData.Traces(time),
                "logs" => OtlpData.Logs(time),
                _ => OtlpData.Metrics(time)
            };
            switch (transport)
            {
                case "json":
                    {
                        using var response = await host.SendJsonAsync(signal, payload, context.CancellationToken);
                        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    }
                    break;
                case "protobuf":
                    {
                        IMessage request = signal switch
                        {
                            "traces" => TestData.ParseTraces(payload),
                            "logs" => ExportLogsServiceRequest.Parser.ParseJson(TestData.ProtobufJson(payload)),
                            _ => ExportMetricsServiceRequest.Parser.ParseJson(payload)
                        };
                        using var content = new ByteArrayContent(request.ToByteArray());
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                        using var response = await host.Http.PostAsync($"http://127.0.0.1:{host.OtlpPort}/v1/{signal}", content,
                            context.CancellationToken);
                        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    }
                    break;
                default:
                    {
                        using var channel = GrpcChannel.ForAddress($"http://127.0.0.1:{host.GrpcPort}");
                        switch (signal)
                        {
                            case "traces":
                                {
                                    await ExportGrpc(channel, "TraceService", TestData.ParseTraces(payload),
                                        ExportTraceServiceResponse.Parser, context.CancellationToken);
                                }
                                break;
                            case "logs":
                                {
                                    await ExportGrpc(channel, "LogsService",
                                        ExportLogsServiceRequest.Parser.ParseJson(TestData.ProtobufJson(payload)),
                                        ExportLogsServiceResponse.Parser, context.CancellationToken);
                                }
                                break;
                            default:
                                {
                                    await ExportGrpc(channel, "MetricsService", ExportMetricsServiceRequest.Parser.ParseJson(payload),
                                        ExportMetricsServiceResponse.Parser, context.CancellationToken);
                                }
                                break;
                        }
                    }
                    break;
            }

            var result = await host.CallAsync("sources_status", "{}", context.CancellationToken);
            Assert.AreNotEqual(true, result.IsError);
            var service = Content(result).GetProperty("services").EnumerateArray()
                .Single(static r => r.GetProperty("service").GetString() == "checkout");
            var status = service.GetProperty("signals").EnumerateArray()
                .Single(r => r.GetProperty("signal").GetString() == signal);
            Assert.AreEqual("active", status.GetProperty("kind").GetString());
        }

        await using var store = new DuckDbStore(Path.Combine(dir, "nami.duckdb"));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        switch (signal)
        {
            case "traces":
                {
                    Assert.HasCount(1, snapshot.Spans);
                    Assert.AreEqual("GET /orders", snapshot.Spans[0].Name);
                }
                break;
            case "logs":
                {
                    Assert.HasCount(1, snapshot.Logs);
                    Assert.Contains("order accepted", snapshot.Logs[0].Body!);
                }
                break;
            default:
                {
                    Assert.HasCount(1, snapshot.Metrics);
                    Assert.AreEqual("http.server.active_requests", snapshot.Metrics[0].MetricName);
                    var points = await store.ListMetricPointsAsync(
                        "default", snapshot.Metrics[0].MetricName, snapshot.Metrics[0].SeriesId,
                        10, context.CancellationToken);
                    using var data = JsonDocument.Parse(Assert.ContainsSingle(points).DataJson);
                    Assert.AreEqual("1", data.RootElement.GetProperty("value").GetProperty("value").GetString());
                }
                break;
        }
    }

    private static async Task ExportGrpc<TRequest, TResponse>(GrpcChannel channel, string service, TRequest request,
        MessageParser<TResponse> parser, CancellationToken cancellationToken)
        where TRequest : class, IMessage<TRequest> where TResponse : class, IMessage<TResponse>
    {
        var signal = service switch { "TraceService" => "trace", "LogsService" => "logs", _ => "metrics" };
        var method = new Method<TRequest, TResponse>(MethodType.Unary,
            $"opentelemetry.proto.collector.{signal}.v1.{service}", "Export",
            Marshallers.Create<TRequest>(static r => r.ToByteArray(),
                bytes => (TRequest)request.Descriptor.Parser.ParseFrom(bytes)),
            Marshallers.Create<TResponse>(static r => r.ToByteArray(), parser.ParseFrom));
        using var call = channel.CreateCallInvoker()
            .AsyncUnaryCall(method, null, new CallOptions(cancellationToken: cancellationToken), request);
        var response = await call.ResponseAsync;
        Assert.IsNotNull(response);
    }

    public static IEnumerable<TestDataRow<(string Tool, string Transport)>> ToolTransportCases()
    {
        var tools = Directory
            .GetFiles(Path.Combine(ProcessRunner.RepositoryRoot, "contracts/json-schema"), "*.input.json")
            .Select(static path => Path.GetFileName(path)[..^".input.json".Length]).Order(StringComparer.Ordinal)
            .ToArray();
        if (!tools.SequenceEqual(s_toolNames)) throw new InvalidOperationException("The generated tool schemas are not those of s_toolNames.");
        foreach (var tool in tools)
            foreach (var transport in new[] { "json", "protobuf", "grpc" })
            {
                yield return new TestDataRow<(string Tool, string Transport)>((tool, transport))
                { ArgumentsDisplayName = tool + " via " + transport };
            }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    [DynamicData(nameof(ToolTransportCases))]
    public async Task EveryTool_ThreeOtlpTransports_ReturnsTypedEvidence(string tool, string transport)
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);
        var time = TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-3));
        var traces = JsonNode.Parse(OtlpData.Traces(time, error: true, exceptionEvent: true))!;
        traces["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray()
            .Add((JsonNode)OtlpData.Attribute("service.version", "1.0.0"));
        var logs = OtlpData.Logs(time, exception: true, trace: 1.ToString("x32", CultureInfo.InvariantCulture),
            span: 1.ToString("x16", CultureInfo.InvariantCulture), sessionId: "session-e2e-1");
        var metrics = OtlpData.Metrics(time);
        foreach (var signal in new[] { "traces", "logs", "metrics" })
        {
            var payload = signal switch { "traces" => traces.ToJsonString(), "logs" => logs, _ => metrics };
            switch (transport)
            {
                case "json":
                    {
                        using var response = await host.SendJsonAsync(signal, payload, context.CancellationToken);
                        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    }
                    break;
                case "protobuf":
                    {
                        IMessage request = signal switch
                        {
                            "traces" => TestData.ParseTraces(payload),
                            "logs" => ExportLogsServiceRequest.Parser.ParseJson(TestData.ProtobufJson(payload)),
                            _ => ExportMetricsServiceRequest.Parser.ParseJson(payload)
                        };
                        using var content = new ByteArrayContent(request.ToByteArray());
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                        using var response = await host.Http.PostAsync($"http://127.0.0.1:{host.OtlpPort}/v1/{signal}", content,
                            context.CancellationToken);
                        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    }
                    break;
                default:
                    {
                        using var channel = GrpcChannel.ForAddress($"http://127.0.0.1:{host.GrpcPort}");
                        switch (signal)
                        {
                            case "traces":
                                {
                                    await ExportGrpc(channel, "TraceService", TestData.ParseTraces(payload),
                                        ExportTraceServiceResponse.Parser, context.CancellationToken);
                                }
                                break;
                            case "logs":
                                {
                                    await ExportGrpc(channel, "LogsService",
                                        ExportLogsServiceRequest.Parser.ParseJson(TestData.ProtobufJson(payload)),
                                        ExportLogsServiceResponse.Parser, context.CancellationToken);
                                }
                                break;
                            default:
                                {
                                    await ExportGrpc(channel, "MetricsService", ExportMetricsServiceRequest.Parser.ParseJson(payload),
                                        ExportMetricsServiceResponse.Parser, context.CancellationToken);
                                }
                                break;
                        }
                    }
                    break;
            }
        }

        var args = tool switch
        {
            "traces_get" => "{\"trace_id\":\"" + 1.ToString("x32", CultureInfo.InvariantCulture) + "\"}",
            "logs_search" => "{\"query\":\"order\"}",
            "sessions_get" => "{\"session_id\":\"session-e2e-1\"}",
            "conventions_check" => "{\"names\":[\"gen_ai.system\"]}",
            "instrumentation_status" => "{\"service\":\"checkout\"}",
            _ => "{}"
        };
        var result = await host.CallAsync(tool, args, context.CancellationToken);
        Assert.AreNotEqual(true, result.IsError);
        var value = Content(result);
        Assert.IsNull(ContractJson.Validate(ContractTypes.Analysis(tool).Output, value));
        if (tool == "traces_get") Assert.AreEqual(1, value.GetProperty("trace").GetProperty("span_count").GetInt32());
        else if (tool == "sessions_get") Assert.AreEqual("session-e2e-1", value.GetProperty("session").GetProperty("session_id").GetString());
        else if (tool == "instrumentation_status")
        {
            var coverage = value.GetProperty("coverage");
            Assert.AreEqual("checkout", coverage.GetProperty("service").GetString());
            Assert.AreEqual(3, coverage.GetProperty("scope_count").GetInt32());
            Assert.AreEqual(3, coverage.GetProperty("scopes").GetArrayLength());
        }
        else
        {
            var member = tool switch
            {
                "sources_status" => "services",
                "errors_recent" => "groups",
                "traces_slowest" => "traces",
                "logs_search" => "records",
                "sessions_search" => "sessions",
                "conventions_check" => "names",
                "interfaces_status" => "interfaces",
                _ => "changes"
            };
            Assert.AreEqual(1, value.GetProperty(member).GetArrayLength());
            switch (tool)
            {
                case "errors_recent":
                    // The exception on the span is the one in the log written inside it.
                    var group = value.GetProperty("groups")[0];
                    Assert.AreEqual(1, group.GetProperty("count").GetInt32());
                    // The text names the trace its advice "traces_get for a listed trace_id" is about.
                    var text = Assert.IsExactInstanceOfType<TextContentBlock>(result.Content[0]).Text;
                    Assert.Contains("service=\"checkout\"", text);
                    Assert.Contains($"example_trace_id=\"{group.GetProperty("example_trace_id").GetString()}\"", text);
                    break;
                case "logs_search": Assert.AreEqual("order accepted", value.GetProperty("records")[0].GetProperty("body").GetString()); break;
                case "sessions_search": Assert.AreEqual("session-e2e-1", value.GetProperty("sessions")[0].GetProperty("session_id").GetString()); break;
                case "conventions_check": Assert.AreEqual("gen_ai.provider.name", value.GetProperty("names")[0].GetProperty("replaced_by").GetString()); break;
                case "changes_recent": Assert.AreEqual("1.0.0", value.GetProperty("changes")[0].GetProperty("to").GetString()); break;
                case "interfaces_status":
                    var called = value.GetProperty("interfaces")[0];
                    Assert.AreEqual("failing: OrderFailure", called.GetProperty("state").GetString() + ": " + called.GetProperty("error").GetProperty("type").GetString());
                    break;
            }
        }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    [DataRow(false, ArgumentsDisplayName = "HTTP MCP result")]
    [DataRow(true, ArgumentsDisplayName = "stdio MCP result")]
    public async Task Result_ThreeParts_OneSource(bool stdio)
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, stdio,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);
        var result = await host.CallAsync("sources_status", "{}", context.CancellationToken);
        Assert.AreNotEqual(true, result.IsError);
        Assert.HasCount(2, result.Content);
        using var textContent =
            JsonDocument.Parse(Assert.IsExactInstanceOfType<TextContentBlock>(result.Content[1]).Text);
        Assert.IsTrue(JsonElement.DeepEquals(Content(result), textContent.RootElement),
            "Text and structuredContent must contain exactly the same JSON value.");
        Assert.Contains("incomplete", Assert.IsExactInstanceOfType<TextContentBlock>(result.Content[0]).Text);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task ToolsList_Snapshot_MatchesAnnotationsAndCache()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);
        var list = await host.Client.ListToolsAsync(new ListToolsRequestParams(), context.CancellationToken);
        Assert.AreSequenceEqual(s_toolNames, [.. list.Tools.Select(static t => t.Name)]);
        Assert.AreEqual(TimeSpan.FromHours(1), list.TimeToLive);
        Assert.AreEqual(CacheScope.Public, list.CacheScope);
        foreach (var tool in list.Tools)
        {
            Assert.IsNotNull(tool.Annotations);
            Assert.IsTrue(tool.Annotations.ReadOnlyHint);
            Assert.IsTrue(tool.Annotations.IdempotentHint);
            Assert.IsFalse(tool.Annotations.DestructiveHint);
            Assert.IsFalse(tool.Annotations.OpenWorldHint);
            Assert.IsFalse(string.IsNullOrWhiteSpace(tool.Title));
            Assert.AreEqual(tool.Title, tool.Annotations.Title);
            Assert.IsNotNull(tool.OutputSchema);
        }

        var second = await host.Client.ListToolsAsync(new ListToolsRequestParams(), context.CancellationToken);
        Assert.AreSequenceEqual([.. list.Tools.Select(static t => t.Name)],
            [.. second.Tools.Select(static t => t.Name)]);
        for (var i = 0; i < list.Tools.Count; i++)
            Assert.IsTrue(JsonElement.DeepEquals(list.Tools[i].InputSchema, second.Tools[i].InputSchema));
        var complete =
            JsonSerializer.SerializeToElement(list, McpJsonUtilities.DefaultOptions.GetTypeInfo<ListToolsResult>());
        var actualPath =
            Path.Combine(
                context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
                "tools-list.actual.json");
        await File.WriteAllTextAsync(actualPath, complete.GetRawText(), context.CancellationToken);
        context.AddResultFile(actualPath);
        var expectedPath =
            Path.Combine(ProcessRunner.RepositoryRoot, "tests/Nami.EndToEndTests/Fixtures/tools-list.json");
        Assert.IsTrue(File.Exists(expectedPath), "The committed tools/list golden is missing. Actual: " + actualPath);
        using var expected = JsonDocument.Parse(await File.ReadAllTextAsync(expectedPath, context.CancellationToken));
        Assert.IsTrue(JsonElement.DeepEquals(expected.RootElement, complete),
            "Full tools/list manifest differs from committed golden. Actual: " + actualPath);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task AgentHosts_ExposeTheSameReadOnlyToolContract_LocalSurfaces()
    {
        // What an agent host is offered must not depend on how it reaches nami. The whole tools/list result is
        // compared: names and their order, descriptions, input and output schemas, annotations and cache hints.
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        var expectedPath =
            Path.Combine(ProcessRunner.RepositoryRoot, "tests/Nami.EndToEndTests/Fixtures/tools-list.json");
        using var expected = JsonDocument.Parse(await File.ReadAllTextAsync(expectedPath, context.CancellationToken));

        async Task<JsonElement> ListAsync(string surface)
        {
            await using var host = await McpHarness.StartAsync(TestData.HostBinary, surface == "stdio",
                Path.Combine(directory, surface), context.CancellationToken);
            var list = await host.Client.ListToolsAsync(new ListToolsRequestParams(), context.CancellationToken);
            var complete =
                JsonSerializer.SerializeToElement(list, McpJsonUtilities.DefaultOptions.GetTypeInfo<ListToolsResult>());
            var actualPath = Path.Combine(directory, "tools-list." + surface + ".actual.json");
            await File.WriteAllTextAsync(actualPath, complete.GetRawText(), context.CancellationToken);
            context.AddResultFile(actualPath);
            Assert.AreSequenceEqual(s_toolNames,
                [.. complete.GetProperty("tools").EnumerateArray().Select(static t => t.GetProperty("name").GetString())]);
            return complete;
        }

        var stdio = await ListAsync("stdio");
        var http = await ListAsync("http");
        Assert.IsTrue(JsonElement.DeepEquals(stdio, http),
            "tools/list over stdio differs from tools/list over Streamable HTTP at " +
            FirstDifference(stdio, http, "$") + ". Actual: " + directory);
        Assert.IsTrue(JsonElement.DeepEquals(expected.RootElement, stdio),
            "tools/list over stdio differs from the committed golden at " +
            FirstDifference(expected.RootElement, stdio, "$") + ". Actual: " + directory);
        Assert.IsTrue(JsonElement.DeepEquals(expected.RootElement, http),
            "tools/list over Streamable HTTP differs from the committed golden at " +
            FirstDifference(expected.RootElement, http, "$") + ". Actual: " + directory);
    }

    /// <summary>The JSON path of the first place where two values differ; null when no place does.</summary>
    private static string? FirstDifference(JsonElement left, JsonElement right, string path)
    {
        if (left.ValueKind != right.ValueKind) return path;
        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var name in left.EnumerateObject().Select(static p => p.Name)
                             .Union(right.EnumerateObject().Select(static p => p.Name), StringComparer.Ordinal))
                {
                    var member = path + "." + name;
                    if (!left.TryGetProperty(name, out var leftValue) ||
                        !right.TryGetProperty(name, out var rightValue)) return member;
                    var inMember = FirstDifference(leftValue, rightValue, member);
                    if (inMember is not null) return inMember;
                }

                return null;
            case JsonValueKind.Array:
                if (left.GetArrayLength() != right.GetArrayLength()) return path + ".length";
                for (var i = 0; i < left.GetArrayLength(); i++)
                {
                    var inItem = FirstDifference(left[i], right[i],
                        path + "[" + i.ToString(CultureInfo.InvariantCulture) + "]");
                    if (inItem is not null) return inItem;
                }

                return null;
            default:
                return JsonElement.DeepEquals(left, right) ? null : path;
        }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task SourcesStatus_AfterOneRequest_LastSeenWithinOneSecond()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);
        var before = DateTimeOffset.UtcNow;
        using var response = await host.SendJsonAsync("traces", OtlpData.Traces(TestData.Nanos(before.AddMinutes(3))),
            context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = Content(await host.CallAsync("sources_status", "{}", context.CancellationToken));
        var signals = result.GetProperty("services").EnumerateArray()
            .Single(static s => s.GetProperty("service").GetString() == "checkout").GetProperty("signals");
        var trace = signals.EnumerateArray().Single(static s => s.GetProperty("signal").GetString() == "traces");
        var last = DateTimeOffset.Parse(trace.GetProperty("last_seen").GetString()!, CultureInfo.InvariantCulture);
        Assert.IsTrue(last >= before && last <= DateTimeOffset.UtcNow);
        Assert.IsLessThanOrEqualTo(1, (last - before).TotalSeconds);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Http_KeyAndResourceConflict_Refused()
    {
        const string Keys =
            "{\"a\":[{\"key\":\"test-a\",\"roles\":[\"ingest\",\"read\"]}],\"b\":[{\"key\":\"test-b\",\"roles\":[\"ingest\",\"read\"]}]}";
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken, Keys, "test-a");
        using var missing = await host.SendJsonAsync("traces",
            OtlpData.Traces(TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-2)), project: "a"),
            context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, missing.StatusCode);
        using var conflict = await host.SendJsonAsync("traces",
            OtlpData.Traces(TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-2)), project: "b"),
            context.CancellationToken, "test-a");
        Assert.AreEqual(HttpStatusCode.BadRequest, conflict.StatusCode);
        using var valid = await host.SendJsonAsync("traces",
            OtlpData.Traces(TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-2)), project: "a"),
            context.CancellationToken, "test-a");
        Assert.AreEqual(HttpStatusCode.OK, valid.StatusCode);
        var response = Content(await host.CallAsync("traces_slowest", "{}", context.CancellationToken));
        Assert.HasCount(1, response.GetProperty("traces").EnumerateArray().ToArray());
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task IncomingMeta_Traceparent_ParentsToolSpan()
    {
        const string TraceId = "0123456789abcdef0123456789abcdef";
        const string ParentId = "fedcba9876543210";
        const string Keys = "{\"nami\":[{\"key\":\"self-read\",\"roles\":[\"read\"]}]}";
        await using var host = await McpHarness.StartSelfObservedAsync(TestData.HostBinary,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken, Keys, "self-read");
        await host.Client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = "sources_status",
                Meta = new JsonObject { ["traceparent"] = "00-" + TraceId + "-" + ParentId + "-01" }
            }, context.CancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        JsonElement recorded;
        while (true)
        {
            var result = await host.CallAsync("traces_get", "{\"trace_id\":\"" + TraceId + "\"}",
                deadline.Token);
            if (result.IsError != true)
            {
                var candidate = Content(result).GetProperty("trace");
                var names = candidate.GetProperty("spans").EnumerateArray()
                    .Select(static s => s.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
                if (names.Contains("tools/call sources_status") &&
                    names.Contains("tools/query") &&
                    names.Contains("tools/format"))
                {
                    recorded = candidate;
                    break;
                }
            }

            await Task.Delay(100, deadline.Token);
        }

        var rootId = recorded.GetProperty("root_span").GetProperty("span_id").GetString();
        var spans = recorded.GetProperty("spans").EnumerateArray().ToArray();
        var root = spans.Single(s => s.GetProperty("span_id").GetString() == rootId);
        Assert.AreEqual("tools/call sources_status", root.GetProperty("name").GetString());
        Assert.AreEqual(ParentId, root.GetProperty("parent_span_id").GetString());
        var querySpan = spans.Single(static s => s.GetProperty("name").GetString() == "tools/query");
        var formatSpan = spans.Single(static s => s.GetProperty("name").GetString() == "tools/format");
        Assert.AreEqual(rootId, querySpan.GetProperty("parent_span_id").GetString());
        Assert.AreEqual(rootId, formatSpan.GetProperty("parent_span_id").GetString());
        Assert.IsTrue(root.TryGetProperty("self_time_ns", out _));
        Assert.IsFalse(querySpan.TryGetProperty("self_time_ns", out _));
        Assert.IsFalse(formatSpan.TryGetProperty("self_time_ns", out _));
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Http_KeyRolesAndCrossProjectReads_AreEnforced()
    {
        const string Keys =
            "{\"a\":[{\"key\":\"ingest-a\",\"roles\":[\"ingest\"]},{\"key\":\"read-a\",\"roles\":[\"read\"]}],\"b\":[{\"key\":\"read-b\",\"roles\":[\"read\"]}]}";
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken, Keys, "read-a");
        var json = OtlpData.Traces(TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-2)), project: "a");
        using var refused = await host.SendJsonAsync("traces", json, context.CancellationToken, "read-a");
        Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode);
        using var accepted = await host.SendJsonAsync("traces", json, context.CancellationToken, "ingest-a");
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
        using var unauthorized = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{host.HttpPort}/mcp");
        unauthorized.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        unauthorized.Headers.Add("x-otlp-api-key", "ingest-a");
        using var answer = await host.Http.SendAsync(unauthorized, context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Forbidden, answer.StatusCode);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"http://127.0.0.1:{host.HttpPort}/mcp"),
            AdditionalHeaders = new Dictionary<string, string> { { "x-otlp-api-key", "read-b" } }
        });
        await using var otherTransport = transport;
        await using var client = await McpClient.CreateAsync(transport,
            new McpClientOptions { ProtocolVersion = "2026-07-28" }, cancellationToken: context.CancellationToken);
        var foreign = await client.CallToolAsync(new CallToolRequestParams { Name = "traces_slowest" },
            context.CancellationToken);
        Assert.AreEqual(0, Content(foreign).GetProperty("traces").GetArrayLength());
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    [DataRow(false, ArgumentsDisplayName = "Missing traceparent")]
    [DataRow(true, ArgumentsDisplayName = "Malformed traceparent")]
    public async Task IncomingMeta_AbsentOrInvalid_StartsRoot(bool invalid)
    {
        const string Keys = "{\"nami\":[{\"key\":\"self-read\",\"roles\":[\"read\"]}]}";
        await using var host = await McpHarness.StartSelfObservedAsync(TestData.HostBinary,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken, Keys, "self-read");
        var call = new CallToolRequestParams { Name = "sources_status" };
        if (invalid) call.Meta = new JsonObject { ["traceparent"] = "invalid" };
        var first = await host.Client.CallToolAsync(call, context.CancellationToken);
        Assert.AreNotEqual(true, first.IsError);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        JsonElement root;
        while (true)
        {
            // Polling emits its own spans; query the operation under test before applying the top-ten limit.
            var rows = Content(await host.CallAsync("traces_slowest", "{\"operation\":\"tools/call sources_status\"}",
                deadline.Token)).GetProperty("traces");
            var matches = rows.EnumerateArray()
                .Where(static r => r.GetProperty("operation").GetString() == "tools/call sources_status").ToArray();
            if (matches.Length > 0)
            {
                var traceId = matches[0].GetProperty("trace_id").GetString();
                var trace = Content(await host.CallAsync("traces_get",
                    new JsonObject { ["trace_id"] = traceId }.ToJsonString(), deadline.Token));
                var id = trace.GetProperty("trace").GetProperty("root_span").GetProperty("span_id").GetString();
                root = trace.GetProperty("trace").GetProperty("spans").EnumerateArray()
                    .Single(span => span.GetProperty("span_id").GetString() == id);
                break;
            }

            await Task.Delay(100, deadline.Token);
        }

        Assert.IsFalse(root.TryGetProperty("parent_span_id", out _));
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Host_RealEngineKilledMidCall_FailsPendingCallsExitsNonZeroAndLeavesNoOrphan()
    {
        // P04 (eng/proofs: Spec.HostExitsNonZeroWhenEngineDies; Proofs/Host.lean proves it for the host as it
        // is, hostExitsNonZeroWhenEngineDies, and Mutants.lean refutes it for the host at 843383e,
        // mutant_hostExitsNonZero). The engine is stopped so that no call can finish, then killed: every call
        // must end typed, the host must exit non-zero, and no engine may be left behind.
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false, directory,
            context.CancellationToken);
        var owner = LinuxProcess.ParentOf(host.HostProcessId);
        var engine = LinuxProcess.ChildOf(host.HostProcessId, TestData.HostBinary);
        Assert.AreSequenceEqual((int[])[host.HostProcessId, engine], LinuxProcess.RunningIn(directory, owner).Order(),
            "Precondition: the host and its engine are what runs in the test's directory.");
        await LinuxProcess.SignalAsync(engine, "STOP", context.CancellationToken);
        // One call more than the host lets wait on its engine (engine.ts, ENGINE_LIMITS.max_pending). The host
        // refuses a call only while that many wait, and it writes a call's frame in the step in which the call
        // starts to wait. So the first answer says that the other calls are pending in the host and that their
        // frames are written to the stopped engine. Nothing else shows it: in this protocol revision the host
        // sends its client no byte before a call has its result, and Bun writes a frame with send(2) on a socket
        // pair, which no counter in /proc/<pid>/io sees.
        var calls = Enumerable.Range(0, EngineLimits.MaxPendingDefault + 1)
            .Select(_ => host.CallAsync("sources_status", "{}", context.CancellationToken).AsTask()).ToArray();
        await Task.WhenAny(calls).WaitAsync(TimeSpan.FromSeconds(15), context.CancellationToken);
        _ = Assert.ContainsSingle(static call => call.IsCompleted, calls,
            "Only the call beyond the limit may have an answer while the engine is stopped.");
        await LinuxProcess.SignalAsync(engine, "KILL", context.CancellationToken);
        foreach (var result in await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(15), context.CancellationToken))
        {
            Assert.IsTrue(result.IsError);
            Assert.AreEqual("collector_unavailable", Content(result).GetProperty("code").GetString());
            Assert.IsTrue(Content(result).GetProperty("retryable").GetBoolean());
        }

        Assert.IsTrue(await host.WaitForHostExitAsync(TimeSpan.FromSeconds(15), context.CancellationToken),
            "The host must exit when its engine dies; it was still running 15 seconds later.");
        Assert.AreNotEqual(0, host.HostExitCode, "The host must exit non-zero when its engine dies.");
        // The test killed this engine itself, so that it is gone says nothing. What the host owes is that
        // nothing it started, this engine or another, runs on after it.
        await LinuxProcess.AssertNothingLeftInAsync(directory, owner, TimeSpan.FromSeconds(5), context.CancellationToken);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Host_ToldTwiceToStopWhileItsEngineIsStopped_ExitsNonZeroAndLeavesNoOrphan()
    {
        // The engine is stopped, so it reads neither the end of its input nor a SIGTERM: only the host's SIGKILL
        // ends it. The first SIGTERM closes the listener and waits for the engine; the second ends the host at
        // once (main.ts, stop), and the host's exit listener must take the engine with it (engine.ts, stopChild).
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false, directory,
            context.CancellationToken);
        var owner = LinuxProcess.ParentOf(host.HostProcessId);
        var engine = LinuxProcess.ChildOf(host.HostProcessId, TestData.HostBinary);
        await LinuxProcess.SignalAsync(engine, "STOP", context.CancellationToken);
        await LinuxProcess.SignalAsync(host.HostProcessId, "TERM", context.CancellationToken);
        // Two SIGTERMs sent together may arrive as one. The host has acted on the first once its listener refuses.
        using (var closing = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken))
        {
            closing.CancelAfter(TimeSpan.FromSeconds(15));
            while (true)
            {
                try
                {
                    using var response = await host.Http.GetAsync($"http://127.0.0.1:{host.HttpPort}/health", closing.Token);
                }
                catch (HttpRequestException)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25), closing.Token);
            }
        }

        Assert.IsEmpty(LinuxProcess.RunningIn(directory, owner).Except([host.HostProcessId, engine]),
            "Precondition: nothing but the host and its engine runs in the test's directory.");
        await LinuxProcess.SignalAsync(host.HostProcessId, "TERM", context.CancellationToken);
        Assert.IsTrue(await host.WaitForHostExitAsync(TimeSpan.FromSeconds(15), context.CancellationToken),
            "The second SIGTERM must end the host at once; it was still running 15 seconds later.");
        Assert.AreNotEqual(0, host.HostExitCode, "A host that was made to stop before its engine ended exits non-zero.");
        await LinuxProcess.AssertNothingLeftInAsync(directory, owner, TimeSpan.FromSeconds(5), context.CancellationToken);
    }

    [TestMethod]
    [Timeout(180000, CooperativeCancellation = true)]
    public async Task Host_CancelInFlightCallEndToEnd_StaysHealthyAndServesSubsequentCalls()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false, directory,
            context.CancellationToken);
        var enginePidBefore = await EngineChildPidAsync(host.HostProcessId, context.CancellationToken);
        const string TraceId = "000000000000000000000000000000a1";
        await SeedLargeTraceAsync(host, TraceId, 20_000, context.CancellationToken);

        const int Attempts = 5;
        var cancelledInFlight = false;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            using var callCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            var slowCalls = Enumerable.Range(0, 3)
                .Select(_ => host.CallAsync("traces_get", $$"""{"trace_id":"{{TraceId}}","max_bytes":4096}""",
                    callCts.Token).AsTask())
                .ToArray();
            var probe = await host.CallAsync("sources_status", "{}", context.CancellationToken);
            Assert.AreNotEqual(true, probe.IsError, "Probe call failed before cancellation.");

            if (slowCalls.All(static call => call.IsCompleted))
            {
                await Task.WhenAll(slowCalls);
                continue;
            }

            await callCts.CancelAsync();
            foreach (var slowCall in slowCalls)
            {
                try
                {
                    await slowCall;
                }
                catch (OperationCanceledException)
                {
                    cancelledInFlight = true;
                }
            }

            if (cancelledInFlight) break;
        }

        Assert.IsTrue(cancelledInFlight,
            $"In {Attempts} attempts all slow calls finished before cancellation could observe an in-flight call.");

        using var health = await host.Http.GetAsync($"http://127.0.0.1:{host.HttpPort}/health", context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        Assert.AreEqual(enginePidBefore, await EngineChildPidAsync(host.HostProcessId, context.CancellationToken),
            "Cancelling an in-flight call must not restart the engine.");

        // Full MaxPendingDefault burst proves cancelled slots were freed end-to-end across host and engine.
        var followUps = await Task.WhenAll(Enumerable.Range(0, EngineLimits.MaxPendingDefault)
            .Select(_ => host.CallAsync("sources_status", "{}", context.CancellationToken).AsTask()));
        foreach (var answer in followUps)
        {
            Assert.AreNotEqual(true, answer.IsError, "Follow-up call failed after cancellation.");
            var service = Assert.ContainsSingle(Content(answer).GetProperty("services").EnumerateArray().ToArray());
            Assert.AreEqual("e2e-d4", service.GetProperty("service").GetString());
        }
    }

    [TestMethod]
    [Timeout(180000, CooperativeCancellation = true)]
    public async Task Host_RealEngineKilledWhileExecutingCall_ReturnsCollectorUnavailableAndLeavesNoOrphan()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false, directory,
            context.CancellationToken);
        int? owner = Directory.Exists("/proc/self") ? LinuxProcess.ParentOf(host.HostProcessId) : null;
        var enginePid = await EngineChildPidAsync(host.HostProcessId, context.CancellationToken);
        const string TraceId = "000000000000000000000000000000b2";
        await SeedLargeTraceAsync(host, TraceId, 30_000, context.CancellationToken);

        const int Attempts = 5;
        Task<CallToolResult>[]? inFlight = null;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            // Keep the engine running (never SIGSTOP'd) while 3 real traces_get calls actively execute inside it
            // and a 4th worker answers the sources_status probe confirming the slow calls reached the engine.
            var slowCalls = ReadLargeTrace();
            var probe = await host.CallAsync("sources_status", "{}", context.CancellationToken);
            Assert.AreNotEqual(true, probe.IsError, "Probe call must succeed before the kill.");

            // Three more, because the first ones may be done when the signal arrives: starting kill takes a few milliseconds.
            slowCalls = [.. slowCalls, .. ReadLargeTrace()];
            var stillRunning = slowCalls.Where(static call => !call.IsCompleted).ToArray();
            if (stillRunning.Length > 0)
            {
                await LinuxProcess.SignalAsync(enginePid, "KILL", context.CancellationToken);
                inFlight = stillRunning;
                break;
            }

            await Task.WhenAll(slowCalls);
        }

        Assert.IsNotNull(inFlight,
            $"In {Attempts} attempts all traces_get calls completed before SIGKILL could hit an active execution.");

        var results = await Task.WhenAll(inFlight).WaitAsync(TimeSpan.FromSeconds(15), context.CancellationToken);
        // What was answered before the signal arrived is a whole answer; every other call says that the engine is gone.
        var cutOff = results.Where(static result => result.IsError == true).ToArray();
        Assert.IsNotEmpty(cutOff, "A call executing when the engine dies must return a typed error.");
        foreach (var result in cutOff)
        {
            Assert.AreEqual("collector_unavailable", Content(result).GetProperty("code").GetString());
            Assert.IsTrue(Content(result).GetProperty("retryable").GetBoolean());
        }

        Assert.IsTrue(await host.WaitForHostExitAsync(TimeSpan.FromSeconds(15), context.CancellationToken),
            "The host must exit after its engine dies; it was still running 15 seconds later.");
        Assert.AreNotEqual(0, host.HostExitCode, "The host must exit non-zero when its engine dies.");
        await AssertNoOrphanProcessesAsync(directory, host.HostProcessId, enginePid, owner, TimeSpan.FromSeconds(5),
            context.CancellationToken);

        Task<CallToolResult>[] ReadLargeTrace() =>
        [
            .. Enumerable.Range(0, 3).Select(_ => host.CallAsync("traces_get", $$"""{"trace_id":"{{TraceId}}","max_bytes":4096}""",
                context.CancellationToken).AsTask())
        ];
    }

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task ConcurrentMultiProjectReadsReconnectsAndTamperedStateIds_IsolateDataAndAmbientTraceContext()
    {
        const string Keys =
            "{\"proj-a\":[{\"key\":\"ingest-a\",\"roles\":[\"ingest\"]},{\"key\":\"read-a\",\"roles\":[\"read\"]}]," +
            "\"proj-b\":[{\"key\":\"ingest-b\",\"roles\":[\"ingest\"]},{\"key\":\"read-b\",\"roles\":[\"read\"]}]," +
            "\"nami\":[{\"key\":\"self-read\",\"roles\":[\"read\"]}]}";
        await using var host = await McpHarness.StartSelfObservedAsync(TestData.HostBinary,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken, Keys, "self-read");

        var now = TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-10));
        var alphaAttrs = new JsonArray(OtlpData.Attribute("session.id", "sess-alpha-secret"));
        var betaAttrs = new JsonArray(OtlpData.Attribute("session.id", "sess-beta-secret"));

        using (var resp = await host.SendJsonAsync("traces",
                   OtlpData.Traces(now, count: 12, offset: 0, project: "proj-a", service: "alpha-only-svc",
                       attributes: alphaAttrs, operation: "ALPHA_SECRET_OP"),
                   context.CancellationToken, "ingest-a"))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        using (var resp = await host.SendJsonAsync("logs",
                   OtlpData.Logs(now, body: "ALPHA_SECRET_LOG_BODY", project: "proj-a", service: "alpha-only-svc",
                       sessionId: "sess-alpha-secret"),
                   context.CancellationToken, "ingest-a"))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        using (var resp = await host.SendJsonAsync("traces",
                   OtlpData.Traces(now, count: 12, offset: 100, project: "proj-b", service: "beta-only-svc",
                       attributes: betaAttrs, operation: "BETA_SECRET_OP"),
                   context.CancellationToken, "ingest-b"))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        using (var resp = await host.SendJsonAsync("logs",
                   OtlpData.Logs(now, body: "BETA_SECRET_LOG_BODY", project: "proj-b", service: "beta-only-svc",
                       sessionId: "sess-beta-secret"),
                   context.CancellationToken, "ingest-b"))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        var alphaTraceId = 1.ToString("x32", CultureInfo.InvariantCulture);

        async Task WithClientAsync(string key, Func<McpClient, Task> action)
        {
            await using var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri($"http://127.0.0.1:{host.HttpPort}/mcp"),
                AdditionalHeaders = new Dictionary<string, string> { ["x-otlp-api-key"] = key }
            });
            await using var client = await McpClient.CreateAsync(transport,
                new McpClientOptions { ProtocolVersion = "2026-07-28" },
                cancellationToken: context.CancellationToken);
            await action(client);
        }

        static async Task<CallToolResult> CallClientAsync(McpClient client, string name, string argsJson,
            CancellationToken cancellationToken, JsonObject? meta = null)
        {
            using var doc = JsonDocument.Parse(argsJson);
            return await client.CallToolAsync(new CallToolRequestParams
            {
                Name = name,
                Arguments = doc.RootElement.EnumerateObject().ToDictionary(static p => p.Name, static p => p.Value.Clone()),
                Meta = meta
            }, cancellationToken);
        }

        static string RawAnswer(CallToolResult result) =>
            string.Join("\n", result.Content.OfType<TextContentBlock>().Select(static b => b.Text)) +
            (result.StructuredContent is JsonElement json ? json.GetRawText() : "");

        // Capture a real snapshot_id and next_cursor belonging to proj-a, and prove proj-a can use them.
        string alphaSnapshotId = "";
        string alphaCursor = "";
        await WithClientAsync("read-a", async client =>
        {
            var page1 = await CallClientAsync(client, "traces_slowest", """{"limit":12,"max_bytes":1024}""",
                context.CancellationToken);
            Assert.AreNotEqual(true, page1.IsError);
            var page1Json = Content(page1);
            alphaSnapshotId = page1Json.GetProperty("snapshot_id").GetString()!;
            alphaCursor = page1Json.GetProperty("next_cursor").GetString()!;
            var page2 = await CallClientAsync(client, "traces_slowest",
                new JsonObject { ["limit"] = 12, ["cursor"] = alphaCursor }.ToJsonString(),
                context.CancellationToken);
            Assert.AreNotEqual(true, page2.IsError);
            Assert.IsNotEmpty(Content(page2).GetProperty("traces").EnumerateArray().ToArray());
        });

        // Run concurrent multi-project reads with client reconnects and distinct W3C traceparents (plus parentless/invalid).
        var alphaTraceParents = Enumerable.Range(1, 6)
            .Select(static i => (
                TraceId: $"a10000000000000000000000000000{i:x2}",
                ParentId: $"a2000000000000{i:x2}"))
            .ToArray();
        var betaTraceParents = Enumerable.Range(1, 3)
            .Select(static i => (
                TraceId: $"b10000000000000000000000000000{i:x2}",
                ParentId: $"b2000000000000{i:x2}"))
            .ToArray();

        var alphaTask = Task.Run(async () =>
        {
            for (var round = 0; round < 3; round++)
            {
                await WithClientAsync("read-a", async client =>
                {
                    for (var step = 0; step < 2; step++)
                    {
                        var index = round * 2 + step;
                        var (traceId, parentId) = alphaTraceParents[index];
                        var sources = await CallClientAsync(client, "sources_status", "{}", context.CancellationToken,
                            new JsonObject { ["traceparent"] = $"00-{traceId}-{parentId}-01" });
                        Assert.AreNotEqual(true, sources.IsError);
                        var rawSources = RawAnswer(sources);
                        Assert.Contains("alpha-only-svc", rawSources);
                        Assert.DoesNotContain("beta-only-svc", rawSources);
                        Assert.DoesNotContain("BETA_SECRET", rawSources);

                        var logs = await CallClientAsync(client, "logs_search", """{"query":"ALPHA_SECRET"}""",
                            context.CancellationToken);
                        Assert.AreNotEqual(true, logs.IsError);
                        var rec = Assert.ContainsSingle(Content(logs).GetProperty("records").EnumerateArray().ToArray());
                        Assert.AreEqual("ALPHA_SECRET_LOG_BODY", rec.GetProperty("body").GetString());

                        var foreignLogs = await CallClientAsync(client, "logs_search", """{"query":"BETA_SECRET"}""",
                            context.CancellationToken);
                        Assert.AreNotEqual(true, foreignLogs.IsError);
                        Assert.AreEqual(0, Content(foreignLogs).GetProperty("records").GetArrayLength());
                    }
                });
            }
        }, context.CancellationToken);

        var betaTask = Task.Run(async () =>
        {
            for (var round = 0; round < 3; round++)
            {
                await WithClientAsync("read-b", async client =>
                {
                    for (var step = 0; step < 2; step++)
                    {
                        var index = round * 2 + step;
                        JsonObject? meta = index < betaTraceParents.Length
                            ? new JsonObject
                            {
                                ["traceparent"] = $"00-{betaTraceParents[index].TraceId}-{betaTraceParents[index].ParentId}-01"
                            }
                            : index == 5
                                ? new JsonObject { ["traceparent"] = "not-a-valid-traceparent" }
                                : null;
                        var sources = await CallClientAsync(client, "sources_status", "{}", context.CancellationToken, meta);
                        Assert.AreNotEqual(true, sources.IsError);
                        var rawSources = RawAnswer(sources);
                        Assert.Contains("beta-only-svc", rawSources);
                        Assert.DoesNotContain("alpha-only-svc", rawSources);
                        Assert.DoesNotContain("ALPHA_SECRET", rawSources);

                        var logs = await CallClientAsync(client, "logs_search", """{"query":"BETA_SECRET"}""",
                            context.CancellationToken);
                        Assert.AreNotEqual(true, logs.IsError);
                        var rec = Assert.ContainsSingle(Content(logs).GetProperty("records").EnumerateArray().ToArray());
                        Assert.AreEqual("BETA_SECRET_LOG_BODY", rec.GetProperty("body").GetString());

                        var foreignLogs = await CallClientAsync(client, "logs_search", """{"query":"ALPHA_SECRET"}""",
                            context.CancellationToken);
                        Assert.AreNotEqual(true, foreignLogs.IsError);
                        Assert.AreEqual(0, Content(foreignLogs).GetProperty("records").GetArrayLength());
                    }
                });
            }
        }, context.CancellationToken);

        await Task.WhenAll(alphaTask, betaTask);

        // Present tampered proj-a state identifiers (snapshot_id, cursor, session_id, trace_id) under proj-b's key.
        string[] snapshotTools = ["sources_status", "traces_slowest"];
        await WithClientAsync("read-b", async client =>
        {
            foreach (var tool in snapshotTools)
            {
                var tamperedSnapshot = await CallClientAsync(client, tool,
                    new JsonObject { ["snapshot_id"] = alphaSnapshotId }.ToJsonString(),
                    context.CancellationToken);
                Assert.IsTrue(tamperedSnapshot.IsError, tool + ": foreign snapshot_id must be refused.");
                Assert.AreEqual("not_found", Content(tamperedSnapshot).GetProperty("code").GetString(), tool);
                Assert.AreEqual("snapshot_id", Content(tamperedSnapshot).GetProperty("field").GetString(), tool);
                Assert.DoesNotContain("alpha-only-svc", RawAnswer(tamperedSnapshot), tool);
                Assert.DoesNotContain("ALPHA_SECRET", RawAnswer(tamperedSnapshot), tool);
            }

            var tamperedCursor = await CallClientAsync(client, "traces_slowest",
                new JsonObject { ["limit"] = 12, ["cursor"] = alphaCursor }.ToJsonString(),
                context.CancellationToken);
            Assert.IsTrue(tamperedCursor.IsError, "Foreign cursor carrying proj-a snapshot_id must be refused.");
            Assert.AreEqual("not_found", Content(tamperedCursor).GetProperty("code").GetString());
            Assert.AreEqual("snapshot_id", Content(tamperedCursor).GetProperty("field").GetString());
            Assert.DoesNotContain("alpha-only-svc", RawAnswer(tamperedCursor));

            var malformedCursor = await CallClientAsync(client, "traces_slowest",
                """{"cursor":"not-a-valid-nami-cursor"}""", context.CancellationToken);
            Assert.IsTrue(malformedCursor.IsError);
            Assert.AreEqual("invalid_argument", Content(malformedCursor).GetProperty("code").GetString());
            Assert.AreEqual("cursor", Content(malformedCursor).GetProperty("field").GetString());

            var tamperedSessionGet = await CallClientAsync(client, "sessions_get",
                """{"session_id":"sess-alpha-secret"}""", context.CancellationToken);
            Assert.IsTrue(tamperedSessionGet.IsError, "Foreign session_id must not resolve under proj-b.");
            Assert.AreEqual("not_found", Content(tamperedSessionGet).GetProperty("code").GetString());
            Assert.DoesNotContain("ALPHA_SECRET", RawAnswer(tamperedSessionGet));

            var tamperedSessionSearch = await CallClientAsync(client, "sessions_search",
                """{"session_id":"sess-alpha-secret"}""", context.CancellationToken);
            Assert.AreNotEqual(true, tamperedSessionSearch.IsError);
            Assert.AreEqual(0, Content(tamperedSessionSearch).GetProperty("sessions").GetArrayLength());

            var tamperedSourcesSession = await CallClientAsync(client, "sources_status",
                """{"session_id":"sess-alpha-secret"}""", context.CancellationToken);
            Assert.AreNotEqual(true, tamperedSourcesSession.IsError);
            Assert.AreEqual(0, Content(tamperedSourcesSession).GetProperty("services").GetArrayLength());

            var tamperedTraceGet = await CallClientAsync(client, "traces_get",
                new JsonObject { ["trace_id"] = alphaTraceId }.ToJsonString(), context.CancellationToken);
            Assert.IsTrue(tamperedTraceGet.IsError);
            Assert.AreEqual("not_found", Content(tamperedTraceGet).GetProperty("code").GetString());
            Assert.DoesNotContain("ALPHA_SECRET", RawAnswer(tamperedTraceGet));

            // Self-telemetry traces in project "nami" must also stay invisible to proj-b.
            var foreignSelfTrace = await CallClientAsync(client, "traces_get",
                new JsonObject { ["trace_id"] = alphaTraceParents[0].TraceId }.ToJsonString(),
                context.CancellationToken);
            Assert.IsTrue(foreignSelfTrace.IsError);
            Assert.AreEqual("not_found", Content(foreignSelfTrace).GetProperty("code").GetString());
        });

        // Reconnect proj-a and confirm its own snapshot, cursor, session and trace remain intact.
        await WithClientAsync("read-a", async client =>
        {
            var ownSnapshot = await CallClientAsync(client, "sources_status",
                new JsonObject { ["snapshot_id"] = alphaSnapshotId }.ToJsonString(), context.CancellationToken);
            Assert.AreNotEqual(true, ownSnapshot.IsError);
            Assert.AreEqual("alpha-only-svc",
                Assert.ContainsSingle(Content(ownSnapshot).GetProperty("services").EnumerateArray().ToArray())
                    .GetProperty("service").GetString());

            var ownSession = await CallClientAsync(client, "sessions_get",
                """{"session_id":"sess-alpha-secret"}""", context.CancellationToken);
            Assert.AreNotEqual(true, ownSession.IsError);
            Assert.AreEqual("sess-alpha-secret", Content(ownSession).GetProperty("session").GetProperty("session_id").GetString());
        });

        // Verify zero ambient trace-context leakage in nami's own recorded self-telemetry spans.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var expectedTraceParents = alphaTraceParents.Concat(betaTraceParents).ToArray();
        var knownTraceIds = expectedTraceParents.Select(static pair => pair.TraceId).ToHashSet(StringComparer.Ordinal);
        foreach (var (traceId, parentId) in expectedTraceParents)
        {
            JsonElement recorded;
            while (true)
            {
                var result = await host.CallAsync("traces_get",
                    new JsonObject { ["trace_id"] = traceId }.ToJsonString(), deadline.Token);
                if (result.IsError != true)
                {
                    var candidate = Content(result).GetProperty("trace");
                    if (candidate.GetProperty("span_count").GetInt32() >= 3)
                    {
                        recorded = candidate;
                        break;
                    }
                }

                await Task.Delay(100, deadline.Token);
            }

            Assert.AreEqual(3, recorded.GetProperty("span_count").GetInt32(),
                $"Trace {traceId} must hold only its own tool span and query/format phase spans; extra spans indicate ambient trace-context leakage.");
            var rootId = recorded.GetProperty("root_span").GetProperty("span_id").GetString();
            var spans = recorded.GetProperty("spans").EnumerateArray().ToArray();
            var root = spans.Single(s => s.GetProperty("span_id").GetString() == rootId);
            Assert.AreEqual("tools/call sources_status", root.GetProperty("name").GetString());
            Assert.AreEqual(parentId, root.GetProperty("parent_span_id").GetString(),
                $"Trace {traceId} must preserve its own parent_span_id.");
            Assert.AreEqual(rootId, spans.Single(static s => s.GetProperty("name").GetString() == "tools/query").GetProperty("parent_span_id").GetString());
            Assert.AreEqual(rootId, spans.Single(static s => s.GetProperty("name").GetString() == "tools/format").GetProperty("parent_span_id").GetString());
        }

        // The 3 parentless/malformed Project B sources_status calls must each have started their own root span.
        var rootTraceIds = new List<string>();
        while (rootTraceIds.Count < 3)
        {
            var rows = Content(await host.CallAsync("traces_slowest",
                """{"operation":"tools/call sources_status","limit":50}""", deadline.Token)).GetProperty("traces");
            rootTraceIds = rows.EnumerateArray()
                .Select(static row => row.GetProperty("trace_id").GetString()!)
                .Where(id => !knownTraceIds.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (rootTraceIds.Count < 3) await Task.Delay(100, deadline.Token);
        }

        foreach (var rootTraceId in rootTraceIds)
        {
            JsonElement trace;
            int expectedSpanCount;
            while (true)
            {
                var candidate = Content(await host.CallAsync("traces_get",
                    new JsonObject { ["trace_id"] = rootTraceId }.ToJsonString(), deadline.Token)).GetProperty("trace");
                // Refused snapshot_id calls fail inside tools/query before tools/format runs (2 spans);
                // successful calls emit root + tools/query + tools/format (3 spans).
                expectedSpanCount = candidate.GetProperty("has_error").GetBoolean() ? 2 : 3;
                if (candidate.GetProperty("span_count").GetInt32() >= expectedSpanCount)
                {
                    trace = candidate;
                    break;
                }

                await Task.Delay(100, deadline.Token);
            }

            Assert.AreEqual(expectedSpanCount, trace.GetProperty("span_count").GetInt32(),
                $"Parentless trace {rootTraceId} must hold only its root span and phase spans.");
            var rootId = trace.GetProperty("root_span").GetProperty("span_id").GetString();
            var spans = trace.GetProperty("spans").EnumerateArray().ToArray();
            var root = spans.Single(s => s.GetProperty("span_id").GetString() == rootId);
            Assert.AreEqual("tools/call sources_status", root.GetProperty("name").GetString());
            Assert.IsFalse(root.TryGetProperty("parent_span_id", out _),
                $"Parentless/invalid traceparent call {rootTraceId} must not inherit a parent span from concurrent calls.");
            Assert.AreEqual(rootId, spans.Single(static s => s.GetProperty("name").GetString() == "tools/query").GetProperty("parent_span_id").GetString());
            if (expectedSpanCount == 3)
                Assert.AreEqual(rootId, spans.Single(static s => s.GetProperty("name").GetString() == "tools/format").GetProperty("parent_span_id").GetString());
        }
    }

    private static async Task SeedLargeTraceAsync(McpHarness host, string traceId, int spans,
        CancellationToken cancellationToken)
    {
        const int SpansPerRequest = 2000;
        var now = TestData.Nanos(TimeProvider.System.GetUtcNow().AddMinutes(-1));
        for (var offset = 0; offset < spans; offset += SpansPerRequest)
        {
            var batch = new StringBuilder(
                "{\"resourceSpans\":[{\"resource\":{\"attributes\":[{\"key\":\"service.name\",\"value\":{\"stringValue\":\"e2e-d4\"}}]},\"scopeSpans\":[{\"scope\":{\"name\":\"e2e-d4\"},\"spans\":[");
            for (var index = offset; index < Math.Min(spans, offset + SpansPerRequest); index++)
            {
                if (index > offset) batch.Append(',');
                batch.Append(CultureInfo.InvariantCulture,
                    $"{{\"traceId\":\"{traceId}\",\"spanId\":\"{index + 1:x16}\",\"name\":\"op{index % 50}\",\"kind\":2," +
                    $"\"startTimeUnixNano\":\"{now + (ulong)index}\",\"endTimeUnixNano\":\"{now + 1_000_000_000UL + (ulong)index}\"}}");
            }

            batch.Append("]}]}]}");
            using var response = await host.SendJsonAsync("traces", batch.ToString(), cancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode,
                await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }

    private static async Task<int> EngineChildPidAsync(int hostPid, CancellationToken cancellationToken)
    {
        if (Directory.Exists("/proc/self"))
            return LinuxProcess.ChildOf(hostPid, TestData.HostBinary);

        var pgrep = await ProcessRunner.RunAsync("pgrep", ["-P", hostPid.ToString(CultureInfo.InvariantCulture)],
            null, cancellationToken);
        Assert.AreEqual(0, pgrep.ExitCode, "Could not locate child engine PID of host " + hostPid + ": " + pgrep.Error);
        var pids = pgrep.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(static s => int.Parse(s.Trim(), CultureInfo.InvariantCulture))
            .ToArray();
        return Assert.ContainsSingle(pids);
    }

    private static async Task AssertNoOrphanProcessesAsync(string directory, int hostPid, int enginePid, int? ownerPid,
        TimeSpan deadline, CancellationToken cancellationToken)
    {
        if (Directory.Exists("/proc/self"))
        {
            await LinuxProcess.AssertNothingLeftInAsync(directory, ownerPid!.Value, deadline, cancellationToken);
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(deadline);
        while (true)
        {
            var engineAlive = (await ProcessRunner.RunAsync("kill", ["-0", enginePid.ToString(CultureInfo.InvariantCulture)],
                null, cancellationToken)).ExitCode == 0;
            var children = await ProcessRunner.RunAsync("pgrep", ["-P", hostPid.ToString(CultureInfo.InvariantCulture)],
                null, cancellationToken);
            if (!engineAlive && children.ExitCode != 0) return;
            var timedOut = false;
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
            }

            if (timedOut)
                Assert.Fail($"Orphan process remained after host exit (engineAlive={engineAlive}, children='{children.Output.Trim()}').");
        }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Health_ReturnsGeneratedSchemaAndRevision()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);
        using var response =
            await host.Http.GetAsync($"http://127.0.0.1:{host.HttpPort}/health", context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(context.CancellationToken));
        Assert.IsNull(ContractJson.Validate("Health.HealthReport", json.RootElement));
        Assert.AreEqual(ContractRevision.Value, json.RootElement.GetProperty("contract_revision").GetString());
        Assert.AreEqual("healthy", json.RootElement.GetProperty("status").GetString());
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task SessionAndAttributeFilter_ThroughMcpHost_IsolatesSessionTelemetry()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);
        var now = TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-2));
        var attrsA = new JsonArray(OtlpData.Attribute("session.id", "e2e-sess-a"),
            OtlpData.Attribute("gen_ai.agent.name", "worker-a"));
        var attrsB = new JsonArray(OtlpData.Attribute("session.id", "e2e-sess-b"),
            OtlpData.Attribute("gen_ai.agent.name", "worker-b"));

        using (var resp = await host.SendJsonAsync("traces",
                   OtlpData.Traces(now, offset: 0, attributes: attrsA, error: true), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        using (var resp = await host.SendJsonAsync("traces",
                   OtlpData.Traces(now, offset: 1, attributes: attrsB, error: true), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        var filtered = Content(await host.CallAsync("traces_slowest",
            """{"session_id":"e2e-sess-a","attributes":[{"key":"gen_ai.agent.name","value":"worker-a"}]}""",
            context.CancellationToken));
        var trace = Assert.ContainsSingle(filtered.GetProperty("traces").EnumerateArray().ToArray());
        Assert.AreEqual(1.ToString("x32", CultureInfo.InvariantCulture), trace.GetProperty("trace_id").GetString());

        var sources = Content(await host.CallAsync("sources_status",
            """{"session_id":"e2e-sess-a"}""", context.CancellationToken));
        var svc = Assert.ContainsSingle(sources.GetProperty("services").EnumerateArray().ToArray());
        Assert.AreEqual("checkout", svc.GetProperty("service").GetString());
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Headline_SessionSources_NameUnexportedFields_AndEmptyResultsSuggestNoListedId()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);
        var now = TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-2));
        var genAi = new JsonArray(OtlpData.Attribute("gen_ai.conversation.id", "e2e-conv-genai"),
            OtlpData.Attribute("gen_ai.operation.name", "chat"),
            OtlpData.Attribute("gen_ai.response.model", "gemini-4-neon-b"));
        using (var resp = await host.SendJsonAsync("traces",
                   OtlpData.Traces(now, service: "agy", attributes: genAi, operation: "chat gemini-4-neon-b"),
                   context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        using (var resp = await host.SendJsonAsync("logs",
                   OtlpData.Logs(now, body: "hook checked", service: "interoception", sessionId: "e2e-bare-hook"),
                   context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        var genAiCall = await host.CallAsync("sessions_get", """{"session_id":"e2e-conv-genai"}""",
            context.CancellationToken);
        Assert.AreNotEqual(true, genAiCall.IsError);
        Assert.AreEqual("genai_spans", Content(genAiCall).GetProperty("session").GetProperty("telemetry_source").GetString());
        var genAiHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(genAiCall.Content[0]).Text;
        Assert.Contains("telemetry_source=\"genai_spans\"", genAiHeadline);
        Assert.Contains("cost_usd_micros=unobserved", genAiHeadline);
        Assert.DoesNotContain("cost_usd_micros=0", genAiHeadline);

        var bareCall = await host.CallAsync("sessions_search", """{"service":"interoception"}""",
            context.CancellationToken);
        Assert.AreNotEqual(true, bareCall.IsError);
        var bareHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(bareCall.Content[0]).Text;
        Assert.Contains("telemetry_source=\"bare_logs\"", bareHeadline);
        Assert.Contains("tool_call_count=unobserved", bareHeadline);
        Assert.Contains("Next: sessions_get for a listed session_id.", bareHeadline);

        // A projection without unobserved_fields says that a 0 may be unobserved instead of presenting it as measured.
        var narrowed = await host.CallAsync("sessions_get",
            """{"session_id":"e2e-conv-genai","fields":["session_id","cost_usd_micros"]}""", context.CancellationToken);
        Assert.AreNotEqual(true, narrowed.IsError);
        Assert.Contains("unobserved_fields omitted by fields, so a 0, an empty or a missing value may mean unobserved.",
            Assert.IsExactInstanceOfType<TextContentBlock>(narrowed.Content[0]).Text);

        // sources_status is empty only under a filter: the advice is to drop it, not that nothing arrived.
        var noSession = await host.CallAsync("sources_status", """{"session_id":"e2e-none"}""", context.CancellationToken);
        Assert.AreNotEqual(true, noSession.IsError);
        var noSessionHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(noSession.Content[0]).Text;
        Assert.Contains("Next: widen since or drop the session_id or attributes filter.", noSessionHeadline);
        Assert.DoesNotContain("  ", noSessionHeadline);

        foreach (var (tool, arguments, listedNext) in new[]
                 {
                     ("sessions_search", """{"session_id":"e2e-none"}""", "sessions_get for a listed session_id"),
                     ("errors_recent", """{"service":"agy"}""", "traces_get for a listed trace_id"),
                     ("logs_search", """{"query":"no-such-text-e2e"}""", "traces_get for a listed trace_id")
                 })
        {
            var call = await host.CallAsync(tool, arguments, context.CancellationToken);
            Assert.AreNotEqual(true, call.IsError, tool);
            Assert.AreEqual(0, Content(call).GetProperty("freshness").GetProperty("returned").GetInt32(), tool);
            var headline = Assert.IsExactInstanceOfType<TextContentBlock>(call.Content[0]).Text;
            Assert.StartsWith(tool + ": 0 results;", headline, headline);
            Assert.DoesNotContain("  ", headline, headline);
            Assert.DoesNotContain(listedNext, headline, headline);
            Assert.Contains("Next: widen since or drop filters, or sources_status", headline, headline);
        }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Freshness_TracesOnlyStore_PreservesWatermarkAndHeadlineNamesUnobservedSignals()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);
        var before = TimeProvider.System.GetUtcNow().AddSeconds(-1);
        using var response = await host.SendJsonAsync("traces",
            OtlpData.Traces(TestData.Nanos(before)), context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        foreach (var (tool, expectedUnobserved) in new (string Tool, string[] Unobserved)[]
                 {
                     ("sources_status", ["metrics", "logs"]),
                     ("errors_recent", ["logs"]),
                     ("changes_recent", ["metrics", "logs"]),
                     ("conventions_check", ["metrics", "logs"])
                 })
        {
            var call = await host.CallAsync(tool, "{}", context.CancellationToken);
            Assert.AreNotEqual(true, call.IsError, tool);
            var freshness = Content(call).GetProperty("freshness");
            var watermarkText = freshness.GetProperty("watermark").GetString();
            Assert.IsNotNull(watermarkText, tool);
            Assert.IsGreaterThanOrEqualTo(before, DateTimeOffset.Parse(watermarkText, CultureInfo.InvariantCulture),
                $"{tool}: watermark {watermarkText} preceded send time {before}");
            Assert.IsFalse(freshness.GetProperty("complete").GetBoolean(), tool);
            Assert.AreSequenceEqual(expectedUnobserved,
                freshness.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray(),
                tool);
            Assert.IsFalse(freshness.TryGetProperty("lagging_signals", out _), tool);

            var headline = Assert.IsExactInstanceOfType<TextContentBlock>(call.Content[0]).Text;
            Assert.Contains("nothing arrived", headline, tool + ": " + headline);
            Assert.Contains(string.Join(", ", expectedUnobserved), headline, tool + ": " + headline);
            Assert.DoesNotContain("ask again after ingestion catches up", headline, tool + ": " + headline);
        }

        var logs = await host.CallAsync("logs_search", """{"query":"order"}""", context.CancellationToken);
        Assert.AreNotEqual(true, logs.IsError);
        var logsFreshness = Content(logs).GetProperty("freshness");
        Assert.AreEqual(JsonValueKind.Null, logsFreshness.GetProperty("watermark").ValueKind);
        Assert.IsFalse(logsFreshness.GetProperty("complete").GetBoolean());
        Assert.AreSequenceEqual(["logs"],
            logsFreshness.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());
        Assert.IsFalse(logsFreshness.TryGetProperty("lagging_signals", out _));
        var logsHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(logs.Content[0]).Text;
        Assert.Contains("no logs received yet (nothing arrived)", logsHeadline);
        Assert.DoesNotContain("ask again after ingestion catches up", logsHeadline);

        var traces = await host.CallAsync("traces_slowest", "{}", context.CancellationToken);
        Assert.AreNotEqual(true, traces.IsError);
        var tracesFreshness = Content(traces).GetProperty("freshness");
        Assert.IsTrue(tracesFreshness.GetProperty("complete").GetBoolean());
        Assert.IsFalse(tracesFreshness.TryGetProperty("unobserved_signals", out _));
        Assert.IsFalse(tracesFreshness.TryGetProperty("lagging_signals", out _));
        Assert.Contains("complete window", Assert.IsExactInstanceOfType<TextContentBlock>(traces.Content[0]).Text);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Freshness_LaggingObservedSignal_HeadlineStillAdvisesRetry()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        string snapshotId;
        await using (var initial = await McpHarness.StartAsync(TestData.HostBinary, false, directory,
                         context.CancellationToken))
        {
            using var response = await initial.SendJsonAsync("traces",
                OtlpData.Traces(TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-5))),
                context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var seedCall = await initial.CallAsync("traces_slowest", "{}", context.CancellationToken);
            Assert.AreNotEqual(true, seedCall.IsError);
            snapshotId = Content(seedCall).GetProperty("snapshot_id").GetString()!;
        }

        ulong laggedNano;
        using (var connection = new DuckDB.NET.Data.DuckDBConnection(
                   new DuckDB.NET.Data.DuckDBConnectionStringBuilder
                   {
                       DataSource = Path.Combine(directory, "nami.duckdb")
                   }.ConnectionString))
        {
            connection.Open();
            ulong capturedAt;
            string existingJson;
            using (var read = connection.CreateCommand())
            {
                read.CommandText =
                    "SELECT CAST(captured_at_unix_nano AS VARCHAR), watermarks_json FROM read_snapshots WHERE snapshot_id = $1";
                read.Parameters.Add(new DuckDB.NET.Data.DuckDBParameter { Value = snapshotId });
                using var reader = read.ExecuteReader();
                Assert.IsTrue(reader.Read());
                capturedAt = ulong.Parse(reader.GetString(0), CultureInfo.InvariantCulture);
                existingJson = reader.GetString(1);
            }

            laggedNano = capturedAt - 30_000_000_000UL;
            var watermarks = JsonNode.Parse(existingJson)!.AsArray();
            Assert.IsNotEmpty(watermarks);
            foreach (var entry in watermarks)
            {
                var obj = entry!.AsObject();
                Assert.IsTrue(obj.ContainsKey("watermarkUnixNano"), existingJson);
                obj["watermarkUnixNano"] = laggedNano;
            }
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE read_snapshots SET watermarks_json = $1 WHERE snapshot_id = $2";
            update.Parameters.Add(new DuckDB.NET.Data.DuckDBParameter { Value = watermarks.ToJsonString() });
            update.Parameters.Add(new DuckDB.NET.Data.DuckDBParameter { Value = snapshotId });
            Assert.AreEqual(1, update.ExecuteNonQuery());
        }

        var expectedWatermark = ContractJson.FormatTimestamp(DateTimeOffset.UnixEpoch.AddTicks((long)(laggedNano / 100)));
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false, directory,
            context.CancellationToken);
        var snapshotArg = new JsonObject { ["snapshot_id"] = snapshotId }.ToJsonString();

        var laggingOnly = await host.CallAsync("traces_slowest", snapshotArg, context.CancellationToken);
        Assert.AreNotEqual(true, laggingOnly.IsError);
        var laggingFreshness = Content(laggingOnly).GetProperty("freshness");
        Assert.AreEqual(expectedWatermark, laggingFreshness.GetProperty("watermark").GetString());
        Assert.IsFalse(laggingFreshness.GetProperty("complete").GetBoolean());
        Assert.IsFalse(laggingFreshness.TryGetProperty("unobserved_signals", out _));
        Assert.AreSequenceEqual(["traces"],
            laggingFreshness.GetProperty("lagging_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());
        var laggingHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(laggingOnly.Content[0]).Text;
        Assert.Contains("traces behind window", laggingHeadline);
        Assert.Contains("ask again after ingestion catches up", laggingHeadline);

        var mixed = await host.CallAsync("errors_recent", snapshotArg, context.CancellationToken);
        Assert.AreNotEqual(true, mixed.IsError);
        var mixedFreshness = Content(mixed).GetProperty("freshness");
        Assert.AreEqual(expectedWatermark, mixedFreshness.GetProperty("watermark").GetString());
        Assert.IsFalse(mixedFreshness.GetProperty("complete").GetBoolean());
        Assert.AreSequenceEqual(["logs"],
            mixedFreshness.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());
        Assert.AreSequenceEqual(["traces"],
            mixedFreshness.GetProperty("lagging_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());
        var mixedHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(mixed.Content[0]).Text;
        Assert.Contains("no logs received yet (nothing arrived)", mixedHeadline);
        Assert.Contains("traces behind window", mixedHeadline);
        Assert.Contains("ask again after ingestion catches up", mixedHeadline);

        var conventions = await host.CallAsync("conventions_check", snapshotArg, context.CancellationToken);
        Assert.AreNotEqual(true, conventions.IsError);
        var conventionsHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(conventions.Content[0]).Text;
        Assert.Contains("no metrics, logs received yet (nothing arrived)", conventionsHeadline);
        Assert.Contains("traces behind window", conventionsHeadline);
        Assert.Contains("ask again after ingestion catches up", conventionsHeadline);
    }

    /// <summary>
    ///     An answer without errors says what it rests on, for a client that reads only the text too: whether there was
    ///     anything to look at, and how many lines at ERROR stand in no group. logs_search lists those without a text.
    /// </summary>
    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Headline_OfAnAnswerWithoutErrors_SaysWhatItRestsOn()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);

        async Task<(string Headline, JsonElement Answer)> AskAsync(string tool, string arguments)
        {
            var result = await host.CallAsync(tool, arguments, context.CancellationToken);
            var text = Assert.IsExactInstanceOfType<TextContentBlock>(result.Content[0]).Text;
            Assert.AreNotEqual(true, result.IsError, text);
            return (text, Content(result));
        }

        Assert.EndsWith("No service has sent telemetry to this project yet.", (await AskAsync("sources_status", "{}")).Headline);
        Assert.Contains("No span or log record of the window matches, so this says nothing about errors.", (await AskAsync("errors_recent", "{}")).Headline);

        var line = JsonNode.Parse(OtlpData.Logs(TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-10)), "the order could not be sent"))!;
        line["resourceLogs"]![0]!["scopeLogs"]![0]!["logRecords"]![0]!["severityNumber"] = 17;
        using (var response = await host.SendJsonAsync("logs", line.ToJsonString(), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var errors = await AskAsync("errors_recent", "{}");
        Assert.AreEqual(0, errors.Answer.GetProperty("groups").GetArrayLength());
        Assert.AreEqual(1, errors.Answer.GetProperty("error_logs_without_exception").GetInt32());
        Assert.Contains("1 log record at ERROR or above carries no exception and is in no group: logs_search with min_severity ERROR lists it.", errors.Headline);
        var record = Assert.ContainsSingle((await AskAsync("logs_search", """{"min_severity":"ERROR"}""")).Answer.GetProperty("records").EnumerateArray().ToArray());
        Assert.AreEqual("the order could not be sent", record.GetProperty("body").GetString());
        Assert.Contains("service=\"checkout\", error_records: logs 1 ", (await AskAsync("sources_status", "{}")).Headline);

        // A number of a person never gets further than the door, and the text says where the program wrote it.
        using (var response = await host.SendJsonAsync("logs", OtlpData.Logs(TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-5)), "paid from AT61 1904 3002 3457 3201"), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("numbers of people replaced: iban in 1 logs, \"log body\"", (await AskAsync("sources_status", "{}")).Headline);
        Assert.AreEqual("paid from [REDACTED:iban]", (await AskAsync("logs_search", """{"query":"[REDACTED:"}""")).Answer.GetProperty("records")[0].GetProperty("body").GetString());
    }

    /// <summary>
    ///     A client that shows the texts alone reads what is broken, since when and with whom; a name that nothing holds; and a name that
    ///     stands elsewhere, with the key to split by. The whole path is the real one: OTLP, the native engine, MCP.
    /// </summary>
    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Headline_OfTheInterfaces_SaysWhatIsBrokenSinceWhenAndWhatWasNeverSeen()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"), context.CancellationToken);
        var now = TimeProvider.System.GetUtcNow();
        foreach (var (minutes, failed) in ((int, bool)[])[(-90, false), (-80, true), (-20, true)])
        {
            var call = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(now.AddMinutes(minutes)), offset: -minutes, error: failed, operation: "POST", attributes: new JsonArray(
                OtlpData.Attribute("http.request.method", "POST"), OtlpData.Attribute("server.address", "erp.example.com"), OtlpData.Attribute("order.kind", "express"))))!;
            call["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!["kind"] = 3;
            using var sent = await host.SendJsonAsync("traces", call.ToJsonString(), context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);
        }

        // A step inside a job is no interface, and its name is no key to split by.
        var step = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(now.AddMinutes(-70)), offset: 70, operation: "read the price list"))!;
        var stepSpan = step["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!;
        stepSpan["kind"] = 1;
        stepSpan["parentSpanId"] = "00f067aa0ba902b7";
        using (var sent = await host.SendJsonAsync("traces", step.ToJsonString(), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);

        var answer = await host.CallAsync("interfaces_status", """{"names":["erp.example.com","payments.example.com","express","price list"]}""", context.CancellationToken);

        var row = Assert.ContainsSingle(Content(answer).GetProperty("interfaces").EnumerateArray().ToArray());
        Assert.AreEqual("failing", row.GetProperty("state").GetString());
        Assert.AreEqual(2, row.GetProperty("failures_in_a_row").GetInt32());
        var headline = Assert.IsExactInstanceOfType<TextContentBlock>(answer.Content[0]).Text;
        Assert.Contains($"1 interface (1 failing); failing since {row.GetProperty("failing_since").GetString()}: \"checkout\" caller \"POST\" \"erp.example.com\"; never seen since ", headline);
        Assert.Contains(": \"payments.example.com\"; \"express\" names no interface but stands in order.kind, which split_by takes; \"price list\" names no interface but stands in the name of a span; ", headline);
        Assert.EndsWith("Next: traces_get for an example_trace_id.", headline);
    }

    /// <summary>A page that asks the database once for every row, over the real path: the answer and its text say how often and how long.</summary>
    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task RepeatedCall_OverMcp_SaysHowOftenTheTraceAskedTheSame()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"), context.CancellationToken);
        var start = TimeProvider.System.GetUtcNow().AddMinutes(-1);
        var trace = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(start), count: 13))!;
        foreach (var (index, span) in trace["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray().Index())
        {
            span!["traceId"] = 1.ToString("x32", CultureInfo.InvariantCulture);
            if (index == 0)
            {
                span["endTimeUnixNano"] = TestData.Nanos(start.AddMilliseconds(100)).ToString(CultureInfo.InvariantCulture);
                continue;
            }

            (span["parentSpanId"], span["name"], span["kind"]) = (1.ToString("x16", CultureInfo.InvariantCulture), "office", 3);
            (span["startTimeUnixNano"], span["endTimeUnixNano"]) = (TestData.Nanos(start.AddMilliseconds(5 * index)).ToString(CultureInfo.InvariantCulture),
                TestData.Nanos(start.AddMilliseconds((5 * index) + 4)).ToString(CultureInfo.InvariantCulture));
            span["attributes"] = new JsonArray(OtlpData.Attribute("db.query.text", $"SELECT name FROM customers WHERE id = {index}"));
        }

        using (var sent = await host.SendJsonAsync("traces", trace.ToJsonString(), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);

        var answer = await host.CallAsync("traces_slowest", "{}", context.CancellationToken);

        var call = Assert.ContainsSingle(Content(answer).GetProperty("traces").EnumerateArray().ToArray()).GetProperty("repeated_call");
        Assert.AreEqual("12 SELECT name FROM customers WHERE id = ?", $"{call.GetProperty("count")} {call.GetProperty("target").GetString()}");
        Assert.AreEqual(48, call.GetProperty("covered_ms").GetDouble(), 0.001);
        Assert.Contains("12 times the same call took 48 ms: \"SELECT name FROM customers WHERE id = ?\"", Assert.IsExactInstanceOfType<TextContentBlock>(answer.Content[0]).Text);
    }

    /// <summary>Whether a fix helped, over the real path: three failures, the change, and three runs without one. Both tools say so.</summary>
    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task SinceChange_OverMcp_SaysThatTheErrorIsGone()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"), context.CancellationToken);
        var now = TimeProvider.System.GetUtcNow();
        foreach (var minutes in (int[])[-33, -32, -31, -3, -2, -1])
        {
            using var sent = await host.SendJsonAsync("traces", OtlpData.Traces(TestData.Nanos(now.AddMinutes(minutes)), offset: -minutes,
                error: minutes < -30, exceptionEvent: minutes < -30), context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);
        }

        foreach (var (tool, rows) in ((string, string)[])[("errors_recent", "groups"), ("interfaces_status", "interfaces")])
        {
            var answer = await host.CallAsync(tool, """{"changed_at":"-10m"}""", context.CancellationToken);

            var change = Assert.ContainsSingle(Content(answer).GetProperty(rows).EnumerateArray().ToArray()).GetProperty("since_change");
            Assert.AreEqual("GONE, 3 of 3 before, 0 of 3 after, 3 needed",
                $"{change.GetProperty("verdict").GetString()}, {change.GetProperty("before").GetProperty("failed")} of {change.GetProperty("before").GetProperty("operations")} before, " +
                $"{change.GetProperty("after").GetProperty("failed")} of {change.GetProperty("after").GetProperty("operations")} after, {change.GetProperty("operations_needed")} needed", tool);
            Assert.Contains("; since the change 1 GONE; ", Assert.IsExactInstanceOfType<TextContentBlock>(answer.Content[0]).Text, tool);
        }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Headline_NamesAMissingRootSpan_AndHowManyNamesWereChecked()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);

        async Task<string> HeadlineAsync(string tool, string arguments)
        {
            var answer = await host.CallAsync(tool, arguments, context.CancellationToken);
            var text = Assert.IsExactInstanceOfType<TextContentBlock>(answer.Content[0]).Text;
            Assert.AreNotEqual(true, answer.IsError, text);
            return text;
        }

        var time = TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-10));
        using (var resp = await host.SendJsonAsync("traces", OtlpData.Traces(time), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        var complete = 1.ToString("x32", CultureInfo.InvariantCulture);
        Assert.DoesNotContain("root_missing", await HeadlineAsync("traces_slowest", "{}"));
        Assert.DoesNotContain("root missing", await HeadlineAsync("traces_get", $$"""{"trace_id":"{{complete}}"}"""));
        var clean = await HeadlineAsync("conventions_check", "{}");
        Assert.MatchesRegex("^conventions_check: checked [1-9][0-9]* distinct names; no deprecated or removed name in the window", clean);
        Assert.StartsWith("conventions_check: checked 1 distinct name; http.method deprecated",
            await HeadlineAsync("conventions_check", """{"names":["http.method"]}"""));

        var orphan = JsonNode.Parse(OtlpData.Traces(time, offset: 1))!;
        orphan["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!["parentSpanId"] = "00000000000000ff";
        using (var resp = await host.SendJsonAsync("traces", orphan.ToJsonString(), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        // Arrived now, stamped two hours ago: under a filter that matches it, neither line may call traces silent.
        var late = JsonNode.Parse(OtlpData.Traces(time - 7_200_000_000_000, offset: 2, service: "late",
            attributes: new JsonArray(OtlpData.Attribute("env", "prod"))))!;
        using (var resp = await host.SendJsonAsync("traces", late.ToJsonString(), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        var filtered = await HeadlineAsync("instrumentation_status",
            """{"service":"late","signal":"traces","since":"-15m","attributes":[{"key":"env","value":"prod"}]}""");
        Assert.Contains("traces=no matching events in window", filtered);
        Assert.Contains("no matching traces with event times in window (late records may have arrived)", filtered);
        Assert.DoesNotContain("silent", filtered);

        var inFlight = 2.ToString("x32", CultureInfo.InvariantCulture);
        Assert.Contains("root_missing=true", await HeadlineAsync("traces_slowest", "{}"));
        var trace = await HeadlineAsync("traces_get", $$"""{"trace_id":"{{inFlight}}"}""");
        Assert.Contains("root missing (in-flight or incomplete trace)", trace);
        Assert.DoesNotContain("root_missing", trace);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Headline_TruncatedResults_AndCrossPageMaxBytesAndIsoSince_WorkOverMcpHost()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);

        var baseNano = TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-10));
        // Seed 12 traces (guaranteed to exceed max_bytes=1024 in traces_slowest); make trace 1 carry 20 spans so
        // traces_get truncates under max_bytes=2048.
        using (var resp = await host.SendJsonAsync("traces", OtlpData.Traces(baseNano, 12), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        var multiSpanTraceId = 1.ToString("x32", CultureInfo.InvariantCulture);
        var rootSpanId = 1.ToString("x16", CultureInfo.InvariantCulture);
        var childBatch = JsonNode.Parse(OtlpData.Traces(baseNano + 50_000, 19, offset: 100))!;
        foreach (var span in childBatch["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray())
        {
            span!["traceId"] = multiSpanTraceId;
            span["parentSpanId"] = rootSpanId;
        }

        using (var resp = await host.SendJsonAsync("traces", childBatch.ToJsonString(), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        // 1. Truncated list headline shows "returned of matched results (truncated)".
        var cut = await host.CallAsync("traces_slowest", """{"limit":2,"since":"PT1H"}""", context.CancellationToken);
        Assert.AreNotEqual(true, cut.IsError);
        var cutHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(cut.Content[0]).Text;
        Assert.Contains("2 of 12 results (truncated)", cutHeadline);

        // 2. Non-truncated list headline keeps "12 results;" without "(truncated)".
        var full = await host.CallAsync("traces_slowest", """{"limit":12,"since":"PT1H"}""", context.CancellationToken);
        Assert.AreNotEqual(true, full.IsError);
        var fullHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(full.Content[0]).Text;
        Assert.Contains("12 results;", fullHeadline);
        Assert.DoesNotContain("(truncated)", fullHeadline);

        // 3. A truncated single entity names how many of its paged spans came back, not "1 result".
        var pagedTrace = await host.CallAsync("traces_get",
            new JsonObject
            {
                ["trace_id"] = multiSpanTraceId,
                ["fields"] = new JsonArray("trace_id", "span_count", "spans"),
                ["max_bytes"] = 2048
            }.ToJsonString(),
            context.CancellationToken);
        var traceHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(pagedTrace.Content[0]).Text;
        Assert.AreNotEqual(true, pagedTrace.IsError, traceHeadline);
        Assert.IsTrue(Content(pagedTrace).GetProperty("freshness").GetProperty("truncated").GetBoolean());
        var pagedSpans = Content(pagedTrace).GetProperty("trace").GetProperty("spans").GetArrayLength();
        Assert.IsLessThan(20, pagedSpans);
        Assert.StartsWith($"traces_get: {pagedSpans} of 20 spans (truncated);", traceHeadline);

        // 4. Changing max_bytes across pages succeeds over the live MCP host.
        var page1 = await host.CallAsync("traces_slowest", """{"limit":12,"max_bytes":1024,"since":"PT1H"}""",
            context.CancellationToken);
        Assert.AreNotEqual(true, page1.IsError);
        var page1Json = Content(page1);
        Assert.IsTrue(page1Json.TryGetProperty("next_cursor", out var nextCursor));
        var page1Headline = Assert.IsExactInstanceOfType<TextContentBlock>(page1.Content[0]).Text;
        Assert.Contains("of 12 results (truncated)", page1Headline);

        var page2 = await host.CallAsync("traces_slowest",
            new JsonObject
            {
                ["limit"] = 12,
                ["since"] = "PT1H",
                ["cursor"] = nextCursor.GetString()
            }.ToJsonString(),
            context.CancellationToken);
        Assert.AreNotEqual(true, page2.IsError, page2.Content[0].ToString());
        Assert.AreEqual(12,
            page1Json.GetProperty("traces").GetArrayLength() +
            Content(page2).GetProperty("traces").GetArrayLength());
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task Headline_SessionRows_NameTruncatedToolCallsAndCaveatOnlyZerosThatMayBeUnobserved()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);
        var now = TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-5));
        const string Caveat = "unobserved_fields omitted by fields, so a 0, an empty or a missing value may mean unobserved.";

        // An agy session: one chat span with tokens and 12 execute_tool spans.
        using (var resp = await host.SendJsonAsync("traces", OtlpData.Traces(now, service: "agy", operation: "chat gemini-4-neon-b",
                   attributes: new JsonArray(OtlpData.Attribute("gen_ai.conversation.id", "e2e-conv-tools"),
                       OtlpData.Attribute("gen_ai.operation.name", "chat"),
                       OtlpData.Attribute("gen_ai.response.model", "gemini-4-neon-b"),
                       new JsonObject { ["key"] = "gen_ai.usage.input_tokens", ["value"] = new JsonObject { ["intValue"] = "40" } })),
                   context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        using (var resp = await host.SendJsonAsync("traces", OtlpData.Traces(now + 1_000_000, 12, offset: 100, service: "agy",
                   operation: "execute_tool run_command",
                   attributes: new JsonArray(OtlpData.Attribute("gen_ai.conversation.id", "e2e-conv-tools"),
                       OtlpData.Attribute("gen_ai.operation.name", "execute_tool"),
                       OtlpData.Attribute("gen_ai.tool.name", "run_command"))),
                   context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        // A Claude Code session that ran Bash without OTEL_LOG_TOOL_DETAILS, and a hook log of it from heavy.
        await SendLogAsync("claude-code", "api_request", now,
            ("model", "\"claude-opus-5-5\""), ("cost_usd_micros", "{\"intValue\":\"23966185\"}"));
        await SendLogAsync("claude-code", "tool_result", now + 1_000_000,
            ("tool_name", "\"Bash\""), ("tool_use_id", "\"toolu_e2e_1\""), ("success", "\"true\""));
        await SendLogAsync("heavy", null, now + 2_000_000);

        // sessions_get pages tool_calls: the headline says how many of the session's tool calls came back.
        var paged = await host.CallAsync("sessions_get",
            """{"session_id":"e2e-conv-tools","fields":["session_id","tool_call_count","tool_calls"],"max_bytes":1024}""",
            context.CancellationToken);
        var pagedHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(paged.Content[0]).Text;
        Assert.AreNotEqual(true, paged.IsError, pagedHeadline);
        Assert.IsTrue(Content(paged).GetProperty("freshness").GetProperty("truncated").GetBoolean(), pagedHeadline);
        var pagedCalls = Content(paged).GetProperty("session").GetProperty("tool_calls").GetArrayLength();
        Assert.IsLessThan(12, pagedCalls);
        Assert.StartsWith($"sessions_get: {pagedCalls} of 12 tool_calls (truncated);", pagedHeadline);

        // The caveat names a projected 0 or empty value only where it may mean unobserved.
        foreach (var (tool, arguments, caveat) in new[]
                 {
                     // efforts is not observed from GenAI spans, and telemetry_source is not projected.
                     ("sessions_search", """{"service":"agy","fields":["session_id","input_tokens","efforts","tool_failure_count"]}""", true),
                     // Measured cost and tool count of a Claude Code session are not in question.
                     ("sessions_search", """{"service":"claude-code","fields":["session_id","telemetry_source","cost_usd_micros","tool_call_count"]}""", false),
                     // Bash ran without tool details: an empty commits list may mean unobserved.
                     ("sessions_get", """{"session_id":"e2e-cc-001","fields":["session_id","telemetry_source","commits"]}""", true),
                     // For the same reason its Bash call names no command.
                     ("sessions_get", """{"session_id":"e2e-cc-001","fields":["session_id","telemetry_source","tool_calls"]}""", true),
                     // Under service=heavy only the hook log is read: its zeros describe the filtered view.
                     ("sessions_search", """{"service":"heavy","fields":["session_id","telemetry_source","cost_usd_micros","tool_call_count"]}""", true)
                 })
        {
            var call = await host.CallAsync(tool, arguments, context.CancellationToken);
            var text = Assert.IsExactInstanceOfType<TextContentBlock>(call.Content[0]).Text;
            Assert.AreNotEqual(true, call.IsError, text);
            Assert.AreEqual(1, Content(call).GetProperty("freshness").GetProperty("returned").GetInt32(), arguments + ": " + text);
            Assert.AreEqual(caveat, text.Contains(Caveat, StringComparison.Ordinal), arguments + ": " + text);
        }

        // Unprojected, the filtered Claude Code row keeps its source and names its zeros unobserved.
        var heavy = await host.CallAsync("sessions_search", """{"service":"heavy"}""", context.CancellationToken);
        var heavyHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(heavy.Content[0]).Text;
        Assert.Contains("telemetry_source=\"claude_code_logs\"", heavyHeadline);
        Assert.Contains("cost_usd_micros=unobserved", heavyHeadline);
        Assert.Contains("tool_call_count=unobserved", heavyHeadline);

        // Caveat checks every returned session on the page, not only the first three shown in headline details.
        for (var i = 1; i <= 3; i++)
        {
            await SendLogForSessionAsync($"e2e-cc-top-{i}", "claude-code", "api_request", now + (ulong)(10 + i) * 1_000_000UL,
                ("model", "\"claude-opus-5-5\""), ("cost_usd_micros", "{\"intValue\":\"1000\"}"));
        }

        var fourRows = await host.CallAsync("sessions_search",
            """{"fields":["session_id","telemetry_source","cost_usd_micros"]}""", context.CancellationToken);
        var fourHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(fourRows.Content[0]).Text;
        Assert.AreNotEqual(true, fourRows.IsError, fourHeadline);
        Assert.IsGreaterThanOrEqualTo(4, Content(fourRows).GetProperty("sessions").GetArrayLength(), fourHeadline);
        Assert.Contains(Caveat, fourHeadline);

        async Task SendLogAsync(string service, string? eventName, ulong time, params (string Key, string Value)[] attributes) =>
            await SendLogForSessionAsync("e2e-cc-001", service, eventName, time, attributes);

        async Task SendLogForSessionAsync(string sessionId, string service, string? eventName, ulong time,
            params (string Key, string Value)[] attributes)
        {
            var payload = JsonNode.Parse(OtlpData.Logs(time, body: eventName is null ? "hook checked" : "claude_code." + eventName,
                service: service, sessionId: sessionId))!;
            var record = payload["resourceLogs"]![0]!["scopeLogs"]![0]!["logRecords"]![0]!;
            if (eventName is not null)
                record["eventName"] = eventName;
            foreach (var (key, value) in attributes)
            {
                var parsed = JsonNode.Parse(value)!;
                record["attributes"]!.AsArray().Add((JsonNode)new JsonObject
                {
                    ["key"] = key,
                    ["value"] = parsed is JsonObject typed ? typed : new JsonObject { ["stringValue"] = parsed.GetValue<string>() }
                });
            }

            using var resp = await host.SendJsonAsync("logs", payload.ToJsonString(), context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        }
    }
}
