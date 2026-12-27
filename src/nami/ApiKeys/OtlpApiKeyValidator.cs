using System.Text;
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

    public static async ValueTask<ProjectApiKey?> ResolveAsync(string? candidate, OtlpApiKeyOptions options, INamiStore store)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        var operatorKey = Resolve(candidate, options);
        if (store.Projects is null || candidate.Length > LongestKey)
            return operatorKey;
        var hostedKey = await ResolveHashAsync(HostedProjects.Hash(candidate), store).ConfigureAwait(false);
        return operatorKey ?? hostedKey;
    }

    /// <summary>The project a key's hash opens. Only the supervising host can present a hash; no request can.</summary>
    public static async ValueTask<ProjectApiKey?> ResolveHashAsync(string keyHash, INamiStore store) =>
        await store.OpenProjectAsync(keyHash).ConfigureAwait(false) is { } opened
            ? new ProjectApiKey(opened.Project.Id, "", opened.Reads ? ApiKeyRoles.Read : ApiKeyRoles.Ingest)
            : null;

    public static ProjectApiKey? Resolve(string? candidate, OtlpApiKeyOptions options)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;

        Span<byte> candidateHash = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> expectedHash = stackalloc byte[SHA256.HashSizeInBytes];
        HashText(candidate, candidateHash);

        // Every entry is compared in fixed time over SHA-256 digests so neither key length nor position leaks.
        ProjectApiKey? match = null;
        foreach (var entry in options.Keys)
        {
            HashText(entry.ApiKey, expectedHash);
            if (CryptographicOperations.FixedTimeEquals(candidateHash, expectedHash))
                match = entry;
        }

        return match;
    }

    private static void HashText(string text, Span<byte> destination)
    {
        var byteCount = Encoding.UTF8.GetByteCount(text);
        if (byteCount <= 256)
        {
            Span<byte> bytes = stackalloc byte[byteCount];
            _ = Encoding.UTF8.GetBytes(text, bytes);
            _ = SHA256.HashData(bytes, destination);
            return;
        }

        _ = SHA256.HashData(Encoding.UTF8.GetBytes(text), destination);
    }
}
