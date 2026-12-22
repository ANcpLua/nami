using Nami.Collector.Storage;

namespace Nami.ApiKeys;

/// <summary>
///     Resolve the credential, and with it the project and roles, for both transports. The TypeScript host's
///     <c>credential</c> in src/nami.mcp/src/main.ts repeats this match for /mcp; this one stays the authority, because
///     the engine resolves the credential of every call again. On a hosted copy a key the operator did not configure may be
///     one of a project somebody created: those are kept as hashes and found by them.
/// </summary>
internal static class OtlpApiKeyValidator
{
    /// <summary>The longest key anybody has: a longer one is not worth its hash.</summary>
    private const int LongestKey = 256;

    public static ProjectApiKey? Resolve(string? candidate, OtlpApiKeyOptions options, HostedProjects? hosted) =>
        Resolve(candidate, options) ??
        (hosted is not null && candidate is { Length: > 0 and <= LongestKey }
            ? ResolveHash(HostedProjects.Hash(candidate), hosted)
            : null);

    /// <summary>The project a key's hash opens. Only the supervising host can present a hash; no request can.</summary>
    public static ProjectApiKey? ResolveHash(string keyHash, HostedProjects hosted) =>
        hosted.Open(keyHash) is { } opened
            ? new ProjectApiKey(opened.Project.Id, "", opened.Reads ? ApiKeyRoles.Read : ApiKeyRoles.Ingest)
            : null;

    public static ProjectApiKey? Resolve(string? candidate, OtlpApiKeyOptions options)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;

        // Every entry is compared, so the time taken does not reveal which credential matched.
        ProjectApiKey? match = null;
        foreach (var entry in options.Keys)
        {
            if (FixedTimeEquals(candidate, entry.ApiKey))
                match = entry;
        }

        return match;
    }

    private static bool FixedTimeEquals(string candidate, string expected)
    {
        if (candidate.Length != expected.Length)
            return false;

        var diff = 0;
        for (var i = 0; i < candidate.Length; i++)
            diff |= candidate[i] ^ expected[i];

        return diff is 0;
    }
}
