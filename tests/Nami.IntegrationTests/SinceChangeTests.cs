using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     Whether a fix helped (docs/specs/agent-tools.md): what <c>since_change</c> of errors_recent and interfaces_status says with
///     <c>changed_at</c>. Each answer is compared with <see cref="ToolOracle" />, which counts the operations on both sides in loops.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class SinceChangeTests(TestContext context)
{
    private const int Internal = 1, Server = 2, Client = 3;

    private static readonly DateTimeOffset s_now = DateTimeOffset.Parse("2027-01-01T12:00:00Z", CultureInfo.InvariantCulture);

    private static readonly DateTimeOffset s_change = s_now.AddMinutes(-30);

    private static readonly (string Key, object Value)[] s_payment = [("http.request.method", "POST"), ("http.route", "/pay")];

    /// <summary>
    ///     Operations ten seconds apart, the change at the bar, <c>3xF</c> for FFF. S does not fail, F fails with Declined, C logs the
    ///     exception Declined and does not fail, O fails with something else. The answer about Declined: the verdict, how many
    ///     operations it asks for, then how many of how many had the error before and after.
    /// </summary>
    [TestMethod]
    [DataRow("3xF|3xS", "GONE, needs 3: 3 of 3, 0 of 3", ArgumentsDisplayName = "It failed each time and no more")]
    [DataRow("3xF|2xS", "UNCLEAR too_few, needs 3: 3 of 3, 0 of 2", ArgumentsDisplayName = "One run short")]
    [DataRow("F|4xS", "UNCLEAR too_few, needs 5: 1 of 1, 0 of 4", ArgumentsDisplayName = "One failure is no proof that it always fails")]
    [DataRow("F|5xS", "GONE, needs 5: 1 of 1, 0 of 5", ArgumentsDisplayName = "One failure, and five runs without it")]
    [DataRow("3xF|", "UNCLEAR not_run, needs 3: 3 of 3, 0 of 0", ArgumentsDisplayName = "Nobody has tried it since")]
    [DataRow("3xF|4xO", "UNCLEAR failed_otherwise, needs 3: 3 of 3, 0 of 4 (4 otherwise)", ArgumentsDisplayName = "It fails earlier now, so nobody knows")]
    [DataRow("3xF|3xS O", "GONE, needs 3: 3 of 3, 0 of 4 (1 otherwise)", ArgumentsDisplayName = "Another error beside runs without this one")]
    [DataRow("3xF|2xS 2xO", "UNCLEAR too_few, needs 3: 3 of 3, 0 of 4 (2 otherwise)", ArgumentsDisplayName = "The others are no runs without an error")]
    [DataRow("3xF|S O F", "HOLDS: 3 of 3, 1 of 3 (1 otherwise)", ArgumentsDisplayName = "It fails both ways")]
    [DataRow("3xF|9xS F", "HOLDS: 3 of 3, 1 of 10", ArgumentsDisplayName = "Once is enough")]
    [DataRow("3xS|F", "HOLDS: 0 of 3, 1 of 1", ArgumentsDisplayName = "The change brought it")]
    [DataRow("6xFSSSSS 4xS|24xS", "UNCLEAR too_few, needs 25: 6 of 40, 0 of 24", ArgumentsDisplayName = "It failed now and then, one run short")]
    [DataRow("6xFSSSSS 4xS|25xS", "GONE, needs 25: 6 of 40, 0 of 25", ArgumentsDisplayName = "It failed now and then, and ran often enough")]
    [DataRow("20xS 3xF|3xS", "GONE, needs 3: 3 of 3, 0 of 3", ArgumentsDisplayName = "It had begun to fail each time")]
    [DataRow("20xS FF|3xS", "UNCLEAR too_few, needs 75: 2 of 22, 0 of 3", ArgumentsDisplayName = "Two in a row may be chance")]
    [DataRow("20xS FOFF|3xS", "GONE, needs 3: 3 of 3, 0 of 3", ArgumentsDisplayName = "Another error in between is no success")]
    [DataRow("20xS FFO|3xS", "UNCLEAR too_few, needs 75: 2 of 22, 0 of 3", ArgumentsDisplayName = "Another error is not this one")]
    [DataRow("SS 2xC|11xS", "UNCLEAR too_few, needs 12: 2 of 4, 0 of 11", ArgumentsDisplayName = "A caught error is among those that did not fail")]
    [DataRow("SS 2xC|12xS", "GONE, needs 12: 2 of 4, 0 of 12", ArgumentsDisplayName = "A caught error that stayed away")]
    [DataRow("SSFC|S C", "HOLDS: 2 of 4, 1 of 2", ArgumentsDisplayName = "Caught and not, before and after")]
    public async Task ErrorsRecent_ChangedAt_SaysOfEachErrorWhetherItStillComes(string pattern, string expected)
    {
        var sent = new Sent(s_now);
        foreach (var (sort, at) in Operations(pattern)) Send(sent, sort, at);

        Assert.AreEqual(expected, await ErrorAsync(sent, "Declined"));
    }

    [TestMethod]
    [DataRow("L|S", "UNCLEAR no_operation: 1, 0", ArgumentsDisplayName = "Logged by nothing that can be counted")]
    [DataRow("L|L", "HOLDS: 1, 1", ArgumentsDisplayName = "And logged again")]
    public async Task ErrorsRecent_AnErrorOutsideOfEverySpan_IsNeverCalledGone(string pattern, string expected)
    {
        var sent = new Sent(s_now);
        foreach (var (sort, at) in Operations(pattern)) Send(sent, sort, at);

        Assert.AreEqual(expected, await ErrorAsync(sent, "Declined"));
    }

    /// <summary>The program of before the change was still at work on it, so the error says nothing about the change.</summary>
    [TestMethod]
    public async Task ErrorsRecent_AnOperationThatBeganBeforeTheChange_BelongsToTheTimeBefore()
    {
        var sent = new Sent(s_now);
        var span = sent.Span("shop", Server, "POST /pay", s_change.AddSeconds(-1), took: 5000, failed: true, attributes: s_payment);
        sent.Log("shop", span, s_change.AddSeconds(3), 17, "ERROR", "declined", ("exception.type", "Declined"));
        Send(sent, 'S', s_change.AddSeconds(10));

        Assert.AreEqual("UNCLEAR too_few, needs 5: 1 of 1, 0 of 1", await ErrorAsync(sent, "Declined"));
    }

    /// <summary>The runs of another program, or of the same one where the filter does not look, prove nothing.</summary>
    [TestMethod]
    [DataRow("{}", "GONE, needs 3: 3 of 3, 0 of 4", ArgumentsDisplayName = "Without a filter")]
    [DataRow("""{"service":"shop"}""", "GONE, needs 3: 3 of 3, 0 of 4", ArgumentsDisplayName = "By service")]
    [DataRow("""{"attributes":[{"key":"region","value":"north"}]}""", "UNCLEAR too_few, needs 3: 3 of 3, 0 of 2", ArgumentsDisplayName = "By an attribute SQL compares")]
    [DataRow("""{"attributes":[{"key":"share","value":"0.5"}]}""", "UNCLEAR too_few, needs 3: 3 of 3, 0 of 1", ArgumentsDisplayName = "By one it leaves to the engine")]
    public async Task ErrorsRecent_WithFilters_CountsOnlyWhatTheyLeave(string arguments, string expected)
    {
        var sent = new Sent(s_now);
        for (var i = 0; i < 4; i++)
        {
            if (i < 3) sent.Span("shop", Server, "POST /pay", s_change.AddMinutes(i - 5), failed: true, error: "Declined", attributes: [("region", "north"), ("share", 0.5)]);
            sent.Span("shop", Server, "POST /pay", s_change.AddMinutes(i + 1), attributes: [("region", i < 2 ? "north" : "south"), ("share", i == 3 ? 0.5 : 0.25)]);
            sent.Span("other-shop", Server, "POST /pay", s_change.AddMinutes(i + 1));
        }

        Assert.AreEqual(expected, await ErrorAsync(sent, "Declined", arguments));
    }

    /// <summary>
    ///     The name of a span often does not say what it called: the HTTP client of .NET names it GET, Npgsql after the database. Whatever
    ///     worked since, on another server, port or path or with another statement, proves nothing about the call that failed; the same one
    ///     with another order does. The same attributes as OpenTelemetry names them today and as it did before.
    /// </summary>
    [TestMethod]
    [DataRow(Client, "server.address=bank.example.com", "server.address=post.example.com", ArgumentsDisplayName = "Another server")]
    [DataRow(Client, "net.peer.name=bank.example.com", "net.peer.name=post.example.com", ArgumentsDisplayName = "Another server, by the older key")]
    [DataRow(Client, "server.address=localhost server.port=5001", "server.address=localhost server.port=5002", ArgumentsDisplayName = "Another port")]
    [DataRow(Client, "url.full=http://localhost/orders/#?full=1", "url.full=http://localhost/health", ArgumentsDisplayName = "Another path")]
    [DataRow(Client, "url.full=http://localhost/v1/orders/#", "url.full=http://localhost/v2/orders/#", ArgumentsDisplayName = "Another version in the path")]
    [DataRow(Client, "http.url=http://localhost/orders/#", "http.url=http://localhost/orders", ArgumentsDisplayName = "Another path, by the older key")]
    [DataRow(Client, "url.template=/orders/{id} url.full=http://localhost/orders/#", "url.template=/stock/{id} url.full=http://localhost/orders/#", ArgumentsDisplayName = "Another template")]
    [DataRow(Client, "db.query.text=UPDATE+stock+SET+n=#", "db.query.text=SELECT+n+FROM+stock", ArgumentsDisplayName = "Another statement")]
    [DataRow(Client, "db.statement=UPDATE+stock+SET+n=#", "db.statement=SELECT+n+FROM+stock", ArgumentsDisplayName = "Another statement, by the older key")]
    [DataRow(Server, "url.path=/orders/#", "url.path=/health", ArgumentsDisplayName = "Another path of a server that sends no route")]
    [DataRow(Server, "http.target=/orders/#?full=1", "http.target=/health", ArgumentsDisplayName = "Another path of it, by the older key")]
    public async Task ErrorsRecent_ACallThatWorks_ProvesNothingAboutAnother(int kind, string failed, string other)
    {
        Assert.AreEqual("UNCLEAR too_few, needs 3: 3 of 3, 0 of 1", await ErrorAsync(SentWith(1), "Declined"));
        Assert.AreEqual("GONE, needs 3: 3 of 3, 0 of 4", await ErrorAsync(SentWith(4), "Declined"));

        Sent SentWith(int same)
        {
            var sent = new Sent(s_now);
            for (var i = 0; i < 3; i++) sent.Span("shop", kind, "GET", s_change.AddMinutes(i - 5), failed: true, error: "Declined", attributes: Attributes(failed, i));
            for (var i = 0; i < 10; i++) sent.Span("shop", kind, "GET", s_change.AddMinutes(i + 1), attributes: Attributes(i < same ? failed : other, 100 + i));
            return sent;
        }

        static (string, object)[] Attributes(string text, int number) => [.. text.Split(' ').Select(static pair => pair.Split('=', 2)).Select(pair =>
            (pair[0], pair[0].EndsWith(".port", StringComparison.Ordinal) ? int.Parse(pair[1], CultureInfo.InvariantCulture)
                : (object)pair[1].Replace('+', ' ').Replace("#", number.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)))];
    }

    /// <summary>What answers a call has its own address there, and its name says which route it is.</summary>
    [TestMethod]
    public async Task ErrorsRecent_AnAnswer_IsToldByItsRouteAndNotByTheHostItWasAskedUnder()
    {
        var sent = new Sent(s_now);
        for (var i = 0; i < 3; i++) sent.Span("shop", Server, "POST /pay", s_change.AddMinutes(i - 5), failed: true, error: "Declined", attributes: [.. s_payment, ("server.address", "shop.example.com"), ("url.path", "/pay")]);
        for (var i = 0; i < 3; i++) sent.Span("shop", Server, "POST /pay", s_change.AddMinutes(i + 1), attributes: [.. s_payment, ("server.address", "10.0.0.7"), ("url.path", "/pay/")]);

        Assert.AreEqual("GONE, needs 3: 3 of 3, 0 of 3", await ErrorAsync(sent, "Declined"));
    }

    /// <summary>One error came from two partners, and only the one that had nearly always worked was called since. The other speaks for the group.</summary>
    [TestMethod]
    [DataRow(0, "UNCLEAR not_run, needs 2: 10 of 10, 0 of 0 in bank.example.com", ArgumentsDisplayName = "Nobody has called the one that failed")]
    [DataRow(2, "UNCLEAR too_few, needs 1900: 1 of 100, 0 of 50 in post.example.com", ArgumentsDisplayName = "It works, and the other failed too rarely to tell")]
    [DataRow(-1, "HOLDS: 10 of 10, 1 of 1 in bank.example.com", ArgumentsDisplayName = "It still fails")]
    public async Task ErrorsRecent_AnErrorOfSeveralCalls_HasTheWordOfTheWorst(int bankSince, string expected)
    {
        var sent = new Sent(s_now);
        for (var i = 0; i < 10; i++) Call("bank.example.com", s_change.AddMinutes(i - 20), failed: true);
        for (var i = 0; i < 100; i++) Call("post.example.com", s_change.AddSeconds(i - 1100), failed: i == 50);
        for (var i = 0; i < 50; i++) Call("post.example.com", s_change.AddSeconds(i + 1), failed: false);
        for (var i = 0; i < Math.Abs(bankSince); i++) Call("bank.example.com", s_change.AddMinutes(i + 1), failed: bankSince < 0);

        Assert.AreEqual(expected, await ErrorAsync(sent, "Declined"));

        void Call(string server, DateTimeOffset at, bool failed) =>
            sent.Span("shop", Client, "POST", at, failed: failed, error: failed ? "Declined" : null, attributes: [("server.address", server)]);
    }

    /// <summary>
    ///     7 of 40 calls gave up after 100 seconds, the others took 50 ms. nami hears of a span when it has ended: 50 seconds after the
    ///     change no call can have given up again, however many went well.
    /// </summary>
    [TestMethod]
    [DataRow(50, "UNCLEAR too_early, needs 20, 25 too recent: 7 of 40, 0 of 25", ArgumentsDisplayName = "Before the first can have given up")]
    [DataRow(110, "UNCLEAR too_early, needs 20, 16 too recent: 7 of 40, 0 of 25", ArgumentsDisplayName = "When nine of them would have")]
    [DataRow(130, "GONE, needs 20: 7 of 40, 0 of 25", ArgumentsDisplayName = "When all of them would have")]
    public async Task BothTools_AskedBeforeAFailureCanHaveEnded_SayThatItIsTooEarly(int secondsSince, string expected)
    {
        var sent = new Sent(s_now);
        var change = s_now.AddSeconds(-secondsSince);
        for (var i = 0; i < 40; i++)
            sent.Span("shop", Client, "POST", change.AddMinutes(i - 45), took: i % 6 == 0 ? 100_000 : 50, failed: i % 6 == 0, error: i % 6 == 0 ? "Declined" : null,
                attributes: [("http.request.method", "POST"), ("server.address", "bank.example.com")]);
        for (var i = 0; i < 25; i++)
            sent.Span("shop", Client, "POST", change.AddSeconds(i + 1), took: 50, attributes: [("http.request.method", "POST"), ("server.address", "bank.example.com")]);

        Assert.AreEqual(expected, await ErrorAsync(sent, "Declined", changedAt: $"-{secondsSince}s"));
        Assert.AreEqual(expected, await InterfaceAsync(sent, "-2h", $"-{secondsSince}s"));
    }

    /// <summary>A log record can match a filter that its span does not. The error happened, so the operation ran.</summary>
    [TestMethod]
    public async Task ErrorsRecent_AFilterOnlyTheLogMatches_StillCountsTheOperationOfTheError()
    {
        var sent = new Sent(s_now);
        var span = sent.Span("shop", Server, "POST /pay", s_change.AddMinutes(-1), attributes: s_payment);
        sent.Log("shop", span, s_change.AddMinutes(-1), 17, "ERROR", "declined", ("exception.type", "Declined"), ("tenant", "a"));

        Assert.AreEqual("UNCLEAR not_run, needs 5: 1 of 1, 0 of 0",
            await ErrorAsync(sent, "Declined", """{"attributes":[{"key":"tenant","value":"a"}]}"""));
    }

    /// <summary>As above, for what one program recorded of one interface. E does not fail and has a line at ERROR in it.</summary>
    [TestMethod]
    [DataRow("3xF|3xS", "GONE, needs 3: 3 of 3, 0 of 3", ArgumentsDisplayName = "It failed each time and no more")]
    [DataRow("3xE|2xS", "UNCLEAR too_few, needs 3: 3 of 3, 0 of 2", ArgumentsDisplayName = "Failures that only the log tells of")]
    [DataRow("3xF|", "UNCLEAR not_run, needs 3: 3 of 3, 0 of 0", ArgumentsDisplayName = "Nobody has called it since")]
    [DataRow("3xF|3xS E", "HOLDS: 3 of 3, 1 of 4", ArgumentsDisplayName = "It fails again")]
    [DataRow("3xS|F", "HOLDS: 0 of 3, 1 of 1", ArgumentsDisplayName = "The change brought it")]
    [DataRow("SFSF|6xS", "UNCLEAR too_few, needs 12: 2 of 4, 0 of 6", ArgumentsDisplayName = "Now and then")]
    [DataRow("20xS FF|3xS", "UNCLEAR too_few, needs 75: 2 of 22, 0 of 3", ArgumentsDisplayName = "Two in a row may be chance")]
    [DataRow("3xS|3xS", "nothing to mend", ArgumentsDisplayName = "It never failed")]
    public async Task InterfacesStatus_ChangedAt_SaysWhetherTheInterfaceStillFails(string pattern, string expected)
    {
        var sent = new Sent(s_now);
        foreach (var (sort, at) in Operations(pattern))
        {
            var span = sent.Span("shop", Client, "POST", at, failed: sort == 'F', attributes: [("http.request.method", "POST"), ("server.address", "bank.example.com")]);
            if (sort == 'E') sent.Log("shop", span, at, 17, "ERROR", "The bank did not take it");
        }

        Assert.AreEqual(expected, await InterfaceAsync(sent, "-2h", "-30m"));
    }

    /// <summary>
    ///     A job of the night is mended in the afternoon and asked about a day later. What failed before the window counts when it failed
    ///     each time up to the change, and a single failure when the window holds nothing else.
    /// </summary>
    [TestMethod]
    [DataRow("-4F -3F -2F -1S", "-44h", "UNCLEAR too_few, needs 3: 3 of 3, 0 of 1", ArgumentsDisplayName = "One good night after three bad ones")]
    [DataRow("-6F -5F -4F -3S -2S -1S", "-90h", "GONE, needs 3: 3 of 3, 0 of 3", ArgumentsDisplayName = "Three good nights")]
    [DataRow("-5S -4F -1S", "-44h", "UNCLEAR too_few, needs 5: 1 of 1, 0 of 1", ArgumentsDisplayName = "One bad night before the window")]
    [DataRow("-5F -4S -1S", "-44h", "nothing to mend", ArgumentsDisplayName = "It had recovered by itself before")]
    public async Task InterfacesStatus_AJobOfTheNight_IsJudgedByItsFailuresRightBeforeTheChange(string nights, string since, string expected)
    {
        var sent = new Sent(s_now);
        foreach (var night in nights.Split(' '))
            sent.Span("import", Internal, "stock-import", s_now.AddDays(int.Parse(night[..^1], CultureInfo.InvariantCulture)).AddHours(14), failed: night[^1] == 'F');
        // The job runs at 2 in the morning and so 10 hours before the question; the change is the day before the first good night.
        var change = nights.Contains("-3S", StringComparison.Ordinal) ? "-60h" : "-22h";

        Assert.AreEqual(expected, await InterfaceAsync(sent, since, change));
    }

    [TestMethod]
    [DataRow("errors_recent", "-2h", "-3h", ArgumentsDisplayName = "An error, before the window")]
    [DataRow("interfaces_status", "-2h", "-2h", ArgumentsDisplayName = "An interface, at its start")]
    [DataRow("errors_recent", "-2h", "2027-01-01T12:00:01Z", ArgumentsDisplayName = "Ahead of now")]
    [DataRow("interfaces_status", "-2h", "yesterday", ArgumentsDisplayName = "No time at all")]
    [DataRow("errors_recent", "-2h", "-0m", ArgumentsDisplayName = "No time ago")]
    public async Task ChangedAt_ThatLeavesNothingToCompare_IsRefusedByItsName(string tool, string since, string changedAt)
    {
        var sent = new Sent(s_now);
        Send(sent, 'F', s_change);
        await using var store = await sent.StoreAsync(context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        var answer = await ToolOracle.AnswerAsync(store, tool, snapshot,
            new JsonObject { ["since"] = since, ["changed_at"] = changedAt }.ToJsonString(), context.CancellationToken);

        Assert.IsTrue(answer.IsError);
        Assert.AreEqual("changed_at", answer.Content.GetProperty("field").GetString(), answer.Content.GetRawText());
    }

    [TestMethod]
    public async Task WithoutChangedAt_NoRowHasTheMember()
    {
        var sent = new Sent(s_now);
        foreach (var (sort, at) in Operations("3xF|3xS")) Send(sent, sort, at);
        await using var store = await sent.StoreAsync(context.CancellationToken);

        foreach (var (tool, rows) in ((string, string)[])[("errors_recent", "groups"), ("interfaces_status", "interfaces")])
        {
            var row = Assert.ContainsSingle((await AskAsync(store, tool, new JsonObject())).GetProperty(rows).EnumerateArray().ToArray());
            Assert.IsFalse(row.TryGetProperty("since_change", out _), tool);
        }
    }

    /// <summary>The operations of a pattern, each with its time.</summary>
    private static IEnumerable<(char Sort, DateTimeOffset At)> Operations(string pattern)
    {
        var sides = pattern.Split('|').Select(static side => string.Concat(side.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(static part =>
            part.Split('x') is [var times, var what] ? string.Concat(Enumerable.Repeat(what, int.Parse(times, CultureInfo.InvariantCulture))) : part))).ToArray();
        return sides[0].Select((sort, index) => (sort, s_change.AddSeconds(10 * (index - sides[0].Length))))
            .Concat(sides[1].Select(static (sort, index) => (sort, s_change.AddSeconds(10 * index))));
    }

    private static void Send(Sent sent, char sort, DateTimeOffset at)
    {
        var span = sort == 'L' ? null : sent.Span("shop", Server, "POST /pay", at, failed: sort is 'F' or 'O',
            error: sort switch { 'F' => "Declined", 'O' => "Timeout", _ => null }, attributes: s_payment);
        if (sort is 'C' or 'L') sent.Log("shop", span, at, 17, "ERROR", "declined", ("exception.type", "Declined"));
    }

    private async Task<string> ErrorAsync(Sent sent, string error, string arguments = "{}", string changedAt = "-30m")
    {
        await using var store = await sent.StoreAsync(context.CancellationToken);
        var call = JsonNode.Parse(arguments)!.AsObject();
        (call["since"], call["changed_at"]) = ("-2h", changedAt);
        return Said(Assert.ContainsSingle((await AskAsync(store, "errors_recent", call)).GetProperty("groups").EnumerateArray()
            .Where(group => group.GetProperty("error_type").GetString() == error).ToArray()));
    }

    private async Task<string> InterfaceAsync(Sent sent, string since, string changedAt)
    {
        await using var store = await sent.StoreAsync(context.CancellationToken);
        return Said(Assert.ContainsSingle((await AskAsync(store, "interfaces_status", new JsonObject { ["since"] = since, ["changed_at"] = changedAt }))
            .GetProperty("interfaces").EnumerateArray().ToArray()));
    }

    private static string Said(JsonElement row)
    {
        if (!row.TryGetProperty("since_change", out var change)) return "nothing to mend";
        return change.GetProperty("verdict").GetString() + (change.TryGetProperty("unclear_because", out var because) ? " " + because.GetString() : "") +
               (change.TryGetProperty("operations_needed", out var needed) ? $", needs {needed}" : "") +
               (change.TryGetProperty("too_recent", out var recent) ? $", {recent} too recent" : "") +
               $": {Side(change.GetProperty("before"))}, {Side(change.GetProperty("after"))}" + (change.TryGetProperty("call", out var call) ? $" in {call}" : "");

        static string Side(JsonElement side) => side.GetProperty("failed") + (side.TryGetProperty("operations", out var ran) ? $" of {ran}" : "") +
                                                (side.TryGetProperty("failed_otherwise", out var otherwise) ? $" ({otherwise} otherwise)" : "");
    }

    /// <summary>The product's answer, after the oracle gave the same one.</summary>
    private async Task<JsonElement> AskAsync(DuckDbStore store, string tool, JsonObject arguments)
    {
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await ToolOracle.AnswerAsync(store, tool, snapshot, arguments.ToJsonString(), context.CancellationToken);
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        return result.Content;
    }
}
