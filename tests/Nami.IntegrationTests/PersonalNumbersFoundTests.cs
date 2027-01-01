using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     Where programs sent numbers of people (docs/specs/agent-tools.md, "Numbers of people"): no column of the store holds one, and
///     <c>personal_numbers</c> of sources_status says where they stood. Each answer is compared with <see cref="ToolOracle" />, which
///     searches every text of every record.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class PersonalNumbersFoundTests(TestContext context)
{
    /// <summary>The day in the last one does not exist, so only the name of its attribute says what it is.</summary>
    private const string Undated = "1002013280";

    private const string Person = "1237010180", Account = "AT611904300234573201", Card = "4111111111111111";

    private static readonly DateTimeOffset s_now = DateTimeOffset.Parse("2027-01-01T12:00:00Z", CultureInfo.InvariantCulture);

    /// <summary>The station of a railway that writes the number of each employee into its log, and a shop that is careful.</summary>
    [TestMethod]
    public async Task APlaceThatHeldThem_IsNamedWithHowOften()
    {
        var sent = new Sent(s_now);
        for (var i = 0; i < 7; i++) sent.Log("station", null, s_now.AddMinutes(-i - 1), 9, "INFO", $"Mitarbeiter {Person} hat sich angemeldet, Konto {(i < 2 ? Account : "-")} und noch einmal {Person}");
        sent.Log("station", null, s_now.AddMinutes(-3), 9, "INFO", "saved", ("employee.id", Person), ("note", "ok"));
        sent.Log("station", null, s_now.AddHours(-5), 9, "INFO", $"before the window {Card}");
        sent.Span("station", 2, $"GET /employees/{Person}", s_now.AddMinutes(-2), attributes: [("payment", $"card {Card}"), ("station.platform", 3)]);
        sent.Log("shop", null, s_now.AddMinutes(-1), 9, "INFO", "order 4711 sent to customer 17");

        var services = await AskAsync(sent, "{}");

        Assert.AreEqual("shop: nothing | station: 7 logs log body at_social_security_number, 2 logs log body iban, 1 logs employee.id at_social_security_number, " +
                        "1 traces payment payment_card, 1 traces span name at_social_security_number", Said(services));
    }

    [TestMethod]
    [DataRow("""{"service":"station"}""", "station: 1 logs log body iban", ArgumentsDisplayName = "By service")]
    [DataRow("""{"since":"-10h"}""", "shop: nothing | station: 2 logs log body iban", ArgumentsDisplayName = "A longer window")]
    [DataRow("""{"attributes":[{"key":"site","value":"north"}]}""", "shop: nothing | station: nothing", ArgumentsDisplayName = "With a filter it is left out")]
    public async Task Arguments_ChooseTheWindowAndTheService(string arguments, string expected)
    {
        var sent = new Sent(s_now);
        sent.Log("station", null, s_now.AddMinutes(-3), 9, "INFO", Account);
        sent.Log("station", null, s_now.AddHours(-5), 9, "INFO", Account);
        sent.Log("shop", null, s_now.AddMinutes(-1), 9, "INFO", "a program that writes [REDACTED:secret] itself");

        Assert.AreEqual(expected, Said(await AskAsync(sent, arguments)));
    }

    [TestMethod]
    public async Task ManyPlaces_TheTwentyWithTheMostRecordsStandInTheAnswer()
    {
        var sent = new Sent(s_now);
        for (var place = 0; place < 25; place++)
        {
            for (var record = 0; record <= place; record++)
                sent.Log("station", null, s_now.AddSeconds(-record - 1), 9, "INFO", "saved", ($"field.{place:00}", Person));
        }

        var places = (await AskAsync(sent, "{}"))[0].GetProperty("personal_numbers").EnumerateArray().Select(static place => place.GetProperty("place").GetString() + " " + place.GetProperty("records")).ToArray();

        Assert.HasCount(20, places);
        Assert.AreEqual("field.24 25, field.05 6", places[0] + ", " + places[^1]);
    }

    /// <summary>
    ///     Everything a program can send a text or a whole number in: body, names, attributes of the record, of its resource, scope and
    ///     events, lists and maps, as JSON in a text. No stored row holds the digits, and the answer names every place it speaks of.
    /// </summary>
    [TestMethod]
    public async Task NoColumnOfTheStore_HoldsOne()
    {
        static JsonNode Value(string text) => new JsonObject { ["stringValue"] = text };
        static JsonNode Attribute(string key, JsonNode value) => new JsonObject { ["key"] = key, ["value"] = value };
        var at = TestData.Nanos(s_now.AddMinutes(-1)).ToString(CultureInfo.InvariantCulture);
        JsonArray Attributes(string prefix) =>
        [
            Attribute(prefix + ".text", Value($"card {Card}.")), Attribute(prefix + ".number", new JsonObject { ["intValue"] = Person }),
            Attribute(prefix + ".list", new JsonObject { ["arrayValue"] = new JsonObject { ["values"] = new JsonArray(Value(Account), new JsonObject { ["intValue"] = Card }) } }),
            Attribute(prefix + ".map", new JsonObject { ["kvlistValue"] = new JsonObject { ["values"] = new JsonArray(Attribute("svnr", new JsonObject { ["intValue"] = Person })) } }),
            Attribute(prefix + ".fraction", new JsonObject { ["doubleValue"] = 1237010180.0 }),
            Attribute("svnr of " + prefix, new JsonObject { ["arrayValue"] = new JsonObject { ["values"] = new JsonArray(new JsonObject { ["intValue"] = Undated }) } }),
            Attribute(prefix + ".json", Value($$"""{"svnr":{{Person}},"iban":"{{Account}}"}"""))
        ];
        JsonObject Resource(string service) => new() { ["attributes"] = new JsonArray(Attribute("service.name", Value(service)), Attribute("host.owner", Value(Person))) };
        var logs = new JsonObject
        {
            ["resourceLogs"] = new JsonArray(new JsonObject
            {
                ["resource"] = Resource("station"),
                ["scopeLogs"] = new JsonArray(new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = $"logger of {Person}", ["attributes"] = Attributes("scope") },
                    ["logRecords"] = new JsonArray(new JsonObject { ["timeUnixNano"] = at, ["severityNumber"] = 9, ["severityText"] = $"INFO {Person}", ["eventName"] = $"saved {Person}", ["body"] = Value($"{Person} {Account} {Card}"), ["attributes"] = Attributes("log") })
                })
            })
        };
        var traces = new JsonObject
        {
            ["resourceSpans"] = new JsonArray(new JsonObject
            {
                ["resource"] = Resource("train"),
                ["scopeSpans"] = new JsonArray(new JsonObject
                {
                    ["spans"] = new JsonArray(new JsonObject
                    {
                        ["traceId"] = 1.ToString("x32", CultureInfo.InvariantCulture), ["spanId"] = 1.ToString("x16", CultureInfo.InvariantCulture), ["name"] = $"save {Person}", ["kind"] = 2,
                        ["startTimeUnixNano"] = at, ["endTimeUnixNano"] = at, ["status"] = new JsonObject { ["code"] = 2, ["message"] = $"refused {Card}" }, ["attributes"] = Attributes("span"),
                        ["traceState"] = $"vendor={Person}",
                        ["events"] = new JsonArray(new JsonObject { ["name"] = $"retry {Person}", ["timeUnixNano"] = at, ["attributes"] = Attributes("event") }),
                        ["links"] = new JsonArray(new JsonObject { ["traceId"] = 2.ToString("x32", CultureInfo.InvariantCulture), ["spanId"] = 2.ToString("x16", CultureInfo.InvariantCulture), ["attributes"] = Attributes("link") })
                    })
                })
            })
        };
        var metrics = new JsonObject
        {
            ["resourceMetrics"] = new JsonArray(new JsonObject
            {
                ["resource"] = Resource("meter"),
                ["scopeMetrics"] = new JsonArray(new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = $"meter of {Person}" },
                    ["metrics"] = new JsonArray(new JsonObject
                    {
                        ["name"] = $"salary of {Person}", ["description"] = $"paid to {Account}", ["unit"] = "EUR",
                        ["gauge"] = new JsonObject { ["dataPoints"] = new JsonArray(new JsonObject { ["timeUnixNano"] = at, ["asInt"] = "1", ["attributes"] = Attributes("point") }) }
                    })
                })
            })
        };
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, traces.ToJsonString(), context.CancellationToken);
        await StorageTestData.SeedLogs(store, logs.ToJsonString(), clock, context.CancellationToken);
        await StorageTestData.SeedMetrics(store, metrics.ToJsonString(), context.CancellationToken);

        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var stored = string.Join('\n', snapshot.Logs.Select(static row => row.ToString()).Concat(snapshot.Spans.Select(static row => row.ToString())).Concat(snapshot.Resources.Select(static row => row.ToString())).Concat(snapshot.Metrics.Select(static row => row.ToString())));
        Assert.IsNotEmpty(snapshot.Metrics);
        foreach (var number in new[] { Person, Account, Card, Undated }) Assert.DoesNotContain(number, stored);

        var places = (await AskAsync(store, "{}")).SelectMany(static service => service.TryGetProperty("personal_numbers", out var found) ? found.EnumerateArray().ToArray() : []).Select(static place => place.GetProperty("place").GetString()).ToHashSet();
        foreach (var place in new[] { "log body", "log event name", "span name", "span status message", "span event name", "host.owner", "log.json", "span.number", "event.map", "log.fraction" })
            Assert.Contains(place, places);
    }

    /// <summary>A personal number inside a span event's name is reported under "span event name" in sources_status.</summary>
    [TestMethod]
    public async Task SpanEventName_IsReportedInSourcesStatus()
    {
        var at = TestData.Nanos(s_now.AddMinutes(-1)).ToString(CultureInfo.InvariantCulture);
        var traces = new JsonObject
        {
            ["resourceSpans"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject { ["attributes"] = new JsonArray(new JsonObject { ["key"] = "service.name", ["value"] = new JsonObject { ["stringValue"] = "train" } }) },
                ["scopeSpans"] = new JsonArray(new JsonObject
                {
                    ["spans"] = new JsonArray(new JsonObject
                    {
                        ["traceId"] = 1.ToString("x32", CultureInfo.InvariantCulture),
                        ["spanId"] = 1.ToString("x16", CultureInfo.InvariantCulture),
                        ["name"] = "checkout",
                        ["kind"] = 2,
                        ["startTimeUnixNano"] = at,
                        ["endTimeUnixNano"] = at,
                        ["events"] = new JsonArray(new JsonObject { ["name"] = $"retry {Person}", ["timeUnixNano"] = at })
                    })
                })
            })
        };
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, traces.ToJsonString(), context.CancellationToken);

        Assert.AreEqual("train: 1 traces span event name at_social_security_number", Said(await AskAsync(store, "{}")));
    }

    private static string Said(IEnumerable<JsonElement> services) => string.Join(" | ", services.Select(static service => service.GetProperty("service").GetString() + ": " +
        (service.TryGetProperty("personal_numbers", out var found)
            ? string.Join(", ", found.EnumerateArray().Select(static one => $"{one.GetProperty("records")} {one.GetProperty("signal")} {one.GetProperty("place")} {one.GetProperty("kind")}"))
            : "nothing")));

    private async Task<JsonElement[]> AskAsync(Sent sent, string arguments)
    {
        await using var store = await sent.StoreAsync(context.CancellationToken);
        return await AskAsync(store, arguments);
    }

    /// <summary>The product's answer, after the oracle gave the same one.</summary>
    private async Task<JsonElement[]> AskAsync(DuckDbStore store, string arguments)
    {
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await ToolOracle.AnswerAsync(store, "sources_status", snapshot, arguments, context.CancellationToken);
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        return [.. result.Content.GetProperty("services").EnumerateArray()];
    }
}
