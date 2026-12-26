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

    [TestMethod]
    public async Task ErrorsRecent_GroupsAlikeInCountAndType_AreInTheOrderOfOperationThenService()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(s_now));
        foreach (var (service, operation, offset) in new[] { ("shop", "POST /b", 0), ("parcels", "POST /b", 1), ("shop", "POST /a", 2), ("parcels", "POST /a", 3) })
            await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(s_now.AddSeconds(-5)), offset: offset, service: service,
                operation: operation, error: true), context.CancellationToken);

        Assert.AreEqual("POST /a parcels, POST /a shop, POST /b parcels, POST /b shop",
            string.Join(", ", (await AskAsync(store, "errors_recent", new JsonObject())).GetProperty("groups").EnumerateArray()
                .Select(static group => $"{group.GetProperty("operation")} {group.GetProperty("service")}")));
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
    ///     One failed span, and what was recorded in it. The same class and message is one error in however many places it was
    ///     written down, and as many as the place that wrote it down most often says; anything else is another error.
    /// </summary>
    [TestMethod]
    [DataRow("span=Shop.Declined:no money, a=Declined:no money", "1 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "On the span and in a log")]
    [DataRow("a=Declined:no money, b=Declined:no money, b=Declined:no money", "2 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "Twice by one logger, once by another")]
    [DataRow("span=Declined:no money, span=Declined:no money, a=Declined:no money", "2 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "Twice on the span, once in a log")]
    [DataRow("span=Declined:no money, a=Declined:no card", "2 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "Two messages")]
    [DataRow("span=Declined:no money, a=Declined", "1 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "A log without the message")]
    [DataRow("span=Declined:no money, a=Declined:", "1 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "A log with an empty message")]
    [DataRow("a=Declined:no money, b=Declined:no card, c=Declined", "2 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "Two messages and a log without one")]
    [DataRow("span=Shop.Failed`1[System.Int32]:no, a=Failed`1:no", "1 Failed`1 in GET /orders, ERROR, log_event", ArgumentsDisplayName = "A generic class")]
    [DataRow("span=Declined:no money, a=TimedOut:no money", "1 Declined in GET /orders, ERROR, span_event; 1 TimedOut in GET /orders, ERROR, log_event", ArgumentsDisplayName = "Two classes")]
    [DataRow("span=Declined:no money, elsewhere=Declined:no money", "1 Declined in GET /orders, ERROR, span_event; 1 Declined in log, ERROR, log_event", ArgumentsDisplayName = "A log outside of the span")]
    public async Task ErrorsRecent_WhatOneSpanAndItsLogsRecorded_IsEachErrorOnce(string recorded, string expected)
    {
        await using var store = await StoreWithSpanAsync(recorded);
        Assert.AreEqual(expected, await GroupsAsync(store));
    }

    /// <summary>
    ///     A failed span is an error whatever a log inside it says. A warning about something else does not explain why it
    ///     failed, so its own failure stays beside it; .NET's HTTP client writes such a record, at INFO, for every request that
    ///     fails. Where the warning is about the failure itself, as the conventions have it for the span of a client, the two
    ///     are one error and no mere warning.
    /// </summary>
    [TestMethod]
    [DataRow("error.type=502, a WARN=TimedOut:no answer", "1 502 in GET /orders, ERROR, span_status; 1 TimedOut in GET /orders, WARN, log_event", ArgumentsDisplayName = "A warning about something else")]
    [DataRow("error.type=502, a INFO=TimedOut:no answer, b INFO=TimedOut:no answer", "1 502 in GET /orders, ERROR, span_status; 1 TimedOut in GET /orders, INFO, log_event", ArgumentsDisplayName = "What an HTTP client logs of a failed request")]
    [DataRow("error.type=502, a UNSPECIFIED=TimedOut:no answer", "1 502 in GET /orders, ERROR, span_status; 1 TimedOut in GET /orders, no severity, log_event", ArgumentsDisplayName = "A log that does not say how bad it is")]
    [DataRow("a WARN=TimedOut:no answer", "1 TimedOut in GET /orders, WARN, log_event; 1 error in GET /orders, ERROR, span_status", ArgumentsDisplayName = "A span that does not say what it failed with")]
    [DataRow("error.type=Shop.TimedOut, a WARN=TimedOut:no answer", "1 TimedOut in GET /orders, ERROR, log_event", ArgumentsDisplayName = "The warning is about the failure")]
    [DataRow("error.type=Shop.TimedOut, a WARN=TimedOut:first try, a WARN=TimedOut:second try", "2 TimedOut in GET /orders, ERROR, log_event", ArgumentsDisplayName = "Both warnings are about the failure")]
    [DataRow("span=Shop.TimedOut:no answer, a WARN=TimedOut:no answer", "1 TimedOut in GET /orders, ERROR, log_event", ArgumentsDisplayName = "The exception of the span as a warning")]
    [DataRow("span=Declined:no money, a WARN=TimedOut:no answer", "1 Declined in GET /orders, ERROR, span_event; 1 TimedOut in GET /orders, WARN, log_event", ArgumentsDisplayName = "The span has an exception of its own")]
    [DataRow("error.type=502, a WARN=TimedOut:no answer, b=Declined:no money", "1 Declined in GET /orders, ERROR, log_event; 1 TimedOut in GET /orders, WARN, log_event", ArgumentsDisplayName = "A log at ERROR explains the failure")]
    [DataRow("a=Declined:no money", "1 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "A log at ERROR, and the span does not say what it failed with")]
    [DataRow("error.type=_OTHER, a=Declined:no money", "1 Declined in GET /orders, ERROR, log_event", ArgumentsDisplayName = "A log at ERROR, and the span says that it does not know")]
    [DataRow("error.type=Shop.TimedOut, a=Declined:no money", "1 Declined in GET /orders, ERROR, log_event; 1 Shop.TimedOut in GET /orders, ERROR, span_status", ArgumentsDisplayName = "A log at ERROR about something else")]
    [DataRow("error.type=connection_error, span=TimedOut:no answer", "1 TimedOut in GET /orders, ERROR, span_event", ArgumentsDisplayName = "The span has the exception and another word for it")]
    [DataRow("error.type=Shop.TimedOut, a DEBUG=TimedOut:no answer", "1 Shop.TimedOut in GET /orders, ERROR, span_status", ArgumentsDisplayName = "Logged at DEBUG only")]
    [DataRow("ok, span=TimedOut:no answer, a WARN=TimedOut:no answer", "1 TimedOut in GET /orders, WARN, log_event", ArgumentsDisplayName = "A span that did not fail")]
    [DataRow("ok, span=TimedOut:no answer", "1 TimedOut in GET /orders, no severity, span_event", ArgumentsDisplayName = "Nobody said how bad it is")]
    public async Task ErrorsRecent_AFailedSpan_StaysAnErrorWhateverWasLoggedInIt(string recorded, string expected)
    {
        await using var store = await StoreWithSpanAsync(recorded);
        Assert.AreEqual(expected, await GroupsAsync(store));
    }

    /// <summary>
    ///     The rule behind the rows above, over every combination of what a span and a log inside it can say: a failed span has an
    ///     error at ERROR, and a span that did not fail has none that is worse than the log says.
    /// </summary>
    [TestMethod]
    public async Task ErrorsRecent_EveryFailedSpan_HasAnErrorAtError_AndNoOtherSpanHasOne()
    {
        var time = TestData.Nanos(s_now.AddSeconds(-5));
        var (spans, logs, severityOfTheLog) = (new JsonArray(), new JsonArray(), new Dictionary<string, int>(StringComparer.Ordinal));
        foreach (var failed in (bool[])[true, false])
        foreach (var errorType in (string?[])[null, "502", "Shop.TimedOut"])
        foreach (var onSpan in (string?[])[null, "Shop.TimedOut", "Shop.Declined"])
        foreach (var severity in (int?[])[null, 0, 5, 9, 13])
        {
            var operation = $"{(failed ? "failed" : "ok")} {errorType} {onSpan} {severity}";
            var sent = JsonNode.Parse(OtlpData.Traces(time, offset: severityOfTheLog.Count, error: failed, operation: operation,
                attributes: errorType is null ? [] : [OtlpData.Attribute("error.type", errorType)]))!["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!.DeepClone();
            if (onSpan is not null) sent["events"] = new JsonArray(ExceptionEvent(s_now.AddSeconds(-5), ("exception.type", onSpan)));
            spans.Add(sent);
            if (severity is not null)
            {
                logs.Add((JsonNode)new JsonObject
                {
                    ["timeUnixNano"] = time.ToString(CultureInfo.InvariantCulture), ["severityNumber"] = severity,
                    ["traceId"] = sent["traceId"]!.DeepClone(), ["spanId"] = sent["spanId"]!.DeepClone(), ["attributes"] = Attributes([("exception.type", "TimedOut")])
                });
            }

            severityOfTheLog.Add(operation, severity ?? 0);
        }

        await using var store = await StoreWithAsync();
        var trace = JsonNode.Parse(OtlpData.Traces(time))!;
        trace["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"] = spans;
        await StorageTestData.SeedTraces(store, trace.ToJsonString(), context.CancellationToken);
        var log = JsonNode.Parse(OtlpData.Logs(time))!;
        log["resourceLogs"]![0]!["scopeLogs"]![0]!["logRecords"] = logs;
        await StorageTestData.SeedLogs(store, log.ToJsonString(), new FakeTimeProvider(s_now), context.CancellationToken);

        var answer = await AskAsync(store, "errors_recent", new JsonObject { ["fields"] = new JsonArray("operation", "severity"), ["max_bytes"] = 49152 });
        Assert.IsFalse(answer.GetProperty("freshness").GetProperty("truncated").GetBoolean());
        var highest = answer.GetProperty("groups").EnumerateArray().GroupBy(static group => group.GetProperty("operation").GetString()!).ToDictionary(static group => group.Key,
            static group => group.Max(static one => one.TryGetProperty("severity", out var severity) ? severity.GetString() switch { "INFO" => 9, "WARN" => 13, "ERROR" => 17, _ => 21 } : 0));
        Assert.AreSequenceEqual([.. severityOfTheLog.Select(static span => $"{span.Key}: {(span.Key.StartsWith("failed", StringComparison.Ordinal) ? 17 : span.Value is 5 ? 0 : span.Value)}")],
            severityOfTheLog.Select(span => $"{span.Key}: {highest.GetValueOrDefault(span.Key)}").ToArray());
    }

    /// <summary>A group reads as a warning only while none of its errors failed its span: here one of two did.</summary>
    [TestMethod]
    public async Task ErrorsRecent_AGroupWithAFailedSpanAndAWarning_ReadsAsAnError()
    {
        await using var store = await StoreWithSpanAsync("ok, a WARN=OrderFailure:declined");
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(s_now.AddSeconds(-5)), offset: 1, service: "shop",
            error: true, exceptionEvent: true), context.CancellationToken);
        Assert.AreEqual("2 OrderFailure in GET /orders, ERROR, log_event", await GroupsAsync(store));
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

        Assert.AreEqual("1 502 in GET /orders, ERROR, span_status; 1 Declined in GET /orders, ERROR, log_event", await GroupsAsync(store));
        Assert.AreEqual("1 502 in GET /orders, ERROR, span_status", await GroupsAsync(store, new JsonObject { ["service"] = "shop" }));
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
    ///     A job of two hours that failed five minutes ago, asked about with a window of one hour: nami holds its failure, so
    ///     "none" would be wrong. It counts at its end, because it began before the window, and under the class of the exception
    ///     it recorded before the window, when it recorded one on its span.
    /// </summary>
    [TestMethod]
    [DataRow("", "1 error in nightly job, ERROR, span_status", ArgumentsDisplayName = "Without an exception")]
    [DataRow("Cancelled, Shop.StockMissing", "1 Shop.StockMissing in nightly job, ERROR, span_event", ArgumentsDisplayName = "With exceptions before the window")]
    public async Task ErrorsRecent_AnOperationThatBeganBeforeTheWindow_CountsWhenItFailedInIt(string exceptions, string expected)
    {
        await using var store = await StoreWithAsync();
        var job = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(s_now.AddHours(-2)), service: "shop", error: true, operation: "nightly job"))!;
        var span = job["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!;
        span["endTimeUnixNano"] = TestData.Nanos(s_now.AddMinutes(-5)).ToString(CultureInfo.InvariantCulture);
        span["events"] = new JsonArray([.. exceptions.Split(", ", StringSplitOptions.RemoveEmptyEntries)
            .Select(static (type, index) => ExceptionEvent(s_now.AddMinutes(-90 + index), ("exception.type", type)))]);
        await StorageTestData.SeedTraces(store, job.ToJsonString(), context.CancellationToken);

        var answer = await AskAsync(store, "errors_recent", new JsonObject());
        var group = Assert.ContainsSingle(answer.GetProperty("groups").EnumerateArray().ToArray());
        Assert.AreEqual(expected, Said(group));
        Assert.AreEqual(s_now.AddMinutes(-5), group.GetProperty("last_seen").GetDateTimeOffset());
        Assert.AreEqual(0, (await AskAsync(store, "errors_recent", new JsonObject { ["since"] = "-4m" })).GetProperty("groups").GetArrayLength());
    }

    /// <summary>
    ///     A job that began before the window and whose clock runs a little ahead of nami's: it ends after the moment of the
    ///     question. nami holds its failure all the same, and both tools say so.
    /// </summary>
    [TestMethod]
    public async Task AFailedSpanOverTheWholeWindow_IsAnErrorInBothTools()
    {
        await using var store = await StoreWithAsync();
        await SeedSpanAsync(store, s_now.AddHours(-2), s_now.AddMilliseconds(100), failed: true);
        Assert.AreEqual("1 error in GET /orders, ERROR, span_status", await GroupsAsync(store));
        Assert.AreEqual("traces active with 1", await SourcesAsync(store));
    }

    /// <summary>An exception on a span that did not fail counts at its own time, in both tools: not in a window that begins after it.</summary>
    [TestMethod]
    [DataRow("-5m", "", "traces active with 0", ArgumentsDisplayName = "The exception lies before the window")]
    [DataRow("-10m", "1 Declined in GET /orders, no severity, span_event", "traces active with 1", ArgumentsDisplayName = "The exception lies in the window")]
    public async Task AnExceptionOnASpan_CountsAtItsOwnTime_InBothTools(string since, string errors, string sources)
    {
        await using var store = await StoreWithAsync();
        await SeedSpanAsync(store, s_now.AddMinutes(-7), s_now.AddMinutes(-4), failed: false, exception: s_now.AddMinutes(-6));
        Assert.AreEqual(errors, await GroupsAsync(store, new JsonObject { ["since"] = since }));
        Assert.AreEqual(sources, await SourcesAsync(store, new JsonObject { ["since"] = since }));
    }

    /// <summary>
    ///     What an exporter sends again after two hours arrives now and is stamped then. A window of one hour holds none of it, so the
    ///     list of services gives no number for the errors: 0 would read as clean.
    /// </summary>
    [TestMethod]
    [DataRow("-1h", "traces active without a number, logs active without a number", ArgumentsDisplayName = "Stamped before the window")]
    [DataRow("-3h", "traces active with 1, logs active with 1", ArgumentsDisplayName = "Stamped in the window")]
    public async Task SourcesStatus_ASignalWithoutARecordInTheWindow_GivesNoNumberOfErrors(string since, string sources)
    {
        await using var store = await StoreWithAsync(Log(17) with { Time = s_now.AddHours(-2) });
        await SeedSpanAsync(store, s_now.AddHours(-2), s_now.AddHours(-2).AddSeconds(1), failed: true);
        Assert.AreEqual(sources, await SourcesAsync(store, new JsonObject { ["since"] = since }));
    }

    /// <summary>A filter whose match SQL cannot decide leaves the same errors as any other, in both tools.</summary>
    [TestMethod]
    public async Task AFilterSqlCannotDecide_KeepsTheErrorsThatMatch_InBothTools()
    {
        await using var store = await StoreWithAsync(Log(17, ("exception.type", "Declined")) with { Share = 0.5 }, Log(17) with { Share = 0.5 },
            Log(17, ("exception.type", "TimedOut")), Log(9) with { Share = 0.5 });
        await SeedSpanAsync(store, s_now.AddSeconds(-5), s_now.AddSeconds(-4), failed: true, share: 0.5);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(s_now.AddSeconds(-5)), offset: 1, service: "shop", error: true), context.CancellationToken);

        static JsonObject Half() => new() { ["attributes"] = new JsonArray(new JsonObject { ["key"] = "share", ["value"] = "0.5" }) };
        Assert.AreEqual("1 Declined in log, ERROR, log_event; 1 error in GET /orders, ERROR, span_status", await GroupsAsync(store, Half()));
        Assert.AreEqual("traces active with 1, logs active with 2", await SourcesAsync(store, Half()));
        Assert.AreEqual("2 error in GET /orders, ERROR, span_status; 1 Declined in log, ERROR, log_event; 1 TimedOut in log, ERROR, log_event", await GroupsAsync(store));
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

        Assert.AreEqual(sources, await SourcesAsync(store));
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

    /// <summary>
    ///     A group is named as its log records are: a search for the name finds each of them and shows it, also where the program
    ///     sent no class and the group has its <c>error.type</c> or the word exception for a name. The two records beside them
    ///     carry no exception, one of them an <c>error.type</c> alone.
    /// </summary>
    [TestMethod]
    [DataRow("exception.type=Shop.Declined", "Shop.Declined", ArgumentsDisplayName = "The class")]
    [DataRow("exception.message=no money, error.type=card_declined", "card_declined", ArgumentsDisplayName = "A message and an error.type")]
    [DataRow("exception.type=, exception.message=no money, error.type=", "exception", ArgumentsDisplayName = "A message alone, the rest empty")]
    [DataRow("eventName=exception", "exception", ArgumentsDisplayName = "The name exception alone")]
    [DataRow("event.name=exception, error.type=card_declined", "card_declined", ArgumentsDisplayName = "The name as an attribute")]
    [DataRow("exception.type=Acme.Declined|exception.type=Declined", "Declined", ArgumentsDisplayName = "Two loggers, one with the namespace")]
    public async Task LogsSearch_ForTheNameOfAGroup_FindsTheRecordsItCounts(string sent, string expected)
    {
        var logs = sent.Split('|').Select(static (record, index) =>
        {
            var members = record.Split(", ").Select(static member => (Key: member.Split('=')[0], Value: member.Split('=')[1])).ToArray();
            return Log(17, [.. members.Where(static member => member.Key != "eventName")]) with
            {
                EventName = members.FirstOrDefault(static member => member.Key == "eventName").Value, InSpan = true, Logger = "logger " + index
            };
        }).ToArray();
        await using var store = await StoreWithAsync([.. logs, Log(17, ("error.type", expected)), Log(17)]);

        var group = Assert.ContainsSingle((await AskAsync(store, "errors_recent", new JsonObject())).GetProperty("groups").EnumerateArray().ToArray());
        Assert.AreEqual($"1 {expected} in log, ERROR, log_event", Said(group));
        var records = (await AskAsync(store, "logs_search", new JsonObject { ["query"] = expected })).GetProperty("records").EnumerateArray().ToArray();
        Assert.HasCount(logs.Length, records);
        foreach (var record in records) Assert.EndsWith(expected, record.GetProperty("exception_type").GetString());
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

    /// <summary>
    ///     A sender may give the severity as text alone. Then the text says how bad the record is, by the names of the logs data
    ///     model, and every answer reads it alike: the one that shows the record, the ones that count it, and the filter. What was
    ///     sent stays in the store.
    /// </summary>
    [TestMethod]
    [DataRow("ERROR", "ERROR", ArgumentsDisplayName = "ERROR")]
    [DataRow("error", "ERROR", ArgumentsDisplayName = "In lower case")]
    [DataRow("SEVERE", "ERROR", ArgumentsDisplayName = "java.util.logging's SEVERE")]
    [DataRow("Critical", "FATAL", ArgumentsDisplayName = ".NET's Critical")]
    [DataRow("Warning", "WARN", ArgumentsDisplayName = "Warning")]
    [DataRow("Information", "INFO", ArgumentsDisplayName = "Information")]
    [DataRow("Verbose", "DEBUG", ArgumentsDisplayName = "Verbose")]
    [DataRow("TRACE", "TRACE", ArgumentsDisplayName = "TRACE")]
    [DataRow("E", "", ArgumentsDisplayName = "A name nami does not know")]
    public async Task ASeverityGivenAsTextAlone_IsReadAlikeByEveryAnswer(string text, string expected)
    {
        string[] names = ["TRACE", "DEBUG", "INFO", "WARN", "ERROR", "FATAL"];
        var rank = Array.IndexOf(names, expected);
        await using var store = await StoreWithAsync(Log(0) with { SeverityText = text }, Log(0, ("exception.type", "Declined")) with { SeverityText = text });

        var shown = (await AskAsync(store, "logs_search", new JsonObject())).GetProperty("records").EnumerateArray().Select(static record => record.GetProperty("severity").GetString());
        Assert.AreSequenceEqual([text, text], shown.ToArray());
        foreach (var name in names)
        {
            var found = (await AskAsync(store, "logs_search", new JsonObject { ["min_severity"] = name })).GetProperty("records").GetArrayLength();
            Assert.AreEqual(rank >= Array.IndexOf(names, name) ? 2 : 0, found, name);
        }

        var errors = await AskAsync(store, "errors_recent", new JsonObject());
        var group = errors.GetProperty("groups").EnumerateArray().Select(Said).SingleOrDefault();
        Assert.AreEqual(rank is 0 or 1 ? null : $"1 Declined in log, {(rank < 0 ? "no severity" : expected)}, log_event", group);
        Assert.AreEqual(rank >= 4 ? 1 : 0, errors.GetProperty("error_logs_without_exception").GetInt64());
        var logs = Assert.ContainsSingle((await AskAsync(store, "sources_status", new JsonObject())).GetProperty("services").EnumerateArray().ToArray())
            .GetProperty("signals").EnumerateArray().Single(static signal => signal.GetProperty("signal").GetString() == "logs");
        Assert.AreEqual(rank switch { >= 4 => 2, 0 or 1 => 0, _ => 1 }, logs.GetProperty("error_records").GetInt64());

        foreach (var row in (await store.ReadSnapshotAsync("default", ct: context.CancellationToken)).Logs)
            Assert.AreEqual<(byte, string?)>((0, text), (row.SeverityNumber, row.SeverityText));
    }

    /// <summary>Every name nami reads, in the range it belongs to: those of the data model's example mappings and syslog's short forms.</summary>
    [TestMethod]
    [DataRow("TRACE", "DEBUG", "TRACE FINEST")]
    [DataRow("DEBUG", "INFO", "DEBUG VERBOSE FINER FINE CONFIG")]
    [DataRow("INFO", "WARN", "INFO INFORMATION INFORMATIONAL NOTICE")]
    [DataRow("WARN", "ERROR", "WARN WARNING")]
    [DataRow("ERROR", "FATAL", "ERROR ERR SEVERE DPANIC PANIC ALERT")]
    [DataRow("FATAL", null, "FATAL CRITICAL CRIT EMERGENCY EMERG")]
    public async Task LogsSearch_MinSeverity_KnowsTheNamesOfTheRange(string severity, string? next, string names)
    {
        var known = names.Split(' ');
        await using var store = await StoreWithAsync([.. known.Select(static name => Log(0) with { SeverityText = name })]);
        async Task<int> FoundAsync(string least) => (await AskAsync(store, "logs_search", new JsonObject { ["min_severity"] = least })).GetProperty("records").GetArrayLength();
        Assert.AreEqual(known.Length, await FoundAsync(severity));
        if (next is not null) Assert.AreEqual(0, await FoundAsync(next));
    }

    /// <summary>The number decides where a sender gives both, and shows as its name where there is no text.</summary>
    [TestMethod]
    [DataRow(17, null, "ERROR", 1, ArgumentsDisplayName = "A number alone")]
    [DataRow(9, "ERROR", "ERROR", 0, ArgumentsDisplayName = "Both, and they differ")]
    [DataRow(0, null, "UNSPECIFIED", 0, ArgumentsDisplayName = "Neither")]
    public async Task ASeverityNumber_DecidesAndHasAName(int number, string? text, string shown, int errors)
    {
        await using var store = await StoreWithAsync(Log(number) with { SeverityText = text });
        var record = Assert.ContainsSingle((await AskAsync(store, "logs_search", new JsonObject())).GetProperty("records").EnumerateArray().ToArray());
        Assert.AreEqual(shown, record.GetProperty("severity").GetString());
        Assert.AreEqual(errors, (await AskAsync(store, "logs_search", new JsonObject { ["min_severity"] = "ERROR" })).GetProperty("records").GetArrayLength());
        Assert.AreEqual(errors, (await AskAsync(store, "errors_recent", new JsonObject())).GetProperty("error_logs_without_exception").GetInt64());
    }

    /// <summary>
    ///     Non-string exception and error.type values (int, bool, double, array) are matched by their
    ///     <see cref="Nami.Collector.Storage.StoredAttributeJson.Text" /> rendering, without false positives on
    ///     storage wrapper keys ("type"/"value") and without falling back to error.type when exception.type is a
    ///     non-empty non-string value. Verified against <see cref="ToolOracle" /> for SQL/oracle parity.
    /// </summary>
    [TestMethod]
    public async Task LogsSearch_NonStringExceptionAndErrorTypeValues_MatchStoredAttributeTextWithoutFalsePositives()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(s_now.AddSeconds(-5));
        await store.InsertLogsAsync(
        [
            // 1. int exception.type + string error.type fallback (must match "500", must NOT match "type"/"value"/"fallback_only").
            new LogStorageRow
            {
                ProjectId = "default", LogId = "nonstring-int-exc", TimeUnixNano = time, ObservedTimeUnixNano = time,
                SeverityNumber = 17, Body = "\"plain\"", ServiceName = "shop",
                AttributesJson = """{"exception.type":{"type":"int","value":"500"},"error.type":"fallback_only"}""",
                ResourceJson = """{"service.name":"shop"}"""
            },
            // 2. absent exception.type + int error.type fallback (must match "502", must NOT match "type"/"value"/"int").
            new LogStorageRow
            {
                ProjectId = "default", LogId = "nonstring-int-err", TimeUnixNano = time + 1, ObservedTimeUnixNano = time + 1,
                SeverityNumber = 17, Body = "\"plain\"", ServiceName = "shop",
                AttributesJson = """{"exception.message":"boom","error.type":{"type":"int","value":"502"}}""",
                ResourceJson = """{"service.name":"shop"}"""
            },
            // 3. bool exception.type + double exception.message (must match "true" and "1.5", NOT "double").
            new LogStorageRow
            {
                ProjectId = "default", LogId = "nonstring-bool-dbl", TimeUnixNano = time + 2, ObservedTimeUnixNano = time + 2,
                SeverityNumber = 17, Body = "\"plain\"", ServiceName = "shop",
                AttributesJson = """{"exception.type":true,"exception.message":{"type":"double","value":1.5}}""",
                ResourceJson = """{"service.name":"shop"}"""
            },
            // 4. null exception.type + double error.type + array exception.stacktrace (must match "2.5" and "frameB" even without exception_stacktrace field, NOT "nope").
            new LogStorageRow
            {
                ProjectId = "default", LogId = "nonstring-dbl-arr", TimeUnixNano = time + 3, ObservedTimeUnixNano = time + 3,
                SeverityNumber = 17, Body = "\"plain\"", ServiceName = "shop",
                AttributesJson = """{"exception.type":null,"exception.message":"arr","error.type":{"type":"double","value":2.5},"exception.stacktrace":["frameA","frameB"]}""",
                ResourceJson = """{"service.name":"shop"}"""
            }
        ], context.CancellationToken);

        async Task<string[]> QueryAsync(string q) =>
            (await AskAsync(store, "logs_search", new JsonObject { ["query"] = q }))
            .GetProperty("records").EnumerateArray()
            .Select(static r => r.GetProperty("exception_type").GetString() ?? "")
            .ToArray();

        Assert.AreSequenceEqual(["500"], await QueryAsync("500"));
        Assert.IsEmpty(await QueryAsync("fallback_only"));
        Assert.AreSequenceEqual(["502"], await QueryAsync("502"));
        Assert.AreSequenceEqual(["true"], await QueryAsync("true"));
        Assert.AreSequenceEqual(["true"], await QueryAsync("1.5"));
        Assert.AreSequenceEqual(["2.5"], await QueryAsync("2.5"));
        Assert.AreSequenceEqual(["2.5"], await QueryAsync("frameB"));
        Assert.IsEmpty(await QueryAsync("type"));
        Assert.IsEmpty(await QueryAsync("value"));
        Assert.IsEmpty(await QueryAsync("double"));
        Assert.IsEmpty(await QueryAsync("nope"));
    }

    /// <summary>
    ///     <c>logs_search</c> omits structured log <c>attributes</c> by default to keep results small, and returns them
    ///     (losslessly, credential-redacted, matching <see cref="ToolOracle" />, and trimmed with <c>omitted.attributes</c>
    ///     when needed to fit <c>max_bytes</c>) when <c>fields</c> names <c>"attributes"</c> — both unfiltered and under
    ///     SQL-definite and ambiguous attribute filters.
    /// </summary>
    [TestMethod]
    public async Task LogsSearch_Attributes_ReturnedOnlyWhenRequested_RedactedShrunkAndOracleMatched()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var time = TestData.Nanos(s_now.AddSeconds(-5));
        var manyAttrs = new JsonObject();
        for (var i = 0; i < 40; i++)
            manyAttrs[$"detail.{i:D2}"] = new string('z', 40);

        await store.InsertLogsAsync(
        [
            new LogStorageRow
            {
                ProjectId = "default", LogId = "log-rich", TimeUnixNano = time + 2, ObservedTimeUnixNano = time + 2,
                SeverityNumber = 17, Body = "\"order failed\"", ServiceName = "shop",
                AttributesJson = """{"order.id":"4711","retry.count":{"type":"int","value":"3"},"ratio":{"type":"double","value":1.25},"api_key":"sk-secret-value-123456","tags":["a","b"]}""",
                ResourceJson = """{"service.name":"shop"}"""
            },
            new LogStorageRow
            {
                ProjectId = "default", LogId = "log-empty", TimeUnixNano = time + 1, ObservedTimeUnixNano = time + 1,
                SeverityNumber = 9, Body = "\"plain message\"", ServiceName = "shop",
                AttributesJson = null,
                ResourceJson = """{"service.name":"shop"}"""
            },
            new LogStorageRow
            {
                ProjectId = "default", LogId = "log-wide", TimeUnixNano = time, ObservedTimeUnixNano = time,
                SeverityNumber = 13, Body = "\"wide attributes\"", ServiceName = "shop",
                AttributesJson = manyAttrs.ToJsonString(),
                ResourceJson = """{"service.name":"shop"}"""
            }
        ], context.CancellationToken);

        // 1. Default logs_search omits attributes on every record.
        var defaultRes = await AskAsync(store, "logs_search", new JsonObject());
        foreach (var rec in defaultRes.GetProperty("records").EnumerateArray())
            Assert.IsFalse(rec.TryGetProperty("attributes", out _), "Default logs_search must omit attributes.");

        // 2. Requesting fields=["body","attributes"] returns structured redacted attributes (and omits when empty).
        var withAttrs = await AskAsync(store, "logs_search", new JsonObject
        {
            ["fields"] = new JsonArray("body", "attributes")
        });
        var byBody = withAttrs.GetProperty("records").EnumerateArray()
            .ToDictionary(static r => r.GetProperty("body").GetString()!, StringComparer.Ordinal);
        var richAttrs = byBody["order failed"].GetProperty("attributes");
        Assert.AreEqual("4711", richAttrs.GetProperty("order.id").GetString());
        Assert.AreEqual("int", richAttrs.GetProperty("retry.count").GetProperty("kind").GetString());
        Assert.AreEqual("3", richAttrs.GetProperty("retry.count").GetProperty("value").GetString());
        Assert.AreEqual("double", richAttrs.GetProperty("ratio").GetProperty("kind").GetString());
        Assert.AreEqual("[REDACTED]", richAttrs.GetProperty("api_key").GetString());
        Assert.AreSequenceEqual(["a", "b"],
            richAttrs.GetProperty("tags").EnumerateArray().Select(static x => x.GetString()!).ToArray());
        Assert.IsFalse(byBody["plain message"].TryGetProperty("attributes", out _),
            "Record without attributes must omit the attributes property.");

        // 3. Filtered SQL-definite (string) and SQL-ambiguous (double) queries both return attributes and match oracle.
        var definite = await AskAsync(store, "logs_search", new JsonObject
        {
            ["attributes"] = new JsonArray(new JsonObject { ["key"] = "order.id", ["value"] = "4711" }),
            ["fields"] = new JsonArray("body", "attributes")
        });
        Assert.AreEqual("4711", Assert.ContainsSingle(definite.GetProperty("records").EnumerateArray().ToArray())
            .GetProperty("attributes").GetProperty("order.id").GetString());

        var ambiguous = await AskAsync(store, "logs_search", new JsonObject
        {
            ["attributes"] = new JsonArray(new JsonObject { ["key"] = "ratio", ["value"] = "1.25" }),
            ["fields"] = new JsonArray("body", "attributes")
        });
        Assert.AreEqual("4711", Assert.ContainsSingle(ambiguous.GetProperty("records").EnumerateArray().ToArray())
            .GetProperty("attributes").GetProperty("order.id").GetString());

        // 4. Oversized attributes on a tight max_bytes page trim cleanly and report omitted.attributes.
        var tight = await AskAsync(store, "logs_search", new JsonObject
        {
            ["query"] = "wide attributes",
            ["fields"] = new JsonArray("body", "attributes"),
            ["max_bytes"] = 1_024
        });
        var wideRec = Assert.ContainsSingle(tight.GetProperty("records").EnumerateArray().ToArray());
        var keptCount = wideRec.GetProperty("attributes").EnumerateObject().Count();
        var omittedCount = wideRec.GetProperty("omitted").GetProperty("attributes").GetInt32();
        Assert.IsGreaterThan(0, omittedCount, "Oversized log attributes must record omitted.attributes.");
        Assert.AreEqual(40, keptCount + omittedCount);
    }

    /// <summary>
    ///     Malformed exception types with trailing separators ("foo.", "bar.", "baz+") must not collapse to ""
    ///     and merge unrelated error groups or satisfy an unrelated failed span.
    /// </summary>
    [TestMethod]
    public async Task ErrorsRecent_TrailingSeparatorsInExceptionTypes_DoNotCollapseUnrelatedTypes()
    {
        await using var store = await StoreWithSpanAsync("error.type=foo., a WARN=bar.:same, b WARN=baz+:same");
        Assert.AreEqual(
            "1 bar. in GET /orders, WARN, log_event; 1 baz+ in GET /orders, WARN, log_event; 1 foo. in GET /orders, ERROR, span_status",
            await GroupsAsync(store));
    }

    /// <summary>A log record of the service shop five seconds ago, in the span of <see cref="OtlpData.Traces" /> or in none.</summary>
    private sealed record LogToSend(int Severity, (string Key, string Value)[] Attributes)
    {
        public string Service { get; init; } = "shop";
        public string? EventName { get; init; }
        public string? Logger { get; init; }
        public string? Body { get; init; } = "Something happened";
        public string? SeverityText { get; init; }
        public double? Share { get; init; }
        public DateTimeOffset Time { get; init; } = s_now.AddSeconds(-5);
        public bool InSpan { get; init; }
    }

    private static LogToSend Log(int severity, params (string Key, string Value)[] attributes) => new(severity, attributes);

    private static JsonArray Attributes((string Key, string Value)[] attributes) =>
        [.. attributes.Select(static attribute => (JsonNode)OtlpData.Attribute(attribute.Key, attribute.Value))];

    private static JsonNode ShareOf(double share) => new JsonObject { ["key"] = "share", ["value"] = new JsonObject { ["doubleValue"] = share } };

    /// <summary>The span of <see cref="OtlpData.Traces" /> with times of its own, an exception Declined at the time given, and an attribute no SQL compares.</summary>
    private Task SeedSpanAsync(DuckDbStore store, DateTimeOffset start, DateTimeOffset end, bool failed, DateTimeOffset? exception = null, double? share = null)
    {
        var trace = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(start), service: "shop", error: failed, attributes: share is { } half ? [ShareOf(half)] : null))!;
        var span = trace["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!;
        span["endTimeUnixNano"] = TestData.Nanos(end).ToString(CultureInfo.InvariantCulture);
        if (exception is { } time) span["events"] = new JsonArray(ExceptionEvent(time, ("exception.type", "Declined")));
        return StorageTestData.SeedTraces(store, trace.ToJsonString(), context.CancellationToken);
    }

    /// <summary>What sources_status says of the one service: each active signal, with the number of its records that tell of an error.</summary>
    private async Task<string> SourcesAsync(DuckDbStore store, JsonObject? arguments = null)
    {
        var services = (await AskAsync(store, "sources_status", arguments ?? new JsonObject())).GetProperty("services").EnumerateArray().ToArray();
        return services.Length == 0 ? "no service" : string.Join(", ", Assert.ContainsSingle(services)
            .GetProperty("signals").EnumerateArray().Where(static signal => signal.GetProperty("kind").GetString() == "active")
            .Select(static signal => $"{signal.GetProperty("signal").GetString()} active {(signal.TryGetProperty("error_records", out var errors) ? "with " + errors.GetRawText() : "without a number")}"));
    }

    private static JsonNode ExceptionEvent(DateTimeOffset time, params (string Key, string Value)[] attributes) => new JsonObject
        { ["name"] = "exception", ["timeUnixNano"] = TestData.Nanos(time).ToString(CultureInfo.InvariantCulture), ["attributes"] = Attributes(attributes) };

    /// <summary>
    ///     A span GET /orders and what was recorded in it, each as <c>place=class:message</c>: <c>span</c> is an event on the span,
    ///     <c>elsewhere</c> a log outside of it, any other place a logger inside it, at ERROR or at the severity behind its name.
    ///     The span failed, with the <c>error.type</c> given, unless the word <c>ok</c> stands there.
    /// </summary>
    private async Task<DuckDbStore> StoreWithSpanAsync(string recorded)
    {
        var events = new JsonArray();
        var logs = new List<LogToSend>();
        var spanAttributes = new JsonArray();
        var records = recorded.Split(", ").Where(static record => record != "ok").Select(static record => (Place: record.Split('=')[0], Said: record.Split('=')[1]));
        foreach (var (place, said) in records)
        {
            if (place == "error.type")
            {
                spanAttributes.Add((JsonNode)OtlpData.Attribute(place, said));
                continue;
            }

            var exception = said.Split(':');
            (string, string)[] attributes = [("exception.type", exception[0]), .. exception[1..].Select(static message => ("exception.message", message))];
            var severity = place.Split(' ') is [_, var name] ? name switch { "UNSPECIFIED" => 0, "DEBUG" => 5, "INFO" => 9, "WARN" => 13, _ => throw new ArgumentException(place, nameof(recorded)) } : 17;
            if (place == "span") events.Add(ExceptionEvent(s_now.AddSeconds(-5), attributes));
            else logs.Add(Log(severity, attributes) with { Logger = place.Split(' ')[0], InSpan = place != "elsewhere" });
        }

        var store = await StoreWithAsync([.. logs]);
        var trace = JsonNode.Parse(OtlpData.Traces(TestData.Nanos(s_now.AddSeconds(-5)), service: "shop", attributes: spanAttributes, error: !recorded.StartsWith("ok", StringComparison.Ordinal)))!;
        trace["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!["events"] = events;
        await StorageTestData.SeedTraces(store, trace.ToJsonString(), context.CancellationToken);
        return store;
    }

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
            var payload = JsonNode.Parse(OtlpData.Logs(TestData.Nanos(log.Time) + (ulong)index, service: log.Service))!;
            var scope = payload["resourceLogs"]![0]!["scopeLogs"]![0]!;
            if (log.Logger is not null) scope["scope"] = new JsonObject { ["name"] = log.Logger };
            var record = scope["logRecords"]![0]!.AsObject();
            record["severityNumber"] = log.Severity;
            record.Remove("severityText");
            if (log.SeverityText is not null) record["severityText"] = log.SeverityText;
            record.Remove("body");
            if (log.Body is not null) record["body"] = new JsonObject { ["stringValue"] = log.Body };
            if (log.EventName is not null) record["eventName"] = log.EventName;
            if (log.InSpan) (record["traceId"], record["spanId"]) = (1.ToString("x32", CultureInfo.InvariantCulture), 1.ToString("x16", CultureInfo.InvariantCulture));
            var attributes = Attributes(log.Attributes);
            if (log.Share is { } share) attributes.Add(ShareOf(share));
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
