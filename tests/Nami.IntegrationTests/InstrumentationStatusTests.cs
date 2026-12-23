using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;
using Microsoft.Extensions.Time.Testing;
using Nami.Api.Contracts;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;
using StorageSnapshot = Nami.Collector.Storage.TelemetrySnapshot;

namespace Nami.IntegrationTests;

/// <summary>
///     Verifies <c>instrumentation_status</c> Slice 1 behavior against real DuckDB storage and byte-for-byte parity
///     with <see cref="ToolOracle" />: multi-signal scopes, unnamed scopes, literal prefix matching, signal filtering,
///     definite SQL + ambiguous C# fallback filtering, resource SDK extraction/fallback/truncation, all six
///     <c>coverage_limits</c> kinds, field projection, byte-budget scope pagination, and <c>serviceRequired</c> refusals.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class InstrumentationStatusTests(TestContext context)
{
    private const string Project = "default";

    private Task<ToolRunResult> RunAsync(DuckDbStore store, StorageSnapshot snapshot, string json) =>
        ToolOracle.AnswerAsync(store, "instrumentation_status", snapshot, json, context.CancellationToken);

    private static string TraceId(int number) => number.ToString("x32", CultureInfo.InvariantCulture);

    private static string SpanId(int number) => number.ToString("x16", CultureInfo.InvariantCulture);

    [TestMethod]
    public async Task MultiSignalScopes_OrdersDeterministically_ComputesInstrumentCountAndTopThreeSampleNames()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var t0 = TestData.Nanos(TestData.s_now.AddMinutes(-5));

        const string Resource =
            """{"service.name":"Paperless.Api","service.version":"1.2.0","telemetry.sdk.name":"opentelemetry","telemetry.sdk.version":"1.22.0","telemetry.sdk.language":"dotnet"}""";

        // Spans:
        // - Scope Microsoft.AspNetCore v1.0 (5 spans, 4 distinct non-empty names + 1 empty name -> top 3 ranked by count DESC, name ASC)
        // - Scope Npgsql v2.0 (2 spans) and Npgsql v1.0 (2 spans) -> tie on count breaks by version ASC
        // - Scope Npgsql v1.0 with schema_url -> tie breaks by schema_url ASC NULLS LAST
        await store.EnqueueAsync(new SpanBatch([
            MakeSpan(1, 1, "POST /docs", t0, "Paperless.Api", "Microsoft.AspNetCore", "1.0", null, Resource),
            MakeSpan(1, 2, "POST /docs", t0 + 1_000, "Paperless.Api", "Microsoft.AspNetCore", "1.0", null, Resource),
            MakeSpan(1, 3, "GET /docs", t0 + 2_000, "Paperless.Api", "Microsoft.AspNetCore", "1.0", null, Resource),
            MakeSpan(1, 4, "GET /docs", t0 + 3_000, "Paperless.Api", "Microsoft.AspNetCore", "1.0", null, Resource),
            MakeSpan(1, 5, "DELETE /docs", t0 + 4_000, "Paperless.Api", "Microsoft.AspNetCore", "1.0", null, Resource),
            MakeSpan(1, 6, "PUT /docs", t0 + 5_000, "Paperless.Api", "Microsoft.AspNetCore", "1.0", null, Resource),
            MakeSpan(1, 7, "", t0 + 6_000, "Paperless.Api", "Microsoft.AspNetCore", "1.0", null, Resource),
            MakeSpan(2, 10, "SELECT", t0 + 10_000, "Paperless.Api", "Npgsql", "2.0", null, Resource),
            MakeSpan(2, 11, "INSERT", t0 + 11_000, "Paperless.Api", "Npgsql", "2.0", null, Resource),
            MakeSpan(2, 12, "SELECT", t0 + 12_000, "Paperless.Api", "Npgsql", "1.0", "https://schema.example/a", Resource),
            MakeSpan(2, 13, "UPDATE", t0 + 13_000, "Paperless.Api", "Npgsql", "1.0", "https://schema.example/a", Resource),
            MakeSpan(2, 14, "SELECT", t0 + 14_000, "Paperless.Api", "Npgsql", "1.0", null, Resource),
            MakeSpan(2, 15, "DELETE", t0 + 15_000, "Paperless.Api", "Npgsql", "1.0", null, Resource),
            // Different service should never bleed in.
            MakeSpan(9, 99, "GET /other", t0 + 16_000, "other-svc", "Other.Scope", "1.0", null,
                """{"service.name":"other-svc","telemetry.sdk.name":"other"}""")
        ]), context.CancellationToken);

        // Metrics: 1 scope with 2 distinct instruments and 4 series (3 series for kestrel.duration, 1 for kestrel.active).
        await InsertMetricSeriesAsync(store, [
            MakeMetric("s1", "kestrel.duration", "inst-1", t0 + 20_000, "Paperless.Api", "Kestrel", "1.0", null, Resource, """{"route":"/a"}"""),
            MakeMetric("s2", "kestrel.duration", "inst-1", t0 + 21_000, "Paperless.Api", "Kestrel", "1.0", null, Resource, """{"route":"/b"}"""),
            MakeMetric("s3", "kestrel.duration", "inst-1", t0 + 22_000, "Paperless.Api", "Kestrel", "1.0", null, Resource, """{"route":"/c"}"""),
            MakeMetric("s4", "kestrel.active", "inst-2", t0 + 23_000, "Paperless.Api", "Kestrel", "1.0", null, Resource, """{"route":"/a"}""")
        ], context.CancellationToken);

        // Logs: 1 scope with event_name + deprecated event.name attribute; 1 scope with no event names (sample_names omitted).
        await store.InsertLogsAsync([
            MakeLog("l1", t0 + 30_000, "Paperless.Api", "App.Auth", "1.0", "login.failed", null, Resource),
            MakeLog("l2", t0 + 31_000, "Paperless.Api", "App.Auth", "1.0", null, """{"event.name":"login.failed"}""", Resource),
            MakeLog("l3", t0 + 32_000, "Paperless.Api", "App.Auth", "1.0", null, """{"event.name":"token.issued"}""", Resource),
            MakeLog("l4", t0 + 33_000, "Paperless.Api", "App.Plain", null, null, null, Resource)
        ], context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        var result = await RunAsync(store, snapshot, """{"service":"Paperless.Api"}""");
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        Assert.IsNull(ContractJson.Validate("Tools.InstrumentationStatusResult", result.Content));

        var freshness = result.Content.GetProperty("freshness");
        Assert.IsTrue(freshness.GetProperty("complete").GetBoolean());
        Assert.AreEqual(13 + 4 + 4, freshness.GetProperty("examined").GetInt32());
        Assert.AreEqual(1, freshness.GetProperty("matched").GetInt32());
        Assert.AreEqual(1, freshness.GetProperty("returned").GetInt32());
        Assert.IsFalse(freshness.GetProperty("truncated").GetBoolean());

        var coverage = result.Content.GetProperty("coverage");
        Assert.AreEqual("Paperless.Api", coverage.GetProperty("service").GetString());
        Assert.AreEqual(7, coverage.GetProperty("scope_count").GetInt32());
        Assert.IsFalse(coverage.TryGetProperty("resource_sdks_truncated", out _));

        var sdk = Assert.ContainsSingle(coverage.GetProperty("resource_sdks").EnumerateArray().ToArray());
        Assert.AreEqual("opentelemetry", sdk.GetProperty("telemetry_sdk_name").GetString());
        Assert.AreEqual("1.22.0", sdk.GetProperty("telemetry_sdk_version").GetString());
        Assert.AreEqual("dotnet", sdk.GetProperty("telemetry_sdk_language").GetString());
        Assert.AreEqual("1.2.0", sdk.GetProperty("service_version").GetString());

        var scopes = coverage.GetProperty("scopes").EnumerateArray().ToArray();
        Assert.HasCount(7, scopes);

        // Traces first: Microsoft.AspNetCore (7), then Npgsql v1.0 with schema_url (2), Npgsql v1.0 null schema_url (2), Npgsql v2.0 (2).
        Assert.AreEqual("traces", scopes[0].GetProperty("signal").GetString());
        Assert.AreEqual("Microsoft.AspNetCore", scopes[0].GetProperty("scope_name").GetString());
        Assert.AreEqual(7, scopes[0].GetProperty("record_count").GetInt32());
        Assert.IsFalse(scopes[0].TryGetProperty("instrument_count", out _));
        Assert.AreSequenceEqual(["GET /docs", "POST /docs", "DELETE /docs"],
            scopes[0].GetProperty("sample_names").EnumerateArray().Select(static s => s.GetString()).ToArray());

        Assert.AreEqual("1.0", scopes[1].GetProperty("scope_version").GetString());
        Assert.AreEqual("https://schema.example/a", scopes[1].GetProperty("scope_schema_url").GetString());
        Assert.AreEqual("1.0", scopes[2].GetProperty("scope_version").GetString());
        Assert.IsFalse(scopes[2].TryGetProperty("scope_schema_url", out _));
        Assert.AreEqual("2.0", scopes[3].GetProperty("scope_version").GetString());

        // Metrics second: Kestrel with record_count=4, instrument_count=2.
        Assert.AreEqual("metrics", scopes[4].GetProperty("signal").GetString());
        Assert.AreEqual("Kestrel", scopes[4].GetProperty("scope_name").GetString());
        Assert.AreEqual(4, scopes[4].GetProperty("record_count").GetInt32());
        Assert.AreEqual(2, scopes[4].GetProperty("instrument_count").GetInt32());
        Assert.AreSequenceEqual(["kestrel.duration", "kestrel.active"],
            scopes[4].GetProperty("sample_names").EnumerateArray().Select(static s => s.GetString()).ToArray());

        // Logs third: App.Auth (3) with effective event names, App.Plain (1) omitting sample_names.
        Assert.AreEqual("logs", scopes[5].GetProperty("signal").GetString());
        Assert.AreEqual("App.Auth", scopes[5].GetProperty("scope_name").GetString());
        Assert.AreEqual(3, scopes[5].GetProperty("record_count").GetInt32());
        Assert.IsFalse(scopes[5].TryGetProperty("instrument_count", out _));
        Assert.AreSequenceEqual(["login.failed", "token.issued"],
            scopes[5].GetProperty("sample_names").EnumerateArray().Select(static s => s.GetString()).ToArray());

        Assert.AreEqual("logs", scopes[6].GetProperty("signal").GetString());
        Assert.AreEqual("App.Plain", scopes[6].GetProperty("scope_name").GetString());
        Assert.AreEqual(1, scopes[6].GetProperty("record_count").GetInt32());
        Assert.IsFalse(scopes[6].TryGetProperty("sample_names", out _));

        // All signals active & caught up -> only build_diagnostics_unavailable limit.
        var limit = Assert.ContainsSingle(coverage.GetProperty("coverage_limits").EnumerateArray().ToArray());
        Assert.AreEqual("build_diagnostics_unavailable", limit.GetProperty("kind").GetString());
        Assert.IsFalse(limit.TryGetProperty("signal", out _));
        Assert.StartsWith(
            "For .NET applications using Nami.Instrumentation, the build reports NAMI001, NAMI002 and NAMI005 on the resource (nami.build.diagnostic.count, nami.build.diagnostics), and the latest resource of Paperless.Api carries no such report: it is not exported by Nami.Instrumentation",
            limit.GetProperty("message").GetString());
    }

    /// <summary>
    ///     The build report comes from the service's latest resource, whatever the window and filters: listed up to the
    ///     contract's 10, without an entry that does not read as a compiler diagnostic, with the sender's count; a later
    ///     resource without a report takes it back, and the limit then says whether the package ran.
    /// </summary>
    [TestMethod]
    public async Task BuildDiagnostics_ComeFromTheLatestResource_AndTheLimitSaysWhyNoneCame()
    {
        var clock = new FakeTimeProvider(TestData.s_now.AddMinutes(-30));
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var entries = Enumerable.Range(1, 12)
            .Select(static line => $"\"Program.cs({line},9): warning NAMI002: Not reported by nami: model calls made on client {line}\"")
            .Prepend("\"not a diagnostic\"")
            .Prepend("\"warning NAMI001: A2A 9.9.9 has not been tried with nami\"");
        var reporting = "{\"service.name\":\"app\",\"telemetry.distro.name\":\"Nami.Instrumentation\",\"telemetry.distro.version\":\"0.1.0\"," +
                        "\"nami.build.diagnostic.count\":{\"type\":\"int\",\"value\":\"14\"},\"nami.build.diagnostics\":[" + string.Join(",", entries) + "]}";
        await store.EnqueueAsync(new SpanBatch([
            MakeSpan(1, 1, "op", TestData.Nanos(clock.GetUtcNow()), "app", "Scope", null, null, reporting),
            MakeSpan(2, 2, "op", TestData.Nanos(clock.GetUtcNow()), "bare", "Scope", null, null, """{"service.name":"bare","telemetry.sdk.language":"dotnet"}""")
        ]), context.CancellationToken);
        clock.Advance(TimeSpan.FromMinutes(1));
        var observed = clock.GetUtcNow();

        // Filtered to a signal and a window without records, the report is still the service's.
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);
        var result = await RunAsync(store, snapshot, """{"service":"app","signal":"logs","since":"-1m"}""");
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        var coverage = result.Content.GetProperty("coverage");
        var build = coverage.GetProperty("build_diagnostics");
        Assert.AreEqual(14, build.GetProperty("count").GetInt32());
        Assert.AreEqual("0.1.0", build.GetProperty("instrumentation_version").GetString());
        Assert.IsLessThan(observed, DateTimeOffset.Parse(build.GetProperty("observed_at").GetString()!, CultureInfo.InvariantCulture));
        var diagnostics = build.GetProperty("diagnostics").EnumerateArray().ToArray();
        Assert.HasCount(10, diagnostics);
        Assert.AreEqual("NAMI001", diagnostics[0].GetProperty("id").GetString());
        Assert.IsFalse(diagnostics[0].TryGetProperty("location", out _));
        Assert.AreEqual("Program.cs(9,9)", diagnostics[9].GetProperty("location").GetString());
        Assert.AreEqual("Not reported by nami: model calls made on client 9", diagnostics[9].GetProperty("message").GetString());
        Assert.DoesNotContain("build_diagnostics_unavailable", coverage.GetProperty("coverage_limits").EnumerateArray()
            .Select(static limit => limit.GetProperty("kind").GetString()).ToArray());

        // This report names no projects, as another sender's may: it is not taken for the whole solution's.
        Assert.IsFalse(build.TryGetProperty("projects", out _));
        Assert.IsFalse(build.TryGetProperty("project_count", out _));
        Assert.Contains("take its count as the application's own project only", LimitMessage(result, "build_projects_unchecked"));

        // A service without the package: no report, and the limit says it is not exported by Nami.Instrumentation.
        var bare = await RunAsync(store, snapshot, """{"service":"bare"}""");
        Assert.IsFalse(bare.Content.GetProperty("coverage").TryGetProperty("build_diagnostics", out _));
        Assert.Contains("it is not exported by Nami.Instrumentation", LimitMessage(bare, "build_diagnostics_unavailable"));

        // The same service restarted from a build that left no report: the latest resource decides.
        await store.EnqueueAsync(new SpanBatch([
            MakeSpan(3, 3, "op", TestData.Nanos(clock.GetUtcNow()), "app", "Scope", null, null,
                """{"service.name":"app","telemetry.distro.name":"Nami.Instrumentation","telemetry.distro.version":"0.1.0"}""")
        ]), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var later = await RunAsync(store, await store.ReadSnapshotAsync(Project, ct: context.CancellationToken), """{"service":"app"}""");
        Assert.IsFalse(later.Content.GetProperty("coverage").TryGetProperty("build_diagnostics", out _));
        Assert.Contains("it runs Nami.Instrumentation 0.1.0, but its build left no report", LimitMessage(later, "build_diagnostics_unavailable"));
    }

    /// <summary>
    ///     A report that names its projects: each diagnostic with its project, the projects up to the contract's 20 without an
    ///     entry that does not read as one, and the unknown ones in a limit of their own. Where every project was checked,
    ///     no limit speaks of the build.
    /// </summary>
    [TestMethod]
    public async Task BuildDiagnostics_NameTheirProjects_AndTheLimitNamesTheUnknownOnes()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var at = TestData.Nanos(clock.GetUtcNow());
        var many = string.Join(",", Enumerable.Range(1, 21).Select(static number => $"\"Lib{number:D2}: unknown\""));
        await store.EnqueueAsync(new SpanBatch([
            MakeSpan(1, 1, "op", at, "shop", "Scope", null, null, Report("shop", 2, 4,
                "\"warning NAMI001: A2A 9.9.9 has not been tried with nami [Shop.Api]\",\"Ask.cs(3,9): warning NAMI002: Not reported by nami: model calls made on clients[0] [Shop: Ai]\"",
                "\"Shop.Api: 1\",\"no count\",\"Shop.Legacy: unknown\",\"Shop: Ai: 1\",\"Shop.Domain: 0\"")),
            MakeSpan(2, 2, "op", at, "whole", "Scope", null, null, Report("whole", 0, 2, "", "\"Whole: 0\",\"Whole.Core: 0\"")),
            MakeSpan(3, 3, "op", at, "many", "Scope", null, null, Report("many", 0, 22, "", "\"Many: 0\"," + many))
        ]), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        var shop = await RunAsync(store, snapshot, """{"service":"shop"}""");
        var build = shop.Content.GetProperty("coverage").GetProperty("build_diagnostics");
        Assert.AreSequenceEqual(["Shop.Api", "Shop: Ai"],
            build.GetProperty("diagnostics").EnumerateArray().Select(static entry => entry.GetProperty("project").GetString()).ToArray());
        Assert.AreEqual("Not reported by nami: model calls made on clients[0]", build.GetProperty("diagnostics")[1].GetProperty("message").GetString());
        Assert.AreEqual(4, build.GetProperty("project_count").GetInt32());
        Assert.AreSequenceEqual(
            [
                """{"name":"Shop.Api","checked":true,"count":1}""", """{"name":"Shop.Legacy","checked":false}""",
                """{"name":"Shop: Ai","checked":true,"count":1}""", """{"name":"Shop.Domain","checked":true,"count":0}"""
            ],
            build.GetProperty("projects").EnumerateArray().Select(static project => project.GetRawText()).ToArray());
        Assert.StartsWith("The build of shop left nothing about 1 of 4 projects: Shop.Legacy. ", LimitMessage(shop, "build_projects_unchecked"));

        var whole = await RunAsync(store, snapshot, """{"service":"whole"}""");
        Assert.DoesNotContain("build_projects_unchecked", whole.Content.GetProperty("coverage").GetProperty("coverage_limits").EnumerateArray()
            .Select(static limit => limit.GetProperty("kind").GetString()).ToArray());

        var cut = await RunAsync(store, snapshot, """{"service":"many"}""");
        Assert.AreEqual(20, cut.Content.GetProperty("coverage").GetProperty("build_diagnostics").GetProperty("projects").GetArrayLength());
        Assert.StartsWith("The build of many left nothing about at least 19 of 22 projects: Lib01, ", LimitMessage(cut, "build_projects_unchecked"));

        static string Report(string service, int count, int projectCount, string diagnostics, string projects) =>
            $$"""{"service.name":"{{service}}","telemetry.distro.name":"Nami.Instrumentation","nami.build.diagnostic.count":{"type":"int","value":"{{count}}"},"nami.build.diagnostics":[{{diagnostics}}],"nami.build.project.count":{"type":"int","value":"{{projectCount}}"},"nami.build.projects":[{{projects}}]}""";
    }

    private static string LimitMessage(ToolRunResult answer, string kind) =>
        answer.Content.GetProperty("coverage").GetProperty("coverage_limits").EnumerateArray()
            .Single(limit => limit.GetProperty("kind").GetString() == kind).GetProperty("message").GetString()!;

    [TestMethod]
    public async Task UnnamedNullScopes_GroupedAndCounted_ExcludedByScopePrefix()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var t0 = TestData.Nanos(TestData.s_now.AddMinutes(-2));
        const string Resource = """{"service.name":"checkout","telemetry.sdk.name":"opentelemetry"}""";

        await store.EnqueueAsync(new SpanBatch([
            MakeSpan(1, 1, "op-null-1", t0, "checkout", null, null, null, Resource),
            MakeSpan(1, 2, "op-null-2", t0 + 1_000, "checkout", null, null, null, Resource),
            MakeSpan(2, 3, "op-named-1", t0 + 2_000, "checkout", "System.Net.Http", "11.0", null, Resource),
            MakeSpan(2, 4, "op-named-2", t0 + 3_000, "checkout", "System.Net.Http", "11.0", null, Resource)
        ]), context.CancellationToken);
        await store.InsertLogsAsync([
            MakeLog("l1", t0 + 4_000, "checkout", null, null, "startup", null, Resource)
        ], context.CancellationToken);
        await InsertMetricSeriesAsync(store, [
            MakeMetric("m1", "custom.counter", "inst-null", t0 + 5_000, "checkout", null, null, null, Resource, null)
        ], context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        // Without scope_prefix: unnamed scopes stay grouped, counted, and sort NULLS LAST on ties.
        var all = await RunAsync(store, snapshot, """{"service":"checkout"}""");
        Assert.IsFalse(all.IsError, all.Content.GetRawText());
        var scopes = all.Content.GetProperty("coverage").GetProperty("scopes").EnumerateArray().ToArray();
        Assert.HasCount(4, scopes);
        Assert.AreEqual("System.Net.Http", scopes[0].GetProperty("scope_name").GetString());
        Assert.IsFalse(scopes[1].TryGetProperty("scope_name", out _));
        Assert.AreEqual(2, scopes[1].GetProperty("record_count").GetInt32());
        Assert.AreEqual("metrics", scopes[2].GetProperty("signal").GetString());
        Assert.IsFalse(scopes[2].TryGetProperty("scope_name", out _));
        Assert.AreEqual("logs", scopes[3].GetProperty("signal").GetString());
        Assert.IsFalse(scopes[3].TryGetProperty("scope_name", out _));

        // With scope_prefix: SQL NULL scope_name rows are excluded, while signals, resource_sdks, and examined stay unchanged.
        var prefixed = await RunAsync(store, snapshot, """{"service":"checkout","scope_prefix":"System."}""");
        Assert.IsFalse(prefixed.IsError, prefixed.Content.GetRawText());
        var prefixedCoverage = prefixed.Content.GetProperty("coverage");
        Assert.AreEqual(1, prefixedCoverage.GetProperty("scope_count").GetInt32());
        var onlyScope = Assert.ContainsSingle(prefixedCoverage.GetProperty("scopes").EnumerateArray().ToArray());
        Assert.AreEqual("System.Net.Http", onlyScope.GetProperty("scope_name").GetString());
        Assert.AreEqual(all.Content.GetProperty("freshness").GetProperty("examined").GetInt32(),
            prefixed.Content.GetProperty("freshness").GetProperty("examined").GetInt32());
        Assert.AreEqual(all.Content.GetProperty("coverage").GetProperty("signals").GetRawText(),
            prefixedCoverage.GetProperty("signals").GetRawText());
        Assert.AreEqual(all.Content.GetProperty("coverage").GetProperty("resource_sdks").GetRawText(),
            prefixedCoverage.GetProperty("resource_sdks").GetRawText());
    }

    [TestMethod]
    public async Task ScopePrefix_LiteralWildcardCharacters_DoesNotMatchLikeWildcards()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var t0 = TestData.Nanos(TestData.s_now.AddMinutes(-2));
        const string Resource = """{"service.name":"checkout"}""";

        await store.EnqueueAsync(new SpanBatch([
            MakeSpan(1, 1, "op", t0, "checkout", "a%b_c", null, null, Resource),
            MakeSpan(1, 2, "op", t0 + 1_000, "checkout", "axbyc", null, null, Resource),
            MakeSpan(1, 3, "op", t0 + 2_000, "checkout", "a%b_d", null, null, Resource),
            MakeSpan(1, 4, "op", t0 + 3_000, "checkout", "a%b", null, null, Resource)
        ]), context.CancellationToken);

        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);
        var result = await RunAsync(store, snapshot, """{"service":"checkout","scope_prefix":"a%b_"}""");
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        var names = result.Content.GetProperty("coverage").GetProperty("scopes").EnumerateArray()
            .Select(static s => s.GetProperty("scope_name").GetString()).ToArray();
        Assert.AreSequenceEqual(["a%b_c", "a%b_d"], names);
    }

    [TestMethod]
    public async Task SignalFilter_NarrowsScopesSignalsSdksLimitsExaminedAndFreshness()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var t0 = TestData.Nanos(TestData.s_now.AddMinutes(-3));

        await store.EnqueueAsync(new SpanBatch([
            MakeSpan(1, 1, "GET /", t0, "paperless", "Microsoft.AspNetCore", null, null,
                """{"service.name":"paperless","telemetry.sdk.name":"otel-traces"}""")
        ]), context.CancellationToken);
        await InsertMetricSeriesAsync(store, [
            MakeMetric("m1", "kestrel.active", "i1", t0 + 1_000, "paperless", "Kestrel", null, null,
                """{"service.name":"paperless","telemetry.sdk.name":"otel-metrics"}""", null)
        ], context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        // Unfiltered: logs unobserved -> complete=false, real watermark (not 1970), unobserved_signals=["logs"].
        var unfiltered = await RunAsync(store, snapshot, """{"service":"paperless"}""");
        Assert.IsFalse(unfiltered.IsError, unfiltered.Content.GetRawText());
        Assert.IsFalse(unfiltered.Content.GetProperty("freshness").GetProperty("complete").GetBoolean());
        Assert.AreEqual(ContractJson.FormatTimestamp(snapshot.CapturedAt),
            unfiltered.Content.GetProperty("freshness").GetProperty("watermark").GetString());
        Assert.AreSequenceEqual(["logs"],
            unfiltered.Content.GetProperty("freshness").GetProperty("unobserved_signals").EnumerateArray()
                .Select(static s => s.GetString()).ToArray());

        // signal="traces": complete=true, only traces signal/scope/SDK/examined, no signal_never_seen.
        var tracesOnly = await RunAsync(store, snapshot, """{"service":"paperless","signal":"traces"}""");
        Assert.IsFalse(tracesOnly.IsError, tracesOnly.Content.GetRawText());
        Assert.IsTrue(tracesOnly.Content.GetProperty("freshness").GetProperty("complete").GetBoolean());
        Assert.AreEqual(1, tracesOnly.Content.GetProperty("freshness").GetProperty("examined").GetInt32());
        var tracesCov = tracesOnly.Content.GetProperty("coverage");
        Assert.AreEqual("traces", Assert.ContainsSingle(tracesCov.GetProperty("signals").EnumerateArray().ToArray())
            .GetProperty("signal").GetString());
        Assert.AreEqual("otel-traces",
            Assert.ContainsSingle(tracesCov.GetProperty("resource_sdks").EnumerateArray().ToArray())
                .GetProperty("telemetry_sdk_name").GetString());
        Assert.AreEqual("build_diagnostics_unavailable",
            Assert.ContainsSingle(tracesCov.GetProperty("coverage_limits").EnumerateArray().ToArray())
                .GetProperty("kind").GetString());

        // signal="logs" (never seen): watermark=null, resource_sdks=[] (no fallback when signal is set!).
        var logsOnly = await RunAsync(store, snapshot, """{"service":"paperless","signal":"logs"}""");
        Assert.IsFalse(logsOnly.IsError, logsOnly.Content.GetRawText());
        Assert.AreEqual(JsonValueKind.Null, logsOnly.Content.GetProperty("freshness").GetProperty("watermark").ValueKind);
        Assert.AreEqual(0, logsOnly.Content.GetProperty("coverage").GetProperty("resource_sdks").GetArrayLength());
        Assert.AreSequenceEqual(["signal_never_seen", "build_diagnostics_unavailable"],
            logsOnly.Content.GetProperty("coverage").GetProperty("coverage_limits").EnumerateArray()
                .Select(static l => l.GetProperty("kind").GetString()).ToArray());
    }

    [TestMethod]
    public async Task AttributeAndSessionFilter_DefiniteSqlAndAmbiguousCSharpFallback_MatchOracle()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var t0 = TestData.Nanos(TestData.s_now.AddMinutes(-4));
        const string Resource = """{"service.name":"agent","telemetry.sdk.name":"opentelemetry"}""";

        // Spans with definite string/session attributes AND ambiguous double/array attributes.
        await store.EnqueueAsync(new SpanBatch([
            MakeSpan(1, 1, "chat", t0, "agent", "MEAI", "11.1", null, Resource, sessionId: "sess-1",
                attributesJson: """{"session.id":"sess-1","temperature":{"type":"double","value":0.5}}"""),
            MakeSpan(1, 2, "execute_tool", t0 + 1_000, "agent", "MEAI", "11.1", null, Resource, sessionId: "sess-1",
                attributesJson: """{"session.id":"sess-1","temperature":{"type":"double","value":0.5}}"""),
            MakeSpan(2, 3, "other_op", t0 + 2_000, "agent", "MEAI", "11.1", null, Resource, sessionId: "sess-2",
                attributesJson: """{"session.id":"sess-2","temperature":{"type":"double","value":0.9}}""")
        ]), context.CancellationToken);

        // Metrics: ONE instrument ("inst-shared") straddling two series where one carries an ambiguous double attribute
        // matching the filter and another carries a definite string attribute matching the filter.
        // Without full-signal C# fallback, split-merging SQL Definite + C# Ambiguous would double-count instrument_count as 2 instead of 1!
        await InsertMetricSeriesAsync(store, [
            MakeMetric("ms1", "gen_ai.duration", "inst-shared", t0 + 3_000, "agent", "MEAI", "11.1", null, Resource,
                """{"score":"1.5"}"""),
            MakeMetric("ms2", "gen_ai.duration", "inst-shared", t0 + 4_000, "agent", "MEAI", "11.1", null, Resource,
                """{"score":{"type":"double","value":1.5}}"""),
            MakeMetric("ms3", "gen_ai.tokens", "inst-other", t0 + 5_000, "agent", "MEAI", "11.1", null, Resource,
                """{"score":{"type":"double","value":2.0}}""")
        ], context.CancellationToken);

        // Logs: one with exotic non-string event.name attribute (array) to exercise exotic-event-name fallback too.
        await store.InsertLogsAsync([
            MakeLog("log-1", t0 + 6_000, "agent", "Logger.A", null, null,
                """{"event.name":["a","b"],"temperature":{"type":"double","value":0.5}}""", Resource, sessionId: "sess-1")
        ], context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        // 1. Definite SQL path (session_id="sess-1"): metrics do not carry session.id -> signal_filtered_empty!
        var definite = await RunAsync(store, snapshot, """{"service":"agent","session_id":"sess-1"}""");
        Assert.IsFalse(definite.IsError, definite.Content.GetRawText());
        var defLimits = definite.Content.GetProperty("coverage").GetProperty("coverage_limits").EnumerateArray()
            .Select(static l => l.GetProperty("kind").GetString() + ":" +
                                (l.TryGetProperty("signal", out var s) ? s.GetString() : "")).ToArray();
        Assert.AreSequenceEqual(["signal_filtered_empty:metrics", "build_diagnostics_unavailable:"], defLimits);

        // 2. Ambiguous C# fallback on metrics (score="1.5" matches both string "1.5" and double 1.5 on ONE instrument).
        var ambigMetric = await RunAsync(store, snapshot,
            """{"service":"agent","signal":"metrics","attributes":[{"key":"score","value":"1.5"}]}""");
        Assert.IsFalse(ambigMetric.IsError, ambigMetric.Content.GetRawText());
        var metricScope = Assert.ContainsSingle(ambigMetric.Content.GetProperty("coverage").GetProperty("scopes")
            .EnumerateArray().ToArray());
        Assert.AreEqual(2, metricScope.GetProperty("record_count").GetInt32());
        Assert.AreEqual(1, metricScope.GetProperty("instrument_count").GetInt32(),
            "Two series of the same instrument across definite and ambiguous rows must count as 1 distinct instrument.");

        // 3. Ambiguous C# fallback across traces + logs (temperature="0.5") + exotic array event.name.
        var ambigTemp = await RunAsync(store, snapshot,
            """{"service":"agent","attributes":[{"key":"temperature","value":"0.5"}]}""");
        Assert.IsFalse(ambigTemp.IsError, ambigTemp.Content.GetRawText());
        var tempScopes = ambigTemp.Content.GetProperty("coverage").GetProperty("scopes").EnumerateArray().ToArray();
        Assert.HasCount(2, tempScopes);
        Assert.AreEqual(2, tempScopes[0].GetProperty("record_count").GetInt32());
        Assert.AreEqual("logs", tempScopes[1].GetProperty("signal").GetString());
        Assert.AreSequenceEqual(["[\"a\",\"b\"]"],
            tempScopes[1].GetProperty("sample_names").EnumerateArray().Select(static s => s.GetString()).ToArray());

        // 4. Filter matching zero records -> resource_sdks stays empty [] (no resource_observations fallback).
        var noMatch = await RunAsync(store, snapshot,
            """{"service":"agent","attributes":[{"key":"temperature","value":"999"}]}""");
        Assert.IsFalse(noMatch.IsError, noMatch.Content.GetRawText());
        Assert.AreEqual(0, noMatch.Content.GetProperty("coverage").GetProperty("resource_sdks").GetArrayLength());
        Assert.AreSequenceEqual(
            ["signal_filtered_empty", "signal_filtered_empty", "signal_filtered_empty", "build_diagnostics_unavailable"],
            noMatch.Content.GetProperty("coverage").GetProperty("coverage_limits").EnumerateArray()
                .Select(static l => l.GetProperty("kind").GetString()).ToArray());
    }

    [TestMethod]
    public async Task ResourceSdks_UnfilteredFallbackOnEmptyWindow_AndTruncationAboveSixteen()
    {
        var clock = new FakeTimeProvider(TestData.s_now.AddHours(-3));
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        // Part A: Silent service sent SDK v1 three hours ago, then SDK v2 two hours ago.
        await store.EnqueueAsync(new SpanBatch([
            MakeSpan(1, 1, "old-op-1", TestData.Nanos(clock.GetUtcNow()), "silent-svc", "Scope.A", null, null,
                """{"service.name":"silent-svc","service.version":"1.0.0","telemetry.sdk.name":"otel"}""")
        ]), context.CancellationToken);
        clock.Advance(TimeSpan.FromHours(1));
        await store.EnqueueAsync(new SpanBatch([
            MakeSpan(2, 2, "old-op-2", TestData.Nanos(clock.GetUtcNow()), "silent-svc", "Scope.A", null, null,
                """{"service.name":"silent-svc","service.version":"2.0.0","telemetry.sdk.name":"otel"}""")
        ]), context.CancellationToken);
        clock.Advance(TimeSpan.FromHours(2)); // Now at TestData.s_now; default -60m window has 0 records.

        var silentSnapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);
        var silentResult = await RunAsync(store, silentSnapshot, """{"service":"silent-svc"}""");
        Assert.IsFalse(silentResult.IsError, silentResult.Content.GetRawText());
        var fallbackSdk = Assert.ContainsSingle(silentResult.Content.GetProperty("coverage")
            .GetProperty("resource_sdks").EnumerateArray().ToArray());
        Assert.AreEqual("2.0.0", fallbackSdk.GetProperty("service_version").GetString(),
            "Unfiltered empty window must fall back only to the latest resource observation, not retired SDKs.");

        // Filtered empty window must NOT fall back to resource_observations_at.
        var silentFiltered = await RunAsync(store, silentSnapshot, """{"service":"silent-svc","signal":"traces"}""");
        Assert.IsFalse(silentFiltered.IsError, silentFiltered.Content.GetRawText());
        Assert.AreEqual(0, silentFiltered.Content.GetProperty("coverage").GetProperty("resource_sdks").GetArrayLength());

        // Part B: 18 distinct non-empty SDK tuples (+ 1 span with no SDK/version attributes) -> sorted most recently seen first, capped at 16, truncated=true.
        var nowNano = TestData.Nanos(clock.GetUtcNow().AddMinutes(-1));
        var spans = new List<SpanStorageRow>
        {
            // All four SDK/version keys absent -> omitted.
            MakeSpan(100, 100, "op", nowNano, "many-sdks", "Scope", null, null, """{"service.name":"many-sdks"}"""),
            // Only service_version present (sdk_name is NULL); older than every named SDK here, so the cap drops it.
            MakeSpan(101, 101, "op", nowNano + 1, "many-sdks", "Scope", null, null,
                """{"service.name":"many-sdks","service.version":"0.0.1"}""")
        };
        for (var i = 17; i >= 1; i--)
        {
            spans.Add(MakeSpan(200 + i, 200 + i, "op", nowNano + (ulong)i + 10, "many-sdks", "Scope", null, null,
                $$"""{"service.name":"many-sdks","telemetry.sdk.name":"sdk-{{i:D2}}","service.version":"1.0.{{i}}"}"""));
        }

        await store.EnqueueAsync(new SpanBatch(spans), context.CancellationToken);
        var manySnapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);
        var manyResult = await RunAsync(store, manySnapshot, """{"service":"many-sdks"}""");
        Assert.IsFalse(manyResult.IsError, manyResult.Content.GetRawText());
        var manyCov = manyResult.Content.GetProperty("coverage");
        var sdks = manyCov.GetProperty("resource_sdks").EnumerateArray().ToArray();
        Assert.HasCount(16, sdks);
        Assert.IsTrue(manyCov.GetProperty("resource_sdks_truncated").GetBoolean());
        Assert.AreEqual("sdk-17", sdks[0].GetProperty("telemetry_sdk_name").GetString());
        Assert.AreEqual("sdk-02", sdks[15].GetProperty("telemetry_sdk_name").GetString());
    }

    [TestMethod]
    public async Task CoverageLimits_FilteredBackdatedRecords_AreNotReportedAsNotArrived()
    {
        var clock = new FakeTimeProvider(TestData.s_now.AddHours(-3));
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var old = TestData.Nanos(TestData.s_now.AddHours(-2));
        const string Resource = """{"service.name":"edge-svc","env":"prod"}""";

        // Received before the window: nothing to say about arrivals in it.
        await InsertMetricSeriesAsync(store, [
            MakeMetric("old-m", "old.metric", "i-old", old, "old-svc", "OldMeter", null, null,
                """{"service.name":"old-svc","env":"prod"}""", null)
        ], context.CancellationToken);

        clock.SetUtcNow(TestData.s_now);
        await store.EnqueueAsync(new SpanBatch([
            MakeSpan(1, 1, "backdated", old, "edge-svc", "BackdatedScope", null, null, Resource)
        ]), context.CancellationToken);
        await InsertMetricSeriesAsync(store, [
            MakeMetric("late-m", "late.metric", "i-late", old, "edge-svc", "LateMeter", null, null, Resource, null)
        ], context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        foreach (var signal in new[] { "traces", "metrics" })
        {
            var message = await SilentMessage("edge-svc", signal);
            Assert.StartsWith($"No matching {signal} for edge-svc had event timestamps in the requested window (latest matching event at ", message);
            Assert.Contains($"The service did receive {signal} in the window", message);
            Assert.DoesNotContain("arrived for", message);
        }

        var before = await SilentMessage("old-svc", "metrics");
        Assert.StartsWith("No matching metrics for old-svc had event timestamps in the requested window", before);
        Assert.DoesNotContain("did receive", before);

        async Task<string> SilentMessage(string service, string signal)
        {
            var result = await RunAsync(store, snapshot,
                $$"""{"service":"{{service}}","signal":"{{signal}}","attributes":[{"key":"env","value":"prod"}]}""");
            Assert.IsFalse(result.IsError, result.Content.GetRawText());
            var limit = Assert.ContainsSingle(result.Content.GetProperty("coverage").GetProperty("coverage_limits")
                .EnumerateArray()
                .Where(static l => l.GetProperty("kind").GetString() == "signal_no_matching_events_in_window").ToArray());
            return limit.GetProperty("message").GetString()!;
        }
    }

    [TestMethod]
    public async Task ResourceSdks_AboveTheCap_KeepTheMostRecentlySeenVersions()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var t0 = TestData.Nanos(TestData.s_now.AddMinutes(-30));
        const ulong Minute = 60_000_000_000;

        // v01 sorts first by name and is the oldest; v20 sorts last and is what runs now. Each version also has
        // one older span, so a tuple's time is its latest record and not its first.
        var spans = new List<SpanStorageRow>();
        for (var i = 1; i <= 20; i++)
        {
            var resource = $$"""{"service.name":"deploys","service.version":"v{{i:D2}}"}""";
            spans.Add(MakeSpan(i, i, "op", t0 + (ulong)i * Minute, "deploys", "Scope", null, null, resource));
            spans.Add(MakeSpan(100 + i, 100 + i, "op", t0 + (ulong)(21 - i), "deploys", "Scope", null, null, resource));
        }

        await store.EnqueueAsync(new SpanBatch(spans), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        var result = await RunAsync(store, snapshot, """{"service":"deploys","since":"-1h"}""");
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        var coverage = result.Content.GetProperty("coverage");
        Assert.IsTrue(coverage.GetProperty("resource_sdks_truncated").GetBoolean());
        Assert.AreSequenceEqual(
            Enumerable.Range(5, 16).Reverse().Select(static i => $"v{i:D2}").ToArray(),
            coverage.GetProperty("resource_sdks").EnumerateArray()
                .Select(static s => s.GetProperty("service_version").GetString()).ToArray());
    }

    [TestMethod]
    public async Task CoverageLimits_AllSixKinds_TriggeredAndOrderedCanonically()
    {
        var path = Path.Combine(
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            "coverage-limits.duckdb");
        var clock = new FakeTimeProvider(TestData.s_now.AddHours(-2));
        string snapshotId;
        var laggedAt = TestData.s_now.AddSeconds(-30);
        var laggedNano = TestData.Nanos(laggedAt);

        await using (var initial = new DuckDbStore(path, timeProvider: clock))
        {
            // Metrics arrived 2 hours ago -> silent_in_window at TestData.s_now.
            await InsertMetricSeriesAsync(initial, [
                MakeMetric("old-m", "old.metric", "i-old", TestData.Nanos(clock.GetUtcNow()), "edge-svc", "OldMeter",
                    null, null, """{"service.name":"edge-svc"}""", null)
            ], context.CancellationToken);

            // Advance to TestData.s_now; send a BACKDATED trace (event time 2 hours ago, receipt time now).
            // traces becomes active by receipt time, has 0 spans in [-60m, now), and we also lag its watermark!
            // logs never arrives -> signal_never_seen!
            clock.SetUtcNow(TestData.s_now);
            await initial.EnqueueAsync(new SpanBatch([
                MakeSpan(1, 1, "backdated", TestData.Nanos(TestData.s_now.AddHours(-2)), "edge-svc", "BackdatedScope",
                    null, null, """{"service.name":"edge-svc"}""")
            ]), context.CancellationToken);

            var created = await initial.ReadSnapshotAsync(Project, ct: context.CancellationToken);
            snapshotId = created.Id;
        }

        // Patch the frozen traces watermark in read_snapshots behind captured_at to trigger signal_watermark_behind.
        using (var connection = new DuckDBConnection(
                   new DuckDBConnectionStringBuilder { DataSource = path }.ConnectionString))
        {
            connection.Open();
            string existingJson;
            using (var read = connection.CreateCommand())
            {
                read.CommandText = "SELECT watermarks_json FROM read_snapshots WHERE snapshot_id = $1";
                read.Parameters.Add(new DuckDBParameter { Value = snapshotId });
                existingJson = (string)read.ExecuteScalar()!;
            }

            var watermarks = JsonNode.Parse(existingJson)!.AsArray();
            foreach (var entry in watermarks)
            {
                var obj = entry!.AsObject();
                if (obj["signal"]?.GetValue<string>() == "traces")
                    obj["watermarkUnixNano"] = laggedNano;
            }

            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE read_snapshots SET watermarks_json = $1 WHERE snapshot_id = $2";
            update.Parameters.Add(new DuckDBParameter { Value = watermarks.ToJsonString() });
            update.Parameters.Add(new DuckDBParameter { Value = snapshotId });
            Assert.AreEqual(1, update.ExecuteNonQuery());
        }

        await using var store = new DuckDbStore(path, timeProvider: clock);
        var snapshot = await store.ReadSnapshotAsync(Project, snapshotId, context.CancellationToken);

        // Unfiltered: traces (watermark_behind, active_no_window_records), metrics (silent_in_window), logs (never_seen), build_diagnostics_unavailable.
        var unfiltered = await RunAsync(store, snapshot, """{"service":"edge-svc"}""");
        Assert.IsFalse(unfiltered.IsError, unfiltered.Content.GetRawText());
        var kinds = unfiltered.Content.GetProperty("coverage").GetProperty("coverage_limits").EnumerateArray()
            .Select(static l => l.GetProperty("kind").GetString() + ":" +
                                (l.TryGetProperty("signal", out var s) ? s.GetString() : "")).ToArray();
        Assert.AreSequenceEqual(
        [
            "signal_watermark_behind:traces",
            "signal_active_no_window_records:traces",
            "signal_silent_in_window:metrics",
            "signal_never_seen:logs",
            "build_diagnostics_unavailable:"
        ], kinds);

        // With scope_prefix set: signal_active_no_window_records must NOT fire!
        var withPrefix = await RunAsync(store, snapshot, """{"service":"edge-svc","scope_prefix":"Backdated"}""");
        Assert.IsFalse(withPrefix.IsError, withPrefix.Content.GetRawText());
        var prefixKinds = withPrefix.Content.GetProperty("coverage").GetProperty("coverage_limits").EnumerateArray()
            .Select(static l => l.GetProperty("kind").GetString() + ":" +
                                (l.TryGetProperty("signal", out var s) ? s.GetString() : "")).ToArray();
        Assert.AreSequenceEqual(
        [
            "signal_watermark_behind:traces",
            "signal_silent_in_window:metrics",
            "signal_never_seen:logs",
            "build_diagnostics_unavailable:"
        ], prefixKinds);

        // With filter matching nothing -> signal_filtered_empty across all three signals.
        var filteredEmpty = await RunAsync(store, snapshot,
            """{"service":"edge-svc","attributes":[{"key":"env","value":"missing"}]}""");
        Assert.IsFalse(filteredEmpty.IsError, filteredEmpty.Content.GetRawText());
        var filteredKinds = filteredEmpty.Content.GetProperty("coverage").GetProperty("coverage_limits").EnumerateArray()
            .Select(static l => l.GetProperty("kind").GetString() + ":" +
                                (l.TryGetProperty("signal", out var s) ? s.GetString() : "")).ToArray();
        Assert.AreSequenceEqual(
        [
            "signal_filtered_empty:traces",
            "signal_filtered_empty:metrics",
            "signal_filtered_empty:logs",
            "build_diagnostics_unavailable:"
        ], filteredKinds);
    }

    [TestMethod]
    public async Task FieldsProjection_AndMaxBytesPaginationOverScopes_PreservesScopeCountAndCoversAllScopes()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var t0 = TestData.Nanos(TestData.s_now.AddMinutes(-2));
        const string Resource = """{"service.name":"paged-svc"}""";

        var spans = new List<SpanStorageRow>(24);
        for (var i = 0; i < 24; i++)
        {
            spans.Add(MakeSpan(i + 1, i + 1, $"GET /endpoint/{i:D2}", t0 + (ulong)i * 1_000, "paged-svc",
                $"Company.Product.Module{i:D2}.Instrumentation", "1.0.0", null, Resource));
        }

        await store.EnqueueAsync(new SpanBatch(spans), context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        // Page through all 24 scopes under tight max_bytes=1024 (projecting scope_count + scopes so the header fits comfortably).
        var input = new JsonObject
        {
            ["service"] = "paged-svc",
            ["signal"] = "traces",
            ["fields"] = new JsonArray("service", "scope_count", "scopes"),
            ["max_bytes"] = 1024
        };
        var seen = new List<string>();
        var pages = 0;
        while (true)
        {
            var page = await RunAsync(store, snapshot, input.ToJsonString());
            Assert.IsFalse(page.IsError, page.Content.GetRawText());
            Assert.IsLessThanOrEqualTo(1024, Encoding.UTF8.GetByteCount(page.Content.GetRawText()));
            var freshness = page.Content.GetProperty("freshness");
            Assert.AreEqual(1, freshness.GetProperty("matched").GetInt32());
            Assert.AreEqual(1, freshness.GetProperty("returned").GetInt32());
            var coverage = page.Content.GetProperty("coverage");
            Assert.AreEqual(24, coverage.GetProperty("scope_count").GetInt32());
            foreach (var scope in coverage.GetProperty("scopes").EnumerateArray())
                seen.Add(scope.GetProperty("scope_name").GetString()!);
            pages++;
            if (!page.Content.TryGetProperty("next_cursor", out var cursor))
            {
                Assert.IsFalse(freshness.GetProperty("truncated").GetBoolean());
                break;
            }

            Assert.IsTrue(freshness.GetProperty("truncated").GetBoolean());
            input["cursor"] = cursor.GetString();
        }

        Assert.IsGreaterThan(1, pages);
        Assert.HasCount(24, seen);
        Assert.HasCount(24, seen.Distinct(StringComparer.Ordinal).ToArray());

        // Projecting without scopes returns only requested members and no pagination.
        var headerOnly = await RunAsync(store, snapshot,
            """{"service":"paged-svc","fields":["service","signals"]}""");
        Assert.IsFalse(headerOnly.IsError, headerOnly.Content.GetRawText());
        var members = headerOnly.Content.GetProperty("coverage").EnumerateObject()
            .Select(static p => p.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.AreSequenceEqual(["service", "signals"], members);

        // Unknown field refused naming all 7 ProjectedServiceCoverage fields.
        var badField = await RunAsync(store, snapshot, """{"service":"paged-svc","fields":["bogus"]}""");
        Assert.IsTrue(badField.IsError);
        Assert.AreEqual("fields", badField.Content.GetProperty("field").GetString());
        Assert.AreSequenceEqual(
            ["service", "scope_count", "signals", "resource_sdks", "resource_sdks_truncated", "scopes", "build_diagnostics", "coverage_limits"],
            badField.Content.GetProperty("allowed").EnumerateArray().Select(static s => s.GetString()).ToArray());
    }

    [TestMethod]
    public async Task UnknownServiceError_ServiceRequiredBranches_OmitsOmitServiceSuggestion()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        // Branch 1: Empty store (names.Count == 0).
        var emptySnapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);
        var instrEmpty = await RunAsync(store, emptySnapshot, """{"service":"missing"}""");
        Assert.IsTrue(instrEmpty.IsError);
        Assert.AreEqual("not_found", instrEmpty.Content.GetProperty("code").GetString());
        Assert.AreEqual("service", instrEmpty.Content.GetProperty("field").GetString());
        Assert.AreEqual("No service has sent telemetry to this project yet.",
            instrEmpty.Content.GetProperty("hint").GetString());
        Assert.IsFalse(instrEmpty.Content.TryGetProperty("allowed", out _));

        // Contrast with optional-service tool on the same empty store.
        var sourcesEmpty = await ToolOracle.AnswerAsync(store, "sources_status", emptySnapshot,
            """{"service":"missing"}""", context.CancellationToken);
        Assert.AreEqual("No service has sent telemetry to this project yet; omit service.",
            sourcesEmpty.Content.GetProperty("hint").GetString());

        // Branch 2: Populated store (<= 20 services).
        var t0 = TestData.Nanos(TestData.s_now.AddSeconds(-1));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(t0, service: "alpha", offset: 1), context.CancellationToken);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(t0, service: "beta", offset: 2), context.CancellationToken);
        var smallSnapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);

        var instrSmall = await RunAsync(store, smallSnapshot, """{"service":"missing"}""");
        Assert.IsTrue(instrSmall.IsError);
        Assert.AreEqual("Use one of the allowed names.", instrSmall.Content.GetProperty("hint").GetString());
        Assert.AreSequenceEqual(["alpha", "beta"],
            instrSmall.Content.GetProperty("allowed").EnumerateArray().Select(static s => s.GetString()).ToArray());

        var sourcesSmall = await ToolOracle.AnswerAsync(store, "sources_status", smallSnapshot,
            """{"service":"missing"}""", context.CancellationToken);
        Assert.AreEqual("Use one of the allowed names, or omit service for all services.",
            sourcesSmall.Content.GetProperty("hint").GetString());

        // Branch 3: > 20 services points to sources_status.
        for (var i = 0; i < 20; i++)
        {
            await StorageTestData.SeedTraces(store, OtlpData.Traces(t0, service: $"svc-{i:D2}", offset: 100 + i),
                context.CancellationToken);
        }

        var manySnapshot = await store.ReadSnapshotAsync(Project, ct: context.CancellationToken);
        var instrMany = await RunAsync(store, manySnapshot, """{"service":"missing"}""");
        Assert.IsTrue(instrMany.IsError);
        Assert.IsFalse(instrMany.Content.TryGetProperty("allowed", out _));
        Assert.AreEqual("service.name is matched exactly; sources_status without service lists every name.",
            instrMany.Content.GetProperty("hint").GetString());
    }

    private static SpanStorageRow MakeSpan(
        int traceNum, int spanNum, string name, ulong startNano, string service,
        string? scopeName, string? scopeVersion, string? scopeSchemaUrl, string resourceJson,
        string? sessionId = null, string? attributesJson = null) => new()
    {
        ProjectId = Project,
        TraceId = TraceId(traceNum),
        SpanId = SpanId(spanNum),
        Name = name,
        Kind = 2,
        StartTimeUnixNano = startNano,
        EndTimeUnixNano = startNano + 1_000_000,
        DurationNs = 1_000_000,
        StatusCode = 1,
        ServiceName = service,
        SessionId = sessionId,
        ScopeName = scopeName,
        ScopeVersion = scopeVersion,
        ScopeSchemaUrl = scopeSchemaUrl,
        AttributesJson = attributesJson,
        ResourceJson = resourceJson
    };

    private static LogStorageRow MakeLog(
        string logId, ulong timeNano, string service, string? scopeName, string? scopeVersion,
        string? eventName, string? attributesJson, string resourceJson, string? sessionId = null) => new()
    {
        ProjectId = Project,
        LogId = logId,
        SessionId = sessionId,
        TimeUnixNano = timeNano,
        ObservedTimeUnixNano = timeNano,
        ReceivedTimeUnixNano = timeNano,
        SeverityNumber = 9,
        SeverityText = "INFO",
        Body = "\"log-body\"",
        EventName = eventName,
        ServiceName = service,
        ScopeName = scopeName,
        ScopeVersion = scopeVersion,
        AttributesJson = attributesJson,
        ResourceJson = resourceJson
    };

    private static MetricSeriesRow MakeMetric(
        string seriesId, string metricName, string instrumentId, ulong seenNano, string service,
        string? scopeName, string? scopeVersion, string? scopeSchemaUrl, string resourceJson,
        string? attributesJson) => new()
    {
        ProjectId = Project,
        SeriesId = seriesId,
        MetricName = metricName,
        MetricKind = 1,
        Temporality = 2,
        IsMonotonic = 1,
        ServiceName = service,
        FirstSeenUnixNano = seenNano,
        LastSeenUnixNano = seenNano,
        ScopeName = scopeName,
        ScopeVersion = scopeVersion,
        ScopeSchemaUrl = scopeSchemaUrl,
        InstrumentId = instrumentId,
        AttributesJson = attributesJson,
        ResourceJson = resourceJson
    };

    private static Task InsertMetricSeriesAsync(DuckDbStore store, IReadOnlyList<MetricSeriesRow> series,
        CancellationToken ct)
    {
        var observations = series.Select(static s => new MetricObservationRow
        {
            ProjectId = s.ProjectId,
            SeriesId = s.SeriesId,
            ObservationId = "obs-" + s.SeriesId,
            MeasurementId = "meas-" + s.SeriesId,
            TimeUnixNano = s.LastSeenUnixNano,
            DataJson = """{"kind":"number","value":{"kind":"int","value":"1"}}"""
        }).ToArray();
        return store.InsertMetricsAsync(series, observations, ct);
    }
}
