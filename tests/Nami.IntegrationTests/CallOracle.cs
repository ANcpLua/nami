using System.Text;
using Nami.Collector.Storage;
using Nami.Tools;

namespace Nami.IntegrationTests;

/// <summary>
///     Which call a span is, worked out a second time for <see cref="ToolOracle" />: letter by letter, where the product has an
///     expression for it (<see cref="CallNames" />).
/// </summary>
internal static class CallOracle
{
    internal static string? Of(SpanStorageRow span)
    {
        if (span.Kind is 3 or 4)
        {
            var (server, port, target) = (Sent(span, "server.address", "net.peer.name"), Sent(span, "server.port", "net.peer.port"), TargetOf(span));
            var call = server + (port is null ? "" : ":" + port) + (target is null ? "" : " " + target);
            return call.Length == 0 ? null : call;
        }

        return span.Kind == 2 && Sent(span, "http.route") is null ? PathOf(Sent(span, "url.path", "http.target")) : null;
    }

    /// <summary>What a call asked for, without the values in it.</summary>
    internal static string? TargetOf(SpanStorageRow span) =>
        WithoutValues(Sent(span, "db.query.text", "db.statement")) ?? Sent(span, "url.template") ?? PathOf(Sent(span, "url.full", "http.url"));

    internal static string? Sent(SpanStorageRow span, params string[] keys) =>
        keys.Select(key => ToolValues.Text(StoredAttributeJson.Attribute(span.AttributesJson, key))).FirstOrDefault(static text => text is not null);

    private static string? PathOf(string? address)
    {
        if (address is null) return null;
        var scheme = address.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0 && address[..scheme].All(static letter => char.IsAsciiLetterOrDigit(letter) || letter is '+' or '.' or '-'))
        {
            var host = scheme + 3;
            while (host < address.Length && address[host] is not ('/' or '?' or '#')) host++;
            address = address[host..];
        }

        if (address.IndexOfAny(['?', '#']) is >= 0 and var behind) address = address[..behind];
        var parts = address.Split('/');
        var path = parts[0] + string.Concat(parts[1..].Select(static part => part.Any(char.IsAsciiDigit) ? "/*" : "/" + part));
        return path.Length == 0 ? null : path;
    }

    private static string? WithoutValues(string? statement)
    {
        if (statement is null) return null;
        // A quoted text, a run of letters, digits and underscores with what joins a UUID or a decimal, or any one character.
        var parts = new StringBuilder();
        for (var i = 0; i < statement.Length;)
        {
            var end = i + 1;
            if (statement[i] == '\'')
            {
                while (end < statement.Length && (statement[end] != '\'' || (end + 1 < statement.Length && statement[end + 1] == '\''))) end += statement[end] == '\'' ? 2 : 1;
                parts.Append(end < statement.Length ? '?' : '\'');
                i = end < statement.Length ? end + 1 : i + 1;
                continue;
            }

            if (!IsWord(statement[i]))
            {
                parts.Append(statement[i++]);
                continue;
            }

            while (end < statement.Length && IsWord(statement[end])) end++;
            var word = statement[i..end];
            if (word.Length == 8 && i + 36 <= statement.Length && Guid.TryParseExact(statement.AsSpan(i, 36), "D", out _) && (i + 36 == statement.Length || !IsWord(statement[i + 36])))
            {
                parts.Append('?');
                i += 36;
                continue;
            }

            if (word.All(char.IsAsciiDigit))
            {
                // A decimal is one number.
                var fraction = end + 1;
                while (end < statement.Length && statement[end] == '.' && fraction < statement.Length && char.IsAsciiDigit(statement[fraction])) fraction++;
                if (fraction > end + 1 && (fraction == statement.Length || !IsWord(statement[fraction]))) end = fraction;
                parts.Append('?');
            }
            else
            {
                parts.Append(word.Length >= 16 && word.All(char.IsAsciiHexDigit) ? "?" : word);
            }

            i = end;
        }

        return ListsAsOne(parts.ToString());
    }

    /// <summary>A parameter is a value, and a list of values one of them: @a, and ?, ?, ?. Those with a colon are only told from a cast in a list.</summary>
    private static string ListsAsOne(string text)
    {
        var result = new StringBuilder();
        for (var i = 0; i < text.Length;)
        {
            var end = EndOfValue(text, i);
            if (end < 0)
            {
                result.Append(text[i++]);
                continue;
            }

            var (last, values) = (end, 1);
            while (true)
            {
                var next = SkipSpaces(text, last);
                if (next >= text.Length || text[next] != ',') break;
                var behind = SkipSpaces(text, next + 1);
                var following = EndOfValue(text, behind);
                if (following < 0 || (text[behind] == ':') != (text[i] == ':')) break;
                (last, values) = (following, values + 1);
            }

            if (values > 1 || text[i] != ':') result.Append('?');
            else result.Append(text, i, end - i);
            i = last;
        }

        return result.ToString();
    }

    private static int EndOfValue(string text, int at)
    {
        if (at >= text.Length) return -1;
        if (text[at] == '?') return at + 1;
        if (text[at] is not ('$' or '@' or ':')) return -1;
        var end = at + 1;
        while (end < text.Length && (IsWord(text[end]) || text[end] == '?')) end++;
        return end > at + 1 ? end : -1;
    }

    private static int SkipSpaces(string text, int at)
    {
        while (at < text.Length && text[at] is ' ' or '\t' or '\n' or '\r' or '\f') at++;
        return at;
    }

    private static bool IsWord(char letter) => char.IsAsciiLetterOrDigit(letter) || letter == '_';
}
