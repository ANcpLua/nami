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
    [DataRow("6xFSSSSS 4xS|20xS", "UNCLEAR too_few, needs 21: 6 of 40, 0 of 20", ArgumentsDisplayName = "It failed now and then, one run short")]
    [DataRow("6xFSSSSS 4xS|21xS", "GONE, needs 21: 6 of 40, 0 of 21", ArgumentsDisplayName = "It failed now and then, and ran often enough")]
    [DataRow("20xS 3xF|3xS", "GONE, needs 3: 3 of 3, 0 of 3", ArgumentsDisplayName = "It had begun to fail each time")]
    [DataRow("20xS FF|3xS", "UNCLEAR too_few, needs 38: 2 of 22, 0 of 3", ArgumentsDisplayName = "Two in a row may be chance")]
    [DataRow("20xS FOFF|3xS", "GONE, needs 3: 3 of 3, 0 of 3", ArgumentsDisplayName = "Another error in between is no success")]
    [DataRow("20xS FFO|3xS", "UNCLEAR too_few, needs 38: 2 of 22, 0 of 3", ArgumentsDisplayName = "Another error is not this one")]
    [DataRow("SS 2xC|6xS", "UNCLEAR too_few, needs 7: 2 of 4, 0 of 6", ArgumentsDisplayName = "A caught error is among those that did not fail")]
    [DataRow("SS 2xC|7xS", "GONE, needs 7: 2 of 4, 0 of 7", ArgumentsDisplayName = "A caught error that stayed away")]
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
    ///     A client span is named POST, whoever is called. A partner that works proves nothing about one that failed; under the older key of
    ///     an address neither. What the program answers itself has its own address there, which is no partner.
    /// </summary>
    [TestMethod]
    [DataRow(Client, "server.address", "UNCLEAR too_few, needs 3: 3 of 3, 0 of 1", ArgumentsDisplayName = "A call")]
    [DataRow(Client, "net.peer.name", "UNCLEAR too_few, needs 3: 3 of 3, 0 of 1", ArgumentsDisplayName = "A call, by the older key")]
    [DataRow(Server, "server.address", "GONE, needs 3: 3 of 3, 0 of 10", ArgumentsDisplayName = "An answer")]
    public async Task ErrorsRecent_ACallToAnotherPartner_ProvesNothingAboutTheOneThatFailed(int kind, string key, string expected)
    {
        var sent = new Sent(s_now);
        for (var i = 0; i < 3; i++)
        {
            var failed = sent.Span("shop", kind, "POST", s_change.AddMinutes(i - 5), failed: i < 2, attributes: [(key, "bank.example.com")]);
            sent.Log("shop", failed, s_change.AddMinutes(i - 5), 17, "ERROR", "declined", ("exception.type", "Declined"));
        }

        for (var i = 0; i < 10; i++)
            sent.Span("shop", kind, "POST", s_change.AddMinutes(i + 1), attributes: [(key, i == 0 ? "bank.example.com" : "post.example.com")]);

        Assert.AreEqual(expected, await ErrorAsync(sent, "Declined"));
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
    [DataRow("SFSF|6xS", "UNCLEAR too_few, needs 7: 2 of 4, 0 of 6", ArgumentsDisplayName = "Now and then")]
    [DataRow("20xS FF|3xS", "UNCLEAR too_few, needs 38: 2 of 22, 0 of 3", ArgumentsDisplayName = "Two in a row may be chance")]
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

    private async Task<string> ErrorAsync(Sent sent, string error, string arguments = "{}")
    {
        await using var store = await sent.StoreAsync(context.CancellationToken);
        var call = JsonNode.Parse(arguments)!.AsObject();
        (call["since"], call["changed_at"]) = ("-2h", "-30m");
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
               $": {Side(change.GetProperty("before"))}, {Side(change.GetProperty("after"))}";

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
