using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Nami.Api.Contracts;

/// <summary>ECMAScript patterns emitted from TypeSpec and shared with the MCP's JSON Schema validator.</summary>
public static class ContractPattern
{
    private static readonly ConcurrentDictionary<string, Regex> s_compiled = new(StringComparer.Ordinal);

    public static bool IsMatch(string pattern, string value)
    {
        return s_compiled.GetOrAdd(pattern, static source => new Regex(ToStrictEndAnchor(source),
            RegexOptions.ECMAScript | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1))).IsMatch(value);
    }

    // In .NET Regex (even with RegexOptions.ECMAScript), `$` matches before a single trailing `\n`,
    // whereas JSON Schema / ECMA-262 `$` without `/m` matches only the true end of the string.
    // Wire schemas keep `$` so linear-time NFA validators without lookarounds accept them.
    private static string ToStrictEndAnchor(string pattern)
    {
        if (!pattern.EndsWith('$')) return pattern;
        var backslashes = 0;
        for (var i = pattern.Length - 2; i >= 0 && pattern[i] == '\\'; i--) backslashes++;
        return (backslashes & 1) == 0 ? string.Concat(pattern.AsSpan(0, pattern.Length - 1), @"(?![\s\S])") : pattern;
    }
}
