#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nami.SemanticConventions;

/// <summary>How far an answer from a pinned registry can be trusted on a given day.</summary>
public enum ConventionTrust
{
    /// <summary>No newer release is known, and the pinned state is young enough that a change since is unlikely.</summary>
    Current,

    /// <summary>No newer release is known, but the pinned state is so old that one has to be expected.</summary>
    CheckUpstream,

    /// <summary>A release newer than the pinned state exists.</summary>
    Superseded
}

/// <summary>
///     One registry nami's names come from, at the state nami is pinned to. <see cref="LatestRelease" /> is the newest
///     release known when this build was made (<c>registry/upstream.json</c>); a running nami learns of no later one,
///     which is why age alone lowers the trust.
/// </summary>
public sealed record ConventionSource(
    string Name,
    string Repository,
    string Version,
    string Commit,
    DateOnly AsOf,
    string LatestRelease,
    DateOnly LatestReleasedOn,
    int TrustedDays)
{
    /// <summary>
    ///     Everything that changed upstream since the pinned state. Twelve hex digits name the commit as surely as forty
    ///     and keep the answer's specifications short enough to stand on every page of a small one.
    /// </summary>
    public string ChangesUrl => $"https://github.com/{Repository}/compare/{Commit[..Math.Min(12, Commit.Length)]}...main";

    /// <summary>The release that overtook the pinned state, or null.</summary>
    public string? NewerRelease => LatestRelease != "v" + Version && LatestReleasedOn > AsOf ? LatestRelease : null;

    public int AgeOn(DateOnly day) => Math.Max(0, day.DayNumber - AsOf.DayNumber);

    public ConventionTrust TrustOn(DateOnly day) =>
        NewerRelease is not null ? ConventionTrust.Superseded
        : AgeOn(day) > TrustedDays ? ConventionTrust.CheckUpstream
        : ConventionTrust.Current;
}

/// <summary>What a name means in the pinned state: valid, deprecated, or removed, and what replaced it.</summary>
public sealed record ConventionName(
    string Name,
    string Kind,
    string Status,
    string Specification,
    string? Stability = null,
    string? ReplacedBy = null,
    string? ChangedIn = null,
    string? Note = null,
    string? Brief = null,
    string? Type = null,
    IReadOnlyList<string>? Values = null)
{
    public bool IsCurrent => Status == "current";
}

/// <summary>
///     Every name the pinned conventions define, and the names that stopped being valid, from
///     <c>Generated/conventions.json</c>. <see cref="AttributeCatalog" /> holds only what the registry defines today.
/// </summary>
public static class Conventions
{
    // Core published its releases a median of 46 days apart (22 gaps, 2023-12 to 2026-12). GenAI has no regular release
    // yet; between September and December 2026 its definitions never stayed unchanged for more than 12 days.
    private const int CoreTrustedDays = 45;
    private const int GenAiTrustedDays = 14;

    private static readonly Lazy<Catalog> s_catalog = new(Load);

    private static readonly Lazy<FrozenDictionary<string, string[]>> s_olderKeys = new(static () => AttributeCatalog.All
        .Where(static definition => definition.Successor is not null &&
                                    !definition.Type.StartsWith("template[", StringComparison.Ordinal))
        .GroupBy(static definition => definition.Successor!, StringComparer.Ordinal)
        .ToFrozenDictionary(static group => group.Key,
            static group => group.Select(static definition => definition.Key).Order(StringComparer.Ordinal).ToArray(),
            StringComparer.Ordinal));

    public static IReadOnlyList<ConventionSource> Sources => s_catalog.Value.Sources;

    public static IReadOnlyList<ConventionName> All => s_catalog.Value.Names;

    /// <summary>The meanings of a name, one for each kind (attribute, metric, span, event) that has it.</summary>
    public static IReadOnlyList<ConventionName> Find(string name)
    {
        var catalog = s_catalog.Value;
        if (catalog.ByName.TryGetValue(name, out var found)) return found;
        return Template(catalog, name) is { } template ? [template] : [];
    }

    /// <summary>The attribute with this key, also when the key expands a declared template such as <c>http.request.header</c>.</summary>
    public static ConventionName? Attribute(string key) => OfKind(key, "attribute");

    public static ConventionName? Metric(string name) => OfKind(name, "metric");

    /// <summary>
    ///     The deprecated attribute keys whose declared successor is <paramref name="key" />, in ordinal order: what a
    ///     sender of older conventions wrote in its place. A template stands for many keys and is none of them.
    /// </summary>
    public static IReadOnlyList<string> OlderKeysOf(string key) =>
        s_olderKeys.Value.TryGetValue(key, out var older) ? older : [];

    private static ConventionName? OfKind(string name, string kind)
    {
        foreach (var meaning in Find(name))
            if (meaning.Kind == kind)
                return meaning;
        return null;
    }

    private static ConventionName? Template(Catalog catalog, string key)
    {
        foreach (var template in catalog.Templates)
            if (key.Length > template.Name.Length + 1 && key[template.Name.Length] == '.' &&
                key.StartsWith(template.Name, StringComparison.Ordinal))
                return template with { Name = key, ReplacedBy = Expanded(template, key) };
        return null;
    }

    // rpc.grpc.request.metadata.<key> became rpc.request.header.<key>: a template's successor takes the same key on.
    // A successor that is no template stands for the whole family and is named as it is.
    private static string? Expanded(ConventionName template, string key) =>
        template.ReplacedBy is { } successor && s_catalog.Value.Templates.Any(other => other.Name == successor)
            ? successor + key[template.Name.Length..]
            : template.ReplacedBy;

    private static Catalog Load()
    {
        var names = Read("Nami.SemanticConventions.Conventions.json", ConventionsJson.Default.ConventionsFile);
        var upstream = Read("Nami.SemanticConventions.Upstream.json", ConventionsJson.Default.DictionaryStringUpstreamRelease);
        ConventionSource[] sources =
        [
            Source("core", "open-telemetry/semantic-conventions", CoreTrustedDays),
            Source("genai", "open-telemetry/semantic-conventions-genai", GenAiTrustedDays)
        ];
        return new Catalog(
            Array.AsReadOnly(sources),
            names.Names,
            names.Names.GroupBy(static name => name.Name, StringComparer.Ordinal)
                .ToFrozenDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal),
            [
                .. names.Names.Where(static name => name.Type?.StartsWith("template[", StringComparison.Ordinal) == true)
            ]);

        ConventionSource Source(string name, string repository, int trustedDays)
        {
            var pinned = names.Sources[name];
            var latest = upstream[repository];
            return new ConventionSource(name, repository, pinned.Version, pinned.Commit, pinned.AsOf, latest.Latest,
                DateOnly.FromDateTime(latest.Released.UtcDateTime), trustedDays);
        }
    }

    private static T Read<T>(string resource, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        using Stream stream = typeof(Conventions).Assembly.GetManifestResourceStream(resource)
                              ?? throw new InvalidOperationException($"The resource {resource} is missing.");
        return JsonSerializer.Deserialize(stream, type)
               ?? throw new InvalidOperationException($"The resource {resource} is empty.");
    }

    private sealed record Catalog(
        IReadOnlyList<ConventionSource> Sources,
        IReadOnlyList<ConventionName> Names,
        FrozenDictionary<string, ConventionName[]> ByName,
        ConventionName[] Templates);
}

internal sealed record PinnedState(string Version, string Commit, DateOnly AsOf);

internal sealed record UpstreamRelease(string Latest, DateTimeOffset Released);

internal sealed record ConventionsFile(Dictionary<string, PinnedState> Sources, ConventionName[] Names);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ConventionsFile))]
[JsonSerializable(typeof(Dictionary<string, UpstreamRelease>))]
internal sealed partial class ConventionsJson : JsonSerializerContext;
