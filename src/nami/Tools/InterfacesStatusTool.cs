using System.Text.Json.Nodes;
using System.Xml;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;

namespace Nami.Tools;

/// <summary>
///     Builds the answer of <c>interfaces_status</c>: which state an interface is in, from what was counted of it. The states and the
///     reasons for each bound are in docs/specs/agent-tools.md, "Which interface is broken".
/// </summary>
internal static class InterfacesStatusTool
{
    /// <summary>What an interface has to have done before anything can be slow against it.</summary>
    private const long KnownBefore = 5;

    /// <summary>Fewer recent operations than this have no quartiles worth the name.</summary>
    private const long EnoughForQuartiles = 3;

    private const int PausesOfARhythm = 3;
    private const long HoursOfAWeekBefore = 3;
    private const ulong DayNano = 24 * InterfacesSql.HourNano;
    private const ulong MinuteNano = InterfacesSql.HourNano / 60;
    private const ulong MillisecondNano = 1_000_000;

    internal static ToolRows RunFromQuery(InterfacesStatusQueryResult query, ToolWindow window)
    {
        var found = query.Interfaces.Select(candidate => new Found(candidate, AttributesOf(candidate, query.Query.SplitBy), SilenceOf(candidate, query.Snapshot, window)))
            .ToArray();
        var context = new JsonObject
        {
            ["kept_since"] = query.KeptSinceUnixNano is { } kept ? ToolDispatcher.Timestamp(kept) : null
        };
        if (query.Query.Names is { } names)
        {
            // Never seen is said only of a text that stands nowhere: a scheduler, say, has the names of its jobs in an attribute the
            // conventions do not know, and a job that ran every night would else read as one that never came.
            string[] unheld = [.. names.Where(name => !found.Any(one => one.Holds(name)))];
            context["never_seen"] = new JsonArray([.. unheld.Where(name => !query.KeysOfNames.ContainsKey(name)).Select(static name => (JsonNode)name)]);
            InterfaceTextElsewhere[] elsewhere = [.. unheld.Where(query.KeysOfNames.ContainsKey).Select(name =>
                new InterfaceTextElsewhere { Name = name, Keys = query.KeysOfNames[name] })];
            if (elsewhere.Length > 0) context["seen_elsewhere"] = new JsonArray([.. elsewhere.Select(static one => (JsonNode)ToolValues.Json(one))]);
            found = [.. found.Where(one => names.Any(one.Holds))];
        }

        var rows = found.Select(one => (one.Candidate, one.Attributes, one.Silence, State: StateOf(one.Candidate, one.Silence, window)))
            .OrderBy(static row => row.State).ThenByDescending(static row => row.Candidate.Latest)
            .ThenBy(static row => row.Candidate.Service, StringComparer.Ordinal).ThenBy(static row => row.Candidate.Operation, StringComparer.Ordinal)
            .ThenBy(static row => row.Candidate.Kind)
            .ThenBy(static row => string.Join('\n', row.Candidate.Names.Concat(row.Candidate.Split)), StringComparer.Ordinal)
            .ToArray();
        return new ToolRows("interfaces",
            new RowsOnDemand(rows.Length, index => ToolValues.Json(StatusOf(rows[index].Candidate, rows[index].Attributes, rows[index].Silence, rows[index].State,
                SinceChangeOf(rows[index].Candidate, query.ChangedAtUnixNano, window)))),
            query.Interfaces.Sum(static candidate => candidate.Operations), ["traces", "logs"], ContractFields.For<ProjectedInterfaceStatus>(), Context: context);
    }

    /// <summary>The first state that holds, in the order of the contract.</summary>
    internal static InterfaceState StateOf(InterfaceCandidate candidate, InterfaceSilence? silence, ToolWindow window)
    {
        if (candidate.FailuresInARow > 0 && (candidate.WindowSuccesses == 0 || candidate.FailuresInARow >= ChangeVerdict.FailuresThatAreNoChance))
            return InterfaceState.Failing;
        if (silence is not null) return InterfaceState.Silent;
        if (IsSlow(candidate)) return InterfaceState.Slow;
        if (candidate.Latest < NamiTimeConversions.ToUnixNanoUnsigned(window.Start)) return InterfaceState.NothingInWindow;
        return candidate.RecentFailed > 0 ? InterfaceState.SomeFailed : InterfaceState.NoFailureSeen;
    }

    // Quartiles and not a high percentile: what has been slow for days is part of the past itself, and a 95th percentile takes it for
    // the usual once a twentieth of the past was slow, a quartile only after a quarter. Less than a millisecond more is no news.
    private static bool IsSlow(InterfaceCandidate candidate)
    {
        if (candidate.RecentDurations is not [var fastQuarter, var median, _, _] ||
            candidate.DurationsBefore is not [_, var medianBefore, var slowQuarterBefore, var longestBefore] ||
            SucceededBefore(candidate) < KnownBefore || median < medianBefore || median - medianBefore < Math.Max(medianBefore, MillisecondNano))
            return false;
        var recent = candidate.Recent - candidate.RecentFailed;
        return fastQuarter > (recent >= EnoughForQuartiles ? slowQuarterBefore : longestBefore);
    }

    private static long SucceededBefore(InterfaceCandidate candidate) =>
        candidate.Operations - candidate.Failed - (candidate.Recent - candidate.RecentFailed);

    // Two things make a silence unusual. An interface that comes to a beat, a job of the night or of every five minutes, has now paused
    // longer than ever; a tenth and a minute more, because a job may start late and its span comes when it has ended. And one that
    // is busy whenever people work had operations a week ago at this time, over several hours, so that one visitor does not count.
    private static InterfaceSilence? SilenceOf(InterfaceCandidate candidate, SnapshotHandle snapshot, ToolWindow window)
    {
        var now = NamiTimeConversions.ToUnixNanoUnsigned(window.End);
        var silent = now > candidate.LatestEnd ? now - candidate.LatestEnd : 0;
        var longest = candidate.LongestPauses.Count > 0 ? candidate.LongestPauses[0] : 0;
        var hasARhythm = candidate.LongestPauses.Count >= PausesOfARhythm && candidate.Latest - candidate.First >= DayNano &&
                         candidate.LongestPauses[PausesOfARhythm - 1] >= longest / 4;
        if (!(hasARhythm && silent > longest + (longest / 10) + MinuteNano) && candidate.WeekBeforeHours < HoursOfAWeekBefore)
            return null;

        var lastSeen = snapshot.Signals.Where(signal => signal.ServiceName == candidate.Service)
            .Select(static signal => signal.LastSeenUnixNano).DefaultIfEmpty().Max();
        return new InterfaceSilence
        {
            SilentFor = WholeSeconds(silent),
            LongestPauseBefore = longest == 0 ? null : WholeSeconds(longest),
            OperationsAWeekBefore = candidate.WeekBefore,
            ServiceLastSeen = lastSeen == 0 ? null : ToolDispatcher.Timestamp(lastSeen)
        };
    }

    // The row of failures right before the change says better how often it failed then than a window that began while all was well. One
    // or two of them may be chance, so they count only where the window holds no operation before the change.
    private static SinceChange? SinceChangeOf(InterfaceCandidate candidate, ulong? changedAt, ToolWindow window)
    {
        if (candidate.Change is not { } change || changedAt is not { } moment) return null;
        var after = Side(moment, change.After, change.FailedAfter);
        if (change.FailingSince is { } failingSince && (change.FailuresInARow >= ChangeVerdict.FailuresThatAreNoChance || change.Before == 0))
            return ChangeVerdict.Of(Side(failingSince, change.FailuresInARow, change.FailuresInARow), after, change.TooRecent);
        return change.FailedBefore + change.FailedAfter == 0
            ? null
            : ChangeVerdict.Of(Side(NamiTimeConversions.ToUnixNanoUnsigned(window.Start), change.Before, change.FailedBefore), after, change.TooRecent);

        static OperationsAroundChange Side(ulong since, long operations, long failed) => new()
        {
            Since = ToolDispatcher.Timestamp(since), Operations = operations, Failed = failed
        };
    }

    private static InterfaceStatus StatusOf(InterfaceCandidate candidate, OrderedDictionary<string, string> attributes, InterfaceSilence? silence,
        InterfaceState state, SinceChange? sinceChange) => new()
    {
        Service = candidate.Service,
        Side = candidate.Kind switch
        {
            InterfaceNames.Client or InterfaceNames.Producer => "caller",
            InterfaceNames.Server or InterfaceNames.Consumer => "called",
            _ => "own_work"
        },
        Operation = candidate.Operation,
        Attributes = attributes.Count == 0 ? null : attributes,
        State = state,
        FailingSince = TimeOf(candidate.FailingSince),
        FailuresInARow = candidate.FailuresInARow == 0 ? null : candidate.FailuresInARow,
        LastSuccess = TimeOf(candidate.LastSuccess),
        LastFailure = TimeOf(candidate.LastFailure),
        Error = candidate.LatestFailure is { } failure ? ErrorOf(failure) : null,
        Silence = silence,
        Recent = Operations(candidate.RecentFrom, candidate.Recent, candidate.RecentFailed, candidate.RecentDurations),
        Earlier = candidate.Operations == candidate.Recent
            ? null
            : Operations(candidate.First, candidate.Operations - candidate.Recent, candidate.Failed - candidate.RecentFailed, candidate.DurationsBefore),
        OtherSide = candidate.OtherEnds.Count == 0
            ? null
            : [.. candidate.OtherEnds.Select(static end => new InterfaceOtherSide
            {
                Service = end.Service, Recorded = end.Operations, FailedThere = end.Failed, FailedHere = end.FailedHere,
                MedianMs = end.MedianNano is { } median ? Milliseconds(median) : null
            })],
        VariesBy = candidate.VariesBy.Count == 0 ? null : candidate.VariesBy,
        SinceChange = sinceChange,
        ExampleTraceId = state is InterfaceState.Failing or InterfaceState.SomeFailed && candidate.LatestFailure is { } example
            ? example.TraceId
            : candidate.LatestTraceId
    };

    private static InterfaceOperations Operations(ulong since, long operations, long failed, IReadOnlyList<ulong>? durations) => new()
    {
        Since = ToolDispatcher.Timestamp(since),
        Operations = operations,
        Failed = failed,
        DurationMs = durations is [var p25, var median, var p75, var max]
            ? new InterfaceDurations { P25 = Milliseconds(p25), Median = Milliseconds(median), P75 = Milliseconds(p75), Max = Milliseconds(max) }
            : null
    };

    private static InterfaceError ErrorOf(InterfaceFailure failure) => new()
    {
        Type = RecordedErrors.Attribute(failure.AttributesJson, "error.type") ?? RecordedErrors.Attribute(failure.ExceptionJson, "exception.type") ??
               RecordedErrors.Attribute(failure.LogJson, "exception.type") ?? RecordedErrors.Attribute(failure.LogJson, "error.type") ?? "error",
        Message = Message(RecordedErrors.Attribute(failure.ExceptionJson, "exception.message")) ?? Message(failure.StatusMessage) ??
                  Message(RecordedErrors.Attribute(failure.LogJson, "exception.message")) ?? Message(failure.LogBody),
        ResponseStatusCode = InterfaceNames.StatusCodes.SelectMany(InterfaceNames.KeysOf)
            .Select(key => ToolValues.Text(StoredAttributeJson.Attribute(failure.AttributesJson, key))).FirstOrDefault(static code => code is { Length: > 0 }),
        RecordedIn = failure.SpanFailed ? "span" : "log"
    };

    private static string? Message(string? text) => text switch
    {
        null or "" => null,
        { Length: > InterfacesSql.MaxMessageLength } => text[..(char.IsHighSurrogate(text[InterfacesSql.MaxMessageLength - 1])
            ? InterfacesSql.MaxMessageLength - 1
            : InterfacesSql.MaxMessageLength)],
        _ => text
    };

    /// <summary>What names the interface, by today's keys: those of its protocol or of the other end, then the ones it was split by.</summary>
    private static OrderedDictionary<string, string> AttributesOf(InterfaceCandidate candidate, IReadOnlyList<string> splitBy)
    {
        // Without a protocol the span's name stands before them, and the answer has that as the operation.
        var (keys, values) = candidate.Protocol > 0
            ? (InterfaceNames.Protocols[candidate.Protocol - 1].NamedBy, candidate.Names)
            : (InterfaceNames.OtherEnd, candidate.Names.Skip(1));
        var attributes = new OrderedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in keys.Zip(values).Concat(splitBy.Zip(candidate.Split.Select(ToolValues.StoredText))))
        {
            if (value is not null) attributes[key] = value;
        }

        return attributes;
    }

    private static string? TimeOf(ulong? nanos) => nanos is { } time ? ToolDispatcher.Timestamp(time) : null;

    private static double Milliseconds(ulong nanos) => Math.Round(nanos / 1_000_000d, 3);

    /// <summary>The contract's duration has no fraction: the whole seconds that have passed.</summary>
    private static string WholeSeconds(ulong nanos) => XmlConvert.ToString(TimeSpan.FromSeconds((long)(nanos / 1_000_000_000)));

    private sealed record Found(InterfaceCandidate Candidate, OrderedDictionary<string, string> Attributes, InterfaceSilence? Silence)
    {
        internal bool Holds(string text) =>
            Contains(Candidate.Service, text) || Contains(Candidate.Operation, text) || Attributes.Values.Any(value => Contains(value, text)) ||
            Candidate.OtherEnds.Any(end => Contains(end.Service, text));

        private static bool Contains(string held, string text) => held.Contains(text, StringComparison.OrdinalIgnoreCase);
    }
}
