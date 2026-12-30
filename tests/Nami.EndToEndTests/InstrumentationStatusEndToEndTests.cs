using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;
using ModelContextProtocol.Protocol;
using Nami.Api.Contracts;
using Nami.Tests.Infrastructure;
using static Nami.EndToEndTests.ToolAnswers;

namespace Nami.EndToEndTests;

[TestClass]
[TestCategory("EndToEnd")]
public sealed class InstrumentationStatusEndToEndTests(TestContext context)
{
    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    [DataRow(false, ArgumentsDisplayName = "HTTP MCP instrumentation_status")]
    [DataRow(true, ArgumentsDisplayName = "stdio MCP instrumentation_status")]
    public async Task InstrumentationStatus_OverHttpAndStdio_ReportsObservedScopesSdksLimitsAndPlaybookInstructions(bool stdio)
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, stdio,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);

        // Verify MCP instructions cover all 11 tools and qualify the build diagnostics to .NET applications.
        var instructions = host.Client.ServerInstructions ?? "";
        foreach (var expectedTerm in new[]
                 {
                     "sources_status", "instrumentation_status", "interfaces_status", "errors_recent", "traces_slowest", "traces_get",
                     "logs_search", "changes_recent", "sessions_search", "sessions_get", "conventions_check",
                     "service=\"claude-code\"", ".NET", "NAMI001, NAMI002 and NAMI005"
                 })
        {
            Assert.Contains(expectedTerm, instructions, $"MCP instructions missing '{expectedTerm}': {instructions}");
        }

        // Verify tools/list exposes instrumentation_status with Goal-2 "as observed over OTLP" description.
        var tools = await host.Client.ListToolsAsync(new ListToolsRequestParams(), context.CancellationToken);
        var tool = Assert.ContainsSingle(tools.Tools.Where(static t => t.Name == "instrumentation_status").ToArray());
        Assert.Contains("as observed over OTLP", tool.Description ?? "");
        Assert.IsTrue(tool.Annotations?.ReadOnlyHint);
        Assert.IsTrue(tool.Annotations?.IdempotentHint);
        Assert.IsFalse(tool.Annotations?.DestructiveHint);
        Assert.IsFalse(tool.Annotations?.OpenWorldHint);

        // Seed Paperless-like traces + metrics (no logs), carrying telemetry.sdk.* and service.version.
        var now = TimeProvider.System.GetUtcNow().AddSeconds(-2);
        var time = TestData.Nanos(now);
        var tracePayload = JsonNode.Parse(OtlpData.Traces(time, service: "Paperless.Api"))!;
        var resourceAttrs = tracePayload["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray();
        resourceAttrs.Add((JsonNode)OtlpData.Attribute("service.version", "1.0.0"));
        resourceAttrs.Add((JsonNode)OtlpData.Attribute("telemetry.sdk.name", "opentelemetry"));
        resourceAttrs.Add((JsonNode)OtlpData.Attribute("telemetry.sdk.version", "1.22.0"));
        resourceAttrs.Add((JsonNode)OtlpData.Attribute("telemetry.sdk.language", "dotnet"));
        tracePayload["resourceSpans"]![0]!["scopeSpans"]![0]!["scope"] = new JsonObject
        {
            ["name"] = "Microsoft.AspNetCore",
            ["version"] = "11.0.1"
        };

        var metricPayload = JsonNode.Parse(OtlpData.Metrics(time, service: "Paperless.Api"))!;
        metricPayload["resourceMetrics"]![0]!["scopeMetrics"]![0]!["scope"] = new JsonObject
        {
            ["name"] = "Microsoft.AspNetCore.Server.Kestrel",
            ["version"] = "11.0.1"
        };

        using (var resp = await host.SendJsonAsync("traces", tracePayload.ToJsonString(), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        using (var resp = await host.SendJsonAsync("metrics", metricPayload.ToJsonString(), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        // 1. Full coverage call: traces + metrics active, logs unobserved.
        var full = await host.CallAsync("instrumentation_status", """{"service":"Paperless.Api"}""",
            context.CancellationToken);
        Assert.AreNotEqual(true, full.IsError);
        var fullJson = Content(full);
        Assert.IsNull(ContractJson.Validate("Tools.InstrumentationStatusResult", fullJson));
        var freshness = fullJson.GetProperty("freshness");
        Assert.AreNotEqual(JsonValueKind.Null, freshness.GetProperty("watermark").ValueKind);
        Assert.IsFalse(freshness.GetProperty("complete").GetBoolean());
        Assert.AreSequenceEqual(["logs"],
            freshness.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());

        var coverage = fullJson.GetProperty("coverage");
        Assert.AreEqual(2, coverage.GetProperty("scope_count").GetInt32());
        var sdk = Assert.ContainsSingle(coverage.GetProperty("resource_sdks").EnumerateArray().ToArray());
        Assert.AreEqual("opentelemetry", sdk.GetProperty("telemetry_sdk_name").GetString());
        Assert.AreEqual("1.22.0", sdk.GetProperty("telemetry_sdk_version").GetString());
        Assert.AreSequenceEqual(["signal_never_seen", "build_diagnostics_unavailable"],
            coverage.GetProperty("coverage_limits").EnumerateArray()
                .Select(static l => l.GetProperty("kind").GetString()).ToArray());
        var buildLimitMessage = coverage.GetProperty("coverage_limits")[1].GetProperty("message").GetString();
        Assert.StartsWith("For .NET applications using Nami.Instrumentation, the build reports NAMI001, NAMI002 and NAMI005 on the resource",
            buildLimitMessage);

        var fullHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(full.Content[0]).Text;
        Assert.Contains("Paperless.Api", fullHeadline);
        Assert.Contains("2 observed scopes", fullHeadline);
        Assert.Contains("traces=active, metrics=active, logs=silent", fullHeadline);
        Assert.Contains("no logs arrived (nothing arrived)", fullHeadline);
        Assert.DoesNotContain("ask again after ingestion catches up", fullHeadline);
        Assert.Contains("NAMI001-NAMI005", fullHeadline);

        // 2. Projected fields omitting scopes, scope_count, signals, and coverage_limits: headline must NOT fabricate "0 scopes".
        var projected = await host.CallAsync("instrumentation_status",
            """{"service":"Paperless.Api","fields":["service"]}""", context.CancellationToken);
        Assert.AreNotEqual(true, projected.IsError);
        var projectedHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(projected.Content[0]).Text;
        Assert.DoesNotContain("0 observed", projectedHeadline);
        Assert.Contains("omitted by fields", projectedHeadline);
        Assert.Contains("no logs received yet (nothing arrived)", projectedHeadline);
        Assert.Contains("coverage_limits", projectedHeadline);

        // 3. Narrowed to single active signal: complete window!
        var tracesOnly = await host.CallAsync("instrumentation_status",
            """{"service":"Paperless.Api","signal":"traces"}""", context.CancellationToken);
        Assert.AreNotEqual(true, tracesOnly.IsError);
        Assert.IsTrue(Content(tracesOnly).GetProperty("freshness").GetProperty("complete").GetBoolean());
        var tracesHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(tracesOnly.Content[0]).Text;
        Assert.Contains("1 observed scope", tracesHeadline);
        Assert.Contains("complete window", tracesHeadline);

        // 4. Unknown service refusal uses serviceRequired hint (no omit-service advice).
        var unknown = await host.CallAsync("instrumentation_status", """{"service":"NoSuchService"}""",
            context.CancellationToken);
        Assert.IsTrue(unknown.IsError);
        Assert.AreEqual("not_found", Content(unknown).GetProperty("code").GetString());
        Assert.AreEqual("Use one of the allowed names.", Content(unknown).GetProperty("hint").GetString());
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task InstrumentationStatus_LaggingWatermarkAndPagination_HeadlineReportsLagAndNextCursor()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        string snapshotId;
        await using (var initial = await McpHarness.StartAsync(TestData.HostBinary, false, directory,
                         context.CancellationToken))
        {
            // Seed spans at -60s so they fall inside [start, laggedWatermark) when watermark is patched to -30s.
            var baseNano = TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-60));
            for (var i = 0; i < 12; i++)
            {
                var payload = JsonNode.Parse(OtlpData.Traces(baseNano + (ulong)i * 1_000, offset: i,
                    service: "laggy-svc", operation: $"GET /item/{i:D2}"))!;
                payload["resourceSpans"]![0]!["scopeSpans"]![0]!["scope"] = new JsonObject
                {
                    ["name"] = $"Company.Service.Component{i:D2}.Telemetry",
                    ["version"] = "1.0.0"
                };
                using var response = await initial.SendJsonAsync("traces", payload.ToJsonString(),
                    context.CancellationToken);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            var seed = await initial.CallAsync("instrumentation_status", """{"service":"laggy-svc"}""",
                context.CancellationToken);
            Assert.AreNotEqual(true, seed.IsError);
            snapshotId = Content(seed).GetProperty("snapshot_id").GetString()!;
        }

        // Patch traces watermark behind captured_at in read_snapshots.
        using (var connection = new DuckDBConnection(
                   new DuckDBConnectionStringBuilder { DataSource = Path.Combine(directory, "nami.duckdb") }.ConnectionString))
        {
            connection.Open();
            ulong capturedAt;
            string existingJson;
            using (var read = connection.CreateCommand())
            {
                read.CommandText =
                    "SELECT CAST(captured_at_unix_nano AS VARCHAR), watermarks_json FROM read_snapshots WHERE snapshot_id = $1";
                read.Parameters.Add(new DuckDBParameter { Value = snapshotId });
                using var reader = read.ExecuteReader();
                Assert.IsTrue(reader.Read());
                capturedAt = ulong.Parse(reader.GetString(0), CultureInfo.InvariantCulture);
                existingJson = reader.GetString(1);
            }

            var laggedNano = capturedAt - 30_000_000_000UL;
            var watermarks = JsonNode.Parse(existingJson)!.AsArray();
            foreach (var entry in watermarks)
                entry!.AsObject()["watermarkUnixNano"] = laggedNano;
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE read_snapshots SET watermarks_json = $1 WHERE snapshot_id = $2";
            update.Parameters.Add(new DuckDBParameter { Value = watermarks.ToJsonString() });
            update.Parameters.Add(new DuckDBParameter { Value = snapshotId });
            Assert.AreEqual(1, update.ExecuteNonQuery());
        }

        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false, directory,
            context.CancellationToken);

        // 1. Lagging traces + unobserved metrics/logs -> headline reports both silence and lag retry advice.
        var lagged = await host.CallAsync("instrumentation_status",
            new JsonObject { ["service"] = "laggy-svc", ["snapshot_id"] = snapshotId }.ToJsonString(),
            context.CancellationToken);
        Assert.AreNotEqual(true, lagged.IsError);
        var laggedLimits = Content(lagged).GetProperty("coverage").GetProperty("coverage_limits").EnumerateArray()
            .Select(static l => l.GetProperty("kind").GetString()).ToArray();
        Assert.AreSequenceEqual(
            ["signal_watermark_behind", "signal_never_seen", "signal_never_seen", "build_diagnostics_unavailable"],
            laggedLimits);
        var laggedHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(lagged.Content[0]).Text;
        Assert.Contains("no metrics, logs arrived (nothing arrived)", laggedHeadline);
        Assert.Contains("traces behind window; ask again after ingestion catches up", laggedHeadline);
        Assert.DoesNotContain("build output", laggedHeadline);
        Assert.DoesNotContain("NAMI001-NAMI005", laggedHeadline);

        // 2. Paginated call under max_bytes=1024 -> headline reports partial slice + next_cursor repeat hint.
        var paged = await host.CallAsync("instrumentation_status",
            new JsonObject
            {
                ["service"] = "laggy-svc",
                ["signal"] = "traces",
                ["snapshot_id"] = snapshotId,
                ["fields"] = new JsonArray("service", "scope_count", "scopes"),
                ["max_bytes"] = 1024
            }.ToJsonString(),
            context.CancellationToken);
        Assert.AreNotEqual(true, paged.IsError);
        var pagedJson = Content(paged);
        Assert.IsTrue(pagedJson.TryGetProperty("next_cursor", out var cursor));
        var pagedHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(paged.Content[0]).Text;
        Assert.Contains("of 12 observed scopes", pagedHeadline);
        Assert.Contains("Repeat instrumentation_status with next_cursor as cursor.", pagedHeadline);

        var nextPage = await host.CallAsync("instrumentation_status",
            new JsonObject
            {
                ["service"] = "laggy-svc",
                ["signal"] = "traces",
                ["snapshot_id"] = snapshotId,
                ["fields"] = new JsonArray("service", "scope_count", "scopes"),
                ["max_bytes"] = 1024,
                ["cursor"] = cursor.GetString()
            }.ToJsonString(),
            context.CancellationToken);
        Assert.AreNotEqual(true, nextPage.IsError);
        Assert.IsGreaterThan(0, Content(nextPage).GetProperty("coverage").GetProperty("scopes").GetArrayLength());
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task InstrumentationStatus_HeadlineDotNetQualification_OmitsDotNetBuildForNonDotNetServices()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);

        var time = TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-2));

        async Task SeedSpanAsync(int offset, string service, string scopeName, string? sdkLanguage)
        {
            var payload = JsonNode.Parse(OtlpData.Traces(time + (ulong)offset * 1_000, offset: offset, service: service))!;
            if (sdkLanguage is not null)
            {
                payload["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray()
                    .Add((JsonNode)OtlpData.Attribute("telemetry.sdk.language", sdkLanguage));
            }

            payload["resourceSpans"]![0]!["scopeSpans"]![0]!["scope"] = new JsonObject
            {
                ["name"] = scopeName,
                ["version"] = "1.0.0"
            };
            using var resp = await host.SendJsonAsync("traces", payload.ToJsonString(), context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        }

        await SeedSpanAsync(0, "claude-code", "com.anthropic.claude_code", "js");
        await SeedSpanAsync(1, "scope-system-svc", "System.Net.Http", null);
        await SeedSpanAsync(2, "scope-nami-svc", "Nami.Instrumentation", null);
        await SeedSpanAsync(3, "sdk-dotnet-svc", "MyApp.CustomWorker", "dotnet");

        // Non-.NET service omits the build output and NAMI001-NAMI005 from the headline while retaining the qualified limit.
        var nonDotNet = await host.CallAsync("instrumentation_status", """{"service":"claude-code"}""",
            context.CancellationToken);
        Assert.AreNotEqual(true, nonDotNet.IsError);
        var nonDotNetHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(nonDotNet.Content[0]).Text;
        Assert.DoesNotContain("build output", nonDotNetHeadline);
        Assert.DoesNotContain("NAMI001-NAMI005", nonDotNetHeadline);
        var buildLimit = Content(nonDotNet).GetProperty("coverage").GetProperty("coverage_limits").EnumerateArray()
            .Single(static l => l.GetProperty("kind").GetString() == "build_diagnostics_unavailable");
        Assert.StartsWith("For .NET applications using Nami.Instrumentation,", buildLimit.GetProperty("message").GetString());

        // .NET services detected by scope prefix (System., Nami.) or telemetry_sdk_language == "dotnet" include the suffix.
        foreach (var dotnetService in new[] { "scope-system-svc", "scope-nami-svc", "sdk-dotnet-svc" })
        {
            var res = await host.CallAsync("instrumentation_status",
                new JsonObject { ["service"] = dotnetService }.ToJsonString(), context.CancellationToken);
            Assert.AreNotEqual(true, res.IsError, dotnetService);
            var text = Assert.IsExactInstanceOfType<TextContentBlock>(res.Content[0]).Text;
            Assert.Contains("; when it is built with Nami.Instrumentation, its build output lists NAMI001-NAMI005.", text, dotnetService + ": " + text);
        }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task InstrumentationStatus_NothingMatched_HeadlineAdvisesWideningInsteadOfInvestigating()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);
        var time = TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-2));
        using (var resp = await host.SendJsonAsync("traces", OtlpData.Traces(time, service: "agy"), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        const string Empty = "Next: widen since or drop filters, or sources_status for the services and signals that arrived.";
        const string Investigate = "Next: conventions_check for deprecated names, or errors_recent / traces_slowest";

        var active = await host.CallAsync("instrumentation_status", """{"service":"agy"}""", context.CancellationToken);
        var activeHeadline = Assert.IsExactInstanceOfType<TextContentBlock>(active.Content[0]).Text;
        Assert.AreNotEqual(true, active.IsError, activeHeadline);
        Assert.Contains(Investigate, activeHeadline);
        Assert.DoesNotContain(Empty, activeHeadline);

        foreach (var arguments in new[]
                 {
                     """{"service":"agy","attributes":[{"key":"nonexistent.e2e.key","value":"nope"}]}""",
                     """{"service":"agy","attributes":[{"key":"nonexistent.e2e.key","value":"nope"}],"fields":["signals"]}""",
                     """{"service":"agy","attributes":[{"key":"nonexistent.e2e.key","value":"nope"}],"fields":["coverage_limits"]}""",
                     """{"service":"agy","signal":"traces","attributes":[{"key":"nonexistent.e2e.key","value":"nope"}],"fields":["coverage_limits"]}"""
                 })
        {
            var empty = await host.CallAsync("instrumentation_status", arguments, context.CancellationToken);
            var headline = Assert.IsExactInstanceOfType<TextContentBlock>(empty.Content[0]).Text;
            Assert.AreNotEqual(true, empty.IsError, headline);
            Assert.Contains(Empty, headline, arguments + ": " + headline);
            Assert.DoesNotContain(Investigate, headline, arguments + ": " + headline);
        }
    }

    /// <summary>
    ///     A service built with Nami.Instrumentation sends what its build said (docs/specs/agent-tools.md, Fork 4 B):
    ///     the answer lists it in build_diagnostics instead of build_diagnostics_unavailable, and the headline names it
    ///     instead of pointing to the build output.
    /// </summary>
    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task InstrumentationStatus_ListsTheBuildReport_TheResourceCarries()
    {
        await using var host = await McpHarness.StartAsync(TestData.HostBinary, false,
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            context.CancellationToken);
        const string Unreached = "Program.cs(5,23): warning NAMI005: Logs not reported by nami: a LoggerFactory made with new keeps the providers it is given. Make it with LoggerFactory.Create, or take it from a host [Report.App]";
        const string Untried = "warning NAMI001: A2A 9.9.9 has not been tried with nami (tried: 1.0.0-preview4 on 2026-12-16); its telemetry is passed on as the library reports it, unverified [Report.Lib]";
        var payload = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(TimeProvider.System.GetUtcNow().AddSeconds(-2)), service: "Report.App"))!;
        var resource = payload["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray();
        resource.Add((JsonNode)OtlpData.Attribute("telemetry.sdk.language", "dotnet"));
        resource.Add((JsonNode)OtlpData.Attribute("telemetry.distro.name", "Nami.Instrumentation"));
        resource.Add((JsonNode)OtlpData.Attribute("telemetry.distro.version", "0.1.0"));
        resource.Add(new JsonObject { ["key"] = "nami.build.diagnostic.count", ["value"] = new JsonObject { ["intValue"] = "2" } });
        resource.Add(new JsonObject
        {
            ["key"] = "nami.build.diagnostics",
            ["value"] = new JsonObject
            {
                ["arrayValue"] = new JsonObject
                {
                    ["values"] = new JsonArray(new JsonObject { ["stringValue"] = Untried }, new JsonObject { ["stringValue"] = Unreached })
                }
            }
        });
        resource.Add(new JsonObject { ["key"] = "nami.build.project.count", ["value"] = new JsonObject { ["intValue"] = "3" } });
        resource.Add(new JsonObject
        {
            ["key"] = "nami.build.projects",
            ["value"] = new JsonObject
            {
                ["arrayValue"] = new JsonObject
                {
                    ["values"] = new JsonArray(new JsonObject { ["stringValue"] = "Report.App: 1" },
                        new JsonObject { ["stringValue"] = "Report.Old: unknown" }, new JsonObject { ["stringValue"] = "Report.Lib: 1" })
                }
            }
        });
        using (var resp = await host.SendJsonAsync("traces", payload.ToJsonString(), context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        var answer = await host.CallAsync("instrumentation_status", """{"service":"Report.App"}""", context.CancellationToken);
        var headline = Assert.IsExactInstanceOfType<TextContentBlock>(answer.Content[0]).Text;
        Assert.AreNotEqual(true, answer.IsError, headline);
        var json = Content(answer);
        Assert.IsNull(ContractJson.Validate("Tools.InstrumentationStatusResult", json));
        var coverage = json.GetProperty("coverage");
        var limits = coverage.GetProperty("coverage_limits").EnumerateArray().Select(static limit => limit.GetProperty("kind").GetString()).ToArray();
        Assert.DoesNotContain("build_diagnostics_unavailable", limits);
        Assert.Contains("build_projects_unchecked", limits);
        var build = coverage.GetProperty("build_diagnostics");
        Assert.AreEqual(2, build.GetProperty("count").GetInt32());
        Assert.AreEqual("0.1.0", build.GetProperty("instrumentation_version").GetString());
        var diagnostics = build.GetProperty("diagnostics").EnumerateArray().ToArray();
        Assert.AreSequenceEqual(["NAMI001", "NAMI005"], diagnostics.Select(static d => d.GetProperty("id").GetString()).ToArray());
        Assert.IsFalse(diagnostics[0].TryGetProperty("location", out _));
        Assert.AreEqual("Program.cs(5,23)", diagnostics[1].GetProperty("location").GetString());
        Assert.AreEqual("warning", diagnostics[1].GetProperty("level").GetString());
        Assert.EndsWith("or take it from a host", diagnostics[1].GetProperty("message").GetString());
        Assert.AreSequenceEqual(["Report.Lib", "Report.App"], diagnostics.Select(static d => d.GetProperty("project").GetString()).ToArray());
        Assert.AreSequenceEqual([true, false, true],
            build.GetProperty("projects").EnumerateArray().Select(static project => project.GetProperty("checked").GetBoolean()).ToArray());

        Assert.Contains("build reported 2 NAMI diagnostics (NAMI001 x1, NAMI005 x1) in the checked projects, nothing known about 1 of 3 (Report.Old) as of ", headline);
        Assert.DoesNotContain("build output", headline);
    }
}
