using System.Globalization;
using System.Text.Json;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     The call a slow trace made over and over (docs/specs/agent-tools.md, "The same call, over and over"): <c>repeated_call</c> of
///     traces_slowest. Each answer is compared with <see cref="RepeatedCallOracle" />, which finds the call in loops.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class RepeatedCallTests(TestContext context)
{
    private const int Internal = 1, Server = 2, Client = 3, Producer = 4, Consumer = 5;

    private static readonly DateTimeOffset s_now = DateTimeOffset.Parse("2027-01-01T12:00:00Z", CultureInfo.InvariantCulture);

    private static readonly DateTimeOffset s_start = s_now.AddMinutes(-5);

    /// <summary>
    ///     The page that asks for its orders once and then for the customer of each. Npgsql names every span after the database, so only
    ///     the statement tells the two apart.
    /// </summary>
    [TestMethod]
    public async Task APageThatAsksOnceForEveryRow_SaysHowOftenAndHowLong()
    {
        var sent = new Sent(s_now);
        var page = sent.Span("shop", Server, "GET /orders", s_start, took: 450);
        Query(sent, page, 5, 20, "SELECT * FROM orders WHERE day = $1");
        for (var i = 0; i < 412; i++) Query(sent, page, 30 + i, 0.9, "SELECT name FROM customers WHERE id = $1");

        Assert.AreEqual("412 x shop office on db.example.com: SELECT name FROM customers WHERE id = ?, 370.8 of 450 ms", await SaidAsync(sent));
    }

    /// <summary>One statement asked with other values is the same one; another statement is not.</summary>
    [TestMethod]
    [DataRow("SELECT * FROM stock WHERE id = {0}", "SELECT * FROM stock WHERE id = ?", ArgumentsDisplayName = "A number in the text")]
    [DataRow("SELECT * FROM stock2 WHERE price > {0}.50", "SELECT * FROM stock2 WHERE price > ?", ArgumentsDisplayName = "A decimal, and a digit in a name")]
    [DataRow("SELECT * FROM stock WHERE name = 'bolt ''{0}'', long' AND x", "SELECT * FROM stock WHERE name = ? AND x", ArgumentsDisplayName = "A text with quotes in it")]
    [DataRow("SELECT * FROM stock WHERE id IN ({1})", "SELECT * FROM stock WHERE id IN (?)", ArgumentsDisplayName = "A list that grows")]
    [DataRow("SELECT * FROM stock WHERE id IN ({2})", "SELECT * FROM stock WHERE id IN (?)", ArgumentsDisplayName = "Parameters that grow")]
    [DataRow("UPDATE stock SET n = $1::int, m = :m WHERE id = @id{0}", "UPDATE stock SET n = ?, m = :m WHERE id = ?", ArgumentsDisplayName = "Parameters and a cast")]
    [DataRow("SELECT * FROM stock WHERE id = '{3}'", "SELECT * FROM stock WHERE id = ?", ArgumentsDisplayName = "A UUID in quotes")]
    [DataRow("DELETE FROM locks WHERE id = {3}", "DELETE FROM locks WHERE id = ?", ArgumentsDisplayName = "A UUID without")]
    [DataRow("find 507f1f77bcf86cd79943{0}", "find ?", ArgumentsDisplayName = "A long id in hex")]
    [DataRow("SELECT * FROM stock_{0}", null, ArgumentsDisplayName = "Another table each time")]
    public async Task Statements_ThatDifferInTheirValues_AreOne(string statement, string? expected)
    {
        var sent = new Sent(s_now);
        var page = sent.Span("shop", Server, "GET /stock", s_start, took: 100);
        for (var i = 1; i <= 12; i++)
        {
            Query(sent, page, i, 1, string.Format(CultureInfo.InvariantCulture, statement, 1000 + i, string.Join(", ", Enumerable.Range(1, i)),
                string.Join(", ", Enumerable.Range(1, i).Select(static number => "@p" + number)), new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11)));
        }

        Assert.AreEqual(expected is null ? "nothing" : $"12 x shop office on db.example.com: {expected}, 12 of 100 ms", await SaidAsync(sent));
    }

    /// <summary>A client of HTTP names its span GET: the template of the URL tells what it asked for, or the URL.</summary>
    [TestMethod]
    [DataRow("url.template", "/articles/{id}", "/articles/{id}", ArgumentsDisplayName = "A template")]
    [DataRow("url.full", "https://stock.example.com/articles/#/price?full=1", "/articles/*/price", ArgumentsDisplayName = "A URL")]
    [DataRow("http.url", "https://stock.example.com/articles/#/price?full=1", "/articles/*/price", ArgumentsDisplayName = "A URL under its older key")]
    [DataRow("url.scheme", "https", null, ArgumentsDisplayName = "Neither")]
    public async Task CallsOverHttp_AreToldByWhatTheyAskedFor(string key, string value, string? expected)
    {
        var sent = new Sent(s_now);
        var page = sent.Span("shop", Server, "GET /orders", s_start, took: 100);
        for (var i = 0; i < 10; i++)
            sent.Span("shop", Client, "GET", s_start.AddMilliseconds(5 * i), took: 4, parent: page,
                attributes: [("server.address", "stock.example.com"), (key, value.Replace("#", i.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))]);

        Assert.AreEqual($"10 x shop GET on stock.example.com{(expected is null ? "" : ": " + expected)}, 40 of 100 ms", await SaidAsync(sent));
    }

    /// <summary>Times in milliseconds of calls that are alike. Those at the same time cover it once.</summary>
    [TestMethod]
    [DataRow(9, 1d, 1d, "nothing", ArgumentsDisplayName = "Nine are no loop")]
    [DataRow(10, 10d, 10d, "10 x shop office on db.example.com: SELECT 1 AS one, 100 of 200 ms", ArgumentsDisplayName = "One after the other")]
    [DataRow(10, 0d, 30d, "10 x shop office on db.example.com: SELECT 1 AS one, 30 of 200 ms", ArgumentsDisplayName = "All at once")]
    [DataRow(10, 5d, 30d, "10 x shop office on db.example.com: SELECT 1 AS one, 75 of 200 ms", ArgumentsDisplayName = "Each while the last still runs")]
    [DataRow(10, 10d, 2d, "10 x shop office on db.example.com: SELECT 1 AS one, 20 of 200 ms", ArgumentsDisplayName = "With pauses")]
    public async Task CoveredTime_CountsWhatOverlapsOnce(int count, double apart, double took, string expected)
    {
        var sent = new Sent(s_now);
        var page = sent.Span("shop", Server, "GET /", s_start, took: 200);
        for (var i = 0; i < count; i++) Query(sent, page, apart * i, took, "SELECT 1 AS one");

        Assert.AreEqual(expected.Replace("SELECT 1", "SELECT ?", StringComparison.Ordinal), await SaidAsync(sent));
    }

    /// <summary>Of two loops the one that took longer counts, not the one with more rounds.</summary>
    [TestMethod]
    public async Task OfTwoLoops_TheOneThatTookLonger_IsNamed()
    {
        var sent = new Sent(s_now);
        var page = sent.Span("shop", Server, "GET /", s_start, took: 500);
        for (var i = 0; i < 40; i++) Query(sent, page, i, 0.5, "SELECT a FROM quick");
        for (var i = 0; i < 12; i++) Query(sent, page, 50 + (20 * i), 20, "SELECT b FROM slow");

        Assert.AreEqual("12 x shop office on db.example.com: SELECT b FROM slow, 240 of 500 ms", await SaidAsync(sent));
    }

    /// <summary>
    ///     Five calls of the one and five of the other are ten alike, or five and five. Most of these pairs are Hanyo's: EF Core writes its
    ///     rows in brackets, a JSON field is a name, MongoDB's operators begin with a dollar sign.
    /// </summary>
    [TestMethod]
    [DataRow("INSERT INTO t (a, b) VALUES (@p0, @p1), (@p2, @p3)", "INSERT INTO t (a, b) VALUES (@p0, @p1), (@p2, @p3), (@p4, @p5)", true, ArgumentsDisplayName = "Two rows and three")]
    [DataRow("SELECT 1 FROM t WHERE id IN ($1::int, $2::int)", "SELECT 1 FROM t WHERE id IN ($1::int, $2::int, $3::int)", true, ArgumentsDisplayName = "A list with casts")]
    [DataRow("SELECT 1 FROM t WHERE id = ANY($1::int[])", "SELECT 1 FROM t WHERE id = ANY($2::int[])", true, ArgumentsDisplayName = "An array with its cast")]
    [DataRow("SELECT 1 FROM t WHERE id IN (:a, :b)", "SELECT 1 FROM t WHERE id IN (:a, :b, :c)", true, ArgumentsDisplayName = "Parameters with a colon")]
    [DataRow("SELECT 1 FROM t WHERE h = 0xFF12", "SELECT 1 FROM t WHERE h = 0xAB34", true, ArgumentsDisplayName = "Numbers in hex")]
    [DataRow("SELECT 1 FROM t WHERE n = N'Anna'", "SELECT 1 FROM t WHERE n = N'Otto'", true, ArgumentsDisplayName = "National texts")]
    [DataRow("GET user:12", "GET user:13", true, ArgumentsDisplayName = "Keys with a number")]
    [DataRow("SELECT data->>'name' FROM t", "SELECT data->>'email' FROM t", false, ArgumentsDisplayName = "JSON fields")]
    [DataRow("SELECT data -> 'name' FROM t", "SELECT data -> 'email' FROM t", false, ArgumentsDisplayName = "JSON fields behind a space")]
    [DataRow("""{"find":"c","filter":{"age":{"$gt":30}}}""", """{"find":"c","filter":{"age":{"$lt":30}}}""", false, ArgumentsDisplayName = "Operators of MongoDB")]
    [DataRow("SELECT a FROM t", "SELECT b FROM t", false, ArgumentsDisplayName = "Columns")]
    [DataRow("http://h/v1/orders", "http://h/v2/orders", false, ArgumentsDisplayName = "Versions in a path")]
    [DataRow("http://h/v1.1/orders", "http://h/v1.2/orders", false, ArgumentsDisplayName = "Versions with a point")]
    [DataRow("http://h/v1a/orders", "http://h/v2b/orders", true, ArgumentsDisplayName = "Ids that begin with a v")]
    [DataRow("http://h/files/a1.png?size=1", "http://h/files/b2.png?size=2", true, ArgumentsDisplayName = "Files with a number")]
    [DataRow("GET user:anna", "GET user:otto", false, ArgumentsDisplayName = "Names without a number, a limit")]
    public async Task TwoStatementsOrPaths_AreTheSameCallOrTwo(string one, string other, bool same)
    {
        var sent = new Sent(s_now);
        var page = sent.Span("shop", Server, "GET /", s_start, took: 100);
        var key = one.StartsWith("http", StringComparison.Ordinal) ? "url.full" : "db.query.text";
        for (var i = 0; i < 10; i++) sent.Span("shop", Client, "call", s_start.AddMilliseconds(2 * i), took: 1, parent: page, attributes: [(key, i % 2 == 0 ? one : other)]);

        Assert.AreEqual(same, await SaidAsync(sent) != "nothing");
    }

    /// <summary>A data mapper and the driver under it each record the query, under one name: a span in a span that asks the same is one call.</summary>
    [TestMethod]
    [DataRow(5, true, "nothing", ArgumentsDisplayName = "Five, recorded twice")]
    [DataRow(12, true, "12 x shop office: SELECT x, 24 of 100 ms", ArgumentsDisplayName = "Twelve, recorded twice")]
    [DataRow(12, false, "12 x shop office: SELECT x, 24 of 100 ms", ArgumentsDisplayName = "Twelve, and each asks for something else inside")]
    public async Task ACallRecordedByTwoLibraries_IsOne(int count, bool sameInside, string expected)
    {
        var sent = new Sent(s_now);
        var page = sent.Span("shop", Server, "GET /", s_start, took: 100);
        for (var i = 0; i < count; i++)
        {
            var outer = sent.Span("shop", Client, "office", s_start.AddMilliseconds(3 * i), took: 2, parent: page, attributes: [("db.query.text", "SELECT x")]);
            sent.Span("shop", Client, "office", s_start.AddMilliseconds(3 * i), took: 1, parent: outer, attributes: [("db.query.text", sameInside ? "SELECT x" : "SELECT y")]);
        }

        Assert.AreEqual(expected, await SaidAsync(sent));
    }

    /// <summary>Twelve tries of which eleven failed are no loop over rows, and the answer shows the difference.</summary>
    [TestMethod]
    public async Task ACallThatIsTriedAgainAndAgain_SaysHowManyFailed()
    {
        var sent = new Sent(s_now);
        var page = sent.Span("shop", Server, "GET /", s_start, took: 100);
        for (var i = 0; i < 12; i++) sent.Span("shop", Client, "GET", s_start.AddMilliseconds(5 * i), took: 2, failed: i < 11, parent: page, attributes: [("url.full", "http://stock/articles/7")]);

        Assert.AreEqual("12 x shop GET: /articles/*, 24 of 100 ms, 11 failed", await SaidAsync(sent));
    }

    /// <summary>Two loops that run at the same time each have their own time: what one covers is not taken from the other.</summary>
    [TestMethod]
    public async Task TwoLoopsAtTheSameTime_EachHaveTheirOwnTime()
    {
        var sent = new Sent(s_now);
        var page = sent.Span("shop", Server, "GET /", s_start, took: 500);
        for (var i = 0; i < 12; i++)
        {
            Query(sent, page, 20 * i, 9, "SELECT a FROM first");
            Query(sent, page, (20 * i) + 1, 10, "SELECT b FROM second");
        }

        Assert.AreEqual("12 x shop office on db.example.com: SELECT b FROM second, 120 of 500 ms", await SaidAsync(sent));
    }

    /// <summary>Only what leaves a program is a call: its own steps, and what another program or a queue handled, are not.</summary>
    [TestMethod]
    [DataRow(Internal, "nothing", ArgumentsDisplayName = "A step inside")]
    [DataRow(Server, "nothing", ArgumentsDisplayName = "An answer")]
    [DataRow(Consumer, "nothing", ArgumentsDisplayName = "A message handled")]
    [DataRow(Producer, "10 x shop orders send, 10 of 100 ms", ArgumentsDisplayName = "A message sent")]
    public async Task ASpanThatIsNoCall_IsNoneHoweverOften(int kind, string expected)
    {
        var sent = new Sent(s_now);
        var page = sent.Span("shop", Server, "GET /", s_start, took: 100);
        for (var i = 0; i < 10; i++) sent.Span("shop", kind, "orders send", s_start.AddMilliseconds(2 * i), took: 1, parent: page);

        Assert.AreEqual(expected, await SaidAsync(sent));
    }

    /// <summary>
    ///     A loop over ten requests is no loop of one of them, and two programs or two databases that do alike are two. The filter picks the
    ///     trace and not the calls, by what SQL compares and by what it leaves to the engine.
    /// </summary>
    [TestMethod]
    [DataRow("{}", ArgumentsDisplayName = "Without a filter")]
    [DataRow("""{"service":"shop"}""", ArgumentsDisplayName = "By service")]
    [DataRow("""{"attributes":[{"key":"share","value":"0.5"}]}""", ArgumentsDisplayName = "By an attribute SQL does not compare")]
    public async Task Calls_OfOtherTracesProgramsAndServers_AreNotAddedUp(string arguments)
    {
        var sent = new Sent(s_now);
        for (var request = 0; request < 3; request++)
        {
            var page = sent.Span("shop", Server, $"GET /{request}", s_start.AddSeconds(request), took: 900 - request, attributes: [("share", 0.5)]);
            for (var i = 0; i < 18; i++)
                sent.Span(i % 2 == 0 ? "shop" : "stock", Client, "office", s_start.AddSeconds(request).AddMilliseconds(i), took: 1, parent: page,
                    attributes: [("server.address", request == 2 || i < 9 ? "a.example.com" : "b.example.com"), ("db.query.text", "SELECT x")]);
            if (request == 1) Query(sent, page, 1100, 1, "SELECT x");
        }

        var last = sent.Span("shop", Server, "GET /3", s_start.AddSeconds(5), took: 100, attributes: [("share", 0.5)]);
        for (var i = 0; i < 10; i++) Query(sent, last, 5000 + i, 1, "SELECT x");

        Assert.AreEqual("nothing; nothing; nothing; 10 x shop office on db.example.com: SELECT x, 10 of 100 ms", await SaidAsync(sent, arguments));
    }

    [TestMethod]
    public async Task ALongStatement_IsCutBehindWhatTellsItApart()
    {
        var sent = new Sent(s_now);
        var page = sent.Span("shop", Server, "GET /", s_start, took: 100);
        var columns = string.Join("+", Enumerable.Repeat("price", 120));
        for (var i = 0; i < 20; i++) Query(sent, page, i, i % 2 == 0 ? 1 : 0.5, $"SELECT {columns} FROM {(i % 2 == 0 ? "a" : "b")}");

        var target = (await AskAsync(sent, "{}"))[0].GetProperty("repeated_call");
        Assert.AreEqual("10 calls, 512 characters", $"{target.GetProperty("count")} calls, {target.GetProperty("target").GetString()!.Length} characters");
    }

    private static void Query(Sent sent, string page, double at, double took, string statement) =>
        sent.Span("shop", Client, "office", s_start.AddMilliseconds(at), took: took, parent: page,
            attributes: [("db.system.name", "postgresql"), ("server.address", "db.example.com"), ("db.query.text", statement)]);

    private async Task<string> SaidAsync(Sent sent, string arguments = "{}") => string.Join("; ", (await AskAsync(sent, arguments)).Select(static trace =>
        trace.TryGetProperty("repeated_call", out var call)
            ? string.Create(CultureInfo.InvariantCulture, $"{call.GetProperty("count")} x {call.GetProperty("service")} {call.GetProperty("operation")}") +
              (call.TryGetProperty("server", out var server) ? $" on {server}" : "") + (call.TryGetProperty("target", out var target) ? $": {target}" : "") +
              string.Create(CultureInfo.InvariantCulture, $", {Math.Round(call.GetProperty("covered_ms").GetDouble(), 3)} of {trace.GetProperty("duration_ms").GetDouble()} ms") +
              (call.TryGetProperty("failed", out var failed) ? $", {failed} failed" : "")
            : "nothing"));

    /// <summary>The product's answer, after the oracle gave the same one.</summary>
    private async Task<JsonElement[]> AskAsync(Sent sent, string arguments)
    {
        await using var store = await sent.StoreAsync(context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await ToolOracle.AnswerAsync(store, "traces_slowest", snapshot, arguments, context.CancellationToken);
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        return [.. result.Content.GetProperty("traces").EnumerateArray()];
    }
}
