using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Api.Contracts.Common;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.SemanticConventions;
using Nami.Tests.Infrastructure;
using Nami.Tools;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace Nami.IntegrationTests;

/// <summary>
///     traces_get says what spans have in common once and points to it (<see cref="TraceTables" />). These tests put every
///     span together again from the answer and compare it with the stored row, so that saying less never means losing
///     something; the last one holds the price (docs/directory-submission.md, section 7, "What an answer costs").
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class TraceTablesTests(TestContext context)
{
    private const string Trace = "00000000000000000000000000000001";
    private static readonly string[] s_services = ["shop-web", "orders", "payments"];
    private static readonly string[] s_libraries = ["Shop.Http", "Shop.Domain"];

    /// <summary>
    ///     A trace of three services, two libraries each, read in pages of three sizes: each page lists exactly the
    ///     resources and scopes its spans point to, each once, an id means the same on every page, and every stored span
    ///     comes back with all it had.
    /// </summary>
    [TestMethod]
    [DataRow(ToolReadInput.MaxBytesMaximum, ArgumentsDisplayName = "Pages of the largest size: one page")]
    [DataRow(6_000, ArgumentsDisplayName = "Pages of 6000 bytes: several pages")]
    [DataRow(2_500, ArgumentsDisplayName = "Pages of 2500 bytes: a few spans each")]
    public async Task EachResourceAndScope_StandsOncePerPage_AndEverySpanIsWhole(int maxBytes)
    {
        await using var store = await StoreAsync(Shop());
        var stored = (await store.ReadSnapshotAsync("default", ct: context.CancellationToken)).Spans
            .ToDictionary(static span => span.SpanId, StringComparer.Ordinal);

        var pages = await PagesAsync(store, new JsonObject(), maxBytes);

        Assert.AreEqual(maxBytes == ToolReadInput.MaxBytesMaximum, pages.Count == 1);
        var meaning = new Dictionary<string, string>(StringComparer.Ordinal);
        var read = 0;
        foreach (var trace in pages)
        {
            var spans = trace.GetProperty("spans").EnumerateArray().ToArray();
            foreach (var (list, id) in new[] { ("resources", "resource_id"), ("scopes", "scope_id") })
            {
                var listed = trace.GetProperty(list).EnumerateArray().ToArray();
                Assert.AreSequenceEqual(spans.Select(span => span.GetProperty(id).GetString()).Distinct().ToArray(),
                    listed.Select(entry => entry.GetProperty(id).GetString()).ToArray(), list);
                foreach (var entry in listed)
                {
                    var name = entry.GetProperty(id).GetString()!;
                    if (!meaning.TryAdd(name, entry.GetRawText())) Assert.AreEqual(meaning[name], entry.GetRawText(), name);
                }
            }

            foreach (var span in spans)
            {
                AssertWhole(stored[span.GetProperty("span_id").GetString()!], trace, span);
                read++;
            }
        }

        Assert.AreEqual(stored.Count, read);
        Assert.HasCount(s_services.Length + s_libraries.Length, meaning);
    }

    /// <summary>The sender's own repetition: what every span of a resource carries alike stands on the resource.</summary>
    [TestMethod]
    public async Task AttributesOnEverySpan_AreTheOnesAllSpansOfTheResourceCarryAlike()
    {
        await using var store = await StoreAsync(Export(
            ("app", "lib", [Attributes(("user.id", "u"), ("step", "1"), ("some", "x")), Attributes(("user.id", "u"), ("step", "2"))]),
            ("alone", "lib", [Attributes(("user.id", "u"), ("step", "3"))])));

        var trace = Assert.ContainsSingle(await PagesAsync(store, new JsonObject(), ToolReadInput.MaxBytesDefault));

        var resources = trace.GetProperty("resources").EnumerateArray()
            .ToDictionary(static resource => resource.GetProperty("service_name").GetString()!, StringComparer.Ordinal);
        Assert.AreEqual("""{"user.id":"u"}""", resources["app"].GetProperty("attributes_on_every_span").GetRawText());
        Assert.IsFalse(resources["alone"].TryGetProperty("attributes_on_every_span", out _), "One span shares nothing with another.");
        Assert.AreSequenceEqual(["""{"some":"x","step":"1"}""", """{"step":"2"}""", """{"step":"3","user.id":"u"}"""],
            trace.GetProperty("spans").EnumerateArray().Select(static span => span.GetProperty("attributes").GetRawText()).ToArray());
    }

    /// <summary>A 1 that was sent as a number is not the text "1": such values are not alike, and both stay as sent.</summary>
    [TestMethod]
    public async Task AttributesOnEverySpan_ANumberAndItsText_AreNotAlike()
    {
        var number = new JsonArray(new JsonObject { ["key"] = "retry", ["value"] = new JsonObject { ["intValue"] = "1" } });
        await using var store = await StoreAsync(Export(("app", "lib", [number, Attributes(("retry", "1"))])));

        var trace = Assert.ContainsSingle(await PagesAsync(store, new JsonObject(), ToolReadInput.MaxBytesDefault));

        Assert.IsFalse(trace.GetProperty("resources")[0].TryGetProperty("attributes_on_every_span", out _));
        Assert.AreSequenceEqual(["""{"retry":{"kind":"int","value":"1"}}""", """{"retry":"1"}"""],
            trace.GetProperty("spans").EnumerateArray().Select(static span => span.GetProperty("attributes").GetRawText()).ToArray());
    }

    /// <summary>1,200,010,101 ns have the check digit of a social security number, and both span ids one of an account or a card.</summary>
    [TestMethod]
    public async Task ATraceWhoseDurationAndIdsPassAsNumbersOfPeople_IsAnsweredAsItIs()
    {
        var start = TestData.Nanos(TestData.s_now.AddSeconds(-5));
        const ulong duration = 1_200_010_101UL;
        var export = JsonNode.Parse(OtlpData.Traces(start, 2, service: "orders"))!;
        var spans = export["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray();
        spans[0]!["traceId"] = Trace;
        spans[0]!["spanId"] = "4000000000000002";
        spans[0]!["startTimeUnixNano"] = start.ToString(CultureInfo.InvariantCulture);
        spans[0]!["endTimeUnixNano"] = (start + duration).ToString(CultureInfo.InvariantCulture);
        spans[1]!["traceId"] = Trace;
        spans[1]!["spanId"] = "be00000000000002";
        spans[1]!["parentSpanId"] = "4000000000000002";
        spans[1]!["startTimeUnixNano"] = start.ToString(CultureInfo.InvariantCulture);
        spans[1]!["endTimeUnixNano"] = start.ToString(CultureInfo.InvariantCulture);

        await using var store = await StoreAsync(export.ToJsonString());
        var answer = await AnswerAsync(store, new JsonObject { ["trace_id"] = Trace });
        var trace = answer.GetProperty("trace");

        Assert.AreEqual("1200010101", trace.GetProperty("duration_ns").GetString());
        Assert.AreEqual("4000000000000002", trace.GetProperty("root_span").GetProperty("span_id").GetString());
        var returnedSpans = trace.GetProperty("spans").EnumerateArray().ToArray();
        Assert.AreEqual("4000000000000002", returnedSpans[0].GetProperty("span_id").GetString());
        Assert.AreEqual("1200010101", returnedSpans[0].GetProperty("self_time_ns").GetString());
        Assert.AreEqual("be00000000000002", returnedSpans[1].GetProperty("span_id").GetString());
        Assert.AreEqual("4000000000000002", returnedSpans[1].GetProperty("parent_span_id").GetString());
    }

    /// <summary>nami takes spans from a clock up to five minutes ahead of its own, and shows them: the one that failed may be among them.</summary>
    [TestMethod]
    public async Task ASpanFromAClockThatRunsAhead_IsInItsTrace()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var rootStart = TestData.Nanos(TestData.s_now.AddSeconds(-2));
        var skewedStart = TestData.Nanos(TestData.s_now.AddSeconds(5));
        var skewedTraceId = 99.ToString("x32", CultureInfo.InvariantCulture);

        var mixed = JsonNode.Parse(OtlpData.Traces(rootStart, 2, service: "orders"))!;
        var mixedSpans = mixed["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray();
        mixedSpans[0]!["traceId"] = Trace;
        mixedSpans[0]!["spanId"] = 1.ToString("x16", CultureInfo.InvariantCulture);
        mixedSpans[1]!["traceId"] = Trace;
        mixedSpans[1]!["spanId"] = 2.ToString("x16", CultureInfo.InvariantCulture);
        mixedSpans[1]!["parentSpanId"] = 1.ToString("x16", CultureInfo.InvariantCulture);
        mixedSpans[1]!["startTimeUnixNano"] = skewedStart.ToString(CultureInfo.InvariantCulture);
        mixedSpans[1]!["endTimeUnixNano"] = (skewedStart + 1_000_000).ToString(CultureInfo.InvariantCulture);
        mixedSpans[1]!["status"] = new JsonObject { ["code"] = 2 };

        var futureOnly = JsonNode.Parse(OtlpData.Traces(skewedStart, 1, service: "orders"))!;
        var futureSpan = futureOnly["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!;
        futureSpan["traceId"] = skewedTraceId;
        futureSpan["spanId"] = 3.ToString("x16", CultureInfo.InvariantCulture);

        await StorageTestData.SeedTraces(store, mixed.ToJsonString(), context.CancellationToken);
        await StorageTestData.SeedTraces(store, futureOnly.ToJsonString(), context.CancellationToken);

        var mixedAnswer = await AnswerAsync(store, new JsonObject { ["trace_id"] = Trace });
        var mixedTrace = mixedAnswer.GetProperty("trace");
        Assert.AreEqual(2, mixedTrace.GetProperty("span_count").GetInt32());
        Assert.IsTrue(mixedTrace.GetProperty("has_error").GetBoolean());

        var futureAnswer = await AnswerAsync(store, new JsonObject { ["trace_id"] = skewedTraceId });
        Assert.AreEqual(1, futureAnswer.GetProperty("trace").GetProperty("span_count").GetInt32());
    }

    /// <summary>
    ///     What spans point to comes with them, asked for or not; without spans, resources, scopes and convention_status
    ///     describe the whole trace.
    /// </summary>
    [TestMethod]
    [DataRow("spans", "resources,scopes,spans", ArgumentsDisplayName = "spans: resources and scopes come with them")]
    [DataRow("trace_id,spans", "trace_id,resources,scopes,spans", ArgumentsDisplayName = "trace_id and spans: resources and scopes come with them")]
    [DataRow("spans,convention_status", "convention_status,resources,scopes,spans", ArgumentsDisplayName = "spans and convention_status: resources and scopes come with them")]
    [DataRow("resources", "resources", ArgumentsDisplayName = "resources alone: no pointer leaves it")]
    [DataRow("scopes,convention_status", "convention_status,scopes", ArgumentsDisplayName = "scopes and convention_status: no spans, so no resources")]
    [DataRow("trace_id,span_count", "trace_id,span_count", ArgumentsDisplayName = "trace_id and span_count: no pointer, no table")]
    public async Task Fields_NeverLeaveAPointerWithoutItsTarget(string fields, string expected)
    {
        await using var store = await StoreAsync(Shop());

        var pages = await PagesAsync(store, new JsonObject
        {
            ["fields"] = new JsonArray([.. fields.Split(',').Select(static field => (JsonNode)field)])
        }, ToolReadInput.MaxBytesMaximum);

        var trace = Assert.ContainsSingle(pages);
        Assert.AreSequenceEqual(expected.Split(','), trace.EnumerateObject().Select(static member => member.Name).ToArray());
        if (trace.TryGetProperty("resources", out var resources)) Assert.AreEqual(s_services.Length, resources.GetArrayLength());
        if (trace.TryGetProperty("scopes", out var scopes)) Assert.AreEqual(2, scopes.GetArrayLength());
        if (trace.TryGetProperty("convention_status", out var status))
            Assert.AreEqual("""{"unknown":["shop.item"],"development":["nami.project.id"]}""", status.GetRawText());
    }

    /// <summary>
    ///     Resources asked for without spans and larger than a page: each keeps as many attributes as fit and counts the
    ///     rest, instead of losing them all.
    /// </summary>
    [TestMethod]
    public async Task Fields_ResourcesLargerThanAPage_KeepAsManyAttributesAsFit()
    {
        const int Sent = 40;
        var payload = JsonNode.Parse(Shop())!;
        foreach (var part in payload["resourceSpans"]!.AsArray())
        {
            foreach (var i in Enumerable.Range(0, Sent))
                part!["resource"]!["attributes"]!.AsArray().Add((JsonNode)OtlpData.Attribute($"shop.label.{i:D2}", new string('a', 100)));
        }

        await using var store = await StoreAsync(payload.ToJsonString());
        var whole = Assert.ContainsSingle(await PagesAsync(store, Only("resources"), ToolReadInput.MaxBytesMaximum));
        var cut = Assert.ContainsSingle(await PagesAsync(store, Only("resources"), 8_192));

        foreach (var (full, kept) in whole.GetProperty("resources").EnumerateArray().Zip(cut.GetProperty("resources").EnumerateArray()))
        {
            Assert.IsFalse(full.TryGetProperty("omitted", out _));
            var attributes = TraceAnswer.Map(kept, "attributes").Count;
            Assert.IsGreaterThan(10, attributes, "The page is used.");
            Assert.AreEqual(TraceAnswer.Map(full, "attributes").Count, attributes + kept.GetProperty("omitted").GetProperty("attributes").GetInt32());
        }

        static JsonObject Only(string field) => new() { ["fields"] = new JsonArray(field) };
    }

    /// <summary>
    ///     The budget counts what the answer holds and not the tables it leaves out: an answer fits a page of exactly its
    ///     own size, with and without keys that are not current.
    /// </summary>
    [TestMethod]
    [DataRow("url.path", ArgumentsDisplayName = "Every key is stable")]
    [DataRow("acme.custom", ArgumentsDisplayName = "One key is unknown")]
    public async Task ABudgetOfExactlyTheAnswersSize_HoldsTheWholeAnswer(string key)
    {
        await using var store = await StoreAsync(Export(("app", "lib", [
            .. Enumerable.Range(0, 12).Select(i => Attributes((key, $"value {i}")))
        ])));
        var whole = await AnswerAsync(store, new JsonObject { ["trace_id"] = Trace });
        var size = Encoding.UTF8.GetByteCount(whole.GetRawText());

        var exact = await AnswerAsync(store, new JsonObject { ["trace_id"] = Trace, ["max_bytes"] = size });
        var less = await AnswerAsync(store, new JsonObject { ["trace_id"] = Trace, ["max_bytes"] = size - 1 });

        Assert.AreEqual(whole.GetProperty("trace").GetRawText(), exact.GetProperty("trace").GetRawText());
        Assert.IsFalse(exact.TryGetProperty("next_cursor", out _));
        Assert.IsTrue(less.TryGetProperty("next_cursor", out _));
    }

    /// <summary>
    ///     Rows stored before ingest redacted credentials, with one in a value, in keys, and at the end of a key that
    ///     extends a deprecated template: neither the tables nor the status show it, whatever is asked for, and two keys
    ///     that redact to the same text stay two.
    /// </summary>
    [TestMethod]
    [DataRow("", ArgumentsDisplayName = "The whole trace")]
    [DataRow("resources", ArgumentsDisplayName = "Resources alone")]
    [DataRow("convention_status", ArgumentsDisplayName = "The status alone")]
    public async Task ACredentialInAnOldRow_IsNotShownByTheTables(string field)
    {
        const string Token = "gh" + "p_" + "SYNTHETICsyntheticSYNTHETIC012345678";
        var json = $$"""{"container.labels.{{Token}}9":"x","note":"{{Token}}9","quota.{{Token}}1":"first","quota.{{Token}}2":"second"}""";
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var start = TestData.Nanos(TestData.s_now.AddSeconds(-5));
        await store.EnqueueAsync(new SpanBatch([
            .. Enumerable.Range(1, 2).Select(i => new SpanStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, TraceId = Trace, SpanId = i.ToString("x16", CultureInfo.InvariantCulture),
                Name = "old", Kind = 1, StartTimeUnixNano = start, EndTimeUnixNano = start + 1, DurationNs = 1, StatusCode = 0,
                ServiceName = "app", AttributesJson = json, ResourceJson = json, ScopeName = "lib", ScopeAttributesJson = json
            })
        ]), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var input = new JsonObject { ["trace_id"] = Trace };
        if (field.Length > 0) input["fields"] = new JsonArray(field);

        var answer = await AnswerAsync(store, input);

        Assert.DoesNotContain(Token, answer.GetRawText());
        var trace = answer.GetProperty("trace");
        if (trace.TryGetProperty("resources", out var resources))
        {
            foreach (var map in new[] { "attributes", "attributes_on_every_span" })
            {
                Assert.AreSequenceEqual(["first", "second"], TraceAnswer.Map(resources[0], map)
                    .Where(static attribute => attribute.Key.StartsWith("quota.", StringComparison.Ordinal))
                    .Select(static attribute => attribute.Value.GetString()).ToArray(), map);
            }
        }

        if (trace.TryGetProperty("convention_status", out var status))
            Assert.StartsWith("container.label.", status.GetProperty("deprecated")[0].GetProperty("replaced_by").GetString());
    }

    /// <summary>
    ///     The Claude Code capture's largest trace, 27 spans that each name the user, the session and the client again. It
    ///     took four pages of 32 KB until 22 December 2026 and takes one since.
    /// </summary>
    [TestMethod]
    public async Task TheClaudeCodeTrace_FitsOneDefaultPage_WithEverySpanWhole()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-16T04:00:00Z", CultureInfo.InvariantCulture));
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        foreach (var body in ClaudeCodeCapture.SignedIn().Where(static body => body.Signal == "traces"))
        {
            var batch = OtlpConverter.ConvertTraceRequest(ExportTraceServiceRequest.Parser.ParseFrom(body.Payload), TestData.AnyReceivedTime);
            await store.EnqueueAsync(new SpanBatch(IngestionStorageMapper.ToSpanStorageRows(batch)), context.CancellationToken);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        var largest = (await store.ReadSnapshotAsync("default", ct: context.CancellationToken)).Spans
            .GroupBy(static span => span.TraceId).MaxBy(static trace => trace.Count())!;

        var trace = Assert.ContainsSingle(await PagesAsync(store, new JsonObject { ["trace_id"] = largest.Key }, ToolReadInput.MaxBytesDefault));

        var stored = largest.ToDictionary(static span => span.SpanId, StringComparer.Ordinal);
        var spans = trace.GetProperty("spans").EnumerateArray().ToArray();
        Assert.HasCount(27, spans);
        foreach (var span in spans) AssertWhole(stored[span.GetProperty("span_id").GetString()!], trace, span);
        Assert.Contains("user.id", TraceAnswer.Map(trace.GetProperty("resources")[0], "attributes_on_every_span").Keys);
        Assert.IsLessThan(1_200, Encoding.UTF8.GetByteCount(trace.GetRawText()) / spans.Length, "Bytes for a span, with its share of the tables.");
    }

    /// <summary>
    ///     Spans with stored direct children carry <c>self_time_ns</c> equal to the wall time within the span not covered
    ///     by any direct child (merging overlapping children and clipping children that extend beyond the parent), computed
    ///     across the full trace before pagination; leaf spans and self-referencing spans omit <c>self_time_ns</c>.
    /// </summary>
    [TestMethod]
    [DataRow(ToolReadInput.MaxBytesMaximum, ArgumentsDisplayName = "Single page")]
    [DataRow(1_800, ArgumentsDisplayName = "Multiple pages separating parent from children")]
    public async Task SelfTimeNs_ComputesUncoveredTimeAcrossOverlappingClippedAndMultiPageChildren(int maxBytes)
    {
        var baseTime = TestData.Nanos(TestData.s_now.AddSeconds(-5));
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        static SpanStorageRow MakeSpan(ulong origin, string id, string? parentId, ulong startOffset, ulong endOffset, string name) => new()
        {
            ProjectId = "default",
            TraceId = Trace,
            SpanId = id,
            ParentSpanId = parentId,
            Name = name,
            Kind = 1,
            StartTimeUnixNano = origin + startOffset,
            EndTimeUnixNano = origin + endOffset,
            DurationNs = endOffset > startOffset ? endOffset - startOffset : 0,
            StatusCode = 1,
            ServiceName = "shop",
            ResourceJson = """{"service.name":"shop"}""",
            AttributesJson = $$"""{"span.label":"{{name}}","payload":"{{new string('x', 80)}}"}"""
        };

        await store.EnqueueAsync(new SpanBatch(
        [
            // Root [0, 1000]: children A [100, 500], B [300, 700] (overlap), C [900, 1200] (clipped to 1000),
            // D [1100, 1300] (outside parent). Covered union = [100, 700] (600) + [900, 1000] (100) = 700 -> self = 300.
            MakeSpan(baseTime, "0000000000000001", null, 0, 1_000, "root"),
            MakeSpan(baseTime, "0000000000000002", "0000000000000001", 100, 500, "child-a"),
            MakeSpan(baseTime, "0000000000000003", "0000000000000002", 150, 250, "grandchild-a1"),
            MakeSpan(baseTime, "0000000000000004", "0000000000000001", 300, 700, "child-b"),
            MakeSpan(baseTime, "0000000000000005", "0000000000000001", 900, 1_200, "child-c"),
            MakeSpan(baseTime, "0000000000000006", "0000000000000001", 1_100, 1_300, "child-d"),
            // Fully covered parent [2000, 2500] with child [1900, 2600] -> clipped [2000, 2500] -> self = 0.
            MakeSpan(baseTime, "0000000000000007", null, 2_000, 2_500, "covered-parent"),
            MakeSpan(baseTime, "0000000000000008", "0000000000000007", 1_900, 2_600, "wider-child"),
            // Self-referencing span must not count itself as a child (omits self_time_ns).
            MakeSpan(baseTime, "0000000000000009", "0000000000000009", 3_000, 3_500, "self-loop"),
            // Zero-duration parent [4000, 4000] with child -> self_time_ns = 0 (no underflow).
            MakeSpan(baseTime, "000000000000000a", null, 4_000, 4_000, "instant-parent"),
            MakeSpan(baseTime, "000000000000000b", "000000000000000a", 4_100, 4_200, "instant-child")
        ]), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));

        var pages = await PagesAsync(store, new JsonObject(), maxBytes);
        Assert.AreEqual(maxBytes == ToolReadInput.MaxBytesMaximum, pages.Count == 1);

        var selfBySpanId = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            foreach (var span in page.GetProperty("spans").EnumerateArray())
            {
                var id = span.GetProperty("span_id").GetString()!;
                selfBySpanId[id] = Member(span, "self_time_ns");
            }
        }

        Assert.HasCount(11, selfBySpanId);
        Assert.AreEqual("300", selfBySpanId["0000000000000001"]);
        Assert.AreEqual("300", selfBySpanId["0000000000000002"]);
        Assert.IsNull(selfBySpanId["0000000000000003"], "Leaf grandchild must omit self_time_ns.");
        Assert.IsNull(selfBySpanId["0000000000000004"], "Leaf child must omit self_time_ns.");
        Assert.IsNull(selfBySpanId["0000000000000005"], "Leaf child must omit self_time_ns.");
        Assert.IsNull(selfBySpanId["0000000000000006"], "Leaf child must omit self_time_ns.");
        Assert.AreEqual("0", selfBySpanId["0000000000000007"]);
        Assert.IsNull(selfBySpanId["0000000000000008"], "Leaf child must omit self_time_ns.");
        Assert.IsNull(selfBySpanId["0000000000000009"], "Self-referencing span must omit self_time_ns.");
        Assert.AreEqual("0", selfBySpanId["000000000000000a"]);
        Assert.IsNull(selfBySpanId["000000000000000b"], "Leaf child must omit self_time_ns.");

        // Legacy inverted-bounds row (end < start) also computes 0 without underflow.
        var inverted = TraceTables.ComputeSelfTimes(
        [
            MakeSpan(baseTime, "000000000000000c", null, 5_500, 5_000, "inverted-parent"),
            MakeSpan(baseTime, "000000000000000d", "000000000000000c", 5_100, 5_200, "inverted-child")
        ]);
        Assert.AreEqual(0UL, inverted["000000000000000c"]);
    }

    /// <summary>Everything the row holds is on the page: on the span, on its resource or on its scope.</summary>
    private static void AssertWhole(SpanStorageRow row, JsonElement trace, JsonElement span)
    {
        var resource = TraceAnswer.Resource(trace, span);
        AssertSame(row.ResourceJson, TraceAnswer.Map(resource, "attributes"), row.SpanId + " resource");
        Assert.AreEqual(row.ServiceName, Member(resource, "service_name"));
        Assert.AreEqual(row.ResourceSchemaUrl, Member(resource, "schema_url"));
        Assert.AreEqual(Dropped(row.ResourceDroppedAttributesCount), Member(resource, "dropped_attributes_count"));
        var entities = row.ResourceEntityRefsJson is { } json ? JsonDocument.Parse(json).RootElement.GetArrayLength() : 0;
        Assert.AreEqual(entities, resource.TryGetProperty("entity_refs", out var refs) ? refs.GetArrayLength() : 0);

        var scope = TraceAnswer.Scope(trace, span) ?? throw new InvalidOperationException("The span names no scope.");
        Assert.AreEqual(row.ScopeName, Member(scope, "name"));
        Assert.AreEqual(row.ScopeVersion, Member(scope, "version"));
        Assert.AreEqual(row.ScopeSchemaUrl, Member(scope, "schema_url"));
        Assert.AreEqual(Dropped(row.ScopeDroppedAttributesCount), Member(scope, "dropped_attributes_count"));
        AssertSame(row.ScopeAttributesJson, TraceAnswer.Map(scope, "attributes"), row.SpanId + " scope");

        // Ingest copies service.name from the resource; the answer says it there alone.
        var attributes = TraceAnswer.Attributes(trace, span);
        attributes.TryAdd("service.name", resource.GetProperty("service_name"));
        AssertSame(row.AttributesJson, attributes, row.SpanId);
        Assert.AreEqual(row.Name, Member(span, "name"));
        Assert.AreEqual(row.ParentSpanId, Member(span, "parent_span_id"));
        Assert.AreEqual(row.TraceState, Member(span, "trace_state"));
        Assert.AreEqual(row.Flags?.ToString(CultureInfo.InvariantCulture), Member(span, "flags"));
        Assert.AreEqual(row.Kind, span.GetProperty("kind").GetInt32());
        Assert.AreEqual(row.StartTimeUnixNano.ToString(CultureInfo.InvariantCulture), Member(span, "start_time_unix_nano"));
        Assert.AreEqual(row.EndTimeUnixNano.ToString(CultureInfo.InvariantCulture), Member(span, "end_time_unix_nano"));
        Assert.AreEqual(row.StatusCode, span.GetProperty("status").GetProperty("code").GetInt32());
        Assert.AreEqual(row.StatusMessage, Member(span.GetProperty("status"), "message"));
        Assert.AreEqual(Dropped(row.DroppedAttributesCount), Member(span, "dropped_attributes_count"));
        Assert.AreEqual(Dropped(row.DroppedEventsCount), Member(span, "dropped_events_count"));
        Assert.AreEqual(Dropped(row.DroppedLinksCount), Member(span, "dropped_links_count"));

        var events = SpanChildStorage.DeserializeEvents(row.EventsJson) ?? [];
        var answeredEvents = Entries(span, "events");
        Assert.HasCount(events.Count, answeredEvents);
        foreach (var (stored, answered) in events.Zip(answeredEvents))
        {
            Assert.AreEqual(stored.Name, Member(answered, "name"));
            Assert.AreEqual(stored.TimeUnixNano.ToString(CultureInfo.InvariantCulture), Member(answered, "time_unix_nano"));
            Assert.AreEqual(Dropped(stored.DroppedAttributesCount), Member(answered, "dropped_attributes_count"));
            AssertSame(stored.AttributesJson, TraceAnswer.Map(answered, "attributes"), row.SpanId + " event");
        }

        var links = SpanChildStorage.DeserializeLinks(row.LinksJson) ?? [];
        var answeredLinks = Entries(span, "links");
        Assert.HasCount(links.Count, answeredLinks);
        foreach (var (stored, answered) in links.Zip(answeredLinks))
        {
            Assert.AreEqual((stored.TraceId, stored.SpanId), (Member(answered, "trace_id"), Member(answered, "span_id")));
            Assert.AreEqual(Dropped(stored.DroppedAttributesCount), Member(answered, "dropped_attributes_count"));
            AssertSame(stored.AttributesJson, TraceAnswer.Map(answered, "attributes"), row.SpanId + " link");
        }

        var status = trace.TryGetProperty("convention_status", out var judged) ? judged : default;
        foreach (var key in attributes.Keys)
        {
            var convention = Conventions.Attribute(key);
            var expected = convention is null ? "unknown" : !convention.IsCurrent ? convention.Status : convention.Stability == "stable" ? null : convention.Stability;
            Assert.AreEqual(expected, Listed(status, key), key);
        }
    }

    /// <summary>The text of a member; null when it is absent.</summary>
    private static string? Member(JsonElement owner, string name) =>
        !owner.TryGetProperty(name, out var value) ? null
        : value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();

    // An answer leaves a count of 0 out.
    private static string? Dropped(uint? count) => count is > 0 ? count.Value.ToString(CultureInfo.InvariantCulture) : null;

    private static JsonElement[] Entries(JsonElement owner, string list) =>
        owner.TryGetProperty(list, out var entries) ? [.. entries.EnumerateArray()] : [];

    private static string? Listed(JsonElement status, string key) =>
        status.ValueKind != JsonValueKind.Object
            ? null
            : status.EnumerateObject().SingleOrDefault(list => list.Value.EnumerateArray().Any(entry =>
                (entry.ValueKind == JsonValueKind.String ? entry : entry.GetProperty("key")).GetString() == key)) is
                { Value.ValueKind: JsonValueKind.Array } found
                ? found.Name
                : null;

    private static void AssertSame(string? storedJson, Dictionary<string, JsonElement> answered, string where)
    {
        var stored = StoredAttributeJson.Attributes(storedJson);
        Assert.AreSequenceEqual(stored.Select(static attribute => attribute.Key).ToArray(),
            answered.Keys.Order(StringComparer.Ordinal).ToArray(), where);
        foreach (var (key, value) in stored)
            Assert.AreEqual(StoredAttributeJson.Text(value) ?? "", Text(answered[key]), where + " " + key);
    }

    private static string Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => "",
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Object when value.GetProperty("kind").GetString() is "int" => value.GetProperty("value").GetString()!,
        JsonValueKind.Object when value.GetProperty("kind").GetString() is "double" => value.GetProperty("value").GetRawText().Trim('"'),
        _ => value.GetRawText()
    };

    /// <summary>
    ///     Thirty spans, each service with two libraries and a value of its own on every span. Every third span has an
    ///     event, a link, a failure and counts of what the sender dropped; resources and scopes have a schema and counts too.
    /// </summary>
    private static string Shop()
    {
        var export = JsonNode.Parse(Export([
            .. s_services.SelectMany(static service => s_libraries.Select(library => (service, library,
                Enumerable.Range(0, 5).Select(i => Attributes(("http.request.method", "GET"), ("url.path", $"/{library}/{i}"),
                    ("shop.item", $"{service} {i}"))).ToArray())))
        ]))!;
        var number = 0;
        foreach (var part in export["resourceSpans"]!.AsArray())
        {
            part!["schemaUrl"] = "https://opentelemetry.io/schemas/1.46.0";
            part["resource"]!["droppedAttributesCount"] = 3;
            part["resource"]!["entityRefs"] = new JsonArray(new JsonObject { ["type"] = "service", ["idKeys"] = new JsonArray("service.name") });
            var scope = part["scopeSpans"]![0]!;
            scope["schemaUrl"] = "https://opentelemetry.io/schemas/1.45.0";
            scope["scope"]!["attributes"] = Attributes(("shop.item", "of the library"));
            scope["scope"]!["droppedAttributesCount"] = 2;
            foreach (var span in scope["spans"]!.AsArray())
            {
                if (number++ % 3 != 0) continue;
                span!["traceState"] = "shop=1";
                span["flags"] = 257;
                span["droppedAttributesCount"] = 4;
                span["droppedEventsCount"] = 5;
                span["droppedLinksCount"] = 6;
                span["status"] = new JsonObject { ["code"] = 2, ["message"] = "declined" };
                span["events"] = new JsonArray(new JsonObject
                {
                    ["name"] = "exception", ["timeUnixNano"] = span["startTimeUnixNano"]!.DeepClone(), ["droppedAttributesCount"] = 7,
                    ["attributes"] = Attributes(("exception.type", "Declined"), ("shop.item", "of the event"))
                });
                span["links"] = new JsonArray(new JsonObject
                {
                    ["traceId"] = new string('a', 32), ["spanId"] = new string('b', 16), ["droppedAttributesCount"] = 8,
                    ["attributes"] = Attributes(("shop.item", "of the link"))
                });
            }
        }

        return export.ToJsonString();
    }

    private static JsonArray Attributes(params (string Key, string Value)[] attributes) =>
        [.. attributes.Select(static attribute => (JsonNode)OtlpData.Attribute(attribute.Key, attribute.Value))];

    /// <summary>One trace: each part is one library of one service, a span for each of its attribute lists.</summary>
    private static string Export(params (string Service, string Library, JsonArray[] Spans)[] parts)
    {
        var id = 0;
        var exports = new JsonArray();
        foreach (var (service, library, lists) in parts)
        {
            var export = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-5)), lists.Length, service: service))!
                ["resourceSpans"]![0]!.DeepClone();
            export["scopeSpans"]![0]!["scope"] = new JsonObject { ["name"] = library, ["version"] = "1.0.0" };
            var spans = export["scopeSpans"]![0]!["spans"]!.AsArray();
            for (var i = 0; i < lists.Length; i++)
            {
                id++;
                spans[i]!["traceId"] = Trace;
                spans[i]!["spanId"] = id.ToString("x16", CultureInfo.InvariantCulture);
                spans[i]!["startTimeUnixNano"] = (TestData.Nanos(TestData.s_now.AddSeconds(-5)) + (ulong)id * 1_000).ToString(CultureInfo.InvariantCulture);
                if (id > 1) spans[i]!["parentSpanId"] = 1.ToString("x16", CultureInfo.InvariantCulture);
                spans[i]!["attributes"] = lists[i];
            }

            exports.Add(export);
        }

        return new JsonObject { ["resourceSpans"] = exports }.ToJsonString();
    }

    private async Task<DuckDbStore> StoreAsync(string export)
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, export, context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        return store;
    }

    private async Task<JsonElement> AnswerAsync(DuckDbStore store, JsonObject input)
    {
        using var document = JsonDocument.Parse(input.ToJsonString());
        var result = await new NamiToolService(store).InvokeAsync("traces_get", document.RootElement, "default", context.CancellationToken);
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        return result.Content;
    }

    /// <summary>The trace of every page.</summary>
    private async Task<List<JsonElement>> PagesAsync(DuckDbStore store, JsonObject input, int maxBytes)
    {
        var pages = new List<JsonElement>();
        input["trace_id"] ??= Trace;
        input["max_bytes"] = maxBytes;
        while (true)
        {
            var answer = await AnswerAsync(store, input);
            Assert.IsLessThanOrEqualTo(maxBytes, Encoding.UTF8.GetByteCount(answer.GetRawText()));
            pages.Add(answer.GetProperty("trace"));
            if (!answer.TryGetProperty("next_cursor", out var cursor)) return pages;
            Assert.IsLessThan(100, pages.Count, "Paging must end.");
            input["cursor"] = cursor.GetString();
        }
    }
}
