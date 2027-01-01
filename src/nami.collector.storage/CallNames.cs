using Nami.SemanticConventions;

namespace Nami.Collector.Storage;

/// <summary>
///     Which call a span is, where its name does not say it: the HTTP client of .NET names every span GET, Npgsql names it after the
///     database, whatever was asked of whom. So a call is told by its server and port and by what it asked for, without the values in
///     it: another order is the same call, another path is not. docs/specs/agent-tools.md, "Whether a fix helped", says what for.
/// </summary>
internal static class CallNames
{
    /// <summary>
    ///     A statement without its values: what stands between single quotes, a UUID or another long id in hex, a number that is no part of a
    ///     name, and a parameter with its cast are <c>?</c>. So is a list of them, and a list of rows in brackets: their length says how
    ///     many were asked for at once. The order matters: a quoted text may hold numbers, and a list holds what the others left.
    ///     <para>
    ///         The name of a JSON field behind <c>-&gt;</c> is no value, so it goes into double quotes first. A <c>$</c> is a parameter only
    ///         before a number, because MongoDB's operators begin with one, and a lone <c>:name</c> stays, because a cast reads the same.
    ///     </para>
    /// </summary>
    private const string WithoutValues =
        """
        regexp_replace(regexp_replace(regexp_replace(regexp_replace(regexp_replace(regexp_replace({0},
            '(->>?\s*)''((?:[^'']|'''')*)''', '\1"\2"', 'g'),
            '''(?:[^'']|'''')*''', '?', 'g'),
            '\b(?:[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}|[0-9a-fA-F]{16,}|0[xX][0-9a-fA-F]+)\b', '?', 'g'),
            '\b[0-9]+(?:\.[0-9]+)?\b', '?', 'g'),
            '(?:\?|\$\?|@[\w?]+)(?:::\w+(?:\[\])?)?(?:\s*,\s*(?:\?|\$\?|@[\w?]+)(?:::\w+(?:\[\])?)?)*|:[\w?]+(?:\s*,\s*:[\w?]+)+', '?', 'g'),
            '\(\?\)(?:\s*,\s*\(\?\))+', '(?)', 'g')
        """;

    /// <summary>
    ///     The path of a URL, its host, query and fragment left out: a part with a digit in it is an id and becomes <c>*</c>. A version such
    ///     as <c>v2</c> or <c>v1.1</c> stays, because what works there says nothing about the other one.
    /// </summary>
    private const string PathOnly =
        """
        nullif(array_to_string(list_transform(string_split(regexp_replace({0}, '^[A-Za-z][A-Za-z0-9+.-]*://[^/?#]*|[?#].*$', '', 'g'), '/'),
            lambda part: CASE WHEN regexp_matches(part, '[0-9]') AND NOT regexp_full_match(part, '[vV][0-9]+(?:\.[0-9]+)*') THEN '*' ELSE part END), '/'), '')
        """;

#pragma warning disable CS0618 // An older key without a successor in the registry, read on purpose: programs still send it.
    private const string OlderPathKey = HttpAttributes.Target;
#pragma warning restore CS0618

    /// <summary>
    ///     The call of a span as a text, NULL where the span's name has to do: a step inside a program, and an answer whose route is known.
    /// </summary>
    /// <param name="span">What stands before the columns of the span, such as <c>s.</c>, or nothing.</param>
    internal static string CallSql(string span)
    {
        return $"CASE WHEN {span}kind IN ({InterfaceNames.Client}, {InterfaceNames.Producer}) THEN nullif(concat({Sent(ServerAttributes.Address)}, " +
               $"':' || {Sent(ServerAttributes.Port)}, ' ' || {TargetSql(span)}), '') " +
               $"WHEN {span}kind = {InterfaceNames.Server} AND {Sent(HttpAttributes.Route)} IS NULL THEN {Without(PathOnly, $"coalesce({Sent(UrlAttributes.Path)}, {Sent(OlderPathKey)})")} END";

        string Sent(string key) => SentSql(span, key);
    }

    /// <summary>What a call asked for: its statement, else the template of its URL, else the path of it.</summary>
    internal static string TargetSql(string span) =>
        $"coalesce({Without(WithoutValues, SentSql(span, DbAttributes.QueryText))}, {SentSql(span, UrlAttributes.Template)}, {Without(PathOnly, SentSql(span, UrlAttributes.Full))})";

    // A stored number is an object with its text in value.
    internal static string SentSql(string span, string key) => "coalesce(" + string.Join(", ", InterfaceNames.KeysOf(key).SelectMany(name =>
        (string[])[$"json_extract_string({span}attributes_json, '$.\"{name}\".value')", $"json_extract_string({span}attributes_json, '$.\"{name}\"')"])) + ")";

    private static string Without(string expression, string text) => expression.Replace("{0}", text, StringComparison.Ordinal);
}
