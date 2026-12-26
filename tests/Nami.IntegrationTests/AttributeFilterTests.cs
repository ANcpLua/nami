using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Ingestion;
using Nami.Collector.Ingestion.Primitives;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace Nami.IntegrationTests;

/// <summary>
///     Verifies <c>session_id</c> and <c>attributes</c> filtering across all six read tools (T14):
///     <list type="bullet">
///         <item>The product's SQL answers match the in-memory oracle (ToolOracle) byte-for-byte.</item>
///         <item>Matches both record attributes and resource attributes, plus typed <c>session_id</c> columns.</item>
///         <item>Handles strings, empty strings, booleans, 64-bit ints, doubles, NaN, arrays, kvlists, nulls, and special keys.</item>
///         <item>Isolates individual Claude Code sessions in the recorded multi-session OTLP capture.</item>
///     </list>
/// </summary>
[TestClass]
[TestCategory("Integration")]
[DependsOn(typeof(IngestStoreTests), nameof(IngestStoreTests.Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
public sealed class AttributeFilterTests(TestContext context)
{
    private static readonly DateTimeOffset s_now =
        DateTimeOffset.Parse("2026-12-14T12:00:00Z", CultureInfo.InvariantCulture);

    private static string TraceId(int number) => number.ToString("x32", CultureInfo.InvariantCulture);
    private static string SpanId(int number) => number.ToString("x16", CultureInfo.InvariantCulture);

    [TestMethod]
    public async Task LiveSqlAndFrozenSnapshot_SessionAndAttributeFilters_MatchByteForByteAcrossAllSixTools()
    {
        var path = Path.Combine(
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            "attr-filter-parity.duckdb");
        var clock = new FakeTimeProvider(s_now);
        var baseNs = TestData.Nanos(s_now.AddMinutes(-10));
        await using var store = new DuckDbStore(path, timeProvider: clock);

        var traceSess1 = TraceId(1);
        var traceSess2 = TraceId(2);
        var traceResSess = TraceId(3);
        var traceTyped = TraceId(4);

        // Seed spans across multiple sessions, resource vs record attributes, multi-span trace, and complex AnyValues.
        var spans = new List<SpanStorageRow>
        {
            // Multi-span trace in sess-1: root span has session.id + resource env=prod; child span has tool_name=Bash.
            new()
            {
                ProjectId = "default",
                TraceId = traceSess1,
                SpanId = SpanId(1),
                ParentSpanId = null,
                SessionId = "sess-1",
                Name = "claude_code.interaction",
                Kind = 1,
                StartTimeUnixNano = baseNs,
                EndTimeUnixNano = baseNs + 80_000_000,
                DurationNs = 80_000_000,
                StatusCode = 1,
                ServiceName = "claude-code",
                AttributesJson = """{"session.id":"sess-1","gen_ai.agent.name":"worker-1","empty.key":"","null.key":null}""",
                ResourceJson = """{"service.name":"claude-code","service.version":"2.1.347","deployment.environment.name":"prod"}"""
            },
            new()
            {
                ProjectId = "default",
                TraceId = traceSess1,
                SpanId = SpanId(2),
                ParentSpanId = SpanId(1),
                SessionId = "sess-1",
                Name = "claude_code.tool",
                Kind = 1,
                StartTimeUnixNano = baseNs + 10_000_000,
                EndTimeUnixNano = baseNs + 70_000_000,
                DurationNs = 60_000_000,
                StatusCode = 2,
                ServiceName = "claude-code",
                AttributesJson = """{"session.id":"sess-1","tool_name":"Bash","error.type":"ToolError","retry":true,"attempt":{"type":"int","value":"3"}}""",
                ResourceJson = """{"service.name":"claude-code","service.version":"2.1.347","deployment.environment.name":"prod"}"""
            },
            // Trace in sess-2 on same service with a different error.
            new()
            {
                ProjectId = "default",
                TraceId = traceSess2,
                SpanId = SpanId(3),
                ParentSpanId = null,
                SessionId = "sess-2",
                Name = "claude_code.interaction",
                Kind = 1,
                StartTimeUnixNano = baseNs + 1_000_000,
                EndTimeUnixNano = baseNs + 150_000_000,
                DurationNs = 149_000_000,
                StatusCode = 2,
                ServiceName = "claude-code",
                AttributesJson = """{"session.id":"sess-2","gen_ai.agent.name":"worker-2","error.type":"OtherSessionError","retry":false}""",
                ResourceJson = """{"service.name":"claude-code","service.version":"2.1.348","deployment.environment.name":"staging"}"""
            },
            // Trace where session.id sits ONLY on resource_json (and session_id column is null, simulating legacy row).
            new()
            {
                ProjectId = "default",
                TraceId = traceResSess,
                SpanId = SpanId(4),
                ParentSpanId = null,
                SessionId = null,
                Name = "worker.job",
                Kind = 2,
                StartTimeUnixNano = baseNs + 2_000_000,
                EndTimeUnixNano = baseNs + 42_000_000,
                DurationNs = 40_000_000,
                StatusCode = 2,
                ServiceName = "worker-svc",
                AttributesJson = """{"error.type":"ResourceSessionError"}""",
                ResourceJson = """{"service.name":"worker-svc","session.id":"sess-resource-only","service.version":"1.0.0"}"""
            },
            // Trace with complex value types (double, NaN, array, kvlist) and special keys (quotes, backslash, unicode, brackets).
            new()
            {
                ProjectId = "default",
                TraceId = traceTyped,
                SpanId = SpanId(5),
                ParentSpanId = null,
                SessionId = "sess-typed",
                Name = "complex.op",
                Kind = 1,
                StartTimeUnixNano = baseNs + 3_000_000,
                EndTimeUnixNano = baseNs + 23_000_000,
                DurationNs = 20_000_000,
                StatusCode = 1,
                ServiceName = "typed-svc",
                AttributesJson = """{"session.id":"sess-typed","cost_usd":{"type":"double","value":0.125},"bad_num":{"type":"double","value":"NaN"},"tags":["a","b"],"meta":{"type":"kvlist","values":{"k":"v"}},"odd\"key\\x":"hit-quoted","a[0].$x":"hit-bracket","schlüssel":"wert"}""",
                ResourceJson = """{"service.name":"typed-svc"}"""
            }
        };
        await store.EnqueueAsync(new SpanBatch(spans), context.CancellationToken);

        // Seed logs across sessions and types.
        var logs = new List<LogStorageRow>
        {
            new()
            {
                ProjectId = "default",
                LogId = "log-s1-ok",
                TraceId = traceSess1,
                SpanId = SpanId(1),
                SessionId = "sess-1",
                TimeUnixNano = baseNs + 15_000_000,
                ObservedTimeUnixNano = baseNs + 15_000_000,
                ReceivedTimeUnixNano = baseNs + 15_000_000,
                SeverityNumber = 9,
                SeverityText = "INFO",
                Body = "\"claude_code.api_request completed\"",
                ServiceName = "claude-code",
                AttributesJson = """{"session.id":"sess-1","model":"claude-opus-5-5","attempt":{"type":"int","value":"3"}}""",
                ResourceJson = """{"service.name":"claude-code","deployment.environment.name":"prod"}"""
            },
            new()
            {
                ProjectId = "default",
                LogId = "log-s2-err",
                TraceId = traceSess2,
                SpanId = SpanId(3),
                EventName = "exception",
                SessionId = "sess-2",
                TimeUnixNano = baseNs + 20_000_000,
                ObservedTimeUnixNano = baseNs + 20_000_000,
                ReceivedTimeUnixNano = baseNs + 20_000_000,
                SeverityNumber = 17,
                SeverityText = "ERROR",
                Body = "\"claude_code.api_request failed\"",
                ServiceName = "claude-code",
                AttributesJson = """{"session.id":"sess-2","exception.type":"ApiFailure"}""",
                ResourceJson = """{"service.name":"claude-code","deployment.environment.name":"staging"}"""
            },
            new()
            {
                ProjectId = "default",
                LogId = "log-res-sess",
                TraceId = traceResSess,
                SpanId = SpanId(4),
                SessionId = null,
                TimeUnixNano = baseNs + 25_000_000,
                ObservedTimeUnixNano = baseNs + 25_000_000,
                ReceivedTimeUnixNano = baseNs + 25_000_000,
                SeverityNumber = 9,
                SeverityText = "INFO",
                Body = "\"claude_code.api_request resource-scoped\"",
                ServiceName = "worker-svc",
                AttributesJson = """{"cost_usd":{"type":"double","value":0.125},"odd\"key\\x":"hit-quoted"}""",
                ResourceJson = """{"service.name":"worker-svc","session.id":"sess-resource-only"}"""
            }
        };
        await store.InsertLogsAsync(logs, context.CancellationToken);

        // Seed metrics for sess-1 only so sources_status sees metrics active for sess-1 and silent for sess-2.
        var metricsJson = new JsonObject
        {
            ["resourceMetrics"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject
                {
                    ["attributes"] = new JsonArray(
                        OtlpData.Attribute("nami.project.id", "default"),
                        OtlpData.Attribute("service.name", "claude-code"),
                        OtlpData.Attribute("service.version", "2.1.347"),
                        OtlpData.Attribute("deployment.environment.name", "prod"))
                },
                ["scopeMetrics"] = new JsonArray(new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = "com.anthropic.claude_code" },
                    ["metrics"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "claude_code.cost.usage",
                        ["sum"] = new JsonObject
                        {
                            ["aggregationTemporality"] = 2,
                            ["isMonotonic"] = true,
                            ["dataPoints"] = new JsonArray(new JsonObject
                            {
                                ["startTimeUnixNano"] = baseNs.ToString(CultureInfo.InvariantCulture),
                                ["timeUnixNano"] = (baseNs + 30_000_000).ToString(CultureInfo.InvariantCulture),
                                ["asDouble"] = 0.05,
                                ["attributes"] = new JsonArray(OtlpData.Attribute("session.id", "sess-1"))
                            })
                        }
                    })
                })
            })
        }.ToJsonString();
        await StorageTestData.SeedMetrics(store, metricsJson, context.CancellationToken);

        // Seed a second resource observation for worker-svc carrying sess-resource-only with version change.
        clock.Advance(TimeSpan.FromSeconds(1));
        var changeTrace = JsonNode.Parse(OtlpData.Traces(baseNs + 50_000_000, offset: 50, service: "worker-svc"))!;
        var resAttrs = changeTrace["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray();
        resAttrs.Add((JsonNode)OtlpData.Attribute("session.id", "sess-resource-only"));
        resAttrs.Add((JsonNode)OtlpData.Attribute("service.version", "1.1.0"));
        await StorageTestData.SeedTraces(store, changeTrace.ToJsonString(), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));

        var tools = new NamiToolService(store);
        var cases = new (string Tool, string Args)[]
        {
            // sources_status
            ("sources_status", """{"session_id":"sess-1"}"""),
            ("sources_status", """{"session_id":"sess-2"}"""),
            ("sources_status", """{"session_id":"sess-resource-only"}"""),
            ("sources_status", """{"session_id":"no-such-session"}"""),
            ("sources_status", """{"service":"claude-code","session_id":"no-such-session"}"""),
            ("sources_status", """{"attributes":[{"key":"cost_usd","value":"0.125"}]}"""),
            ("sources_status", """{"attributes":[{"key":"odd\"key\\x","value":"hit-quoted"}]}"""),
            // errors_recent
            ("errors_recent", """{"session_id":"sess-1"}"""),
            ("errors_recent", """{"session_id":"sess-2"}"""),
            ("errors_recent", """{"session_id":"sess-resource-only"}"""),
            ("errors_recent", """{"session_id":"sess-1","attributes":[{"key":"retry","value":"true"},{"key":"attempt","value":"3"}]}"""),
            ("errors_recent", """{"attributes":[{"key":"deployment.environment.name","value":"prod"}]}"""),
            // traces_slowest
            ("traces_slowest", """{"session_id":"sess-1"}"""),
            ("traces_slowest", """{"session_id":"sess-1","attributes":[{"key":"tool_name","value":"Bash"}]}"""),
            ("traces_slowest", """{"session_id":"sess-resource-only"}"""),
            ("traces_slowest", """{"attributes":[{"key":"empty.key","value":""}]}"""),
            ("traces_slowest", """{"attributes":[{"key":"null.key","value":""}]}"""),
            ("traces_slowest", """{"attributes":[{"key":"cost_usd","value":"0.125"}]}"""),
            ("traces_slowest", """{"attributes":[{"key":"bad_num","value":"NaN"}]}"""),
            ("traces_slowest", """{"attributes":[{"key":"tags","value":"[\"a\",\"b\"]"}]}"""),
            ("traces_slowest", """{"attributes":[{"key":"meta","value":"{\"kind\":\"kvlist\",\"values\":{\"k\":\"v\"}}"}]}"""),
            ("traces_slowest", """{"attributes":[{"key":"odd\"key\\x","value":"hit-quoted"}]}"""),
            ("traces_slowest", """{"attributes":[{"key":"a[0].$x","value":"hit-bracket"}]}"""),
            ("traces_slowest", """{"attributes":[{"key":"schlüssel","value":"wert"}]}"""),
            ("traces_slowest", """{"session_id":"sess-1","attributes":[{"key":"session.id","value":"sess-1"}]}"""),
            ("traces_slowest", """{"session_id":"sess-1","attributes":[{"key":"session.id","value":"sess-2"}]}"""),
            // logs_search
            ("logs_search", """{"query":"claude_code.api_request","session_id":"sess-1"}"""),
            ("logs_search", """{"query":"claude_code.api_request","session_id":"sess-2"}"""),
            ("logs_search", """{"query":"claude_code.api_request","session_id":"sess-resource-only"}"""),
            ("logs_search", """{"query":"claude_code.api_request","attributes":[{"key":"cost_usd","value":"0.125"}]}"""),
            ("logs_search", """{"query":"claude_code.api_request","attributes":[{"key":"odd\"key\\x","value":"hit-quoted"}]}"""),
            ("logs_search", """{"query":"claude_code.api_request","attributes":[{"key":"attempt","value":"3"},{"key":"deployment.environment.name","value":"prod"}]}"""),
            // changes_recent
            ("changes_recent", """{"session_id":"sess-resource-only"}"""),
            ("changes_recent", """{"attributes":[{"key":"deployment.environment.name","value":"prod"}]}"""),
            ("changes_recent", """{"session_id":"sess-1"}"""),
            // conventions_check, whose names are read by SQL and, for a filter SQL cannot decide, from the rows
            ("conventions_check", """{"names":["http.method","tool_name","session.id"],"session_id":"sess-1"}"""),
            ("conventions_check", """{"names":["service.name"],"session_id":"sess-resource-only"}"""),
            ("conventions_check", """{"names":["cost_usd","service.name"],"attributes":[{"key":"cost_usd","value":"0.125"}]}"""),
            ("conventions_check", """{"names":["tags","service.name"],"attributes":[{"key":"tags","value":"[\"a\",\"b\"]"}]}"""),
            ("conventions_check", """{"names":["odd\"key\\x"],"attributes":[{"key":"odd\"key\\x","value":"hit-quoted"}]}"""),
            // traces_get (matching and non-matching)
            ("traces_get", $$$"""{"trace_id":"{{{traceSess1}}}","session_id":"sess-1","attributes":[{"key":"tool_name","value":"Bash"}]}"""),
            ("traces_get", $$$"""{"trace_id":"{{{traceResSess}}}","session_id":"sess-resource-only"}"""),
            ("traces_get", $$$"""{"trace_id":"{{{traceTyped}}}","attributes":[{"key":"odd\"key\\x","value":"hit-quoted"}]}""")
        };

        foreach (var (tool, args) in cases)
        {
            using var doc = JsonDocument.Parse(args);
            var live = await tools.InvokeAsync(tool, doc.RootElement, "default", context.CancellationToken);
            Assert.IsFalse(live.IsError, $"{tool} {args} live failed: {live.Content.GetRawText()}");
            var snapshotId = live.Content.GetProperty("snapshot_id").GetString();

            var snapshot = await store.ReadSnapshotAsync("default", snapshotId, context.CancellationToken);
            var frozen = ToolOracle.Run(tool, snapshot, doc.RootElement);
            Assert.IsFalse(frozen.IsError, $"{tool} {args} frozen failed: {frozen.Content.GetRawText()}");
            Assert.AreEqual(frozen.Content.GetRawText(), live.Content.GetRawText(),
                $"Mismatch between the in-memory oracle and the product's SQL for {tool} {args}");
        }

        // Spot-check exact semantic results on key queries:
        // 1. sources_status for sess-1 has traces, metrics, and logs ALL active for claude-code only.
        var sess1Sources = await CallAsync(tools, "sources_status", """{"session_id":"sess-1"}""");
        var sess1Svc = Assert.ContainsSingle(sess1Sources.GetProperty("services").EnumerateArray().ToArray());
        Assert.AreEqual("claude-code", sess1Svc.GetProperty("service").GetString());
        foreach (var signal in sess1Svc.GetProperty("signals").EnumerateArray())
            Assert.AreEqual("active", signal.GetProperty("kind").GetString(), signal.GetRawText());

        // 2. sources_status for sess-2 has traces & logs active, metrics silent!
        var sess2Sources = await CallAsync(tools, "sources_status", """{"session_id":"sess-2"}""");
        var sess2Svc = Assert.ContainsSingle(sess2Sources.GetProperty("services").EnumerateArray().ToArray());
        var sess2BySignal = sess2Svc.GetProperty("signals").EnumerateArray()
            .ToDictionary(static s => s.GetProperty("signal").GetString()!, static s => s.GetProperty("kind").GetString()!);
        Assert.AreEqual("active", sess2BySignal["traces"]);
        Assert.AreEqual("silent", sess2BySignal["metrics"]);
        Assert.AreEqual("active", sess2BySignal["logs"]);

        // 3. sources_status for nonexistent session returns 0 services when service is omitted,
        //    and 1 silent service when service is explicitly named.
        var noneSources = await CallAsync(tools, "sources_status", """{"session_id":"no-such-session"}""");
        Assert.AreEqual(0, noneSources.GetProperty("services").GetArrayLength());
        var namedSilent = await CallAsync(tools, "sources_status",
            """{"service":"claude-code","session_id":"no-such-session"}""");
        var namedSvc = Assert.ContainsSingle(namedSilent.GetProperty("services").EnumerateArray().ToArray());
        Assert.AreEqual("claude-code", namedSvc.GetProperty("service").GetString());
        foreach (var signal in namedSvc.GetProperty("signals").EnumerateArray())
            Assert.AreEqual("silent", signal.GetProperty("kind").GetString());

        // 4. errors_recent for sess-1 returns only ToolError (not OtherSessionError or ApiFailure).
        var sess1Errors = await CallAsync(tools, "errors_recent", """{"session_id":"sess-1"}""");
        var errGroup = Assert.ContainsSingle(sess1Errors.GetProperty("groups").EnumerateArray().ToArray());
        Assert.AreEqual("ToolError", errGroup.GetProperty("error_type").GetString());

        // 5. traces_slowest with child attribute tool_name=Bash returns full multi-span traceSess1 with root name & full 80ms duration.
        var bashTraces = await CallAsync(tools, "traces_slowest",
            """{"session_id":"sess-1","attributes":[{"key":"tool_name","value":"Bash"}]}""");
        var bashTrace = Assert.ContainsSingle(bashTraces.GetProperty("traces").EnumerateArray().ToArray());
        Assert.AreEqual(traceSess1, bashTrace.GetProperty("trace_id").GetString());
        Assert.AreEqual("claude_code.interaction", bashTrace.GetProperty("operation").GetString());
        Assert.AreEqual(80d, bashTrace.GetProperty("duration_ms").GetDouble());

        // 6. null.key must NOT match empty string "", whereas empty.key MUST match "".
        var emptyMatch = await CallAsync(tools, "traces_slowest", """{"attributes":[{"key":"empty.key","value":""}]}""");
        Assert.AreEqual(1, emptyMatch.GetProperty("traces").GetArrayLength());
        var nullMatch = await CallAsync(tools, "traces_slowest", """{"attributes":[{"key":"null.key","value":""}]}""");
        Assert.AreEqual(0, nullMatch.GetProperty("traces").GetArrayLength());

        // 7. Conflicting session_id and attributes[{key: "session.id"}] returns 0 matches (logical AND).
        var conflict = await CallAsync(tools, "traces_slowest",
            """{"session_id":"sess-1","attributes":[{"key":"session.id","value":"sess-2"}]}""");
        Assert.AreEqual(0, conflict.GetProperty("traces").GetArrayLength());

        // 8. traces_get returns whole trace (both spans) when matching, and not_found when filter does not match.
        var fullTrace = await CallAsync(tools, "traces_get",
            $$$"""{"trace_id":"{{{traceSess1}}}","attributes":[{"key":"tool_name","value":"Bash"}]}""");
        Assert.AreEqual(2, fullTrace.GetProperty("trace").GetProperty("span_count").GetInt32());

        using var mismatchDoc = JsonDocument.Parse($$$"""{"trace_id":"{{{traceSess1}}}","session_id":"sess-2"}""");
        var notFoundLive = await tools.InvokeAsync("traces_get", mismatchDoc.RootElement, "default",
            context.CancellationToken);
        Assert.IsTrue(notFoundLive.IsError);
        Assert.AreEqual("not_found", notFoundLive.Content.GetProperty("code").GetString());
        Assert.AreEqual("trace_id", notFoundLive.Content.GetProperty("field").GetString());

        // 9. changes_recent with session_id="sess-resource-only" returns worker-svc's version changes only.
        var resChanges = await CallAsync(tools, "changes_recent", """{"session_id":"sess-resource-only"}""");
        var changesArr = resChanges.GetProperty("changes").EnumerateArray().ToArray();
        Assert.HasCount(2, changesArr);
        Assert.IsTrue(changesArr.All(static c => c.GetProperty("service").GetString() == "worker-svc"));
    }

    [TestMethod]
    public async Task ResourceSessionId_PopulatesTypedSessionColumnAndSessionCount()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(s_now.AddSeconds(-5));

        var tracePayload = JsonNode.Parse(OtlpData.Traces(time))!;
        tracePayload["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray()
            .Add((JsonNode)OtlpData.Attribute("session.id", "res-sess-42"));
        await StorageTestData.SeedTraces(store, tracePayload.ToJsonString(), context.CancellationToken);

        var logPayload = JsonNode.Parse(OtlpData.Logs(time, "resource session log"))!;
        logPayload["resourceLogs"]![0]!["resource"]!["attributes"]!.AsArray()
            .Add((JsonNode)OtlpData.Attribute("session.id", "res-sess-42"));
        await StorageTestData.SeedLogs(store, logPayload.ToJsonString(), clock, context.CancellationToken);

        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.AreEqual("res-sess-42", Assert.ContainsSingle(snapshot.Spans).SessionId);
        Assert.AreEqual("res-sess-42", Assert.ContainsSingle(snapshot.Logs).SessionId);

        var stats = await store.GetStorageStatsAsync("default", context.CancellationToken);
        Assert.AreEqual(1L, stats.SessionCount);
    }

    [TestMethod]
    public async Task Cursor_ChangingSessionIdOrAttributes_Refused()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var attrs = new JsonArray(OtlpData.Attribute("session.id", "sess-page"));
        await StorageTestData.SeedTraces(store,
            OtlpData.Traces(TestData.Nanos(s_now.AddSeconds(-1)), 30, attributes: attrs),
            context.CancellationToken);

        var tools = new NamiToolService(store);
        var first = await CallAsync(tools, "traces_slowest",
            """{"session_id":"sess-page","limit":100,"max_bytes":1024}""");
        var cursor = first.GetProperty("next_cursor").GetString();

        using var changedSession = JsonDocument.Parse(
            new JsonObject { ["session_id"] = "other-sess", ["limit"] = 100, ["max_bytes"] = 1024, ["cursor"] = cursor }
                .ToJsonString());
        var refused = await tools.InvokeAsync("traces_slowest", changedSession.RootElement, "default",
            context.CancellationToken);
        Assert.IsTrue(refused.IsError);
        Assert.AreEqual("cursor", refused.Content.GetProperty("field").GetString());
    }

    [TestMethod]
    public async Task ClaudeCodeMultiSessionCapture_SessionIdIsolatesSingleSession()
    {
        var bodies = ClaudeCodeCapture.SignedIn();
        var maxTime = bodies.Where(static b => b.Signal == "traces")
            .SelectMany(static b => ExportTraceServiceRequest.Parser.ParseFrom(b.Payload).ResourceSpans)
            .SelectMany(static r => r.ScopeSpans).SelectMany(static s => s.Spans)
            .Max(static s => s.EndTimeUnixNano);
        var clock = new FakeTimeProvider(TimeConversions.NanosToDateTimeOffset(maxTime).AddSeconds(5));
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var received = TestData.Nanos(clock.GetUtcNow());
        foreach (var body in bodies)
        {
            switch (body.Signal)
            {
                case "traces":
                    var traces = OtlpConverter.ConvertTraceRequest(ExportTraceServiceRequest.Parser.ParseFrom(body.Payload), received);
                    await store.EnqueueAsync(new SpanBatch(IngestionStorageMapper.ToSpanStorageRows(traces, "default")),
                        context.CancellationToken);
                    break;
                case "logs":
                    var logs = OtlpConverter.ConvertLogs(ExportLogsServiceRequest.Parser.ParseFrom(body.Payload), received);
                    await store.InsertLogsAsync(IngestionStorageMapper.ToLogStorageRows(logs, "default"),
                        context.CancellationToken);
                    break;
                case "metrics":
                    var metrics = OtlpConverter.ConvertMetrics(ExportMetricsServiceRequest.Parser.ParseFrom(body.Payload), received);
                    var rows = MetricStorageMapper.ToStorageRows(metrics, "default");
                    await store.InsertMetricsAsync(rows.Series, rows.Observations, context.CancellationToken);
                    break;
            }
        }

        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var distinctSessions = snapshot.Spans.Select(static s => s.SessionId).OfType<string>()
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Assert.IsGreaterThanOrEqualTo(2, distinctSessions.Length,
            "Fixture must contain at least two distinct Claude Code sessions.");

        var targetSession = distinctSessions[0];
        var tools = new NamiToolService(store);

        var allTraces = await CallAsync(tools, "traces_slowest", """{"since":"-24h","limit":100}""");
        var filteredTraces = await CallAsync(tools, "traces_slowest",
            $$$"""{"since":"-24h","limit":100,"session_id":"{{{targetSession}}}"}""");
        Assert.IsGreaterThan(0, filteredTraces.GetProperty("traces").GetArrayLength());
        Assert.IsLessThan(allTraces.GetProperty("freshness").GetProperty("matched").GetInt32(),
            filteredTraces.GetProperty("freshness").GetProperty("matched").GetInt32());

        // Every returned trace must have at least one span belonging to targetSession.
        var spansByTrace = snapshot.Spans.ToLookup(static s => s.TraceId, StringComparer.Ordinal);
        foreach (var item in filteredTraces.GetProperty("traces").EnumerateArray())
        {
            var tid = item.GetProperty("trace_id").GetString()!;
            Assert.Contains(s => s.SessionId == targetSession, spansByTrace[tid],
                $"Trace {tid} returned for session {targetSession} had no span with that session.id.");
        }

        // logs_search filtered by session_id narrows claude_code.api_request hits to that session.
        var allApiLogs = await CallAsync(tools, "logs_search",
            """{"since":"-24h","query":"claude_code.api_request"}""");
        var sessApiLogs = await CallAsync(tools, "logs_search",
            $$$"""{"since":"-24h","query":"claude_code.api_request","session_id":"{{{targetSession}}}"}""");
        Assert.IsGreaterThan(0, sessApiLogs.GetProperty("records").GetArrayLength());
        Assert.IsLessThan(allApiLogs.GetProperty("freshness").GetProperty("matched").GetInt32(),
            sessApiLogs.GetProperty("freshness").GetProperty("matched").GetInt32());
    }

    private async Task<JsonElement> CallAsync(NamiToolService tools, string tool, string args)
    {
        using var doc = JsonDocument.Parse(args);
        var result = await tools.InvokeAsync(tool, doc.RootElement, "default", context.CancellationToken);
        Assert.IsFalse(result.IsError, $"{tool} {args} failed: {result.Content.GetRawText()}");
        return result.Content;
    }
}
