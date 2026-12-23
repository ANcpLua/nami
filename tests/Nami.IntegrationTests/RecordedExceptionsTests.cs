using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     What errors_recent counts as an error (docs/specs/agent-tools.md, "What counts as an error"), on what the .NET and the
///     Python SDK of OpenTelemetry really send. <c>Fixtures/RecordedExceptions</c> holds the telemetry of two programs that
///     record their exceptions in every way: caught and logged, on the span as well, logged twice on the way up, several in
///     one span, as a warning, as a debug line, and outside of any span.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class RecordedExceptionsTests(TestContext context)
{
    /// <summary>Both programs ran in the last three minutes before it.</summary>
    private static readonly DateTimeOffset s_now = DateTimeOffset.Parse("2026-12-23T00:00:00Z", CultureInfo.InvariantCulture);

    /// <summary>
    ///     The case nami missed until 2026-12-23: a program that logs its exception and answers 200 OK had its errors in nami,
    ///     and the answer was none. The double cases beside it: one exception on the span and in one or two logs is one
    ///     error, although both SDKs name its class with the namespace on the span and without it in the log.
    /// </summary>
    [TestMethod]
    [DataRow("dotnet",
        "3 TimeoutException in POST /parcels, ERROR, log_event",
        "2 StockMissingException in POST /caught/{id:int}, ERROR, log_event",
        "1 StockMissingException in POST /rethrown/{id:int}, ERROR, log_event",
        "1 StockMissingException in POST /unhandled/{id:int}, ERROR, log_event",
        "1 TimeoutException in POST /lines, WARN, log_event",
        ArgumentsDisplayName = "ASP.NET Core with OpenTelemetry 1.22.0")]
    [DataRow("python",
        "3 TimeoutError in parcels, ERROR, log_event",
        "2 StockMissing in caught, ERROR, log_event",
        "1 StockMissing in log, ERROR, log_event",
        "1 StockMissing in rethrown, ERROR, log_event",
        "1 StockMissing in unhandled, ERROR, log_event",
        "1 TimeoutError in lines, WARN, log_event",
        ArgumentsDisplayName = "Python logging with opentelemetry-sdk 1.46.2")]
    public async Task ErrorsRecent_CountsEveryExceptionAProgramRecorded_Once(string program, params string[] expected)
    {
        await using var store = await StoreOfAsync(program);

        var answer = await AskAsync(store, "errors_recent", new JsonObject());

        Assert.AreSequenceEqual(expected, answer.GetProperty("groups").EnumerateArray().Select(Said).ToArray());
        Assert.AreEqual(1, answer.GetProperty("error_logs_without_exception").GetInt64(),
            "The line at ERROR that names no exception is in no group, and the answer says that there is one.");
    }

    /// <summary>
    ///     A program's own word on how bad an exception is: DEBUG and TRACE say that it is no problem ("Exceptions that don't
    ///     indicate an actual issue SHOULD be recorded with severity DEBUG", OpenTelemetry 1.46.0, exceptions in logs). Every
    ///     other one counts, and the group says how it was called.
    /// </summary>
    [TestMethod]
    [DataRow(0, "1 Declined in log, no severity, log_event", ArgumentsDisplayName = "No severity")]
    [DataRow(1, "", ArgumentsDisplayName = "TRACE")]
    [DataRow(8, "", ArgumentsDisplayName = "The highest DEBUG")]
    [DataRow(9, "1 Declined in log, INFO, log_event", ArgumentsDisplayName = "INFO")]
    [DataRow(13, "1 Declined in log, WARN, log_event", ArgumentsDisplayName = "WARN")]
    [DataRow(24, "1 Declined in log, FATAL, log_event", ArgumentsDisplayName = "The highest FATAL")]
    public async Task ErrorsRecent_AnExceptionInALog_CountsUnlessItsSeverityIsDebugOrTrace(int severity, string expected)
    {
        await using var store = await StoreWithAsync(Log(severity, ("exception.type", "Declined")));
        Assert.AreEqual(expected, await GroupsAsync(store));
    }

    /// <summary>
    ///     What the record holds makes it an exception, not its name: a logger names it after nothing or after an event of
    ///     its own, and the conventions name it after the operation.
    /// </summary>
    [TestMethod]
    [DataRow("http.client.request.exception", "exception.type", "Declined", "1 Declined in log, ERROR, log_event", ArgumentsDisplayName = "An event named after its operation")]
    [DataRow(null, "exception.message", "the card was declined", "1 exception in log, ERROR, log_event", ArgumentsDisplayName = "A message without a class")]
    [DataRow("exception", "order.id", "17", "1 exception in log, ERROR, log_event", ArgumentsDisplayName = "The name exception alone")]
    [DataRow(null, "exception.type", "", "", ArgumentsDisplayName = "An empty class")]
    [DataRow(null, "error.type", "Declined", "", ArgumentsDisplayName = "Only an error.type")]
    [DataRow(null, "tool_input", """{"exception.type":"Declined"}""", "", ArgumentsDisplayName = "The key inside another value")]
    public async Task ErrorsRecent_ALogRecord_IsAnErrorByTheExceptionItCarries(string? eventName, string key, string value, string expected)
    {
        await using var store = await StoreWithAsync(Log(17, (key, value)) with { EventName = eventName });
        var answer = await AskAsync(store, "errors_recent", new JsonObject());
        Assert.AreEqual(expected, string.Join("; ", answer.GetProperty("groups").EnumerateArray().Select(Said)));
        Assert.AreEqual(expected.Length == 0 ? 1 : 0, answer.GetProperty("error_logs_without_exception").GetInt64(),
            "A record at ERROR is in a group or in this number, never in both and never in neither.");
    }

    /// <summary>
    ///     One span, and what was recorded in it. The same class and message is one error in however many places it was written
    ///     down, and as many as the place that wrote it down most often says; anything else is another error.
    /// </summary>
    [TestMethod]
    [DataRow("span=Shop.Declined:no money, a=Declined:no money", "1 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "On the span and in a log")]
    [DataRow("a=Declined:no money, b=Declined:no money, b=Declined:no money", "2 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "Twice by one logger, once by another")]
    [DataRow("span=Declined:no money, span=Declined:no money, a=Declined:no money", "2 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "Twice on the span, once in a log")]
    [DataRow("span=Declined:no money, a=Declined:no card", "2 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "Two messages")]
    [DataRow("span=Declined:no money, a=Declined", "1 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "A log without the message")]
    [DataRow("span=Declined:no money, a=Declined:", "1 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "A log with an empty message")]
    [DataRow("span=Shop.Failed`1[System.Int32]:no, a=Failed`1:no", "1 Failed`1 in GET /orders, ERROR, log_event", ArgumentsDisplayName = "A generic class")]
    [DataRow("span=Declined:no money, a=TimedOut:no money", "1 Declined in GET /orders, no severity, span_event; 1 TimedOut in GET /orders, ERROR, log_event", ArgumentsDisplayName = "Two classes")]
    [DataRow("span=Declined:no money, elsewhere=Declined:no money", "1 Declined in GET /orders, no severity, span_event; 1 Declined in log, ERROR, log_event", ArgumentsDisplayName = "A log outside of the span")]
    public async Task ErrorsRecent_WhatOneSpanAndItsLogsRecorded_IsEachErrorOnce(string recorded, string expected)
    {
        var time = TestData.Nanos(s_now.AddSeconds(-5));
        var events = new JsonArray();
        var logs = new List<LogToSend>();
        foreach (var record in recorded.Split(", "))
        {
            var (place, exception) = (record.Split('=')[0], record.Split('=')[1].Split(':'));
            (string, string)[] attributes = [("exception.type", exception[0]), .. exception[1..].Select(static message => ("exception.message", message))];
            if (place == "span") events.Add((JsonNode)new JsonObject { ["name"] = "exception", ["timeUnixNano"] = time.ToString(CultureInfo.InvariantCulture), ["attributes"] = Attributes(attributes) });
            else logs.Add(Log(17, attributes) with { Logger = place, InSpan = place != "elsewhere" });
        }

        await using var store = await StoreWithAsync([.. logs]);
        var trace = JsonNode.Parse(OtlpData.Traces(time, service: "shop", error: true))!;
        trace["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!["events"] = events;
        await StorageTestData.SeedTraces(store, trace.ToJsonString(), context.CancellationToken);

        Assert.AreEqual(expected, await GroupsAsync(store));
    }

    /// <summary>
    ///     A program that writes its log under the span of its caller does not take the caller's own error away: the answer for
    ///     one service is the same whether or not the question names it.
    /// </summary>
    [TestMethod]
    public async Task ErrorsRecent_AnExceptionAnotherProgramLoggedUnderTheSpan_LeavesTheSpansOwnError()
    {
        await using var store = await StoreWithAsync(Log(17, ("exception.type", "Declined")) with { Service = "cards", InSpan = true });
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(s_now.AddSeconds(-5)), service: "shop", error: true,
            attributes: new JsonArray(OtlpData.Attribute("error.type", "502"))), context.CancellationToken);

        Assert.AreEqual("1 502 in GET /orders, no severity, span_status; 1 Declined in GET /orders, ERROR, log_event", await GroupsAsync(store));
        Assert.AreEqual("1 502 in GET /orders, no severity, span_status", await GroupsAsync(store, new JsonObject { ["service"] = "shop" }));
    }

    /// <summary>
    ///     "None" says what it rests on: how many records of the window the question covers, and how many lines at ERROR
    ///     among them name no exception. Both follow the filters, also one whose match SQL cannot decide.
    /// </summary>
    [TestMethod]
    [DataRow("{}", 5, 3, ArgumentsDisplayName = "Everything")]
    [DataRow("""{"service":"cards"}""", 1, 1, ArgumentsDisplayName = "One service")]
    [DataRow("""{"session_id":"session-1"}""", 1, 1, ArgumentsDisplayName = "One session")]
    [DataRow("""{"attributes":[{"key":"share","value":"0.5"}]}""", 1, 1, ArgumentsDisplayName = "An attribute SQL cannot compare")]
    [DataRow("""{"attributes":[{"key":"order.id","value":"17"}]}""", 0, 0, ArgumentsDisplayName = "A filter nothing matches")]
    [DataRow("""{"since":"-1s"}""", 0, 0, ArgumentsDisplayName = "A window in which nothing arrived")]
    public async Task ErrorsRecent_ThatFindsNone_SaysWhatItLookedAt(string arguments, int examined, int errorLines)
    {
        await using var store = await StoreWithAsync(Log(17, ("session.id", "session-1")), Log(21) with { Share = 0.5 },
            Log(18) with { Service = "cards" }, Log(16));
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(s_now.AddSeconds(-5)), service: "shop"), context.CancellationToken);

        var answer = await AskAsync(store, "errors_recent", JsonNode.Parse(arguments)!.AsObject());

        Assert.AreEqual(0, answer.GetProperty("groups").GetArrayLength());
        Assert.AreEqual(examined, answer.GetProperty("freshness").GetProperty("examined").GetInt64());
        Assert.AreEqual(errorLines, answer.GetProperty("error_logs_without_exception").GetInt64());
    }

    /// <summary>
    ///     A job of two hours that fails five minutes ago, asked about with a window of one hour: nami holds its failure, so
    ///     "none" would be wrong. It counts at its end, because it began before the window.
    /// </summary>
    [TestMethod]
    public async Task ErrorsRecent_AnOperationThatBeganBeforeTheWindow_CountsWhenItFailedInIt()
    {
        await using var store = await StoreWithAsync();
        var job = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(s_now.AddHours(-2)), service: "shop", error: true, operation: "nightly job"))!;
        var ended = TestData.Nanos(s_now.AddMinutes(-5));
        job["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!["endTimeUnixNano"] = ended.ToString(CultureInfo.InvariantCulture);
        await StorageTestData.SeedTraces(store, job.ToJsonString(), context.CancellationToken);

        var answer = await AskAsync(store, "errors_recent", new JsonObject());
        var group = Assert.ContainsSingle(answer.GetProperty("groups").EnumerateArray().ToArray());
        Assert.AreEqual("1 error in nightly job, no severity, span_status", Said(group));
        Assert.AreEqual(s_now.AddMinutes(-5), group.GetProperty("last_seen").GetDateTimeOffset());
        Assert.AreEqual(0, (await AskAsync(store, "errors_recent", new JsonObject { ["since"] = "-4m" })).GetProperty("groups").GetArrayLength());
    }

    /// <summary>
    ///     Three states a question about a program can meet, and none may sound like another: nothing arrived, the spans are
    ///     clean and the logs are not, all of it is clean. Both the list of services and the errors tell them apart.
    /// </summary>
    [TestMethod]
    [DataRow("nothing arrived", "no service", "0 groups of 0 records", ArgumentsDisplayName = "Nothing arrived")]
    [DataRow("logs", "traces active with 0, logs active with 2", "1 group of 4 records", ArgumentsDisplayName = "Clean spans, errors in the logs")]
    [DataRow("clean", "traces active with 0, logs active with 0", "0 groups of 4 records", ArgumentsDisplayName = "All clean")]
    [DataRow("spans", "traces active with 1, logs active with 0", "1 group of 4 records", ArgumentsDisplayName = "An error on a span, clean logs")]
    public async Task ThreeStates_SoundLikeThemselves(string state, string sources, string errors)
    {
        await using var store = await StoreWithAsync(state switch
        {
            "nothing arrived" => [],
            "logs" => [Log(17, ("exception.type", "Declined")), Log(17), Log(5, ("exception.type", "Cancelled"))],
            _ => [Log(9), Log(9), Log(5, ("exception.type", "Cancelled"))]
        });
        if (state != "nothing arrived")
            await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(s_now.AddSeconds(-5)), service: "shop",
                error: state == "spans", exceptionEvent: state == "spans"), context.CancellationToken);

        var services = (await AskAsync(store, "sources_status", new JsonObject())).GetProperty("services").EnumerateArray().ToArray();
        Assert.AreEqual(sources, services.Length == 0 ? "no service" : string.Join(", ", Assert.ContainsSingle(services)
            .GetProperty("signals").EnumerateArray().Where(static signal => signal.GetProperty("kind").GetString() == "active")
            .Select(static signal => $"{signal.GetProperty("signal").GetString()} active with {signal.GetProperty("error_records").GetRawText()}")));
        var answer = await AskAsync(store, "errors_recent", new JsonObject());
        var groups = answer.GetProperty("groups").GetArrayLength();
        Assert.AreEqual(errors, $"{groups} {(groups == 1 ? "group" : "groups")} of {answer.GetProperty("freshness").GetProperty("examined").GetRawText()} records");
    }

    /// <summary>
    ///     The way from a group to its cause: the log records of the exception, found by what the group or a span calls it, by
    ///     its message or by a place in its stack trace. The body of such a record names none of the four.
    /// </summary>
    [TestMethod]
    [DataRow("TimeoutException", 4, ArgumentsDisplayName = "The class as the log names it")]
    [DataRow("System.TimeoutException", 4, ArgumentsDisplayName = "The class with its namespace")]
    [DataRow("did not answer within 4 s", 4, ArgumentsDisplayName = "The message")]
    [DataRow("Shop.Warehouse.Book()", 4, ArgumentsDisplayName = "A method in the stack trace")]
    [DataRow("was not booked", 3, ArgumentsDisplayName = "The body")]
    [DataRow("timeoutexception", 0, ArgumentsDisplayName = "Another case")]
    public async Task LogsSearch_FindsARecordByItsException_AndShowsIt(string query, int hits)
    {
        await using var store = await StoreOfAsync("dotnet");
        var records = (await AskAsync(store, "logs_search", new JsonObject { ["query"] = query })).GetProperty("records");
        Assert.AreEqual(hits, records.GetArrayLength());
        foreach (var record in records.EnumerateArray())
        {
            Assert.AreEqual("TimeoutException", record.GetProperty("exception_type").GetString());
            Assert.AreEqual("The carrier did not answer within 4 s", record.GetProperty("exception_message").GetString());
            Assert.IsFalse(record.TryGetProperty("exception_stacktrace", out _), "Long, so only for the asking.");
        }
    }

    [TestMethod]
    public async Task LogsSearch_AStackTraceComesWhenFieldsNamesIt()
    {
        await using var store = await StoreOfAsync("dotnet");
        var answer = await AskAsync(store, "logs_search", new JsonObject
            { ["query"] = "Parcel 2", ["fields"] = new JsonArray("body", "exception_stacktrace") });
        var record = Assert.ContainsSingle(answer.GetProperty("records").EnumerateArray().ToArray());
        Assert.HasCount(2, record.EnumerateObject().ToArray());
        Assert.Contains("at Shop.Warehouse.Book() in /src/shop.cs:line ", record.GetProperty("exception_stacktrace").GetString()!);
    }

    /// <summary>What errors_recent only counts can be read: every line at ERROR, whatever its text, and one without a body.</summary>
    [TestMethod]
    [DataRow("ERROR", "The price list is missing, prices are those of yesterday|no body", ArgumentsDisplayName = "At ERROR")]
    [DataRow("FATAL", "no body", ArgumentsDisplayName = "At FATAL")]
    public async Task LogsSearch_BySeverity_NeedsNoText(string severity, string expected)
    {
        await using var store = await StoreOfAsync("python");
        await SendAsync(store, new FakeTimeProvider(s_now), Log(22, ("order.id", "17")) with { Body = null }, Log(0));
        var answer = await AskAsync(store, "logs_search", new JsonObject { ["min_severity"] = severity });
        var bodies = answer.GetProperty("records").EnumerateArray().Where(static record => !record.TryGetProperty("exception_type", out _))
            .Select(static record => record.GetProperty("body").GetString() is { Length: > 0 } body ? body : "no body");
        Assert.AreSequenceEqual(expected.Split('|').Order(StringComparer.Ordinal), bodies.Order(StringComparer.Ordinal));
        Assert.AreEqual(12 + 2, (await AskAsync(store, "logs_search", new JsonObject())).GetProperty("records").GetArrayLength(),
            "Without a text and a severity it is every record.");
    }

    /// <summary>A log record of the service shop five seconds ago, in the span of <see cref="OtlpData.Traces" /> or in none.</summary>
    private sealed record LogToSend(int Severity, (string Key, string Value)[] Attributes)
    {
        public string Service { get; init; } = "shop";
        public string? EventName { get; init; }
        public string? Logger { get; init; }
        public string? Body { get; init; } = "Something happened";
        public double? Share { get; init; }
        public bool InSpan { get; init; }
    }

    private static LogToSend Log(int severity, params (string Key, string Value)[] attributes) => new(severity, attributes);

    private static JsonArray Attributes((string Key, string Value)[] attributes) =>
        [.. attributes.Select(static attribute => (JsonNode)OtlpData.Attribute(attribute.Key, attribute.Value))];

    private async Task<DuckDbStore> StoreWithAsync(params LogToSend[] logs)
    {
        var clock = new FakeTimeProvider(s_now);
        var store = new DuckDbStore(":memory:", timeProvider: clock);
        await SendAsync(store, clock, logs);
        return store;
    }

    private async Task SendAsync(DuckDbStore store, FakeTimeProvider clock, params LogToSend[] logs)
    {
        foreach (var (log, index) in logs.Select(static (log, index) => (log, index)))
        {
            var payload = JsonNode.Parse(OtlpData.Logs(TestData.Nanos(s_now.AddSeconds(-5)) + (ulong)index, service: log.Service))!;
            var scope = payload["resourceLogs"]![0]!["scopeLogs"]![0]!;
            if (log.Logger is not null) scope["scope"] = new JsonObject { ["name"] = log.Logger };
            var record = scope["logRecords"]![0]!.AsObject();
            record["severityNumber"] = log.Severity;
            record.Remove("severityText");
            record.Remove("body");
            if (log.Body is not null) record["body"] = new JsonObject { ["stringValue"] = log.Body };
            if (log.EventName is not null) record["eventName"] = log.EventName;
            if (log.InSpan) (record["traceId"], record["spanId"]) = (1.ToString("x32", CultureInfo.InvariantCulture), 1.ToString("x16", CultureInfo.InvariantCulture));
            var attributes = Attributes(log.Attributes);
            if (log.Share is { } share) attributes.Add((JsonNode)new JsonObject { ["key"] = "share", ["value"] = new JsonObject { ["doubleValue"] = share } });
            record["attributes"] = attributes;
            await StorageTestData.SeedLogs(store, payload.ToJsonString(), clock, context.CancellationToken);
        }
    }

    private async Task<string> GroupsAsync(DuckDbStore store, JsonObject? arguments = null) =>
        string.Join("; ", (await AskAsync(store, "errors_recent", arguments ?? new JsonObject())).GetProperty("groups").EnumerateArray().Select(Said));

    private static string Said(JsonElement group) => string.Create(CultureInfo.InvariantCulture,
        $"{group.GetProperty("count").GetInt64()} {group.GetProperty("error_type").GetString()} in {group.GetProperty("operation").GetString()}, {(group.TryGetProperty("severity", out var severity) ? severity.GetString() : "no severity")}, {group.GetProperty("source").GetString()}");

    private async Task<DuckDbStore> StoreOfAsync(string program)
    {
        var clock = new FakeTimeProvider(s_now);
        var store = new DuckDbStore(":memory:", timeProvider: clock);
        var sent = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(ProcessRunner.RepositoryRoot,
            "tests/Nami.IntegrationTests/Fixtures/RecordedExceptions", program + ".json"), context.CancellationToken))!;
        await StorageTestData.SeedTraces(store, sent["traces"]!.ToJsonString(), context.CancellationToken);
        await StorageTestData.SeedLogs(store, sent["logs"]!.ToJsonString(), clock, context.CancellationToken);
        return store;
    }

    /// <summary>The product's answer, after the oracle gave the same one (ToolOracle.cs).</summary>
    private async Task<JsonElement> AskAsync(DuckDbStore store, string tool, JsonObject arguments)
    {
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await ToolOracle.AnswerAsync(store, tool, snapshot, arguments.ToJsonString(), context.CancellationToken);
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        return result.Content;
    }
}
