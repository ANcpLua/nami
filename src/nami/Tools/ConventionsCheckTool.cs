using System.Text.Json.Nodes;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;
using Nami.SemanticConventions;

namespace Nami.Tools;

/// <summary>
///     Judges names by the OpenTelemetry conventions this build carries and says how old those are. nami reads no
///     network here: what it cannot know, whether upstream has moved since, it says as a doubt that grows with the age
///     of its state, with the address that answers it.
/// </summary>
internal static class ConventionsCheckTool
{
    internal static string[]? RequestedNames(JsonElement input) =>
        input.TryGetProperty("names", out var names)
            ? [.. names.EnumerateArray().Select(static name => name.GetString()!).Distinct(StringComparer.Ordinal)]
            : null;

    internal static ToolRows RunFromQuery(NamesSentQueryResult query, ToolWindow window, string[]? requested)
    {
        var sent = query.NamesByService.OrderBy(static service => service.Key, StringComparer.Ordinal)
            .SelectMany(static service => service.Value.OrderBy(static name => name.Key.Signal, StringComparer.Ordinal)
                .Select(name => new SentName(name.Key.Kind, name.Key.Name, service.Key, name.Key.Signal, name.Value.Records, name.Value.LastSeenUnixNano)))
            .ToLookup(static name => name.Name, StringComparer.Ordinal);
        var rows = requested is null ? Outdated(sent) : requested.SelectMany(name => Judged(name, sent[name]));
        return new ToolRows("names", RowsOnDemand.Of([.. rows]), query.EvidenceCount,
            ["traces", "metrics", "logs"], ContractFields.For<ProjectedCheckedName>(),
            Context: new JsonObject
            {
                ["specifications"] = Specifications(DateOnly.FromDateTime(window.End.UtcDateTime)),
                ["checked_count"] = requested?.Length ?? sent.Count
            });
    }

    /// <summary>The state of each specification on the day of the snapshot, so a replayed snapshot gives the same answer.</summary>
    internal static JsonArray Specifications(DateOnly today) =>
        new([.. Conventions.Sources.Select(JsonNode (source) => ToolValues.Json(new SpecificationState
        {
            Specification = source.Name,
            Version = source.Version,
            AsOf = Day(source.AsOf),
            AgeDays = source.AgeOn(today),
            Status = source.TrustOn(today) switch
            {
                ConventionTrust.Superseded => "superseded",
                ConventionTrust.CheckUpstream => "check_upstream",
                _ => "current"
            },
            NewerVersion = source.NewerRelease,
            NewerSince = source.NewerRelease is null ? null : Day(source.LatestReleasedOn),
            ChangesUrl = source.ChangesUrl
        }))]);

    // The names to correct: those the conventions had and have no more, the most used first.
    private static IEnumerable<CheckedName> Outdated(ILookup<string, SentName> sent) =>
        sent.SelectMany(uses => Judged(uses.Key, [.. uses]))
            .Where(static name => name is { Status: "deprecated" or "removed", SentBy: not null })
            .OrderByDescending(static name => name.SentBy!.Sum(static use => use.Count))
            .ThenBy(static name => name.Name, StringComparer.Ordinal)
            .ThenBy(static name => name.Kind, StringComparer.Ordinal);

    private static IEnumerable<CheckedName> Judged(string name, IEnumerable<SentName> sent)
    {
        var uses = sent.ToLookup(static use => use.Kind, StringComparer.Ordinal);
        var meanings = Conventions.Find(name);
        foreach (var meaning in meanings)
            yield return new CheckedName
            {
                Name = name,
                Kind = meaning.Kind,
                Status = meaning.Status,
                ReplacedBy = meaning.ReplacedBy,
                ChangedIn = meaning.ChangedIn,
                Note = meaning.Note,
                Stability = meaning.IsCurrent ? meaning.Stability : null,
                Specification = meaning.Specification,
                Brief = meaning.Brief,
                Type = meaning.Type,
                Values = meaning.Values,
                SentBy = SentBy(uses[meaning.Kind])
            };

        // A name sent as a kind the conventions do not know it as is a name of the sender's own.
        foreach (var kind in uses.Select(static use => use.Key).Where(kind => meanings.All(meaning => meaning.Kind != kind))
                     .Order(StringComparer.Ordinal))
            yield return new CheckedName { Name = name, Kind = kind, Status = "unknown", SentBy = SentBy(uses[kind]) };

        if (meanings.Count == 0 && uses.Count == 0)
            yield return new CheckedName { Name = name, Status = "unknown" };
    }

    private static NameUse[]? SentBy(IEnumerable<SentName> uses)
    {
        NameUse[] sentBy =
        [
            .. uses.OrderByDescending(static use => use.Count)
                .Select(static use => new NameUse
                {
                    Service = use.Service,
                    Signal = use.Signal,
                    Count = use.Count,
                    LastSeen = ToolDispatcher.Timestamp(use.LastSeenUnixNano)
                })
        ];
        return sentBy.Length == 0 ? null : sentBy;
    }

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record SentName(string Kind, string Name, string Service, string Signal, long Count, ulong LastSeenUnixNano);
}
