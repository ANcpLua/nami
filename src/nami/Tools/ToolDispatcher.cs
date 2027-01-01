using System.Text;
using System.Text.Json.Nodes;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Common;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;
using Nami.SemanticConventions;
using Nami.Telemetry;

namespace Nami.Tools;

/// <summary>
///     What every tool call shares before and after the store answers it: the call's validation, its window and
///     filters, and the one shape of a refusal. <see cref="NamiToolService" /> runs a call.
/// </summary>
internal static class ToolDispatcher
{
    // The most recorded services a refusal names; a longer list is left to sources_status.
    private const int MaxServicesNamed = 20;

    private const string MalformedIsoDurationMessage =
        "Malformed ISO-8601 duration; use weeks (P2W), days (P1D), or time units (PT15M, P1DT2H30M).";

    private const string OutOfRangeIsoDurationMessage =
        "ISO-8601 duration is outside its supported range.";

    internal const int MaxAnswerValueUtf8Bytes = ToolAnswerRedactor.MaxAnswerValueUtf8Bytes;

    private static IReadOnlyList<string> Tools => ContractTypes.Tools;

    public static IReadOnlyList<string> Names => Tools;

    internal static bool TryValidateCall(string name, JsonElement input, out string outputSchema,
        out ToolRunResult refusal)
    {
        if (!Tools.Contains(name, StringComparer.Ordinal))
        {
            outputSchema = string.Empty;
            refusal = Error("not_found", "Unknown tool.", "name", Tools);
            return false;
        }

        var contracts = ContractTypes.Analysis(name);
        if (ContractJson.Validate(contracts.Input, input) is { } issue)
        {
            outputSchema = string.Empty;
            refusal = InvalidArgument(issue);
            return false;
        }

        outputSchema = contracts.Output;
        refusal = default;
        return true;
    }

    internal static bool TryReadProjectionAndBudget(JsonElement input, out string[] fields, out int maxBytes,
        out ToolRunResult refusal)
    {
        fields = input.TryGetProperty("fields", out var projection)
            ? projection.EnumerateArray().Select(static f => f.GetString() ?? "").ToArray()
            : [];
        if (fields.Any(static field => field is "profiles" or "baggage"))
        {
            maxBytes = 0;
            refusal = Error("data_unavailable", "Profiles and baggage are not recorded signals in this collector.",
                "fields");
            return false;
        }

        maxBytes = input.TryGetProperty("max_bytes", out var budget)
            ? ContractJson.ReadInteger(budget)
            : ToolReadInput.MaxBytesDefault;
        refusal = default;
        return true;
    }

    internal static ToolRunResult? TryMapException(Exception error) => error switch
    {
        ToolInputException inputError => Error("invalid_argument", inputError.Message, inputError.Field,
            inputError.Allowed),
        ToolNotFoundException notFound => Error("not_found", notFound.Message, notFound.Field, null,
            notFound.ResourceId,
            notFound.Excluded ? null : "Check the ID, which is matched exactly; records older than the retention are deleted."),
        OverflowException => Error("invalid_argument", "Timestamp or count is outside its supported range.", "since"),
        ArgumentOutOfRangeException => Error("invalid_argument", "Timestamp is outside its supported range.", "since"),
        // A retained value nested past the JSON readers' depth, stored before ingest bounded nesting, cannot be
        // rendered; the read is refused instead of failing the engine call.
        // The database's limit or the collector's (DOTNET_GCHeapHardLimit): this answer alone failed, and nami goes on.
        QuestionTooLargeException or OutOfMemoryException => Error("limit_reached",
            "The question reads more than nami holds in memory for one.",
            hint: "Ask for a shorter window, one service or fewer filters."),
        JsonException => Error("data_unavailable", "A retained record is nested too deeply to render."),
        _ => null
    };

    internal static ToolRunResult UnknownServiceError(string service, IReadOnlyList<string> names,
        bool serviceRequired = false)
    {
        var message = $"service {service} has sent no telemetry to this project.";
        return names.Count switch
        {
            0 => Error("not_found", message, "service",
                hint: serviceRequired
                    ? "No service has sent telemetry to this project yet."
                    : "No service has sent telemetry to this project yet; omit service."),
            <= MaxServicesNamed => Error("not_found", message, "service", names,
                hint: serviceRequired
                    ? "Use one of the allowed names."
                    : "Use one of the allowed names, or omit service for all services."),
            _ => Error("not_found", message, "service",
                hint: "service.name is matched exactly; sources_status without service lists every name.")
        };
    }

    internal static ToolRunResult InvalidArgument(ContractIssue issue) =>
        Error("invalid_argument", issue.Message, issue.Field, issue.Allowed,
            hint: issue.Hint ?? $"Constraint: {issue.Keyword}.");

    internal static ToolRunResult Error(string code, string message, string? field = null,
        IReadOnlyList<string>? allowed = null, string? resourceId = null, string? hint = null, bool retryable = false)
    {
        // Refusals obey the minimum valid response budget too. Echoes are bounded by their
        // encoded JSON bytes, so control characters and non-ASCII cannot bypass the limit.
        const int MaxErrorBytes = 1024;
        var value = ToolValues.Json(new ToolError
        {
            Code = BoundedEcho(code, 64),
            Message = BoundedEcho(message, 320),
            Retryable = retryable,
            Field = field is null ? null : BoundedEcho(field, 128),
            Hint = hint is null ? null : BoundedEcho(hint, 128),
            ResourceType = resourceId is null ? null : field switch
            {
                "trace_id" => "trace",
                "session_id" => "session",
                _ => "snapshot"
            },
            ResourceId = resourceId is null ? null : BoundedEcho(resourceId, 128)
        });

        if (allowed is not null)
        {
            var choices = new JsonArray();
            value["allowed"] = choices;
            var omitted = false;
            foreach (var choice in allowed)
            {
                choices.Add((JsonNode?)JsonValue.Create(BoundedEcho(choice, 80)));
                if (Encoding.UTF8.GetByteCount(value.ToJsonString()) <= MaxErrorBytes - 48) continue;
                choices.RemoveAt(choices.Count - 1);
                omitted = true;
                break;
            }

            if (omitted) value["hint"] = "More allowed values omitted.";
        }

        var output = ContractJson.Serialize("Common.ToolError", ContractJson.ToElement(value));
        while (Encoding.UTF8.GetByteCount(output.GetRawText()) > MaxErrorBytes)
        {
            var current = value["message"]?.GetValue<string>() ?? "";
            value["message"] = BoundedEcho(current, Math.Max(3, current.Length / 2));
            output = ContractJson.Serialize("Common.ToolError", ContractJson.ToElement(value));
        }

        return new ToolRunResult(output, true);
    }

    private static string BoundedEcho(string value, int encodedByteLimit)
    {
        value = ToolAnswerRedactor.Redact(value);
        var result = new StringBuilder();
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var text = rune.ToString();
            var length = JsonEncodedText.Encode(text).EncodedUtf8Bytes.Length;
            if (bytes + length > encodedByteLimit - 3) return result.Append("...").ToString();
            result.Append(text);
            bytes += length;
        }

        return result.ToString();
    }

    internal static string? Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    internal static string RequiredText(JsonElement value, string name) =>
        Text(value, name) ?? throw new ToolInputException(name, $"Missing required string field '{name}'.");

    internal static string? ReadSessionIdFilter(JsonElement input, bool includeSessionId = true)
    {
        var rawSessionId = Text(input, "session_id");
        if (rawSessionId is not null)
            RefuseACredential("session_id", CollectorSemanticAttributeCatalog.SessionId, rawSessionId);
        return includeSessionId ? rawSessionId : null;
    }

    internal static IReadOnlyList<AttributeFilter>? ReadAttributeFilters(JsonElement input)
    {
        if (Text(input, "agent_name") is { } agentName)
            RefuseACredential("agent_name", "gen_ai.agent.name", agentName);

        var hasArray = input.TryGetProperty("attributes", out var array) &&
                       array.ValueKind == JsonValueKind.Array &&
                       array.GetArrayLength() > 0;
        if (!hasArray)
            return null;

        var list = new List<AttributeFilter>(array.GetArrayLength());
        var seen = new HashSet<(string Key, string Value)>();
        foreach (var item in array.EnumerateArray())
        {
            var key = RequiredText(item, "key");
            var value = RequiredText(item, "value");
            RefuseACredential("attributes", key, value);
            if (seen.Add((key, value)))
                list.Add(new AttributeFilter { Key = key, Value = value });
        }

        return list;
    }

    /// <summary>The texts of <c>names</c> or the keys of <c>split_by</c>, each once; null when the call has none.</summary>
    internal static IReadOnlyList<string>? ReadTexts(JsonElement input, string field)
    {
        if (!input.TryGetProperty(field, out var array)) return null;
        string[] texts = [.. array.EnumerateArray().Select(static text => text.GetString() ?? "").Distinct(StringComparer.Ordinal)];
        foreach (var text in texts) RefuseACredential(field, field == "split_by" ? text : "", text);
        return texts;
    }

    // An answer shows a credential redacted (ToolAnswerRedactor.Project), but a filter is compared with the stored
    // value, which a row stored before the credential stage holds as sent: matched would tell whether a guessed secret
    // is stored there. A filter whose key names a credential or whose value holds one is refused, by the request alone.
    private static void RefuseACredential(string field, string key, string value)
    {
        if (CredentialRedaction.NamesACredential(key) || !ReferenceEquals(ToolAnswerRedactor.Redact(value, key), value))
            throw new ToolInputException(field, "Answers show credentials and numbers of people redacted, so a filter cannot name or hold one.");
    }

    /// <summary>The moment <c>changed_at</c> names, as the start of a window; null when the call has none.</summary>
    internal static WindowSpec? ReadChangedAt(JsonElement input)
    {
        if (Text(input, "changed_at") is not { } value) return null;
        try
        {
            return ParseWindowSpec(value, null);
        }
        catch (ToolInputException error) when (error.Field == "since")
        {
            throw new ToolInputException("changed_at", error.Message);
        }
    }

    internal static WindowSpec ParseWindowSpec(string value, string? service,
        IReadOnlyList<AttributeFilter>? attributes = null, string? sessionIdFilter = null)
    {
        if (value.StartsWith('-') && value.Length > 2 && double.TryParse(value.AsSpan(1, value.Length - 2),
                NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) &&
            double.IsFinite(amount))
        {
            if (amount <= 0)
                throw new ToolInputException("since", "Relative time duration must be greater than zero.");
            var duration = value[^1] switch
            {
                's' => TimeSpan.FromSeconds(amount),
                'm' => TimeSpan.FromMinutes(amount),
                'h' => TimeSpan.FromHours(amount),
                'd' => TimeSpan.FromDays(amount),
                _ => throw new ToolInputException("since",
                    "Relative time must use seconds (s), minutes (m), hours (h), or days (d).")
            };
            return new WindowSpec(null, duration, service, attributes, sessionIdFilter);
        }

        if (TryParseIsoDuration(value, out var isoDuration))
            return new WindowSpec(null, isoDuration, service, attributes, sessionIdFilter);

        if (ContractJson.Validate("Common.Timestamp", ContractJson.ToElement(JsonValue.Create(value))) is not null ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out var absolute))
            throw new ToolInputException("since", WindowSpec.InvalidSinceMessage);
        return new WindowSpec(absolute, null, service, attributes, sessionIdFilter);
    }

    private static bool TryParseIsoDuration(string value, out TimeSpan duration)
    {
        var span = value.StartsWith('-') ? value.AsSpan(1) : value.AsSpan();
        if (span.IsEmpty || span[0] != 'P')
        {
            duration = default;
            return false;
        }

        if (span.Length == 1)
        {
            throw new ToolInputException("since",
                "ISO-8601 duration must specify at least one unit (for example PT15M or P1D).");
        }

        var index = 1;
        var inTime = false;
        var hasDays = false;
        var lastTimeRank = 0;
        long totalTicks = 0;

        while (index < span.Length)
        {
            if (span[index] == 'T')
            {
                if (inTime)
                    throw new ToolInputException("since", MalformedIsoDurationMessage);

                inTime = true;
                index++;
                if (index == span.Length)
                {
                    throw new ToolInputException("since",
                        "ISO-8601 duration has no time units after 'T' (for example PT15M or P1DT2H).");
                }

                continue;
            }

            var start = index;
            while (index < span.Length && char.IsAsciiDigit(span[index]))
                index++;

            if (index == start || index == span.Length)
                throw new ToolInputException("since", MalformedIsoDurationMessage);

            if (!long.TryParse(span[start..index], NumberStyles.None, CultureInfo.InvariantCulture, out var amount))
                throw new ToolInputException("since", OutOfRangeIsoDurationMessage);

            var unit = span[index++];
            if (!inTime)
            {
                switch (unit)
                {
                    case 'Y' or 'M':
                        throw new ToolInputException("since",
                            "ISO-8601 duration cannot use calendar-ambiguous years (Y) or months (M); use weeks (W), days (D), or time units (H, M, S).");
                    case 'W':
                        if (hasDays || index != span.Length)
                        {
                            throw new ToolInputException("since",
                                "Malformed ISO-8601 duration; weeks (W) cannot be combined with other units.");
                        }

                        AddIsoTicks(ref totalTicks, amount, 7 * TimeSpan.TicksPerDay);
                        break;
                    case 'D':
                        if (hasDays)
                            throw new ToolInputException("since", MalformedIsoDurationMessage);

                        hasDays = true;
                        AddIsoTicks(ref totalTicks, amount, TimeSpan.TicksPerDay);
                        break;
                    default:
                        throw new ToolInputException("since", MalformedIsoDurationMessage);
                }
            }
            else
            {
                var (rank, ticksPerUnit) = unit switch
                {
                    'H' => (1, TimeSpan.TicksPerHour),
                    'M' => (2, TimeSpan.TicksPerMinute),
                    'S' => (3, TimeSpan.TicksPerSecond),
                    _ => (0, 0L)
                };
                if (rank == 0) throw new ToolInputException("since", MalformedIsoDurationMessage);
                if (rank <= lastTimeRank)
                {
                    throw new ToolInputException("since",
                        "Malformed ISO-8601 duration; time units must appear in H, M, S order (for example PT1H30M).");
                }

                lastTimeRank = rank;
                AddIsoTicks(ref totalTicks, amount, ticksPerUnit);
            }
        }

        if (totalTicks <= 0)
            throw new ToolInputException("since", "ISO-8601 duration must be greater than zero.");

        duration = TimeSpan.FromTicks(totalTicks);
        return true;
    }

    private static void AddIsoTicks(ref long totalTicks, long amount, long ticksPerUnit)
    {
        if (amount > (TimeSpan.MaxValue.Ticks - totalTicks) / ticksPerUnit)
            throw new ToolInputException("since", OutOfRangeIsoDurationMessage);
        totalTicks += amount * ticksPerUnit;
    }

    internal static ToolWindow BuildWindow(SnapshotHandle snapshot, WindowSpec spec) =>
        BuildWindow(snapshot.Signals, spec.ResolveStart(snapshot.CapturedAt), snapshot.CapturedAt, spec.Service,
            spec.Attributes, spec.SessionIdFilter);

    internal static ToolWindow BuildWindow(IReadOnlyList<SignalWatermarkRow> signals, DateTimeOffset start,
        DateTimeOffset end, string? service, IReadOnlyList<AttributeFilter>? attributes,
        string? sessionIdFilter = null)
    {
        var watermarks = signals.Where(s => service is null || s.ServiceName == service)
            .GroupBy(static s => s.Signal)
            .ToDictionary(static g => g.Key, static g => g.Max(s => s.WatermarkUnixNano), StringComparer.Ordinal);
        return new ToolWindow(start, end, service)
        {
            Watermarks = watermarks,
            Attributes = attributes,
            SessionIdFilter = sessionIdFilter
        };
    }

    internal static string Timestamp(ulong nanos) =>
        ContractJson.FormatTimestamp(NamiTimeConversions.NanosToDateTimeOffset(nanos));
}

internal readonly partial record struct ToolWindow
{
    internal string? SessionIdFilter { get; init; }
    internal bool HasRecordFilters => SessionIdFilter is not null || Attributes is { Count: > 0 };

    internal bool Matches(string? service) => Service is null || Service == service;

    internal bool MatchesAttributes(string? attributesJson, string? resourceJson, string? sessionId = null) =>
        AttributeFilterMatcher.MatchesRecord(Attributes, SessionIdFilter, attributesJson, resourceJson, sessionId);

    internal bool MatchesResource(string? resourceJson) =>
        AttributeFilterMatcher.MatchesResource(Attributes, SessionIdFilter, resourceJson);

    internal bool Contains(ulong nanos, string? signal = null)
    {
        var end = NamiTimeConversions.ToUnixNanoUnsigned(End);
        if (Watermarks is not { } watermarks)
            return nanos >= NamiTimeConversions.ToUnixNanoUnsigned(Start) && nanos < end;
        if (signal is null && watermarks.Count > 0) end = Math.Min(end, watermarks.Values.Max());
        else if (signal is not null && watermarks.TryGetValue(signal, out var watermark))
            end = Math.Min(end, watermark);

        return nanos >= NamiTimeConversions.ToUnixNanoUnsigned(Start) && nanos < end;
    }
}

internal sealed class ToolInputException(string fieldName, string message, IReadOnlyList<string>? allowed = null)
    : Exception(message)
{
    internal string Field => fieldName;
    internal IReadOnlyList<string>? Allowed => allowed;
}

internal sealed class ToolNotFoundException : Exception
{
    /// <summary>No record of the resource is retained in this project.</summary>
    internal ToolNotFoundException(string fieldName, string resourceId)
        : base($"No retained {fieldName} matches {resourceId} in this project.")
    {
        Field = fieldName;
        ResourceId = resourceId;
    }

    /// <summary>
    ///     Records of the resource are retained, but the window's service, session_id or attribute filters excluded
    ///     every one of them: the message names those filters, so the caller drops them instead of concluding the
    ///     resource is gone.
    /// </summary>
    internal ToolNotFoundException(string fieldName, string resourceId, ToolWindow window)
        : base(ExcludedMessage(fieldName, resourceId, window))
    {
        Field = fieldName;
        ResourceId = resourceId;
        Excluded = window.Service is not null || window.SessionIdFilter is not null || window.Attributes is { Count: > 0 };
    }

    /// <summary>The resource is retained and only the call's filters exclude it; the message names them.</summary>
    internal bool Excluded { get; }
    internal string Field { get; }
    internal string ResourceId { get; }

    private static string ExcludedMessage(string fieldName, string resourceId, ToolWindow window)
    {
        var applied = new List<string>(3);
        var arguments = new List<string>(3);
        if (window.Service is { } service)
        {
            applied.Add($"service={service}");
            arguments.Add("service");
        }

        if (window.SessionIdFilter is { } sessionId)
        {
            applied.Add($"session_id={sessionId}");
            arguments.Add("session_id");
        }

        if (window.Attributes is { Count: > 0 })
        {
            applied.Add("the attributes filter");
            arguments.Add("attributes");
        }

        return applied.Count == 0
            ? $"No retained {fieldName} matches {resourceId} in this project."
            : $"No retained {fieldName} matches {resourceId} under {string.Join(" and ", applied)}; retry without {string.Join(" and ", arguments)}.";
    }
}

internal sealed class NamiToolService(INamiStore store)
{
    public async Task<ToolRunResult> InvokeAsync(string name, JsonElement input, string projectId,
        CancellationToken cancellationToken = default)
    {
        string? snapshotId = null;
        try
        {
            if (!ToolDispatcher.TryValidateCall(name, input, out var outputSchema, out var refusal))
                return refusal;
            snapshotId = ToolPaginator.SnapshotId(input);

            if (!ToolDispatcher.TryReadProjectionAndBudget(input, out var fields, out var maxBytes, out refusal))
                return refusal;
            var service = ToolDispatcher.Text(input, "service");
            var sessionIdFilter = ToolDispatcher.ReadSessionIdFilter(input, includeSessionId: name != "sessions_get");
            var attributes = ToolDispatcher.ReadAttributeFilters(input);
            var windowSpec = ToolDispatcher.ParseWindowSpec(
                ToolDispatcher.Text(input, "since") ?? ToolReadInput.SinceDefault, service, attributes, sessionIdFilter);

            AnalyticalQuery query = name switch
            {
                "sources_status" => new SourcesStatusQuery(windowSpec),
                "errors_recent" => new ErrorsRecentQuery(windowSpec, ToolDispatcher.ReadChangedAt(input)),
                "traces_slowest" => new TracesSlowestQuery(windowSpec, ToolDispatcher.Text(input, "operation"),
                    input.TryGetProperty("limit", out var limit)
                        ? ContractJson.ReadInteger(limit)
                        : TracesSlowestInput.LimitDefault),
                "logs_search" => new LogsSearchQuery(windowSpec, ToolDispatcher.Text(input, "query"),
                    LogsSearchTool.MinSeverityNumber(input), LogsSearchTool.WantsStackTraces(fields),
                    LogsSearchTool.WantsAttributes(fields), ToolPaginator.CursorOffset(input),
                    LogsSearchTool.PageCapacity(fields, maxBytes), LogsSearchTool.WantsService(fields)),
                "sessions_search" => new SessionsSearchQuery(windowSpec, ToolDispatcher.Text(input, "agent_name")),
                "sessions_get" => new SessionsGetQuery(windowSpec, ToolDispatcher.RequiredText(input, "session_id")),
                "changes_recent" => new ChangesRecentQuery(windowSpec),
                "traces_get" => new TracesGetQuery(windowSpec, ToolDispatcher.RequiredText(input, "trace_id")),
                "conventions_check" => new NamesSentQuery(windowSpec),
                "instrumentation_status" => new InstrumentationStatusQuery(windowSpec,
                    ToolDispatcher.Text(input, "signal"), ToolDispatcher.Text(input, "scope_prefix")),
                "interfaces_status" => new InterfacesStatusQuery(windowSpec, ToolDispatcher.ReadTexts(input, "names"),
                    ToolDispatcher.ReadTexts(input, "split_by") ?? [], ToolDispatcher.ReadChangedAt(input)),
                _ => throw new InvalidOperationException(
                    $"Tool '{name}' is in Tools but has no case in NamiToolService.InvokeAsync.")
            };

            AnalyticalResult? outcome;
            using (NamiTelemetry.StartPhase("tools/query", name))
            {
                outcome = await store.QueryAnalyticsAsync(projectId, snapshotId, query, cancellationToken)
                    .ConfigureAwait(false);
            }

            ToolRunResult PageResult(SnapshotHandle snapshot, ToolRows rows, ToolWindow window, int? matched = null) =>
                ToolPaginator.Page(name, outputSchema, snapshot.Id, snapshot.Signals, input, rows, fields, maxBytes,
                    window, matched, store.Projects?.GapsFor(projectId));

            ToolRunResult PageWithWindow(SnapshotHandle snapshot, Func<ToolWindow, ToolRows> run)
            {
                var window = ToolDispatcher.BuildWindow(snapshot, windowSpec);
                return PageResult(snapshot, run(window), window);
            }

            using (NamiTelemetry.StartPhase("tools/format", name))
            {
                return outcome switch
                {
                    UnknownServiceResult unknown => ToolDispatcher.UnknownServiceError(unknown.Service,
                        unknown.KnownServices, serviceRequired: name == "instrumentation_status"),
                    InvalidSinceResult invalid => ToolDispatcher.Error("invalid_argument", invalid.Message, invalid.Field),
                    SourcesStatusQueryResult sources => PageWithWindow(sources.Snapshot,
                        window => SourcesStatusTool.RunFromQuery(sources, window)),
                    ErrorsRecentQueryResult errors => PageWithWindow(errors.Snapshot,
                        window => ErrorsRecentTool.RunFromQuery(errors, window)),
                    TracesSlowestQueryResult slowest => PageResult(slowest.Snapshot,
                        TracesSlowestTool.RunFromQuery(slowest, out var matched),
                        ToolDispatcher.BuildWindow(slowest.Snapshot, windowSpec), matched),
                    LogsSearchQueryResult logs => PageWithWindow(logs.Snapshot, _ => LogsSearchTool.RunFromQuery(logs)),
                    SessionsSearchQueryResult sessions => PageWithWindow(sessions.Snapshot,
                        window => SessionsSearchTool.RunFromQuery(sessions, window,
                            ToolDispatcher.Text(input, "agent_name"))),
                    SessionsGetQueryResult session => PageWithWindow(session.Snapshot,
                        window => SessionsGetTool.RunFromQuery(session, window,
                            ToolDispatcher.RequiredText(input, "session_id"))),
                    ChangesRecentQueryResult changes => PageWithWindow(changes.Snapshot,
                        window => ChangesRecentTool.RunFromQuery(changes, window)),
                    TracesGetQueryResult trace => PageWithWindow(trace.Snapshot,
                        window => TracesGetTool.RunFromQuery(trace, window, ToolDispatcher.RequiredText(input, "trace_id"))),
                    NamesSentQueryResult sent => PageWithWindow(sent.Snapshot,
                        window => ConventionsCheckTool.RunFromQuery(sent, window, ConventionsCheckTool.RequestedNames(input))),
                    InstrumentationStatusQueryResult coverage => PageWithWindow(coverage.Snapshot,
                        window => InstrumentationStatusTool.RunFromQuery(coverage, window)),
                    InterfacesStatusQueryResult interfaces => PageWithWindow(interfaces.Snapshot,
                        window => InterfacesStatusTool.RunFromQuery(interfaces, window)),
                    null => throw new InvalidOperationException("Unexpected empty analytical result.")
                };
            }
        }
        catch (SnapshotUnavailableException error)
        {
            return ToolDispatcher.Error("not_found", error.Message, "snapshot_id", resourceId: snapshotId,
                hint: "Omit snapshot_id and cursor to read a new snapshot; a snapshot expires after 30 minutes.");
        }
        catch (Exception error) when (ToolDispatcher.TryMapException(error) is { } mapped)
        {
            return mapped;
        }
    }
}
