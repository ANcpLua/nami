using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;
using Nami.SemanticConventions;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     What interfaces_status says of the calls and jobs of observed programs (docs/specs/agent-tools.md, "Which interface is broken").
///     Every answer is compared with <see cref="InterfaceOracle" />, which counts the same rows in loops. <c>Fixtures/RecordedInterfaces</c>
///     holds what an ASP.NET Core API, a Blazor front end, a job and a Kotlin app really send; the other tests make up their time.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class InterfacesStatusTests(TestContext context)
{
    private const int Internal = 1, Server = 2, Client = 3, Producer = 4, Consumer = 5;

    /// <summary>A Tuesday at noon.</summary>
    private static readonly DateTimeOffset s_now = DateTimeOffset.Parse("2026-12-29T12:00:00Z", CultureInfo.InvariantCulture);

    /// <summary>
    ///     The span of a call to a partner is named <c>POST</c>, whoever the partner is, so its name alone tells none apart. The API answered
    ///     202 to a payment it could not take, and a job caught its exception: both failures stand in a log record only. The phone gave up
    ///     on two calls the API recorded without an error.
    /// </summary>
    [TestMethod]
    public async Task RecordedPrograms_EachInterface_IsNamedByTheConventionsAndJudgedByTheSideThatRecordedIt()
    {
        var sent = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(ProcessRunner.RepositoryRoot,
            "tests/Nami.IntegrationTests/Fixtures/RecordedInterfaces/office.json"), context.CancellationToken))!;
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-30T01:00:00Z", CultureInfo.InvariantCulture));
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, sent["traces"]!.ToJsonString(), context.CancellationToken);
        await StorageTestData.SeedLogs(store, sent["logs"]!.ToJsonString(), clock, context.CancellationToken);

        var rows = (await AskAsync(store, "{}")).GetProperty("interfaces").EnumerateArray().Select(Said).ToArray();

        Assert.AreSequenceEqual((string[])
        [
            "failing backoffice-web caller POST localhost:8080, 2 of 2 failed: 500 500 in span; orders-api 2/2/2",
            "failing field-app caller POST 127.0.0.1:1, 1 of 1 failed: java.net.ConnectException Failed to connect to /127.0.0.1:1 in span",
            "failing orders-api called POST api/orders, 2 of 2 failed: System.Net.Http.HttpRequestException 500 Response status code does not indicate success: 500 (Internal Server Error). in span; backoffice-web 2/2/2",
            "failing orders-api called POST api/payments, 2 of 2 failed: HttpRequestException 202 Connection refused (payments.example.com:80) in log",
            "failing orders-api called POST api/stock, 2 of 2 failed: Npgsql.PostgresException 500 55P03: could not obtain lock on relation \"stock\" in span",
            "failing orders-api caller POST erp.example.com:80, 2 of 2 failed: 500 500 in span",
            "failing orders-api caller POST payments.example.com:80, 2 of 2 failed: connection_error Connection refused (payments.example.com:80) in span",
            "no_failure_seen backoffice-web called GET /articles, 0 of 2 failed",
            "no_failure_seen backoffice-web called GET /new-order, 0 of 2 failed",
            "no_failure_seen backoffice-web called GET, 0 of 1 failed",
            "no_failure_seen backoffice-web caller GET localhost:8080, 0 of 2 failed; orders-api 2/0/0",
            "no_failure_seen import-worker caller postgresql office 127.0.0.1:5432, 0 of 6 failed",
            "no_failure_seen orders-api called GET api/articles, 0 of 2 failed; backoffice-web 2/0/0",
            "no_failure_seen orders-api called GET api/orders/{id:int}, 0 of 2 failed",
            "no_failure_seen orders-api called GET, 0 of 1 failed",
            "no_failure_seen orders-api called POST api/sync, 0 of 5 failed; field-app 5/2/0",
            "some_failed field-app caller POST 127.0.0.1:8080, 2 of 5 failed: java.net.SocketException Socket closed in span; orders-api 5/0/2",
            "some_failed import-worker own_work Quartz.Job.Execute, 1 of 2 failed: System.IO.FileNotFoundException Job threw an unhandled exception in span",
            "some_failed import-worker own_work stock-import, 1 of 2 failed: FileNotFoundException The stock list of the day is not there in log",
            "some_failed orders-api caller postgresql office 127.0.0.1:5432, 2 of 14 failed: 55P03 55P03 55P03: could not obtain lock on relation \"stock\" in span"
        ], rows.Where(static row => !row.Contains("JobStore", StringComparison.Ordinal) && !row.Contains("Route /", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>S is a success, F a failure, each ten minutes after the last; the window begins at the bar.</summary>
    [TestMethod]
    [DataRow("SSSS|SSS", "no_failure_seen", ArgumentsDisplayName = "Nothing failed")]
    [DataRow("SSSF|SSS", "no_failure_seen", ArgumentsDisplayName = "A failure before the window, successes in it")]
    [DataRow("SSSS|SFS", "some_failed", ArgumentsDisplayName = "A failure between successes")]
    [DataRow("SSSS|SSF", "some_failed, 1 since -10", ArgumentsDisplayName = "Only the last one failed")]
    [DataRow("SSSS|SSFF", "some_failed, 2 since -20", ArgumentsDisplayName = "Two in a row")]
    [DataRow("SSSS|SFFF", "failing, 3 since -30", ArgumentsDisplayName = "Three in a row are no chance")]
    [DataRow("SSSS|FF", "failing, 2 since -20", ArgumentsDisplayName = "None of the window succeeded")]
    [DataRow("SSFF|FF", "failing, 4 since -80", ArgumentsDisplayName = "Since before the window")]
    [DataRow("SSSF|", "failing, 1 since -70", ArgumentsDisplayName = "A job whose last run failed, and nothing since")]
    [DataRow("SFFS|", "nothing_in_window", ArgumentsDisplayName = "The last run succeeded")]
    [DataRow("FFFF|F", "failing, 5 since -100", ArgumentsDisplayName = "It never succeeded")]
    public async Task State_OfOperationsThatFailed_DependsOnTheSuccessesInBetween(string pattern, string expected)
    {
        var sent = new Sent(s_now);
        var window = pattern.IndexOf('|', StringComparison.Ordinal);
        for (var i = 0; i < pattern.Length; i++)
        {
            // Before the window from -100 minutes on; in it, the last operation is ten minutes ago.
            var minutes = i < window ? -100 + (10 * i) : (i - pattern.Length) * 10;
            if (i != window) sent.Span("orders-api", Client, "POST", s_now.AddMinutes(minutes), failed: pattern[i] == 'F', attributes: s_erp);
        }

        await using var store = await sent.StoreAsync(context.CancellationToken);
        var row = await OnlyRowAsync(store);

        Assert.AreEqual(expected, Text(row, "state") + (row.TryGetProperty("failures_in_a_row", out var inARow)
            ? $", {inARow} since {(Time(row, "failing_since") - s_now).TotalMinutes}"
            : ""));
    }

    /// <summary>The question of the ERP that has answered 500 for 31 hours, asked with the window of the last hour.</summary>
    [TestMethod]
    public async Task Failing_SinceLongBeforeTheWindow_SaysTheLastSuccessAndWhatWasBefore()
    {
        var sent = new Sent(s_now);
        foreach (var hour in Enumerable.Range(0, 60))
        {
            sent.Span("orders-api", Client, "POST", s_now.AddHours(-90 + hour).AddMinutes(30), failed: hour >= 59, took: 80 + hour,
                error: hour >= 59 ? "500" : null, attributes: s_erp);
            if (hour >= 59) continue;
            sent.Span("orders-api", Client, "POST", s_now.AddHours(-30 + (hour / 2d)).AddMinutes(45), failed: true, error: "500", attributes: s_erp);
        }

        await using var store = await sent.StoreAsync(context.CancellationToken);
        var row = await OnlyRowAsync(store);

        Assert.AreEqual("failing", Text(row, "state"));
        Assert.AreEqual(s_now.AddHours(-31.5), Time(row, "last_success") - TimeSpan.Zero);
        Assert.AreEqual(s_now.AddHours(-30.5), Time(row, "failing_since"));
        Assert.AreEqual(60, row.GetProperty("failures_in_a_row").GetInt32());
        Assert.AreEqual("60 of 60 since -30.5h", Counted(row.GetProperty("recent")));
        Assert.AreEqual("0 of 59 since -89.5h, 94/109/124/138", Counted(row.GetProperty("earlier")));
    }

    /// <summary>
    ///     Durations in milliseconds of the operations before the window and in it. What has been slow for days is a part of the past
    ///     itself, so up to a quarter of the past may be slow and the interface still reads slow.
    /// </summary>
    [TestMethod]
    [DataRow("10,11,12,13,14,15,16,17", "40,41,42", "slow", ArgumentsDisplayName = "Three times as long")]
    [DataRow("10,11,12,13,14,15,16,17", "20,21,22", "no_failure_seen", ArgumentsDisplayName = "Not twice as long")]
    [DataRow("10,11,12,13,14,15,16,17", "12,41,42", "no_failure_seen", ArgumentsDisplayName = "A quarter as fast as ever")]
    [DataRow("10,10,10,10,10,10,40,40", "40,41,42", "slow", ArgumentsDisplayName = "A quarter of the past was slow already")]
    [DataRow("10,10,10,10,10,40,40,40", "40,41,42", "no_failure_seen", ArgumentsDisplayName = "More than a quarter of the past was")]
    [DataRow("10,11,12,13", "40,41,42", "no_failure_seen", ArgumentsDisplayName = "Four before are too few to say")]
    [DataRow("10,11,12,13,14", "40,41,42", "slow", ArgumentsDisplayName = "Five before are enough")]
    [DataRow("10,11,12,13,14,45", "40,41", "no_failure_seen", ArgumentsDisplayName = "Two recent ones have to beat the longest before")]
    [DataRow("10,11,12,13,14,39", "40,41", "slow", ArgumentsDisplayName = "Two recent ones that do")]
    [DataRow("10,11,12,13,14,90", "", "slow", ArgumentsDisplayName = "Nothing in the window, and the last run took longest")]
    [DataRow("10,11,12,13,90,14", "", "nothing_in_window", ArgumentsDisplayName = "Nothing in the window, and the last run did not")]
    public async Task State_Slow_IsAgainstThePastOfTheInterfaceItself(string before, string recent, string expected)
    {
        var sent = new Sent(s_now);
        foreach (var (start, durations) in ((int, string)[])[(-600, before), (-50, recent)])
        {
            foreach (var (index, took) in durations.Split(',', StringSplitOptions.RemoveEmptyEntries).Index())
                sent.Span("orders-api", Client, "POST", s_now.AddMinutes(start + (5 * index)), took: double.Parse(took, CultureInfo.InvariantCulture), attributes: s_erp);
        }

        await using var store = await sent.StoreAsync(context.CancellationToken);
        Assert.AreEqual(expected, Text(await OnlyRowAsync(store), "state"));
    }

    /// <summary>
    ///     Silence is a finding only against a rhythm. The runs are given as hours before now, a Tuesday noon: a job of every night at
    ///     02:00 ran 10, 34, 58 … hours ago. <c>busy</c> is an interface people use on weekdays from 8 to 18, every ten minutes.
    /// </summary>
    [TestMethod]
    [DataRow("nightly", 0, false, ArgumentsDisplayName = "Every night, last night too")]
    [DataRow("nightly", 1, true, ArgumentsDisplayName = "Every night, but not the last")]
    [DataRow("nightly", 8, true, ArgumentsDisplayName = "Every night until a week ago")]
    [DataRow("weekday nights", 0, false, ArgumentsDisplayName = "Every night of a weekday, last night too")]
    [DataRow("due", 25, false, ArgumentsDisplayName = "Every night, and an hour late")]
    [DataRow("due", 27, true, ArgumentsDisplayName = "Every night, and three hours late")]
    [DataRow("three nights", 1, false, ArgumentsDisplayName = "Two pauses are no rhythm")]
    [DataRow("burst", 0, false, ArgumentsDisplayName = "Five calls within a minute, days ago")]
    [DataRow("busy", 1, false, ArgumentsDisplayName = "Busy on weekdays, quiet for an hour")]
    [DataRow("busy", 3, true, ArgumentsDisplayName = "Busy on weekdays, quiet for more than two hours")]
    [DataRow("busy", 66, true, ArgumentsDisplayName = "Busy on weekdays, and nothing since the weekend")]
    [DataRow("visitor", 0, false, ArgumentsDisplayName = "One visitor a week ago")]
    public async Task State_Silent_NeedsARhythmThatStopped(string rhythm, int missing, bool silent)
    {
        double[] hours = rhythm switch
        {
            "nightly" => [.. Enumerable.Range(missing, 12).Select(static night => 10d + (24 * night) + (night % 3 / 60d))],
            "weekday nights" => [.. Enumerable.Range(missing, 14).Select(static night => 10d + (24 * night)).Where(static at => IsWeekday(at))],
            "due" => [.. Enumerable.Range(0, 9).Select(night => missing + (24d * night))],
            "three nights" => [.. Enumerable.Range(missing, 3).Select(static night => 10d + (24 * night))],
            "burst" => [.. Enumerable.Range(0, 5).Select(static call => 72 + (call / 300d))],
            "busy" => [.. Enumerable.Range(0, 6 * 24 * 15).Select(static step => (step + 0.5) / 6).Where(at => at >= missing && IsWeekday(at) && s_now.AddHours(-at).Hour is >= 8 and < 18)],
            _ => [30, .. Enumerable.Range(0, 60).Select(static call => (7 * 24) + 3 + (call / 60d))]
        };
        var sent = new Sent(s_now);
        foreach (var at in hours) sent.Span("import-worker", Internal, "price-import", s_now.AddHours(-at));
        await using var store = await sent.StoreAsync(context.CancellationToken);

        var row = await OnlyRowAsync(store);

        Assert.AreEqual(silent, Text(row, "state") == "silent", row.GetRawText());
        Assert.AreEqual(silent, row.TryGetProperty("silence", out _));

        static bool IsWeekday(double hoursAgo) => s_now.AddHours(-hoursAgo).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
    }

    [TestMethod]
    public async Task Silence_SaysWhatItIsComparedWith()
    {
        var sent = new Sent(s_now);
        foreach (var night in Enumerable.Range(1, 9)) sent.Span("import-worker", Internal, "price-import", s_now.AddHours(-10 - (24 * night)), took: 60_000);
        await using var store = await sent.StoreAsync(context.CancellationToken);

        var silence = (await OnlyRowAsync(store)).GetProperty("silence");

        Assert.AreEqual("P1DT9H59M", Text(silence, "silent_for"), "Since the end of the last run, which took a minute.");
        Assert.AreEqual("P1D", Text(silence, "longest_pause_before"));
        Assert.AreEqual(1, silence.GetProperty("operations_a_week_before").GetInt32());
        Assert.AreEqual(s_now, Time(silence, "service_last_seen"), "The store received the export now, whatever its spans are dated.");
    }

    /// <summary>A long-running operation that ended seconds ago is not silent just because it started more than an hour ago.</summary>
    [TestMethod]
    public async Task State_Silent_MeasuresFromEndOfLongRunningOperation()
    {
        var sent = new Sent(s_now);
        // Active a week ago across 3 distinct UTC hours covering the 61-minute span window.
        sent.Span("batch-worker", Internal, "sync", s_now.AddDays(-7).AddHours(-1).AddMinutes(10), took: 1000);
        sent.Span("batch-worker", Internal, "sync", s_now.AddDays(-7).AddMinutes(-5), took: 1000);
        sent.Span("batch-worker", Internal, "sync", s_now.AddDays(-7).AddMinutes(-1), took: 1000);
        // Actually active across 3 UTC hours when now is 12:00Z -> 09:50, 10:50, 11:50 (121m ago -> 3 hours).
        sent.Span("batch-worker", Internal, "sync", s_now.AddDays(-7).AddMinutes(-121), took: 1000);
        sent.Span("batch-worker", Internal, "sync", s_now.AddDays(-7).AddMinutes(-61), took: 1000);
        // Operation started 125 minutes ago and ended just 5 seconds ago.
        sent.Span("batch-worker", Internal, "sync", s_now.AddMinutes(-125), took: 125 * 60_000 - 5_000);
        await using var store = await sent.StoreAsync(context.CancellationToken);

        var row = await OnlyRowAsync(store);

        Assert.AreNotEqual("silent", Text(row, "state"), row.GetRawText());
        Assert.IsFalse(row.TryGetProperty("silence", out _));
    }

    /// <summary>Being quiet for just over an hour across two UTC hour boundaries is not a multi-hour silence.</summary>
    [TestMethod]
    public async Task State_Silent_DoesNotTriggerAfterOneHourAcrossTwoHourBoundaries()
    {
        var edgeNow = DateTimeOffset.Parse("2026-12-29T12:00:02Z", CultureInfo.InvariantCulture);
        var sent = new Sent(edgeNow);
        // A week ago: 10:59:59, 11:30:00, 12:00:01 -> three distinct UTC hours within 60m 4s.
        sent.Span("orders-api", Client, "POST", edgeNow.AddDays(-7).AddMinutes(-60).AddSeconds(-3), attributes: s_erp);
        sent.Span("orders-api", Client, "POST", edgeNow.AddDays(-7).AddMinutes(-30), attributes: s_erp);
        sent.Span("orders-api", Client, "POST", edgeNow.AddDays(-7).AddSeconds(-1), attributes: s_erp);
        // Last operation ended 60m 4s ago (10:59:58Z).
        sent.Span("orders-api", Client, "POST", edgeNow.AddMinutes(-60).AddSeconds(-4), took: 10, attributes: s_erp);
        await using var store = await sent.StoreAsync(context.CancellationToken);

        var row = await OnlyRowAsync(store);

        Assert.AreNotEqual("silent", Text(row, "state"), row.GetRawText());
        Assert.IsFalse(row.TryGetProperty("silence", out _));
    }

    /// <summary>Sub-millisecond jitter (100 ns -> 200 ns) is not an urgent slow regression.</summary>
    [TestMethod]
    public async Task State_Slow_IgnoresSubMillisecondJitter()
    {
        var clock = new FakeTimeProvider(s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var spans = new JsonArray();
        spans.Add(SubMillisecondSpan(1, s_now.AddMinutes(-120), 100));
        spans.Add(SubMillisecondSpan(2, s_now.AddMinutes(-115), 100));
        spans.Add(SubMillisecondSpan(3, s_now.AddMinutes(-110), 100));
        spans.Add(SubMillisecondSpan(4, s_now.AddMinutes(-105), 100));
        spans.Add(SubMillisecondSpan(5, s_now.AddMinutes(-100), 100));
        spans.Add(SubMillisecondSpan(6, s_now.AddMinutes(-20), 200));
        spans.Add(SubMillisecondSpan(7, s_now.AddMinutes(-15), 200));
        spans.Add(SubMillisecondSpan(8, s_now.AddMinutes(-10), 200));
        var export = new JsonObject
        {
            ["resourceSpans"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject { ["attributes"] = new JsonArray(OtlpData.Attribute("service.name", "orders-api")) },
                ["scopeSpans"] = new JsonArray(new JsonObject { ["spans"] = spans })
            })
        };
        await StorageTestData.SeedTraces(store, export.ToJsonString(), context.CancellationToken);

        Assert.AreEqual("no_failure_seen", Text(await OnlyRowAsync(store), "state"));

        static JsonObject SubMillisecondSpan(int number, DateTimeOffset at, ulong durationNs) => new()
        {
            ["traceId"] = number.ToString("x32", CultureInfo.InvariantCulture),
            ["spanId"] = number.ToString("x16", CultureInfo.InvariantCulture),
            ["name"] = "POST",
            ["kind"] = Client,
            ["startTimeUnixNano"] = TestData.Nanos(at).ToString(CultureInfo.InvariantCulture),
            ["endTimeUnixNano"] = (TestData.Nanos(at) + durationNs).ToString(CultureInfo.InvariantCulture),
            ["status"] = new JsonObject { ["code"] = 0 },
            ["attributes"] = new JsonArray(
                OtlpData.Attribute("http.request.method", "POST"),
                OtlpData.Attribute("server.address", "erp.example.com"),
                new JsonObject { ["key"] = "server.port", ["value"] = new JsonObject { ["intValue"] = "443" } })
        };
    }

    /// <summary>An ERROR log emitted by another service with the same trace_id and span_id does not fail this service's interface.</summary>
    [TestMethod]
    public async Task AnOperation_WithAnErrorLogFromAnotherService_DoesNotFailThisService()
    {
        var sent = new Sent(s_now);
        var run = sent.Span("orders-api", Client, "POST", s_now.AddMinutes(-20), attributes: s_erp);
        sent.Log("other-service", run, s_now.AddMinutes(-20), 17, "ERROR", "Unrelated error on another service",
            ("exception.type", "InvalidOperationException"), ("exception.message", "other service failed"));
        await using var store = await sent.StoreAsync(context.CancellationToken);

        Assert.AreEqual("no_failure_seen", Text(await OnlyRowAsync(store), "state"));
    }

    /// <summary>A program that catches its exception and writes a line has a span without an error.</summary>
    [TestMethod]
    [DataRow(17, "", "failing: FileNotFoundException the list is not there in log", ArgumentsDisplayName = "ERROR")]
    [DataRow(0, "Critical", "failing: FileNotFoundException the list is not there in log", ArgumentsDisplayName = "A severity that is only a text")]
    [DataRow(13, "", "no_failure_seen", ArgumentsDisplayName = "WARN")]
    public async Task AnOperation_WithALogRecordAtErrorInIt_Failed(int severity, string text, string expected)
    {
        var sent = new Sent(s_now);
        var run = sent.Span("import-worker", Internal, "stock-import", s_now.AddMinutes(-20));
        sent.Log("import-worker", run, s_now.AddMinutes(-20), severity, text, "The import failed",
            ("exception.type", "FileNotFoundException"), ("exception.message", "the list is not there"));
        sent.Log("import-worker", null, s_now.AddMinutes(-20), 17, "", "A line outside of the run");
        await using var store = await sent.StoreAsync(context.CancellationToken);

        var row = await OnlyRowAsync(store);

        Assert.AreEqual(expected, Text(row, "state") + (row.TryGetProperty("error", out var error) ? ": " + ErrorOf(error) : ""));
    }

    /// <summary>
    ///     The phone waited ten seconds and gave up. What the API recorded of the same calls decides who has to look: nothing any more
    ///     (0 operations, where it recorded the earlier ones), or all of them and no failure.
    /// </summary>
    [TestMethod]
    [DataRow(false, "orders-api 0/0/0", ArgumentsDisplayName = "The calls no longer arrive")]
    [DataRow(true, "orders-api 3/0/3", ArgumentsDisplayName = "They arrive, and the API sees no failure")]
    public async Task OtherSide_OfFailedCalls_SaysWhatItRecordedOfThem(bool arrive, string expected)
    {
        var sent = new Sent(s_now);
        for (var i = 0; i < 8; i++)
        {
            var failed = i >= 5;
            var call = sent.Span("field-app", Client, "POST", s_now.AddMinutes(-180 + (20 * i)), failed: failed, error: failed ? "timeout" : null, attributes: s_erp);
            if (!failed || arrive) sent.Span("orders-api", Server, "POST /sync", s_now.AddMinutes(-180 + (20 * i)), parent: call, attributes: [("http.request.method", "POST"), ("http.route", "/sync")]);
        }

        await using var store = await sent.StoreAsync(context.CancellationToken);
        var row = (await AskAsync(store, """{"service":"field-app"}""")).GetProperty("interfaces")[0];

        Assert.AreEqual("failing", Text(row, "state"));
        Assert.AreEqual(expected, Sides(row));
    }

    /// <summary>A queue has two sides as a call has, and one message can have several receivers. Only the five that recorded most are listed.</summary>
    [TestMethod]
    public async Task OtherSide_OfAMessage_IsEachProgramThatHandledIt()
    {
        var sent = new Sent(s_now);
        (string, object)[] queue = [("messaging.system.name", "rabbitmq"), ("messaging.destination.name", "invoices"), ("messaging.operation.name", "publish")];
        var message = sent.Span("orders-api", Producer, "publish invoices", s_now.AddMinutes(-9), attributes: queue);
        foreach (var number in Enumerable.Range(1, 6))
            sent.Span("receiver-" + number, Consumer, "process invoices", s_now.AddMinutes(-8), failed: number == 2, parent: message, attributes: queue);
        await using var store = await sent.StoreAsync(context.CancellationToken);

        var rows = (await AskAsync(store, """{"names":["publish"]}""")).GetProperty("interfaces").EnumerateArray().ToArray();

        Assert.HasCount(7, rows, "One of the sender and one of each receiver: the operation of all is publish.");
        var sender = rows.Single(static row => Text(row, "side") == "caller");
        Assert.AreEqual("receiver-1 1/0/0, receiver-2 1/1/0, receiver-3 1/0/0, receiver-4 1/0/0, receiver-5 1/0/0", Sides(sender));
        Assert.AreEqual("orders-api 1/0/1", Sides(rows.Single(static row => Text(row, "service") == "receiver-2")));
    }

    /// <summary>
    ///     What names an interface, by the kind of the span and what was sent. The first text is the answer's attributes. Older names of
    ///     the conventions read as today's.
    /// </summary>
    [TestMethod]
    [DataRow(Client, "http.request.method=POST server.address=erp.example.com server.port=443", "url.full=https://erp.example.com/orders/17", ArgumentsDisplayName = "A call over HTTP, without the URL")]
    [DataRow(Client, "http.request.method=GET url.template=/orders/{id} server.address=erp.example.com", "", ArgumentsDisplayName = "A client that sends the template")]
    [DataRow(Client, "http.request.method=POST server.address=erp.example.com server.port=443", "http.method=POST net.peer.name=erp.example.com net.peer.port=443 net.host.name=laptop -", ArgumentsDisplayName = "An older client over HTTP")]
    [DataRow(Server, "http.request.method=POST http.route=/orders", "server.address=api.example.com client.address=10.0.0.9", ArgumentsDisplayName = "A server over HTTP, whatever name it was called by")]
    [DataRow(Client, "db.system.name=postgresql db.namespace=office server.address=db.example.com", "db.query.summary=INSERT@orders db.collection.name=orders", ArgumentsDisplayName = "A database, whatever is asked of it")]
    [DataRow(Client, "db.system.name=mssql db.namespace=office", "db.system=mssql db.name=office -", ArgumentsDisplayName = "An older client of a database")]
    [DataRow(Client, "db.system.name=elasticsearch server.address=search.example.com", "http.request.method=POST", ArgumentsDisplayName = "A database that is spoken to over HTTP")]
    [DataRow(Client, "rpc.system.name=grpc rpc.method=office.Orders/Create server.address=orders.example.com", "", ArgumentsDisplayName = "A call over gRPC")]
    [DataRow(Client, "rpc.system.name=grpc rpc.method=office.Orders/Create server.address=orders.example.com", "rpc.system=grpc rpc.service=office.Orders rpc.method=Create server.address=orders.example.com -", ArgumentsDisplayName = "An older client over gRPC")]
    [DataRow(Server, "rpc.system.name=grpc rpc.method=office.Orders/Create", "server.address=orders.example.com", ArgumentsDisplayName = "A server over gRPC")]
    [DataRow(Producer, "messaging.system.name=rabbitmq messaging.operation.name=publish messaging.destination.name=invoices", "", ArgumentsDisplayName = "A sender to a queue")]
    [DataRow(Consumer, "messaging.system.name=kafka messaging.operation.name=process messaging.destination.name=invoices messaging.consumer.group.name=billing", "messaging.destination.partition.id=7", ArgumentsDisplayName = "A receiver, whatever the partition")]
    [DataRow(Producer, "messaging.system.name=nats messaging.destination.template=reply.{id}", "messaging.destination.name=reply.81723", ArgumentsDisplayName = "A destination whose name is made at run time")]
    [DataRow(Client, "server.service.name=ledger server.address=10.1.2.3", "peer.service=ledger server.address=10.1.2.3 -", ArgumentsDisplayName = "A client written by hand")]
    [DataRow(Internal, "", "quartz.job.name=prices", ArgumentsDisplayName = "A job is named by its span")]
    public async Task Attributes_OfAnInterface_AreWhatTheConventionsNameItBy(int kind, string expected, string more)
    {
        // The expected attributes are sent too, but for a row that ends in a dash, which says all that was sent.
        var all = (more.EndsWith('-') ? more[..^1] : expected + " " + more).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sent = new Sent(s_now);
        sent.Span("orders-api", kind, "an operation", s_now.AddMinutes(-5), attributes: [.. all.Select(static pair => pair.Split('='))
            .Select(static pair => (pair[0], int.TryParse(pair[1], out var number) ? (object)number : pair[1].Replace('@', ' ')))]);
        await using var store = await sent.StoreAsync(context.CancellationToken);

        Assert.AreEqual(expected, Named(await OnlyRowAsync(store)));
    }

    /// <summary>
    ///     Asked for by name: what an interface is named by, whatever the case; what stands elsewhere in a span, because a scheduler gives
    ///     all of its jobs one span name; and what is nowhere. Taking the second for the third would say that a job never ran.
    /// </summary>
    [TestMethod]
    public async Task Names_AskedFor_AreHeldOrSeenElsewhereOrNeverSeen()
    {
        var sent = new Sent(s_now);
        var run = sent.Span("import-worker", Internal, "Quartz.Job.Execute", s_now.AddHours(-3), attributes: [("quartz.job.name", "price-import"), ("run", 41)]);
        sent.Span("import-worker", Internal, "read the price list", s_now.AddHours(-3), parent: run);
        sent.Span("orders-api", Client, "POST", s_now.AddHours(-2), attributes: s_erp);
        await using var store = await sent.StoreAsync(context.CancellationToken);

        var answer = await AskAsync(store, """{"names":["ERP.example","Price-Import","price list","payments.example.com"]}""");

        Assert.AreEqual("orders-api", string.Join(", ", answer.GetProperty("interfaces").EnumerateArray().Select(static row => Text(row, "service"))));
        Assert.AreEqual("payments.example.com", string.Join(", ", answer.GetProperty("never_seen").EnumerateArray()));
        Assert.AreEqual("Price-Import in quartz.job.name; price list in span.name", string.Join("; ", answer.GetProperty("seen_elsewhere").EnumerateArray()
            .Select(static one => Text(one, "name") + " in " + string.Join(", ", one.GetProperty("keys").EnumerateArray()))));
        Assert.AreEqual(s_now.AddHours(-3), Time(answer, "kept_since"));
    }

    [TestMethod]
    public async Task WithoutTelemetry_ANameIsNeverSeen_AndNothingIsSaidOfTheTimeBefore()
    {
        await using var store = await new Sent(s_now).StoreAsync(context.CancellationToken);

        var answer = await AskAsync(store, """{"names":["erp.example.com"]}""");

        Assert.AreEqual(JsonValueKind.Null, answer.GetProperty("kept_since").ValueKind);
        Assert.AreEqual("erp.example.com", string.Join(", ", answer.GetProperty("never_seen").EnumerateArray()));
        Assert.IsFalse(answer.GetProperty("freshness").GetProperty("complete").GetBoolean());
        Assert.AreEqual(0, answer.GetProperty("freshness").GetProperty("examined").GetInt64());
    }

    /// <summary>One job of two fails, and the other hides it as long as both are one interface. The key may stand on the resource as well.</summary>
    [TestMethod]
    public async Task SplitBy_AnAttribute_MakesAnInterfaceOfEachOfItsValues()
    {
        var sent = new Sent(s_now);
        foreach (var (job, failed) in ((string, bool)[])[("prices", true), ("stock", false)])
            sent.Span("import-worker", Internal, "Quartz.Job.Execute", s_now.AddMinutes(failed ? -30 : -20), failed: failed, attributes: [("quartz.job.name", job)]);
        await using var store = await sent.StoreAsync(context.CancellationToken);

        Assert.AreEqual("some_failed", Text(await OnlyRowAsync(store), "state"));
        var split = (await AskAsync(store, """{"split_by":["quartz.job.name","site","missing"]}""")).GetProperty("interfaces").EnumerateArray();
        Assert.AreEqual("failing quartz.job.name=prices site=north; no_failure_seen quartz.job.name=stock site=north",
            string.Join("; ", split.Select(static row => Text(row, "state") + " " + Named(row))));
    }

    /// <summary>
    ///     What would hide a job that fails says so: two jobs, twice each, under the name their scheduler gives all of them. The number of a run
    ///     is another every time and no hint, and neither is what all of them have in common.
    /// </summary>
    [TestMethod]
    public async Task VariesBy_OwnWorkOfSeveralJobs_NamesTheKeysToSplitBy()
    {
        var sent = new Sent(s_now);
        foreach (var run in Enumerable.Range(0, 4))
            sent.Span("import-worker", Internal, "Quartz.Job.Execute", s_now.AddMinutes(-40 + run), failed: run == 0,
                attributes: [("quartz.job.name", run % 2 == 0 ? "prices" : "stock"), ("quartz.fire.instance.id", run), ("quartz.scheduler.name", "office")]);
        await using var store = await sent.StoreAsync(context.CancellationToken);

        var row = await OnlyRowAsync(store);

        Assert.AreEqual("some_failed quartz.job.name", Text(row, "state") + " " + string.Join(", ", row.GetProperty("varies_by").EnumerateArray()));
        Assert.AreEqual(1.ToString("x32", CultureInfo.InvariantCulture), Text(row, "example_trace_id"), "The first run is the one that failed.");
        var split = (await AskAsync(store, """{"split_by":["quartz.job.name"]}""")).GetProperty("interfaces").EnumerateArray().ToArray();
        Assert.HasCount(2, split);
        Assert.DoesNotContain(static one => one.TryGetProperty("varies_by", out _), split);
        Assert.AreEqual(4.ToString("x32", CultureInfo.InvariantCulture), Text(split.Single(static one => Text(one, "state") == "no_failure_seen"), "example_trace_id"));
    }

    /// <summary>A filter on a list is decided in C# and not in SQL; it chooses the operations and not what the other side recorded of them.</summary>
    [TestMethod]
    [DataRow("""{"attributes":[{"key":"tags","value":"[\"a\",\"b\"]"}]}""", ArgumentsDisplayName = "An attribute that is a list")]
    [DataRow("""{"attributes":[{"key":"server.port","value":"443"}]}""", ArgumentsDisplayName = "An attribute SQL decides")]
    [DataRow("""{"service":"field-app"}""", ArgumentsDisplayName = "The service")]
    public async Task Filters_ChooseTheOperations_AndKeepTheOtherSide(string arguments)
    {
        var sent = new Sent(s_now);
        var call = sent.Span("field-app", Client, "POST", s_now.AddMinutes(-9), attributes: [.. s_erp, ("tags", s_list)]);
        sent.Span("orders-api", Server, "POST /sync", s_now.AddMinutes(-9), parent: call, attributes: [("http.request.method", "POST"), ("http.route", "/sync")]);
        sent.Span("backoffice-web", Client, "POST", s_now.AddMinutes(-9), attributes: [("http.request.method", "POST"), ("server.address", "erp.example.com"), ("server.port", 8443)]);
        await using var store = await sent.StoreAsync(context.CancellationToken);

        var row = Assert.ContainsSingle((await AskAsync(store, arguments)).GetProperty("interfaces").EnumerateArray().ToArray());

        Assert.AreEqual("field-app, orders-api 1/0/0", Text(row, "service") + ", " + Sides(row));
    }

    /// <summary>The unsigned columns of the store allow no time before 1970, and a statement that computed one failed as a whole.</summary>
    [TestMethod]
    public async Task ASpanDatedAtTheBeginningOfTime_IsAnInterfaceLikeAnyOther()
    {
        var sent = new Sent(s_now);
        sent.Span("orders-api", Client, "POST", DateTimeOffset.UnixEpoch, attributes: s_erp);
        await using var store = await sent.StoreAsync(context.CancellationToken);
        Assert.AreEqual("nothing_in_window", Text(await OnlyRowAsync(store), "state"));
    }

    [TestMethod]
    public async Task Pages_CarryEveryInterfaceOnce_TheMostUrgentFirst()
    {
        var sent = new Sent(s_now);
        foreach (var number in Enumerable.Range(0, 40))
            sent.Span("orders-api", Server, "GET", s_now.AddMinutes(-9), failed: number % 7 == 3, attributes: [("http.request.method", "GET"), ("http.route", "/items/" + number)]);
        await using var store = await sent.StoreAsync(context.CancellationToken);

        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var (states, routes, cursor) = (new List<string>(), new HashSet<string>(), (string?)null);
        do
        {
            var page = await AskAsync(store, cursor is null ? """{"max_bytes":4096}""" : $$"""{"max_bytes":4096,"cursor":"{{cursor}}"}""", snapshot);
            Assert.IsTrue(page.TryGetProperty("kept_since", out _), "Every page says how far back nami can see.");
            foreach (var row in page.GetProperty("interfaces").EnumerateArray())
            {
                states.Add(Text(row, "state"));
                Assert.IsTrue(routes.Add(Named(row)));
            }

            cursor = page.TryGetProperty("next_cursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);

        Assert.HasCount(40, routes);
        Assert.AreSequenceEqual([.. Enumerable.Repeat("failing", 6), .. Enumerable.Repeat("no_failure_seen", 34)], states);
    }

    /// <summary>
    ///     The keys that name an interface are not nami's choice: each is one the conventions put on the duration metric of the operation,
    ///     and what tells the protocol is required there. A registry that drops one of them fails here.
    /// </summary>
    [TestMethod]
    public async Task InterfaceNames_AreAttributesOfTheDurationMetricOfTheOperation()
    {
        using var registry = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(ProcessRunner.RepositoryRoot, "registry/resolved.json"), context.CancellationToken));
        var catalog = registry.RootElement.GetProperty("attribute_catalog").EnumerateArray().Select(static one => one.GetProperty("key").GetString()!).ToArray();
        var metrics = registry.RootElement.GetProperty("registry").GetProperty("metrics").EnumerateArray().ToDictionary(static one => one.GetProperty("name").GetString()!);
        foreach (var protocol in InterfaceNames.Protocols)
        {
            var attributes = metrics[protocol.Duration].GetProperty("attributes").EnumerateArray()
                .ToDictionary(one => catalog[one.GetProperty("base").GetInt32()], static one => one.GetProperty("requirement_level").ToString());
            Assert.AreEqual("required", attributes[protocol.ToldBy], protocol.Duration);
            foreach (var key in protocol.NamedBy) Assert.IsTrue(attributes.ContainsKey(key), $"{key} is no attribute of {protocol.Duration}.");
        }

        foreach (var key in InterfaceNames.OtherEnd.Concat(InterfaceNames.StatusCodes)) Assert.IsNotNull(Conventions.Attribute(key), key);
    }

    private static readonly (string Key, object Value)[] s_erp = [("http.request.method", "POST"), ("server.address", "erp.example.com"), ("server.port", 443)];

    private static readonly string[] s_list = ["a", "b"];
    private static readonly string[] s_errorMembers = ["type", "response_status_code", "message"];

    private static string Said(JsonElement row)
    {
        var recent = row.GetProperty("recent");
        var attributes = row.TryGetProperty("attributes", out _) ? Named(row).Split(' ').Select(static pair => pair[(pair.IndexOf('=', StringComparison.Ordinal) + 1)..]).ToArray() : [];
        // The name of the span and the method say the same: here what tells the partner.
        var partner = Text(row, "side") == "caller" && attributes.Length > 2 ? $" {(attributes.Length > 3 ? attributes[1] + " " : "")}{attributes[^2]}:{attributes[^1]}" : "";
        return $"{Text(row, "state")} {Text(row, "service")} {Text(row, "side")} {Text(row, "operation")}{partner}, {recent.GetProperty("failed")} of {recent.GetProperty("operations")} failed" +
               (row.TryGetProperty("error", out var error) ? ": " + ErrorOf(error) : "") + (row.TryGetProperty("other_side", out _) ? "; " + Sides(row) : "");
    }

    private static string ErrorOf(JsonElement error) => string.Join(' ', s_errorMembers.Where(member => error.TryGetProperty(member, out _)).Select(member => Text(error, member))) + " in " + Text(error, "recorded_in");

    /// <summary>Per program at the other end: how many operations it recorded, how many of them as failed, and how many failed on this side.</summary>
    private static string Sides(JsonElement row) => string.Join(", ", row.GetProperty("other_side").EnumerateArray().Select(static side =>
        $"{Text(side, "service")} {side.GetProperty("recorded")}/{side.GetProperty("failed_there")}/{side.GetProperty("failed_here")}"));

    private static string Named(JsonElement row) => row.TryGetProperty("attributes", out var attributes)
        ? string.Join(' ', attributes.EnumerateObject().Select(static pair => pair.Name + "=" + pair.Value))
        : "";

    private static string Counted(JsonElement operations) =>
        $"{operations.GetProperty("failed")} of {operations.GetProperty("operations")} since {(Time(operations, "since") - s_now).TotalHours.ToString(CultureInfo.InvariantCulture)}h" +
        (operations.TryGetProperty("duration_ms", out var took) ? ", " + string.Join('/', took.EnumerateObject().Select(static one => one.Value.ToString())) : "");

    private static string Text(JsonElement element, string member) => element.GetProperty(member).GetString()!;

    private static DateTimeOffset Time(JsonElement element, string member) => element.GetProperty(member).GetDateTimeOffset();

    private async Task<JsonElement> OnlyRowAsync(DuckDbStore store) =>
        Assert.ContainsSingle((await AskAsync(store, "{}")).GetProperty("interfaces").EnumerateArray().ToArray());

    /// <summary>The product's answer, after the oracle gave the same one.</summary>
    private async Task<JsonElement> AskAsync(DuckDbStore store, string arguments, TelemetrySnapshot? snapshot = null)
    {
        snapshot ??= await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await ToolOracle.AnswerAsync(store, "interfaces_status", snapshot, arguments, context.CancellationToken);
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        return result.Content;
    }
}
