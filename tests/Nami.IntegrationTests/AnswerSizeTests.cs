using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Common;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

/// <summary>
///     Every answer fits what Claude takes, and nothing nami stores is out of reach behind that limit
///     (docs/directory-submission.md, section 7, "Result size"): the lists of a long session are paged, and a span
///     that is larger than a page is shortened and says what is missing.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class AnswerSizeTests(TestContext context)
{
    private const string LongSession = "long-session-1";
    private const int Commands = 300;
    private const int CommitEvery = 10;

    /// <summary>
    ///     nami sends an answer twice, as structured content and as JSON text, and inside the text every character is at
    ///     most escaped to two: three times max_bytes is the most both can take. Claude's chat takes about 150,000
    ///     characters; Claude Code reads the structured content alone and moves more than 50,000 characters to a file.
    /// </summary>
    [TestMethod]
    public void MaxBytes_TheLargestAnswer_FitsChatAndClaudeCode()
    {
        Assert.IsLessThan(150_000, 3 * ToolReadInput.MaxBytesMaximum);
        Assert.IsLessThan(50_000, ToolReadInput.MaxBytesMaximum);
    }

    [TestMethod]
    [DataRow(ToolReadInput.MaxBytesDefault, ArgumentsDisplayName = "The default budget")]
    [DataRow(ToolReadInput.MaxBytesMaximum, ArgumentsDisplayName = "The largest budget")]
    [DataRow(4096, ArgumentsDisplayName = "A small budget")]
    public async Task SessionsGet_ALongSession_IsReadInPages_WithEveryRowOfItsListsOnce(int maxBytes)
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedLogs(store, LongSessionLogs(), clock, context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));

        var pages = await PagesAsync(store, "sessions_get", new JsonObject { ["session_id"] = LongSession }, maxBytes);

        Assert.IsGreaterThan(1, pages.Count);
        var expected = Enumerable.Range(0, Commands).Select(static i => $"toolu_{i:D4}").ToArray();
        Assert.AreSequenceEqual(expected,
        [
            .. pages.SelectMany(static page => Rows(page.GetProperty("session"), "tool_calls"))
                .Select(static row => row.GetProperty("tool_use_id").GetString())
        ]);

        var revisions = Enumerable.Range(0, Commands / CommitEvery).Select(static i => Revision(i * CommitEvery)).ToArray();
        foreach (var (list, member) in new[] { ("commits", "revision"), ("test_claims", "commit") })
        {
            Assert.AreSequenceEqual(revisions,
            [
                .. pages.SelectMany(page => Rows(page.GetProperty("session"), list))
                    .Select(row => row.GetProperty(member).GetString())
            ]);
        }

        // An empty list would say that the session has none.
        foreach (var list in new[] { "commits", "test_claims", "tool_calls" })
        {
            Assert.DoesNotContain(page => page.GetProperty("session").TryGetProperty(list, out var rows) &&
                                          rows.GetArrayLength() == 0, pages, list);
        }

        Assert.AreEqual(Commands, pages[0].GetProperty("session").GetProperty("tool_call_count").GetInt32());
    }

    /// <summary>
    ///     A span whose values alone exceed every page: each value is cut further and still names its stored size, and
    ///     the spans after it are read as ever.
    /// </summary>
    [TestMethod]
    [DataRow(ToolReadInput.MaxBytesDefault, ArgumentsDisplayName = "The default budget")]
    [DataRow(ToolReadInput.MaxBytesMaximum, ArgumentsDisplayName = "The largest budget")]
    public async Task TracesGet_ASpanLargerThanAPage_IsAnsweredShortened_AndTheSpansAfterItFollow(int maxBytes)
    {
        const int Stored = 9_000;
        var attributes = new JsonArray();
        for (var i = 0; i < 40; i++)
            attributes.Add((JsonNode)OtlpData.Attribute($"acme.part.{i}", new string('a', Stored)));
        var pages = await TraceAsync(maxBytes, middle => middle["attributes"] = attributes);

        var spans = pages.SelectMany(static page => Rows(page.GetProperty("trace"), "spans")).ToArray();
        Assert.HasCount(3, spans);
        var values = TraceAnswer.Map(spans[1], "attributes")
            .Where(static attribute => attribute.Key.StartsWith("acme.part.", StringComparison.Ordinal))
            .Select(static attribute => attribute.Value.GetString()).ToArray();
        Assert.HasCount(40, values);
        foreach (var value in values)
            Assert.EndsWith($"...[shortened in this answer: {Stored} bytes stored]", value);
        Assert.IsFalse(spans[1].TryGetProperty("omitted", out _), "No attribute is missing.");
    }

    /// <summary>
    ///     Two spans of 25 KB each: a page has room for one of them, and both are answered whole, one page after the
    ///     other. The root span is named beside the rows and not repeated there.
    /// </summary>
    [TestMethod]
    public async Task TracesGet_SpansThatFitAPageAlone_StayWhole()
    {
        var pages = await TraceAsync(ToolReadInput.MaxBytesMaximum, middle => middle["attributes"] = Large("middle"),
            root => root["attributes"] = Large("root"));

        var spans = pages.SelectMany(static page => Rows(page.GetProperty("trace"), "spans")).ToArray();
        Assert.HasCount(3, spans);
        Assert.IsGreaterThan(1, pages.Count);
        foreach (var page in pages)
        {
            Assert.DoesNotContain("in this answer", page.GetRawText());
            Assert.DoesNotContain("omitted", page.GetRawText());
            Assert.AreEqual("""{"span_id":"0000000000000001","name":"GET /orders","service":"checkout"}""",
                page.GetProperty("trace").GetProperty("root_span").GetRawText());
        }

        static JsonArray Large(string part) =>
        [
            .. Enumerable.Range(0, 7).Select(i => (JsonNode)OtlpData.Attribute($"acme.{part}.{i}", new string('a', 3_500)))
        ];
    }

    /// <summary>
    ///     A resource with more attributes than a page holds: as many as fit are answered beside the span, and the entry
    ///     itself counts the rest.
    /// </summary>
    [TestMethod]
    public async Task TracesGet_AResourceLargerThanAPage_IsShortenedAndCountsWhatIsMissing()
    {
        const int Sent = 400;
        var query = new string('q', 1_000);
        var pages = await TraceAsync(ToolReadInput.MaxBytesDefault,
            middle => middle["attributes"] = new JsonArray(OtlpData.Attribute("db.query.text", query)), resources:
        [
            .. Enumerable.Range(0, Sent).Select(static i => OtlpData.Attribute($"acme.part.{i:D3}", new string('a', 400)))
        ]);

        var spans = pages.SelectMany(static page => Rows(page.GetProperty("trace"), "spans")).ToArray();
        Assert.HasCount(3, spans);
        Assert.AreEqual(query, TraceAnswer.Map(spans[1], "attributes")["db.query.text"].GetString(), "The resource gives way, not the span.");
        foreach (var page in pages)
        {
            var resource = Assert.ContainsSingle(Rows(page.GetProperty("trace"), "resources").ToArray());
            var kept = TraceAnswer.Map(resource, "attributes").Count;
            Assert.IsGreaterThan(50, kept, "The page is used.");
            // The resource also carries nami.project.id and service.name.
            Assert.AreEqual(Sent + 2, kept + resource.GetProperty("omitted").GetProperty("attributes").GetInt32());
        }
    }

    /// <summary>
    ///     A span with more entries than a page holds: as many as fit are answered, the exception at its end among them,
    ///     and the rest are counted.
    /// </summary>
    [TestMethod]
    public async Task TracesGet_ASpanWithMoreEventsThanAPageHolds_KeepsTheException_AndCountsTheOnesLeftOut()
    {
        const int Events = 1_000;
        var events = new JsonArray();
        for (var i = 1; i <= Events; i++)
        {
            events.Add((JsonNode)new JsonObject
            {
                ["name"] = i == Events ? "exception" : "chunk",
                ["timeUnixNano"] = TestData.Nanos(TestData.s_now.AddSeconds(-2)).ToString(CultureInfo.InvariantCulture),
                ["attributes"] = new JsonArray(OtlpData.Attribute("acme.chunk", $"chunk {i}"))
            });
        }

        var pages = await TraceAsync(ToolReadInput.MaxBytesMaximum, middle => middle["events"] = events);

        var spans = pages.SelectMany(static page => Rows(page.GetProperty("trace"), "spans")).ToArray();
        Assert.HasCount(3, spans);
        var kept = spans[1].GetProperty("events").EnumerateArray().Select(static e => e.GetProperty("name").GetString()).ToArray();
        Assert.IsGreaterThan(200, kept.Length, "The page is used, not filled to a fixed fraction.");
        Assert.AreEqual("exception", kept[^1]);
        Assert.AreEqual(Events, kept.Length + spans[1].GetProperty("omitted").GetProperty("events").GetInt32());
        Assert.IsFalse(spans[2].TryGetProperty("omitted", out _));
    }

    /// <summary>
    ///     Lists and maps as values, on the resource that every span points to and on the span itself. A map is the sender's:
    ///     one that looks like nami's own form of bytes is read as any other map.
    /// </summary>
    [TestMethod]
    public async Task TracesGet_ValuesThatAreLongListsAndMaps_AreLeftOutWithTheirSize_AndEverySpanIsAnswered()
    {
        var arguments = new JsonArray();
        for (var i = 0; i < 1_400; i++) arguments.Add((JsonNode)new JsonObject { ["stringValue"] = $"--reference=/usr/share/lib/number-{i:D4}.dll" });
        var map = JsonNode.Parse("""
            {"key":"acme.map","value":{"kvlistValue":{"values":[{"key":"kind","value":{"stringValue":"bytes"}},{"key":"base64","value":{"boolValue":true}}]}}}
            """);
        var pages = await TraceAsync(ToolReadInput.MaxBytesMaximum, middle => middle["attributes"] = new JsonArray(map),
            resources:
            [
                new JsonObject
                {
                    ["key"] = "process.command_args",
                    ["value"] = new JsonObject { ["arrayValue"] = new JsonObject { ["values"] = arguments } }
                }
            ]);

        var spans = pages.SelectMany(static page => Rows(page.GetProperty("trace"), "spans")).ToArray();
        Assert.HasCount(3, spans);
        foreach (var trace in pages.Select(static page => page.GetProperty("trace")))
        {
            var resource = Assert.ContainsSingle(Rows(trace, "resources").ToArray());
            Assert.StartsWith("[value left out of this answer: ", TraceAnswer.Map(resource, "attributes")["process.command_args"].GetString());
        }

        Assert.Contains("acme.map", spans[1].GetProperty("attributes").GetRawText());
    }

    [TestMethod]
    [DataRow("traces_get", """{"trace_id":"00000000000000000000000000000009"}""", "trace_id",
        "Check the ID, which is matched exactly", ArgumentsDisplayName = "An unknown trace")]
    [DataRow("sources_status", """{"snapshot_id":"nope"}""", "snapshot_id",
        "Omit snapshot_id and cursor", ArgumentsDisplayName = "An unknown snapshot")]
    [DataRow("sources_status", """{"cursor":"abc"}""", "cursor", "omit cursor for the first page",
        ArgumentsDisplayName = "No cursor of nami")]
    [DataRow("sources_status", """{"cursor":"not base64!"}""", "cursor", "omit cursor for the first page",
        ArgumentsDisplayName = "No base64")]
    [DataRow("sources_status", """{"since":"PT1Y"}""", "since", "use weeks (P2W), days (P1D)",
        ArgumentsDisplayName = "A unit durations do not have")]
    public async Task ARefusal_NamesTheArgumentAndWhatToChange(string tool, string input, string field, string repair)
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        using var document = JsonDocument.Parse(input);

        var result = await new NamiToolService(store)
            .InvokeAsync(tool, document.RootElement, ProjectScope.DefaultProjectId, context.CancellationToken);

        Assert.IsTrue(result.IsError, result.Content.GetRawText());
        Assert.IsNull(ContractJson.Validate("Common.ToolError", result.Content));
        Assert.AreEqual(field, result.Content.GetProperty("field").GetString());
        var hint = result.Content.TryGetProperty("hint", out var value) ? value.GetString() : null;
        Assert.Contains(repair, result.Content.GetProperty("message").GetString() + " " + hint);
    }

    /// <summary>One trace of three spans; <paramref name="grow" /> makes the middle one large.</summary>
    private async Task<List<JsonElement>> TraceAsync(int maxBytes, Action<JsonObject> grow,
        Action<JsonObject>? growRoot = null, IReadOnlyList<JsonObject>? resources = null)
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var payload = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-5)), 3))!;
        var spans = payload["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray();
        var root = spans[0]!["spanId"]!.GetValue<string>();
        for (var i = 0; i < spans.Count; i++)
        {
            spans[i]!["traceId"] = 1.ToString("x32", CultureInfo.InvariantCulture);
            if (i > 0) spans[i]!["parentSpanId"] = root;
        }

        grow(spans[1]!.AsObject());
        growRoot?.Invoke(spans[0]!.AsObject());
        foreach (var attribute in resources ?? [])
            payload["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray().Add((JsonNode)attribute);
        await StorageTestData.SeedTraces(store, payload.ToJsonString(), context.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        return await PagesAsync(store, "traces_get",
            new JsonObject { ["trace_id"] = 1.ToString("x32", CultureInfo.InvariantCulture) }, maxBytes);
    }

    private async Task<List<JsonElement>> PagesAsync(DuckDbStore store, string tool, JsonObject input, int maxBytes)
    {
        var pages = new List<JsonElement>();
        input["max_bytes"] = maxBytes;
        while (true)
        {
            using var document = JsonDocument.Parse(input.ToJsonString());
            var result = await new NamiToolService(store)
                .InvokeAsync(tool, document.RootElement, ProjectScope.DefaultProjectId, context.CancellationToken);
            Assert.IsFalse(result.IsError, result.Content.GetRawText());
            Assert.IsLessThanOrEqualTo(maxBytes, Encoding.UTF8.GetByteCount(result.Content.GetRawText()));
            pages.Add(result.Content);
            var more = result.Content.TryGetProperty("next_cursor", out var cursor);
            Assert.AreEqual(more, result.Content.GetProperty("freshness").GetProperty("truncated").GetBoolean());
            if (!more) return pages;
            Assert.IsLessThan(500, pages.Count, "Paging must end.");
            input["cursor"] = cursor.GetString();
        }
    }

    private static IEnumerable<JsonElement> Rows(JsonElement owner, string list) =>
        owner.TryGetProperty(list, out var rows) ? rows.EnumerateArray() : [];

    private static string Revision(int number) => number.ToString("x40", CultureInfo.InvariantCulture);

    private static string LongSessionLogs()
    {
        var records = new JsonArray();
        for (var i = 0; i < Commands; i++)
        {
            var parameters = new JsonObject
            {
                ["full_command"] = i % CommitEvery == 0 ? $"git commit -am \"Order {i}\"" : i % CommitEvery == 1 ? "dotnet test" : $"cd ~/work/shop && dotnet test --filter Category=Orders{i} 2>&1 | tail -n 40"
            };
            var attributes = new JsonArray(
                OtlpData.Attribute("event.name", "tool_result"), OtlpData.Attribute("session.id", LongSession),
                OtlpData.Attribute("tool_name", "Bash"), OtlpData.Attribute("success", "true"),
                OtlpData.Attribute("duration_ms", "120"), OtlpData.Attribute("tool_use_id", $"toolu_{i:D4}"),
                OtlpData.Attribute("tool_parameters", parameters.ToJsonString()));
            if (i % CommitEvery == 0) attributes.Add((JsonNode)OtlpData.Attribute("vcs.ref.head.revision", Revision(i)));
            records.Add((JsonNode)new JsonObject
            {
                ["timeUnixNano"] = TestData.Nanos(TestData.s_now.AddSeconds(-600 + i)).ToString(CultureInfo.InvariantCulture),
                ["body"] = new JsonObject { ["stringValue"] = "claude_code.tool_result" },
                ["attributes"] = attributes
            });
        }

        return new JsonObject
        {
            ["resourceLogs"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject
                {
                    ["attributes"] = new JsonArray(OtlpData.Attribute("service.name", "claude-code"))
                },
                ["scopeLogs"] = new JsonArray(new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = "com.anthropic.claude_code.events" },
                    ["logRecords"] = records
                })
            })
        }.ToJsonString();
    }
}
