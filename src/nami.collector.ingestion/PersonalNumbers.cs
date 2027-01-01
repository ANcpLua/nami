namespace Nami.Collector.Ingestion;

/// <summary>
///     Numbers that belong to a person and can be checked by calculation: the Austrian social security number, a bank account (IBAN) and a
///     payment card. nami stores none of them: a program that writes one into a log or an attribute has it replaced on arrival, and
///     <c>sources_status</c> says where it came from. Only numbers with a check digit are looked for, because a name or an address
///     cannot be told from any other word, and a guess would take away what somebody debugs with.
///     <para>
///         Each digit of a text is read a bounded number of times. What is found, what is missed and what is taken by mistake stands in
///         docs/specs/agent-tools.md, "Numbers of people".
///     </para>
/// </summary>
internal static class PersonalNumbers
{
    /// <summary>What every replacement begins with, and no replacement of a credential does.</summary>
    internal const string MarkerStart = "[REDACTED:";

    internal const string SocialSecurityNumber = "at_social_security_number";
    internal const string Iban = "iban";
    internal const string PaymentCard = "payment_card";

    private const int ShortestRun = 4;

    /// <summary>A time in seconds has ten digits too. Those of a year before and after now stand in logs everywhere.</summary>
    private const long SecondsOfAYear = 366 * 24 * 60 * 60;

    /// <summary>How far before a number a word may stand that says what it is.</summary>
    private const int HintDistance = 40;

    private static readonly string[] s_hints = ["svnr", "sv-nr", "sv nr", "svnummer", "sv-nummer", "sozialvers", "versicherungsnummer", "vsnr", "versnr", "social_security", "social security", "socialsecurity"];

    private static readonly SearchValues<string> s_hintNeedles = SearchValues.Create([.. s_hints, "ssn"], StringComparison.OrdinalIgnoreCase);

    /// <summary>The length of an IBAN in each country that has one (Wikipedia, revision 1392201791, read 2027-01-01).</summary>
    private static readonly FrozenDictionary<string, int> s_ibanLengths =
        ("AD24 AE23 AL28 AT20 AZ28 BA20 BE16 BG22 BH22 BI27 BR29 BY28 CH21 CR22 CY28 CZ24 DE22 DJ27 DK18 DO28 EE20 EG29 ES24 FI18 FK18 FO18 FR27 GB22 " +
         "GE22 GI23 GL18 GR27 GT28 HN28 HR21 HU28 IE22 IL23 IQ23 IS26 IT27 JO30 KW30 KZ20 LB28 LC32 LI21 LT20 LU20 LV21 LY25 MC27 MD24 ME22 MK19 MN20 " +
         "MR27 MT31 MU30 NI28 NL18 NO15 OM23 PK24 PL28 PS29 PT25 QA29 RO24 RS22 RU33 SA24 SC31 SD18 SE24 SI19 SK24 SM27 SO23 ST25 SV28 TL23 TN24 TR26 " +
         "UA29 VA22 VG24 XK20 YE30").Split(' ').ToFrozenDictionary(static country => country[..2], static country => int.Parse(country.AsSpan(2), CultureInfo.InvariantCulture), StringComparer.Ordinal);

    internal static string Marker(string kind) => MarkerStart + kind + "]";

    /// <summary>The text with every such number replaced, and the same instance when it holds none.</summary>
    /// <param name="key">The attribute or member whose value the text is; its name can say what a number is.</param>
    /// <param name="now">The time in seconds since 1970: the caller knows it, because converting what arrived reads no clock.</param>
    internal static string Redact(string text, string? key, long now)
    {
        StringBuilder? result = null;
        var copied = 0;
        for (var at = 0; NextRun(text, at) is var (start, end); at = end)
        {
            if (end - start < ShortestRun && !BeginsAnIban(text, start) || Find(text, start, end, key, now) is not var (from, to, kind)) continue;
            result ??= new StringBuilder(text.Length);
            result.Append(text, copied, from - copied).Append(Marker(kind));
            copied = end = to;
        }

        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>What a whole number is, when it is the number of a person.</summary>
    internal static string? KindOf(long number, string? key, long now)
    {
        if (number < 1_000_000_000) return null;
        var digits = number.ToString(CultureInfo.InvariantCulture);
        return Find(digits, 0, digits.Length, key, now) is var (_, _, kind) ? kind : null;
    }

    /// <summary>The same of a number that is stored as a fraction and has none: a column with gaps becomes one of fractions in many a program.</summary>
    internal static string? KindOf(double number, string? key, long now) =>
        number is >= 1_000_000_000 and < 10_000_000_000_000_000 && Math.Floor(number).Equals(number) ? KindOf((long)number, key, now) : null;

    /// <summary>
    ///     Whether a JSON text may hide a personal number behind an escape (<c>\/</c>, <c>\n</c>, <c>\t</c>, <c>\u00a0</c>),
    ///     a scientific-notation number (<c>1.23701018e9</c>), or a member name more than <see cref="HintDistance" /> characters away:
    ///     then only its decoded values show the number.
    /// </summary>
    internal static bool MayBeEscaped(ReadOnlySpan<char> json) =>
        json.ContainsAnyInRange('0', '9') &&
        (json.Contains('\\') || json.ContainsAny(s_hintNeedles) || HasScientificExponent(json));

    private static bool HasScientificExponent(ReadOnlySpan<char> json)
    {
        for (var at = 0; json[at..].IndexOfAny('e', 'E') is var found and >= 0; at += found + 1)
        {
            var index = at + found;
            if (index > 0 && index + 1 < json.Length && char.IsAsciiDigit(json[index - 1]) &&
                (char.IsAsciiDigit(json[index + 1]) || json[index + 1] is '+' or '-'))
                return true;
        }

        return false;
    }

    private static (int Start, int End)? NextRun(string text, int from)
    {
        var start = text.AsSpan(from).IndexOfAnyInRange('0', '9');
        if (start < 0) return null;
        start += from;
        var length = text.AsSpan(start).IndexOfAnyExceptInRange('0', '9');
        return (start, length < 0 ? text.Length : start + length);
    }

    private static (int From, int To, string Kind)? Find(string text, int start, int end, string? key, long now)
    {
        if (BeginsAnIban(text, start)) return IbanEnd(text, start - 2) is var iban and > 0 ? (start - 2, iban, Iban) : null;
        if (!IsFree(text, start)) return null;
        // Behind an underscore stands the number of a person in the name of a file, and an id of 16 digits everywhere else.
        if ((start == 0 || text[start - 1] != '_') && CardEnd(text, start) is var card and > 0) return (start, WithoutFraction(text, card), PaymentCard);
        return SocialSecurityEnd(text, start, end, key, now) is var number and > 0 ? (start, WithoutFraction(text, number), SocialSecurityNumber) : null;
    }

    // Two letters and two digits at the start of a word, the letters both large or both small.
    private static bool BeginsAnIban(string text, int start) =>
        start >= 2 && char.IsAsciiLetter(text[start - 1]) && char.IsAsciiLetter(text[start - 2]) &&
        char.IsAsciiLetterUpper(text[start - 1]) == char.IsAsciiLetterUpper(text[start - 2]) &&
        (start == 2 || !IsWord(text[start - 3]) || EndsAnEscape(text, start - 2)) &&
        start + 1 < text.Length && char.IsAsciiDigit(text[start + 1]);

    // In groups of four with a space between, as on paper, or in one piece. The two letters and their digits go to the end, a letter
    // counts as 10 to 35, and the whole number leaves 1 when it is divided by 97 (ISO 13616). Behind small letters only
    // digits count: be12 begins every 700th id in hex, and an id has the length of a Belgian account.
    private static int IbanEnd(string text, int start)
    {
        if (!s_ibanLengths.TryGetValue(text.Substring(start, 2).ToUpperInvariant(), out var length)) return -1;
        Span<char> sent = stackalloc char[34];
        sent[0] = char.ToUpperInvariant(text[start]);
        sent[1] = char.ToUpperInvariant(text[start + 1]);
        var isLarge = char.IsAsciiLetterUpper(text[start]);
        var (at, count) = (start + 2, 2);
        while (count < length)
        {
            if (at >= text.Length) return -1;
            if (IsSpace(text[at]) && count % 4 == 0) at++;
            if (at >= text.Length || !(char.IsAsciiDigit(text[at]) || (isLarge && char.IsAsciiLetterUpper(text[at])))) return -1;
            sent[count++] = text[at++];
        }

        if (at < text.Length && IsWord(text[at])) return -1;
        var rest = 0;
        for (var i = 0; i < length; i++)
        {
            var letter = sent[(i + 4) % length];
            rest = char.IsAsciiDigit(letter) ? ((rest * 10) + letter - '0') % 97 : ((rest * 100) + letter - 'A' + 10) % 97;
        }

        return rest == 1 ? at : -1;
    }

    // In one piece, or in the groups that are printed on the card with a space or a hyphen between. Four groups out of a longer row of
    // them are no card: in a list of numbers of four digits every tenth window would pass the check digit.
    private static int CardEnd(string text, int start)
    {
        Span<char> digits = stackalloc char[16];
        var (at, count) = (start, 0);
        var separator = '\0';
        while (at < text.Length)
        {
            if (char.IsAsciiDigit(text[at]))
            {
                if (count == digits.Length) return -1;
                digits[count++] = text[at++];
                continue;
            }

            if (count is not (4 or 8 or 10 or 12) || !(IsSpace(text[at]) || text[at] == '-') || (separator != '\0' && text[at] != separator) ||
                at + 1 >= text.Length || !char.IsAsciiDigit(text[at + 1])) break;
            separator = text[at++];
        }

        if (separator != '\0' && (IsAGroup(text, at + 1, at, separator) || (start >= 5 && IsAGroup(text, start - 5, start - 1, separator)))) return -1;
        return IsFreeBehind(text, at) && IsACard(digits[..count]) ? at : -1;
    }

    /// <summary>Whether four digits and no more stand from <paramref name="from" /> on, with the separator at <paramref name="between" />.</summary>
    private static bool IsAGroup(string text, int from, int between, char separator) =>
        between < text.Length && text[between] == separator && from + 4 <= text.Length && !text.AsSpan(from, 4).ContainsAnyExceptInRange('0', '9') &&
        (from == 0 || !char.IsAsciiDigit(text[from - 1])) && (from + 4 == text.Length || !char.IsAsciiDigit(text[from + 4]));

    // The ranges and lengths of Visa, Mastercard, American Express, Discover, Diners Club and JCB that are in use on cards; longer ones
    // exist on paper, and a random number of 19 digits is an id of a trace or a message far more often.
    private static bool IsACard(ReadOnlySpan<char> digits)
    {
        if (digits.Length is < 14 or > 16) return false;
        var four = ((digits[0] - '0') * 1000) + ((digits[1] - '0') * 100) + ((digits[2] - '0') * 10) + digits[3] - '0';
        var known = digits.Length switch
        {
            16 => four is >= 4000 and <= 4999 or >= 5100 and <= 5599 or >= 2221 and <= 2720 or 6011 or >= 6440 and <= 6599 or >= 3528 and <= 3589,
            15 => four is >= 3400 and <= 3499 or >= 3700 and <= 3799,
            _ => four is >= 3000 and <= 3059 or >= 3600 and <= 3699 or >= 3800 and <= 3999
        };
        if (!known) return false;
        // Luhn: every second digit from the right counts twice, and its own digits are added up.
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var digit = digits[digits.Length - 1 - i] - '0';
            sum += i % 2 == 0 ? digit : digit > 4 ? (2 * digit) - 9 : 2 * digit;
        }

        return sum % 10 == 0;
    }

    // A running number from 100, a check digit and the day of birth: 1237 010180, in one piece or with one character between.
    private static int SocialSecurityEnd(string text, int start, int end, string? key, long now)
    {
        int birth, to;
        if (end - start == 10) (birth, to) = (start + 4, end);
        else if (end - start == 4 && end + 7 <= text.Length && (IsSpace(text[end]) || text[end] is '-' or '/')) (birth, to) = (end + 1, end + 7);
        else return -1;
        if (text.AsSpan(birth, 6).ContainsAnyExceptInRange('0', '9') || !IsFreeBehind(text, to) || text[start] == '0') return -1;

        ReadOnlySpan<int> weights = [3, 7, 9, 0, 5, 8, 4, 2, 1, 6];
        var sum = 0;
        for (var i = 0; i < 10; i++) sum += weights[i] * (text[i < 4 ? start + i : birth + i - 4] - '0');
        if (sum % 11 != text[start + 3] - '0') return -1;
        // Whose day of birth nobody knows has one that does not exist. Then only a word can say what the number is, as with the
        // ten digits of a time.
        if (IsHinted(text, start, key)) return to;
        var (day, month) = (int.Parse(text.AsSpan(birth, 2), CultureInfo.InvariantCulture), int.Parse(text.AsSpan(birth + 2, 2), CultureInfo.InvariantCulture));
        if (day is < 1 or > 31 || month is < 1 or > 12) return -1;
        if (end - start != 10) return to;
        var distance = long.Parse(text.AsSpan(start, 10), CultureInfo.InvariantCulture) - now;
        return distance is >= -SecondsOfAYear and <= SecondsOfAYear ? -1 : to;
    }

    private static bool IsHinted(string text, int start, string? key)
    {
        var before = text.AsSpan(Math.Max(0, start - HintDistance), Math.Min(start, HintDistance));
        foreach (var hint in s_hints)
        {
            if (before.Contains(hint, StringComparison.OrdinalIgnoreCase) || key?.Contains(hint, StringComparison.OrdinalIgnoreCase) == true) return true;
        }

        return HoldsSsn(before) || HoldsSsn(key);
    }

    // As a word of its own, also in userSsn and ssn_hash: className holds the same three letters.
    private static bool HoldsSsn(ReadOnlySpan<char> text)
    {
        for (var at = 0; text[at..].IndexOf("ssn", StringComparison.OrdinalIgnoreCase) is var found and >= 0; at += found + 3)
        {
            var (start, end) = (at + found, at + found + 3);
            if ((start == 0 || !char.IsAsciiLetter(text[start - 1]) || (char.IsAsciiLetterLower(text[start - 1]) && char.IsAsciiLetterUpper(text[start]))) &&
                (end == text.Length || !char.IsAsciiLetterLower(text[end]))) return true;
        }

        return false;
    }

    // 1237010180.0 is the number, and the zero behind it goes with it.
    private static int WithoutFraction(string text, int end)
    {
        if (end + 1 >= text.Length || text[end] != '.' || text[end + 1] != '0') return end;
        var behind = text.AsSpan(end + 1).IndexOfAnyExcept('0');
        return behind < 0 ? text.Length : end + 1 + behind;
    }

    /// <summary>A space, or one that keeps a line together, as web pages and PDF files have it in a number.</summary>
    private static bool IsSpace(char letter) => letter is ' ' or '\u00A0' or '\u202F';

    // No part of a longer name or number: INV-1234567890 is an invoice, and 0.1234567890 a fraction. A comma stands between the values of a
    // line more often than in a fraction, and an underscore before the number in the name of a payslip.
    private static bool IsFree(string text, int start)
    {
        if (start == 0) return true;
        if (IsWord(text[start - 1])) return EndsAnEscape(text, start);
        return start == 1 || text[start - 1] switch
        {
            '-' => !char.IsLetterOrDigit(text[start - 2]),
            '.' => !char.IsAsciiDigit(text[start - 2]),
            _ => true
        };
    }

    // A literal JSON/log escape (\n, \r, \t, \b, \f) right before a number or IBAN separates it from the text before,
    // even when the enclosing JSON is truncated or prefixed by non-JSON text.
    private static bool EndsAnEscape(string text, int before)
    {
        if (before < 2 || text[before - 1] is not ('n' or 'r' or 't' or 'b' or 'f')) return false;
        var slashes = 0;
        for (var i = before - 2; i >= 0 && text[i] == '\\'; i--) slashes++;
        return (slashes & 1) == 1;
    }

    private static bool IsFreeBehind(string text, int end)
    {
        if (end == text.Length) return true;
        if (IsWord(text[end])) return false;
        return end + 1 == text.Length || text[end] switch
        {
            '-' => !char.IsLetterOrDigit(text[end + 1]),
            '.' => !char.IsAsciiDigit(text[end + 1]) || (WithoutFraction(text, end) is var whole && whole > end && (whole == text.Length || !(IsWord(text[whole]) || char.IsAsciiDigit(text[whole])))),
            _ => true
        };
    }

    private static bool IsWord(char letter) => char.IsLetterOrDigit(letter);
}
