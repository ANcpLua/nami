using System.Globalization;
using System.Text.Json.Nodes;
using Nami.Collector.Ingestion;
using Nami.Tools;

namespace Nami.UnitTests.Collector;

/// <summary>
///     Which numbers of people nami takes out of what it receives, and what it leaves (docs/specs/agent-tools.md, "Numbers of people").
///     Every number here is an example that Wikipedia or a payment provider publishes for this, or is made up with the right check digit.
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class PersonalNumbersTests
{
    /// <summary>An hour after 1767230105, which has the check digit and the day of a social security number.</summary>
    private const long Now = 1_767_233_705;

    private const string Ssn = "[REDACTED:at_social_security_number]", Iban = "[REDACTED:iban]", Card = "[REDACTED:payment_card]";

    [TestMethod]
    [DataRow("Mitarbeiter 1237010180 angelegt", "Mitarbeiter " + Ssn + " angelegt", ArgumentsDisplayName = "In a sentence")]
    [DataRow("1237010180", Ssn, ArgumentsDisplayName = "Alone")]
    [DataRow("SV-Nr. 1237 010180.", "SV-Nr. " + Ssn + ".", ArgumentsDisplayName = "As it is written on the card, at the end of a sentence")]
    [DataRow("1237/010180 und 1237-010180", Ssn + " und " + Ssn, ArgumentsDisplayName = "With other characters between, twice")]
    [DataRow("17,1237010180,Graz", "17," + Ssn + ",Graz", ArgumentsDisplayName = "In a line of values")]
    [DataRow("GET /employees/1237010180/card", "GET /employees/" + Ssn + "/card", ArgumentsDisplayName = "In a path")]
    [DataRow("nr:1237010180)", "nr:" + Ssn + ")", ArgumentsDisplayName = "Behind a colon")]
    [DataRow("1234010180", null, ArgumentsDisplayName = "A wrong check digit")]
    [DataRow("1002013280", null, ArgumentsDisplayName = "A day that does not exist")]
    [DataRow("svnr=1002013280", "svnr=" + Ssn, ArgumentsDisplayName = "A day that does not exist, and the word for it: nobody knows the real one")]
    [DataRow("at 1767230105 the job began", null, ArgumentsDisplayName = "A time in seconds that would pass")]
    [DataRow("Sozialversicherungsnummer: 1767230105", "Sozialversicherungsnummer: " + Ssn, ArgumentsDisplayName = "The same digits behind the word")]
    [DataRow("1767 230105", Ssn, ArgumentsDisplayName = "The same digits in two groups, as no time is written")]
    [DataRow("Lohnzettel_1237010180.pdf und Lohnzettel_1237010180_2026-12.pdf", "Lohnzettel_" + Ssn + ".pdf und Lohnzettel_" + Ssn + "_2026-12.pdf", ArgumentsDisplayName = "In the name of a file")]
    [DataRow("svnr 1237010180.0 und 1237010180.00,", "svnr " + Ssn + " und " + Ssn + ",", ArgumentsDisplayName = "As a fraction that is none")]
    [DataRow("1237\u00A0010180 1237\u202F010180", Ssn + " " + Ssn, ArgumentsDisplayName = "With the spaces of a web page")]
    [DataRow("userSsn=1002013280 ssn_1002013280", "userSsn=" + Ssn + " ssn_" + Ssn, ArgumentsDisplayName = "Behind ssn as a word of its own")]
    [DataRow("sv_nr=1002013280 sv_nummer: 1767230105 social-security: 1002013280", "sv_nr=" + Ssn + " sv_nummer: " + Ssn + " social-security: " + Ssn, ArgumentsDisplayName = "Behind the names a column or a header has")]
    [DataRow("className 1002013280 session 1002013280", null, ArgumentsDisplayName = "Behind words that only hold its letters")]
    [DataRow("-1237010180 hash=-1237010180 (-4111111111111111)", null, ArgumentsDisplayName = "Negative numbers")]
    [DataRow("-1237 010180 Huber", "-" + Ssn + " Huber", ArgumentsDisplayName = "Behind a hyphen, in groups: no negative number is written so")]
    [DataRow("SVNR: -1237010180", "SVNR: -" + Ssn, ArgumentsDisplayName = "Behind a hyphen and the word for it")]
    [DataRow("SVNR:-1237010180", "SVNR:-" + Ssn, ArgumentsDisplayName = "Behind a hyphen that touches the word for it")]
    [DataRow("- 1237010180", "- " + Ssn, ArgumentsDisplayName = "Behind the dash of a list")]
    [DataRow("INV-1237010180", null, ArgumentsDisplayName = "Part of an id")]
    [DataRow("1237010180-17", null, ArgumentsDisplayName = "Part of an id, in front")]
    [DataRow("0.1237010180 1237010180.5 1237010180.01 x1237010180 1237010180x 12370101801", null, ArgumentsDisplayName = "Part of other numbers and names")]
    [DataRow("0237010180", null, ArgumentsDisplayName = "Running numbers begin with 100")]
    public void AustrianSocialSecurityNumbers(string sent, string? kept) => AssertKept(sent, kept);

    [TestMethod]
    [DataRow("Konto AT611904300234573201 gesperrt", "Konto " + Iban + " gesperrt", ArgumentsDisplayName = "In one piece")]
    [DataRow("AT61 1904 3002 3457 3201", Iban, ArgumentsDisplayName = "In groups")]
    [DataRow("DE89370400440532013000,GB29NWBK60161331926819", Iban + "," + Iban, ArgumentsDisplayName = "Two countries, one with letters")]
    [DataRow("CH93 0076 2011 6238 5295 7 ok", Iban + " ok", ArgumentsDisplayName = "A last group of one")]
    [DataRow("Kontoauszug_AT611904300234573201_2026-12.pdf", "Kontoauszug_" + Iban + "_2026-12.pdf", ArgumentsDisplayName = "In the name of a file")]
    [DataRow("AT61\u00A01904\u00A03002\u00A03457\u00A03201 AT61\u202F1904\u202F3002\u202F3457\u202F3201", Iban + " " + Iban, ArgumentsDisplayName = "With the spaces of a web page")]
    [DataRow("at611904300234573201", Iban, ArgumentsDisplayName = "In small letters")]
    [DataRow("gb29nwbk60161331926819 aT611904300234573201", null, ArgumentsDisplayName = "Small letters with more of them behind, and mixed")]
    [DataRow("AT611904300234573202", null, ArgumentsDisplayName = "A wrong check digit")]
    [DataRow("AT6119043002345732", null, ArgumentsDisplayName = "Too short")]
    [DataRow("AT6119043002345732011", null, ArgumentsDisplayName = "Too long")]
    [DataRow("XAT611904300234573201", null, ArgumentsDisplayName = "Part of a word")]
    [DataRow("QQ611904300234573201", null, ArgumentsDisplayName = "No such country")]
    [DataRow("AT61", null, ArgumentsDisplayName = "Only the beginning")]
    public void Ibans(string sent, string? kept) => AssertKept(sent, kept);

    [TestMethod]
    [DataRow("paid with 4111111111111111 today", "paid with " + Card + " today", ArgumentsDisplayName = "Visa")]
    [DataRow("4111 1111 1111 1111", Card, ArgumentsDisplayName = "In groups")]
    [DataRow("4111-1111-1111-1111", Card, ArgumentsDisplayName = "With hyphens")]
    [DataRow("Karte: -4111 1111 1111 1111", "Karte: -" + Card, ArgumentsDisplayName = "Behind a hyphen, in groups")]
    [DataRow("378282246310005 3782 822463 10005", Card + " " + Card, ArgumentsDisplayName = "American Express, in one piece and in its groups")]
    [DataRow("5555555555554444 2223003122003222", Card + " " + Card, ArgumentsDisplayName = "Mastercard, both ranges")]
    [DataRow("6011111111111117 3530111333300000 30569309025904", Card + " " + Card + " " + Card, ArgumentsDisplayName = "Discover, JCB, Diners")]
    [DataRow("4111111111111111.0", Card, ArgumentsDisplayName = "As a fraction that is none")]
    [DataRow("4111 1111 1111 1111 12/28", Card + " 12/28", ArgumentsDisplayName = "With the month it ends in")]
    [DataRow("for n in 4012 4120 4333 4441 4555; do", null, ArgumentsDisplayName = "A list of numbers of four digits")]
    [DataRow("1000 4111 1111 1111 1111", null, ArgumentsDisplayName = "One more group in front")]
    [DataRow("4111-1111-1111-1111-1111", null, ArgumentsDisplayName = "One more group behind")]
    [DataRow("msg_4111111111111111", null, ArgumentsDisplayName = "An id behind an underscore")]
    [DataRow("4111111111111112", null, ArgumentsDisplayName = "A wrong check digit")]
    [DataRow("1337133713371335, 1337 1337 1337 1337", null, ArgumentsDisplayName = "No card begins so, with the right check digit and without")]
    [DataRow("4111 1111-1111 1111", null, ArgumentsDisplayName = "Groups that do not match")]
    [DataRow("20270101120000 17672256001234567 4000000000000000006", null, ArgumentsDisplayName = "A date, microseconds and an id of 19 digits")]
    [DataRow("0b4c8a52-4111-4111-8111-111111111111", null, ArgumentsDisplayName = "A UUID")]
    public void PaymentCards(string sent, string? kept) => AssertKept(sent, kept);

    /// <summary>A number in a JSON document becomes a text, so that the document stays one; the name beside it says what it is.</summary>
    [TestMethod]
    [DataRow("""{"id":7,"svnr":1237010180,"ok":true}""", """{"id":7,"svnr":"[REDACTED:at_social_security_number]","ok":true}""", ArgumentsDisplayName = "A number")]
    [DataRow("""{"svnr":[1767230105],"at":1767230105}""", """{"svnr":["[REDACTED:at_social_security_number]"],"at":1767230105}""", ArgumentsDisplayName = "In a list under the name, beside a time")]
    [DataRow("""{"svnr":1237010180.0,"n":1237010180.5}""", """{"svnr":"[REDACTED:at_social_security_number]","n":1237010180.5}""", ArgumentsDisplayName = "As a fraction that is none")]
    [DataRow("""{"nr":"1237\/010180","konto":"AT61\u00a01904\u00A03002\u00a03457\u00a03201"}""", """{"nr":"[REDACTED:at_social_security_number]","konto":"[REDACTED:iban]"}""", ArgumentsDisplayName = "With escapes")]
    [DataRow("""{"nr":"1237\/010180"}""", """{"nr":"[REDACTED:at_social_security_number]"}""", ArgumentsDisplayName = "With nothing escaped but the slash, as PHP writes it")]
    [DataRow("""{"note":"Mitarbeiter\n1237010180","konto":"\tAT611904300234573201"}""", """{"note":"Mitarbeiter\n[REDACTED:at_social_security_number]","konto":"\t[REDACTED:iban]"}""", ArgumentsDisplayName = "On a line of their own")]
    [DataRow("""body: {"note":"a\n1237010180\nAT611904300234573201\n4532015112830366\nghp_1234567890abcdef""", """body: {"note":"a\n[REDACTED:at_social_security_number]\n[REDACTED:iban]\n[REDACTED:payment_card]\n[REDACTED]""", ArgumentsDisplayName = "On lines of their own in a document that is cut off")]
    [DataRow("""{"body":"{\"msg\":\"a\\n1237010180\"}"}""", """{"body":"{\"msg\":\"a\\n[REDACTED:at_social_security_number]\"}"}""", ArgumentsDisplayName = "On a line of their own, JSON in JSON")]
    [DataRow("""{"path":"a\/b","n":1}""", """{"path":"a\/b","n":1}""", ArgumentsDisplayName = "Escapes and no number, byte for byte")]
    [DataRow("""{"konto":"AT61 1904 3002 3457 3201","password":"x"}""", """{"konto":"[REDACTED:iban]","password":"[REDACTED]"}""", ArgumentsDisplayName = "A text, beside a password")]
    [DataRow("""{"body":"{\"card\":4111111111111111}"}""", """{"body":"{\"card\":\"[REDACTED:payment_card]\"}"}""", ArgumentsDisplayName = "JSON in JSON")]
    [DataRow("""{"n":1237010180""", """{"n":[REDACTED:at_social_security_number]""", ArgumentsDisplayName = "What only looks like JSON")]
    public void AJsonDocument_StaysOne(string sent, string kept)
    {
        var counts = new IngestCounts();
        Assert.AreEqual(kept, CredentialRedaction.Redact(sent, ref counts, null, Now));
    }

    /// <summary>An answer passes the same stage again, so what stands in the place of a number has to stay as it is.</summary>
    [TestMethod]
    public void WhatStandsInTheirPlace_IsLeftAlone()
    {
        var counts = new IngestCounts();
        var once = CredentialRedaction.Redact("svnr=1237010180 card: 4111111111111111 token=AT611904300234573201 https://x/?a=1", ref counts);
        Assert.AreEqual($"svnr={Ssn} card: {Card} token=[REDACTED] https://x/?[REDACTED]", once);
        Assert.AreSame(once, CredentialRedaction.Redact(once, ref counts));
    }

    /// <summary>In a row stored before the rule the name of an attribute says what its number is, as it does when one arrives.</summary>
    [TestMethod]
    public void AnAnswerAboutAnOldRow_ReadsTheNameOfTheAttributeToo()
    {
        var row = JsonNode.Parse("""{"attributes":{"employee.svnr":"1002013280","svnr":{"kind":"int","value":"1002013280"},"other":"1002013280"}}""")!.AsObject();

        Assert.AreEqual("""{"attributes":{"employee.svnr":"[REDACTED:at_social_security_number]","svnr":"[REDACTED:at_social_security_number]","other":"1002013280"}}""",
            ToolAnswerRedactor.Project(row, []).ToJsonString());
    }

    /// <summary>A row that was stored before the rule has the number still. An answer shows it as a text, because its kind says that it is a number.</summary>
    [TestMethod]
    public void AnAnswerAboutAnOldRow_HasTheWholeNumberReplaced()
    {
        var row = JsonNode.Parse("""{"attributes":{"employee":{"kind":"int","value":"1237010180"},"share":{"kind":"double","value":1237010180.0},"status":{"kind":"int","value":"200"},"rate":{"kind":"double","value":0.5}}}""")!.AsObject();

        Assert.AreEqual("""{"attributes":{"employee":"[REDACTED:at_social_security_number]","share":"[REDACTED:at_social_security_number]","status":{"kind":"int","value":"200"},"rate":{"kind":"double","value":0.5}}}""",
            ToolAnswerRedactor.Project(row, []).ToJsonString());
    }

    /// <summary>The ids and durations of a span are nami's own; an attribute of the same name is a sender's.</summary>
    [TestMethod]
    public void AnAnswersOwnIdsAndDurations_AreLeftAlone_AndAttributesOfTheSameNameAreNot()
    {
        var row = JsonNode.Parse("""{"span_id":"4000000000000002","parent_span_id":"be00000000000002","duration_ns":"1200010101","self_time_ns":"1200010101","attributes":{"duration_ns":"1200010101","span_id":"4000000000000002"}}""")!.AsObject();

        Assert.AreEqual("""{"span_id":"4000000000000002","parent_span_id":"be00000000000002","duration_ns":"1200010101","self_time_ns":"1200010101","attributes":{"duration_ns":"[REDACTED:at_social_security_number]","span_id":"[REDACTED:payment_card]"}}""",
            ToolAnswerRedactor.Project(row, []).ToJsonString());
    }

    [TestMethod]
    [DataRow(1237010180L, null, "at_social_security_number", ArgumentsDisplayName = "A social security number")]
    [DataRow(1767230105L, "expires_at", null, ArgumentsDisplayName = "A time")]
    [DataRow(1767230105L, "employee.svnr", "at_social_security_number", ArgumentsDisplayName = "The same digits under the name")]
    [DataRow(4111111111111111L, null, "payment_card", ArgumentsDisplayName = "A card")]
    [DataRow(200L, "svnr", null, ArgumentsDisplayName = "A status code")]
    [DataRow(-1237010180L, null, null, ArgumentsDisplayName = "A negative number")]
    public void KindOf_AWholeNumber(long number, string? key, string? expected) => Assert.AreEqual(expected, PersonalNumbers.KindOf(number, key, Now));

    [TestMethod]
    [DataRow(1237010180d, null, "at_social_security_number", ArgumentsDisplayName = "Without a fraction")]
    [DataRow(4111111111111111d, null, "payment_card", ArgumentsDisplayName = "A card")]
    [DataRow(1237010180.5, "svnr", null, ArgumentsDisplayName = "With one")]
    [DataRow(1e300, "svnr", null, ArgumentsDisplayName = "Far too large")]
    [DataRow(double.NaN, "svnr", null, ArgumentsDisplayName = "No number")]
    public void KindOf_ANumberStoredAsAFraction(double number, string? key, string? expected) => Assert.AreEqual(expected, PersonalNumbers.KindOf(number, key, Now));

    /// <summary>Only the times around now are left alone: fixed bounds would leave out the running numbers 140 to 219, a tenth of all people or more.</summary>
    [TestMethod]
    [DataRow(-370, "at_social_security_number", ArgumentsDisplayName = "More than a year ago")]
    [DataRow(-360, null, ArgumentsDisplayName = "Less")]
    [DataRow(360, null, ArgumentsDisplayName = "Less than a year ahead")]
    [DataRow(370, "at_social_security_number", ArgumentsDisplayName = "More")]
    public void KindOf_ATimeInSeconds_DependsOnHowFarItIsFromNow(int days, string? expected) =>
        Assert.AreEqual(expected, PersonalNumbers.KindOf(1_767_230_105, null, 1_767_230_105 - (days * 86_400L)));


    /// <summary>
    ///     How often an id that means nobody is taken for a number of a person: of random ids of ten digits about three in a thousand, of 16
    ///     about two in a hundred. The specification names both, so a change of the rules shows here.
    /// </summary>
    [TestMethod]
    [DataRow(10, 2, 4, ArgumentsDisplayName = "Ten digits")]
    [DataRow(16, 15, 30, ArgumentsDisplayName = "Sixteen digits")]
    [DataRow(13, 0, 0, ArgumentsDisplayName = "Milliseconds and other numbers of 13 digits")]
    [DataRow(19, 0, 0, ArgumentsDisplayName = "Nineteen digits")]
    public void RandomIds_AreTakenForAPersonRarely(int digits, int atLeastInAThousand, int atMostInAThousand)
    {
        var random = new Random(20270101);
        const int Ids = 200_000;
        var taken = 0;
        for (var i = 0; i < Ids; i++)
        {
            var id = random.Next(1, 10).ToString(CultureInfo.InvariantCulture) + string.Concat(Enumerable.Range(1, digits - 1).Select(_ => (char)('0' + random.Next(10))));
            if (!ReferenceEquals(PersonalNumbers.Redact(id, null, Now), id)) taken++;
        }

        Assert.IsInRange(atLeastInAThousand, atMostInAThousand, taken * 1000d / Ids);
    }

    /// <summary>A long line of digits and groups is read a bounded number of times.</summary>
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    [DataRow("1237 ", ArgumentsDisplayName = "Groups of four")]
    [DataRow("AT61 ", ArgumentsDisplayName = "Beginnings of an IBAN")]
    [DataRow("7", ArgumentsDisplayName = "One number without end")]
    public void ALongText_IsReadAtOnce(string part)
    {
        var text = string.Concat(Enumerable.Repeat(part, 4_000_000 / part.Length));
        Assert.AreSame(text, PersonalNumbers.Redact(text, null, Now));
    }

    private static void AssertKept(string sent, string? kept)
    {
        var redacted = PersonalNumbers.Redact(sent, null, Now);
        if (kept is null) Assert.AreSame(sent, redacted);
        else Assert.AreEqual(kept, redacted);
    }
}
