using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Api.Contracts;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     Verifies multi-root trace disclosure (<c>root_count</c>, F3) and <c>session_id</c> matching
///     <c>gen_ai.conversation.id</c> across non-session tools (F4).
/// </summary>
[TestClass]
public sealed class MultiRootAndGenAiFilterTests(TestContext context)
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 18, 20, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task TracesSlowestAndGet_DistinguishMultipleRoots_FromSingleRootAndMissingRoot()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-30));
        const ulong Minute = 60_000_000_000UL;
        const ulong Millisecond = 1_000_000UL;

        var multiTraceId = 201.ToString("x32", CultureInfo.InvariantCulture);
        var twoRootTraceId = 204.ToString("x32", CultureInfo.InvariantCulture);
        var singleTraceId = 202.ToString("x32", CultureInfo.InvariantCulture);
        var missingTraceId = 203.ToString("x32", CultureInfo.InvariantCulture);

        // 1. Multi-root trace: 3 unrelated parentless spans spread across 20 minutes and 2 services.
        // Includes an array-valued attribute so an attribute filter on it exercises RunTracesSlowestWithCSharpFilter.
        await StorageTestData.SeedTraces(store, BuildTracePayload("agy-workeropus",
        [
            MakeSpan(multiTraceId, 1.ToString("x16", CultureInfo.InvariantCulture), null,
                "step CORTEX_STEP_TYPE_GIT_COMMIT", t0, t0 + 5 * Millisecond, 1,
                [OtlpData.Attribute("tag", "multi"), ArrayAttr("tags", "multi", "git")])
        ]), context.CancellationToken);
        await StorageTestData.SeedTraces(store, BuildTracePayload("agy",
        [
            MakeSpan(multiTraceId, 2.ToString("x16", CultureInfo.InvariantCulture), null,
                "step CORTEX_STEP_TYPE_GIT_COMMIT", t0 + 10 * Minute, t0 + 10 * Minute + 4 * Millisecond, 1,
                [OtlpData.Attribute("tag", "multi")]),
            MakeSpan(multiTraceId, 3.ToString("x16", CultureInfo.InvariantCulture), null,
                "step CORTEX_STEP_TYPE_GIT_COMMIT", t0 + 20 * Minute, t0 + 20 * Minute + 6 * Millisecond, 1,
                [OtlpData.Attribute("tag", "multi")])
        ]), context.CancellationToken);

        // 1b. Exact boundary: 2 parentless roots (> 1 emits root_count: 2).
        await StorageTestData.SeedTraces(store, BuildTracePayload("agy",
        [
            MakeSpan(twoRootTraceId, 30.ToString("x16", CultureInfo.InvariantCulture), null, "root one",
                t0 + 3 * Minute, t0 + 3 * Minute + 50 * Millisecond, 1, [OtlpData.Attribute("tag", "two")]),
            MakeSpan(twoRootTraceId, 31.ToString("x16", CultureInfo.InvariantCulture), null, "root two",
                t0 + 4 * Minute, t0 + 4 * Minute + 50 * Millisecond, 1, [OtlpData.Attribute("tag", "two")])
        ]), context.CancellationToken);

        // 2. Normal single-root trace: 1 parentless root + 1 child span.
        var singleRootId = 10.ToString("x16", CultureInfo.InvariantCulture);
        await StorageTestData.SeedTraces(store, BuildTracePayload("agy",
        [
            MakeSpan(singleTraceId, singleRootId, null, "invoke_agent antigravity",
                t0 + Minute, t0 + Minute + 500 * Millisecond, 1,
                [OtlpData.Attribute("tag", "single")]),
            MakeSpan(singleTraceId, 11.ToString("x16", CultureInfo.InvariantCulture), singleRootId, "chat neon",
                t0 + Minute + 10 * Millisecond, t0 + Minute + 400 * Millisecond, 1,
                [OtlpData.Attribute("tag", "single")])
        ]), context.CancellationToken);

        // 3. In-flight trace with 2 orphan spans whose shared parent has not arrived (0 parentless spans).
        var absentParentId = 99.ToString("x16", CultureInfo.InvariantCulture);
        await StorageTestData.SeedTraces(store, BuildTracePayload("agy",
        [
            MakeSpan(missingTraceId, 20.ToString("x16", CultureInfo.InvariantCulture), absentParentId, "step A",
                t0 + 2 * Minute, t0 + 2 * Minute + 200 * Millisecond, 1,
                [OtlpData.Attribute("tag", "missing")]),
            MakeSpan(missingTraceId, 21.ToString("x16", CultureInfo.InvariantCulture), absentParentId, "step B",
                t0 + 2 * Minute + 50 * Millisecond, t0 + 2 * Minute + 300 * Millisecond, 1,
                [OtlpData.Attribute("tag", "missing")])
        ]), context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        // Unfiltered and service-filtered SQL paths.
        foreach (var args in new[]
                 {
                     """{"since":"-1h"}""",
                     """{"since":"-1h","service":"agy"}"""
                 })
        {
            var slowest = await ToolOracle.AnswerAsync(store, "traces_slowest", snapshot, args,
                context.CancellationToken);
            Assert.IsFalse(slowest.IsError, slowest.Content.GetRawText());
            Assert.IsNull(ContractJson.Validate("Tools.TracesSlowestResult", slowest.Content), args);

            var byId = slowest.Content.GetProperty("traces").EnumerateArray()
                .ToDictionary(static row => row.GetProperty("trace_id").GetString()!, StringComparer.Ordinal);
            Assert.HasCount(4, byId, args);

            Assert.AreEqual(3L, byId[multiTraceId].GetProperty("root_count").GetInt64(), args);
            Assert.IsFalse(byId[multiTraceId].TryGetProperty("root_missing", out _), args);

            Assert.AreEqual(2L, byId[twoRootTraceId].GetProperty("root_count").GetInt64(), args);
            Assert.IsFalse(byId[twoRootTraceId].TryGetProperty("root_missing", out _), args);

            Assert.IsFalse(byId[singleTraceId].TryGetProperty("root_count", out _), args);
            Assert.IsFalse(byId[singleTraceId].TryGetProperty("root_missing", out _), args);

            Assert.IsTrue(byId[missingTraceId].GetProperty("root_missing").GetBoolean(), args);
            Assert.IsFalse(byId[missingTraceId].TryGetProperty("root_count", out _), args);
        }

        // Attribute-filtered SQL path (scalar) AND C# fallback path (array attribute forces hasAmbiguous=true).
        foreach (var filterArgs in new[]
                 {
                     """{"since":"-1h","attributes":[{"key":"tag","value":"multi"}]}""",
                     """{"since":"-1h","attributes":[{"key":"tags","value":"[\"multi\",\"git\"]"}]}"""
                 })
        {
            var filteredSlowest = await ToolOracle.AnswerAsync(store, "traces_slowest", snapshot, filterArgs,
                context.CancellationToken);
            Assert.IsFalse(filteredSlowest.IsError, filteredSlowest.Content.GetRawText());
            var multiRow = Assert.ContainsSingle(filteredSlowest.Content.GetProperty("traces").EnumerateArray().ToArray());
            Assert.AreEqual(multiTraceId, multiRow.GetProperty("trace_id").GetString(), filterArgs);
            Assert.AreEqual(3L, multiRow.GetProperty("root_count").GetInt64(), filterArgs);
        }

        // traces_get parity for all three traces.
        var multiGet = await ToolOracle.AnswerAsync(store, "traces_get", snapshot,
            $$"""{"trace_id":"{{multiTraceId}}"}""", context.CancellationToken);
        Assert.IsFalse(multiGet.IsError, multiGet.Content.GetRawText());
        Assert.IsNull(ContractJson.Validate("Tools.TracesGetResult", multiGet.Content));
        var multiTrace = multiGet.Content.GetProperty("trace");
        Assert.AreEqual(3L, multiTrace.GetProperty("root_count").GetInt64());
        Assert.IsFalse(multiTrace.TryGetProperty("root_missing", out _));

        var singleGet = await ToolOracle.AnswerAsync(store, "traces_get", snapshot,
            $$"""{"trace_id":"{{singleTraceId}}"}""", context.CancellationToken);
        Assert.IsFalse(singleGet.IsError, singleGet.Content.GetRawText());
        Assert.IsFalse(singleGet.Content.GetProperty("trace").TryGetProperty("root_count", out _));

        var missingGet = await ToolOracle.AnswerAsync(store, "traces_get", snapshot,
            $$"""{"trace_id":"{{missingTraceId}}"}""", context.CancellationToken);
        Assert.IsFalse(missingGet.IsError, missingGet.Content.GetRawText());
        Assert.IsTrue(missingGet.Content.GetProperty("trace").GetProperty("root_missing").GetBoolean());
        Assert.IsFalse(missingGet.Content.GetProperty("trace").TryGetProperty("root_count", out _));
    }

    [TestMethod]
    public async Task SessionIdFilter_MatchesGenAiConversationId_AcrossReadTools()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-10));
        const ulong Millisecond = 1_000_000UL;
        const string TargetConv = "558ce3d1-eb63-4c27-b909-2ceef3909fa9";
        const string OtherConv = "99999999-eb63-4c27-b909-2ceef3909fa9";

        var targetTraceId = 301.ToString("x32", CultureInfo.InvariantCulture);
        var otherTraceId = 302.ToString("x32", CultureInfo.InvariantCulture);

        // Seed GenAI spans keyed ONLY by gen_ai.conversation.id (no session.id).
        await StorageTestData.SeedTraces(store, BuildTracePayload("agy",
        [
            MakeSpan(targetTraceId, 1.ToString("x16", CultureInfo.InvariantCulture), null,
                "invoke_agent antigravity", t0, t0 + 800 * Millisecond, 2,
                [
                    OtlpData.Attribute("gen_ai.operation.name", "invoke_agent"),
                    OtlpData.Attribute("gen_ai.conversation.id", TargetConv)
                ], "tool failure"),
            MakeSpan(otherTraceId, 2.ToString("x16", CultureInfo.InvariantCulture), null,
                "invoke_agent antigravity", t0 + 1000 * Millisecond, t0 + 1500 * Millisecond, 2,
                [
                    OtlpData.Attribute("gen_ai.operation.name", "invoke_agent"),
                    OtlpData.Attribute("gen_ai.conversation.id", OtherConv)
                ], "other failure")
        ]), context.CancellationToken);

        // Seed logs carrying gen_ai.conversation.id: TargetConv on the resource, OtherConv on the record.
        await StorageTestData.SeedLogs(store, BuildLogPayload("agy", t0 + 100 * Millisecond,
            "target conversation log line", [],
            extraResourceAttributes: [OtlpData.Attribute("gen_ai.conversation.id", TargetConv), OtlpData.Attribute("service.version", "2.0.0")]),
            clock, context.CancellationToken);
        await StorageTestData.SeedLogs(store, BuildLogPayload("agy", t0 + 200 * Millisecond,
            "other conversation log line", [OtlpData.Attribute("gen_ai.conversation.id", OtherConv)]),
            clock, context.CancellationToken);

        // Seed metrics carrying gen_ai.conversation.id so MetricDefiniteMatchBody and ResourceDefiniteMatchBody are exercised.
        await StorageTestData.SeedMetrics(store, BuildMetricPayload("agy", t0 + 150 * Millisecond, "gen_ai.client.token.usage",
            [OtlpData.Attribute("gen_ai.conversation.id", TargetConv)]), context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        // 1. traces_slowest pivots cleanly from the GenAI session_id.
        var slowest = await ToolOracle.AnswerAsync(store, "traces_slowest", snapshot,
            $$"""{"service":"agy","session_id":"{{TargetConv}}","since":"-1h"}""", context.CancellationToken);
        Assert.IsFalse(slowest.IsError, slowest.Content.GetRawText());
        var slowRow = Assert.ContainsSingle(slowest.Content.GetProperty("traces").EnumerateArray().ToArray());
        Assert.AreEqual(targetTraceId, slowRow.GetProperty("trace_id").GetString());

        // 2. traces_get matches the target trace and rejects the other trace under session_id.
        var targetGet = await ToolOracle.AnswerAsync(store, "traces_get", snapshot,
            $$"""{"trace_id":"{{targetTraceId}}","session_id":"{{TargetConv}}"}""", context.CancellationToken);
        Assert.IsFalse(targetGet.IsError, targetGet.Content.GetRawText());
        var otherGet = await ToolOracle.AnswerAsync(store, "traces_get", snapshot,
            $$"""{"trace_id":"{{otherTraceId}}","session_id":"{{TargetConv}}"}""", context.CancellationToken);
        Assert.IsTrue(otherGet.IsError);
        Assert.AreEqual("not_found", otherGet.Content.GetProperty("code").GetString());

        // 3. instrumentation_status reports active traces, metrics and logs for TargetConv (and silent metrics for OtherConv).
        var instr = await ToolOracle.AnswerAsync(store, "instrumentation_status", snapshot,
            $$"""{"service":"agy","session_id":"{{TargetConv}}","since":"-1h"}""", context.CancellationToken);
        Assert.IsFalse(instr.IsError, instr.Content.GetRawText());
        var coverage = instr.Content.GetProperty("coverage");
        Assert.IsGreaterThan(0L, coverage.GetProperty("scope_count").GetInt64());
        var signals = coverage.GetProperty("signals").EnumerateArray()
            .ToDictionary(static s => s.GetProperty("signal").GetString()!,
                static s => s.GetProperty("kind").GetString()!, StringComparer.Ordinal);
        Assert.AreEqual("active", signals["traces"]);
        Assert.AreEqual("active", signals["metrics"]);
        Assert.AreEqual("active", signals["logs"]);

        var otherInstr = await ToolOracle.AnswerAsync(store, "instrumentation_status", snapshot,
            $$"""{"service":"agy","session_id":"{{OtherConv}}","since":"-1h"}""", context.CancellationToken);
        Assert.IsFalse(otherInstr.IsError, otherInstr.Content.GetRawText());
        var otherSignals = otherInstr.Content.GetProperty("coverage").GetProperty("signals").EnumerateArray()
            .ToDictionary(static s => s.GetProperty("signal").GetString()!,
                static s => s.GetProperty("kind").GetString()!, StringComparer.Ordinal);
        Assert.AreEqual("silent", otherSignals["metrics"]);

        // 4. errors_recent finds only the target conversation's error span.
        var errors = await ToolOracle.AnswerAsync(store, "errors_recent", snapshot,
            $$"""{"service":"agy","session_id":"{{TargetConv}}","since":"-1h"}""", context.CancellationToken);
        Assert.IsFalse(errors.IsError, errors.Content.GetRawText());
        var group = Assert.ContainsSingle(errors.Content.GetProperty("groups").EnumerateArray().ToArray());
        Assert.AreEqual(1L, group.GetProperty("count").GetInt64());
        Assert.AreEqual(targetTraceId, group.GetProperty("example_trace_id").GetString());

        // 5. logs_search finds only the target conversation's log (matched via resource gen_ai.conversation.id).
        var logs = await ToolOracle.AnswerAsync(store, "logs_search", snapshot,
            $$"""{"query":"conversation log line","session_id":"{{TargetConv}}","since":"-1h"}""",
            context.CancellationToken);
        Assert.IsFalse(logs.IsError, logs.Content.GetRawText());
        var hit = Assert.ContainsSingle(logs.Content.GetProperty("records").EnumerateArray().ToArray());
        Assert.AreEqual("target conversation log line", hit.GetProperty("body").GetString());

        // 6. sources_status reports agy traces, metrics & logs active under session_id.
        var sources = await ToolOracle.AnswerAsync(store, "sources_status", snapshot,
            $$"""{"session_id":"{{TargetConv}}","since":"-1h"}""", context.CancellationToken);
        Assert.IsFalse(sources.IsError, sources.Content.GetRawText());
        var svc = Assert.ContainsSingle(sources.Content.GetProperty("services").EnumerateArray().ToArray());
        Assert.AreEqual("agy", svc.GetProperty("service").GetString());
        var sourceSignals = svc.GetProperty("signals").EnumerateArray()
            .ToDictionary(static s => s.GetProperty("signal").GetString()!,
                static s => s.GetProperty("kind").GetString()!, StringComparer.Ordinal);
        Assert.AreEqual("active", sourceSignals["traces"]);
        Assert.AreEqual("active", sourceSignals["metrics"]);
        Assert.AreEqual("active", sourceSignals["logs"]);

        // 7. changes_recent matches resource-level gen_ai.conversation.id via session_id.
        var changes = await ToolOracle.AnswerAsync(store, "changes_recent", snapshot,
            $$"""{"service":"agy","session_id":"{{TargetConv}}","since":"-1h"}""", context.CancellationToken);
        Assert.IsFalse(changes.IsError, changes.Content.GetRawText());
        var change = Assert.ContainsSingle(changes.Content.GetProperty("changes").EnumerateArray().ToArray());
        Assert.AreEqual("version", change.GetProperty("kind").GetString());
        Assert.AreEqual("2.0.0", change.GetProperty("to").GetString());
    }

    [TestMethod]
    public async Task ExplicitSessionIdAttribute_RemainsExactKey_AndNonStringConversationIdIsIgnored()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        var t0 = TestData.Nanos(s_now.AddMinutes(-10));
        const ulong Millisecond = 1_000_000UL;
        const string ParentSession = "parent-sess-1";
        const string ChildConv = "child-conv-1";

        var dualTraceId = 401.ToString("x32", CultureInfo.InvariantCulture);
        var boolConvTraceId = 402.ToString("x32", CultureInfo.InvariantCulture);

        // Span with BOTH session.id="parent-sess-1" and gen_ai.conversation.id="child-conv-1",
        // plus a second span with non-string gen_ai.conversation.id=true.
        await StorageTestData.SeedTraces(store, BuildTracePayload("agy",
        [
            MakeSpan(dualTraceId, 1.ToString("x16", CultureInfo.InvariantCulture), null,
                "invoke_agent subagent", t0, t0 + 400 * Millisecond, 2,
                [
                    OtlpData.Attribute("session.id", ParentSession),
                    OtlpData.Attribute("gen_ai.conversation.id", ChildConv)
                ], "subagent err"),
            MakeSpan(boolConvTraceId, 2.ToString("x16", CultureInfo.InvariantCulture), null,
                "bool conv span", t0 + 500 * Millisecond, t0 + 700 * Millisecond, 1,
                [BoolAttr("gen_ai.conversation.id", true)])
        ]), context.CancellationToken);

        // Exception log with only gen_ai.conversation.id="child-conv-1" (no session.id) and resource version change.
        await StorageTestData.SeedLogs(store, BuildLogPayload("agy", t0 + 100 * Millisecond,
            "child conv exception log",
            [
                OtlpData.Attribute("event.name", "exception"),
                OtlpData.Attribute("exception.type", "ChildConvFailure"),
                OtlpData.Attribute("gen_ai.conversation.id", ChildConv)
            ],
            extraResourceAttributes:
            [
                OtlpData.Attribute("gen_ai.conversation.id", ChildConv),
                OtlpData.Attribute("service.version", "3.0.0")
            ]),
            clock, context.CancellationToken);

        // Resource observation with non-string gen_ai.conversation.id=true and version change.
        await StorageTestData.SeedLogs(store, BuildLogPayload("agy", t0 + 200 * Millisecond,
            "bool conv resource log", [],
            extraResourceAttributes:
            [
                BoolAttr("gen_ai.conversation.id", true),
                OtlpData.Attribute("service.version", "3.1.0")
            ]),
            clock, context.CancellationToken);

        // Metric carrying only gen_ai.conversation.id="child-conv-1".
        await StorageTestData.SeedMetrics(store, BuildMetricPayload("agy", t0 + 150 * Millisecond,
            "gen_ai.client.token.usage", [OtlpData.Attribute("gen_ai.conversation.id", ChildConv)]),
            context.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, ct: context.CancellationToken);

        // 1. Explicit attributes[{key:"session.id",value:"child-conv-1"}] MUST stay exact-key across every read tool.
        var explicitSlowest = await ToolOracle.AnswerAsync(store, "traces_slowest", snapshot,
            $$"""{"service":"agy","attributes":[{"key":"session.id","value":"{{ChildConv}}"}],"since":"-1h"}""",
            context.CancellationToken);
        Assert.IsFalse(explicitSlowest.IsError, explicitSlowest.Content.GetRawText());
        Assert.AreEqual(0, explicitSlowest.Content.GetProperty("traces").GetArrayLength());

        var explicitTraceGet = await ToolOracle.AnswerAsync(store, "traces_get", snapshot,
            $$"""{"trace_id":"{{dualTraceId}}","attributes":[{"key":"session.id","value":"{{ChildConv}}"}]}""",
            context.CancellationToken);
        Assert.IsTrue(explicitTraceGet.IsError);
        Assert.AreEqual("not_found", explicitTraceGet.Content.GetProperty("code").GetString());

        var explicitErrors = await ToolOracle.AnswerAsync(store, "errors_recent", snapshot,
            $$"""{"service":"agy","attributes":[{"key":"session.id","value":"{{ChildConv}}"}],"since":"-1h"}""",
            context.CancellationToken);
        Assert.IsFalse(explicitErrors.IsError, explicitErrors.Content.GetRawText());
        Assert.AreEqual(0, explicitErrors.Content.GetProperty("groups").GetArrayLength());

        var explicitChanges = await ToolOracle.AnswerAsync(store, "changes_recent", snapshot,
            $$"""{"service":"agy","attributes":[{"key":"session.id","value":"{{ChildConv}}"}],"since":"-1h"}""",
            context.CancellationToken);
        Assert.IsFalse(explicitChanges.IsError, explicitChanges.Content.GetRawText());
        Assert.AreEqual(0, explicitChanges.Content.GetProperty("changes").GetArrayLength());

        var explicitInstr = await ToolOracle.AnswerAsync(store, "instrumentation_status", snapshot,
            $$"""{"service":"agy","attributes":[{"key":"session.id","value":"{{ChildConv}}"}],"since":"-1h"}""",
            context.CancellationToken);
        Assert.IsFalse(explicitInstr.IsError, explicitInstr.Content.GetRawText());
        Assert.AreEqual(0L, explicitInstr.Content.GetProperty("coverage").GetProperty("scope_count").GetInt64());
        foreach (var sig in explicitInstr.Content.GetProperty("coverage").GetProperty("signals").EnumerateArray())
            Assert.AreEqual("silent", sig.GetProperty("kind").GetString());

        var explicitLogs = await ToolOracle.AnswerAsync(store, "logs_search", snapshot,
            $$"""{"query":"child conv","attributes":[{"key":"session.id","value":"{{ChildConv}}"}],"since":"-1h"}""",
            context.CancellationToken);
        Assert.IsFalse(explicitLogs.IsError, explicitLogs.Content.GetRawText());
        Assert.AreEqual(0, explicitLogs.Content.GetProperty("records").GetArrayLength());

        var explicitSessions = await ToolOracle.AnswerAsync(store, "sessions_search", snapshot,
            $$"""{"service":"agy","attributes":[{"key":"session.id","value":"{{ChildConv}}"}],"since":"-1h"}""",
            context.CancellationToken);
        Assert.IsFalse(explicitSessions.IsError, explicitSessions.Content.GetRawText());
        Assert.AreEqual(0, explicitSessions.Content.GetProperty("sessions").GetArrayLength());

        var explicitSources = await ToolOracle.AnswerAsync(store, "sources_status", snapshot,
            $$"""{"service":"agy","attributes":[{"key":"session.id","value":"{{ChildConv}}"}],"since":"-1h"}""",
            context.CancellationToken);
        Assert.IsFalse(explicitSources.IsError, explicitSources.Content.GetRawText());
        foreach (var svc in explicitSources.Content.GetProperty("services").EnumerateArray())
        {
            foreach (var sig in svc.GetProperty("signals").EnumerateArray())
                Assert.AreEqual("silent", sig.GetProperty("kind").GetString());
        }

        var explicitConventions = await ToolOracle.AnswerAsync(store, "conventions_check", snapshot,
            $$"""{"service":"agy","attributes":[{"key":"session.id","value":"{{ChildConv}}"}],"since":"-1h"}""",
            context.CancellationToken);
        Assert.IsFalse(explicitConventions.IsError, explicitConventions.Content.GetRawText());
        Assert.AreEqual(0, explicitConventions.Content.GetProperty("names").GetArrayLength());

        // 2. Combining top-level session_id with explicit attributes[{key:"session.id",...}] ANDs both predicates:
        //    ChildConv fails (no literal session.id="child-conv-1"), while ParentSession succeeds.
        var combinedSlowest = await ToolOracle.AnswerAsync(store, "traces_slowest", snapshot,
            $$"""{"service":"agy","session_id":"{{ChildConv}}","attributes":[{"key":"session.id","value":"{{ChildConv}}"}],"since":"-1h"}""",
            context.CancellationToken);
        Assert.IsFalse(combinedSlowest.IsError, combinedSlowest.Content.GetRawText());
        Assert.AreEqual(0, combinedSlowest.Content.GetProperty("traces").GetArrayLength());

        var positiveCombined = await ToolOracle.AnswerAsync(store, "traces_slowest", snapshot,
            $$"""{"service":"agy","session_id":"{{ParentSession}}","attributes":[{"key":"session.id","value":"{{ParentSession}}"}],"since":"-1h"}""",
            context.CancellationToken);
        Assert.IsFalse(positiveCombined.IsError, positiveCombined.Content.GetRawText());
        Assert.AreEqual(dualTraceId, Assert.ContainsSingle(
            positiveCombined.Content.GetProperty("traces").EnumerateArray().ToArray()).GetProperty("trace_id").GetString());

        // 3. Top-level session_id shorthand STILL matches gen_ai.conversation.id="child-conv-1" across spans and logs.
        var shorthandSlowest = await ToolOracle.AnswerAsync(store, "traces_slowest", snapshot,
            $$"""{"service":"agy","session_id":"{{ChildConv}}","since":"-1h"}""", context.CancellationToken);
        Assert.IsFalse(shorthandSlowest.IsError, shorthandSlowest.Content.GetRawText());
        Assert.AreEqual(dualTraceId, Assert.ContainsSingle(
            shorthandSlowest.Content.GetProperty("traces").EnumerateArray().ToArray()).GetProperty("trace_id").GetString());

        var shorthandErrors = await ToolOracle.AnswerAsync(store, "errors_recent", snapshot,
            $$"""{"service":"agy","session_id":"{{ChildConv}}","since":"-1h"}""", context.CancellationToken);
        Assert.IsFalse(shorthandErrors.IsError, shorthandErrors.Content.GetRawText());
        Assert.IsGreaterThan(0, shorthandErrors.Content.GetProperty("groups").GetArrayLength());

        // 4. Non-string gen_ai.conversation.id=true does NOT match session_id="true" in either SQL or snapshot oracle.
        var boolSlowest = await ToolOracle.AnswerAsync(store, "traces_slowest", snapshot,
            """{"service":"agy","session_id":"true","since":"-1h"}""", context.CancellationToken);
        Assert.IsFalse(boolSlowest.IsError, boolSlowest.Content.GetRawText());
        Assert.AreEqual(0, boolSlowest.Content.GetProperty("traces").GetArrayLength());

        var boolTraceGet = await ToolOracle.AnswerAsync(store, "traces_get", snapshot,
            $$"""{"trace_id":"{{boolConvTraceId}}","session_id":"true"}""", context.CancellationToken);
        Assert.IsTrue(boolTraceGet.IsError);
        Assert.AreEqual("not_found", boolTraceGet.Content.GetProperty("code").GetString());

        var boolChanges = await ToolOracle.AnswerAsync(store, "changes_recent", snapshot,
            """{"service":"agy","session_id":"true","since":"-1h"}""", context.CancellationToken);
        Assert.IsFalse(boolChanges.IsError, boolChanges.Content.GetRawText());
        Assert.AreEqual(0, boolChanges.Content.GetProperty("changes").GetArrayLength());

        var boolSources = await ToolOracle.AnswerAsync(store, "sources_status", snapshot,
            """{"service":"agy","session_id":"true","since":"-1h"}""", context.CancellationToken);
        Assert.IsFalse(boolSources.IsError, boolSources.Content.GetRawText());
        foreach (var svc in boolSources.Content.GetProperty("services").EnumerateArray())
        {
            foreach (var sig in svc.GetProperty("signals").EnumerateArray())
                Assert.AreEqual("silent", sig.GetProperty("kind").GetString());
        }
    }

    private static JsonObject MakeSpan(
        string traceId,
        string spanId,
        string? parentSpanId,
        string name,
        ulong startNano,
        ulong endNano,
        int statusCode,
        JsonObject[] attributes,
        string? statusMessage = null)
    {
        var status = new JsonObject { ["code"] = statusCode };
        if (statusMessage is not null) status["message"] = statusMessage;
        var span = new JsonObject
        {
            ["traceId"] = traceId,
            ["spanId"] = spanId,
            ["name"] = name,
            ["kind"] = 1,
            ["startTimeUnixNano"] = startNano.ToString(CultureInfo.InvariantCulture),
            ["endTimeUnixNano"] = endNano.ToString(CultureInfo.InvariantCulture),
            ["status"] = status,
            ["attributes"] = new JsonArray(attributes.Select(static a => (JsonNode)a).ToArray())
        };
        if (parentSpanId is not null) span["parentSpanId"] = parentSpanId;
        return span;
    }

    private static string BuildTracePayload(string service, JsonObject[] spans) =>
        new JsonObject
        {
            ["resourceSpans"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject
                {
                    ["attributes"] = new JsonArray(OtlpData.Attribute("service.name", service))
                },
                ["scopeSpans"] = new JsonArray(new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = "test.scope" },
                    ["spans"] = new JsonArray(spans.Select(static s => (JsonNode)s).ToArray())
                })
            })
        }.ToJsonString();

    private static JsonObject BoolAttr(string key, bool value) =>
        new()
        {
            ["key"] = key,
            ["value"] = new JsonObject { ["boolValue"] = value }
        };

    private static JsonObject ArrayAttr(string key, params string[] values) =>
        new()
        {
            ["key"] = key,
            ["value"] = new JsonObject
            {
                ["arrayValue"] = new JsonObject
                {
                    ["values"] = new JsonArray(values.Select(static v => (JsonNode)new JsonObject { ["stringValue"] = v }).ToArray())
                }
            }
        };

    private static string BuildLogPayload(string service, ulong timeNano, string body, JsonObject[] attributes,
        JsonObject[]? extraResourceAttributes = null)
    {
        var resourceAttrs = new JsonArray(OtlpData.Attribute("service.name", service));
        if (extraResourceAttributes is not null)
        {
            foreach (var attr in extraResourceAttributes)
                resourceAttrs.Add((JsonNode)attr);
        }

        return new JsonObject
        {
            ["resourceLogs"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject { ["attributes"] = resourceAttrs },
                ["scopeLogs"] = new JsonArray(new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = "test.scope" },
                    ["logRecords"] = new JsonArray(new JsonObject
                    {
                        ["timeUnixNano"] = timeNano.ToString(CultureInfo.InvariantCulture),
                        ["observedTimeUnixNano"] = timeNano.ToString(CultureInfo.InvariantCulture),
                        ["severityNumber"] = 9,
                        ["severityText"] = "INFO",
                        ["body"] = new JsonObject { ["stringValue"] = body },
                        ["attributes"] = new JsonArray(attributes.Select(static a => (JsonNode)a).ToArray())
                    })
                })
            })
        }.ToJsonString();
    }

    private static string BuildMetricPayload(string service, ulong timeNano, string metricName, JsonObject[] attributes) =>
        new JsonObject
        {
            ["resourceMetrics"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject
                {
                    ["attributes"] = new JsonArray(OtlpData.Attribute("service.name", service))
                },
                ["scopeMetrics"] = new JsonArray(new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = "test.scope" },
                    ["metrics"] = new JsonArray(new JsonObject
                    {
                        ["name"] = metricName,
                        ["sum"] = new JsonObject
                        {
                            ["aggregationTemporality"] = 2,
                            ["isMonotonic"] = true,
                            ["dataPoints"] = new JsonArray(new JsonObject
                            {
                                ["startTimeUnixNano"] = (timeNano - 1_000_000UL).ToString(CultureInfo.InvariantCulture),
                                ["timeUnixNano"] = timeNano.ToString(CultureInfo.InvariantCulture),
                                ["asInt"] = "42",
                                ["attributes"] = new JsonArray(attributes.Select(static a => (JsonNode)a).ToArray())
                            })
                        }
                    })
                })
            })
        }.ToJsonString();
}
