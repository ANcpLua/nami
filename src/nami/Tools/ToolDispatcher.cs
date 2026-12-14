using System.Text;
using System.Text.Json.Nodes;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Common;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;
using Nami.SemanticConventions;

namespace Nami.Tools;

/// <summary>Pure, deterministic analysis over an immutable project snapshot.</summary>
internal static class ToolDispatcher
{
    // The most recorded services a refusal names; a longer list is left to sources_status.
    private const int MaxServicesNamed = 20;

    internal const int MaxAnswerValueUtf8Bytes = ToolAnswerRedactor.MaxAnswerValueUtf8Bytes;

    private static IReadOnlyList<string> Tools => ContractTypes.Tools;

    public static IReadOnlyList<string> Names => Tools;

    public static string? SnapshotId(JsonElement input) => ToolPaginator.SnapshotId(input);

    /// <summary>The position among all items where the cursor's page starts; 0 without a cursor.</summary>
    public static int CursorOffset(JsonElement input) => ToolPaginator.CursorOffset(input);

    public static ToolRunResult Run(string name, TelemetrySnapshot snapshot, JsonElement input)
    {
        try
        {
            // The immutable snapshot carries the clock; a replay must ignore elapsed wall time.
            if (!TryValidateCall(name, input, out var outputSchema, out var refusal))
                return refusal;
            var end = snapshot.CapturedAt;
            var start = ParseSince(Text(input, "since") ?? ToolReadInput.SinceDefault, end);
            var service = Text(input, "service");
            var attributes = ReadAttributeFilters(input);
            if (service is not null && UnknownService(snapshot, service) is { } unknown) return unknown;
            var window = BuildWindow(snapshot.Signals, start, end, service, attributes);
            if (!TryReadProjectionAndBudget(input, out var fields, out var maxBytes, out refusal))
                return refusal;

            int? matched = null;
            var result = name switch
            {
                "sources_status" => SourcesStatusTool.Run(snapshot, window),
                "errors_recent" => ErrorsRecentTool.Run(snapshot, window),
                "traces_slowest" => TracesSlowestTool.Run(snapshot, window, Text(input, "operation"),
                    input.TryGetProperty("limit", out var limit)
                        ? ContractJson.ReadInteger(limit)
                        : TracesSlowestInput.LimitDefault, out matched),
                "logs_search" => LogsSearchTool.Run(snapshot, window, RequiredText(input, "query")),
                "changes_recent" => ChangesRecentTool.Run(snapshot, window),
                "traces_get" => TracesGetTool.Run(snapshot, window, RequiredText(input, "trace_id")),
                _ => throw new InvalidOperationException($"Tool '{name}' is in Tools but has no case in ToolDispatcher.Run.")
            };
            return ToolPaginator.Page(name, outputSchema, snapshot.Id, snapshot.Signals, input, result, fields,
                maxBytes, window, matched);
        }
        catch (Exception error) when (TryMapException(error) is { } mapped)
        {
            return mapped;
        }
    }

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
            notFound.ResourceId),
        FormatException => Error("invalid_argument", "Malformed cursor or timestamp.", "cursor"),
        OverflowException => Error("invalid_argument", "Timestamp or count is outside its supported range.", "since"),
        ArgumentOutOfRangeException => Error("invalid_argument", "Timestamp is outside its supported range.", "since"),
        // A retained value nested past the JSON readers' depth, stored before ingest bounded nesting, cannot be
        // rendered; the read is refused instead of failing the engine call.
        JsonException => Error("data_unavailable", "A retained record is nested too deeply to render."),
        _ => null
    };

    private static ToolRunResult? UnknownService(TelemetrySnapshot snapshot, string service)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in snapshot.Signals.Select(static string? (s) => s.ServiceName)
                     .Concat(snapshot.Resources.Select(static string? (r) => r.ServiceName))
                     .Concat(snapshot.Spans.Select(static string? (s) => s.ServiceName))
                     .Concat(snapshot.Logs.Select(static string? (l) => l.ServiceName)))
        {
            if (name == service) return null;
            if (name is not null) names.Add(name);
        }

        return UnknownServiceError(service, [.. names]);
    }

    internal static ToolRunResult UnknownServiceError(string service, IReadOnlyList<string> names)
    {
        var message = $"service {service} has sent no telemetry to this project.";
        return names.Count switch
        {
            0 => Error("not_found", message, "service",
                hint: "No service has sent telemetry to this project yet; omit service."),
            <= MaxServicesNamed => Error("not_found", message, "service", names,
                hint: "Use one of the allowed names, or omit service for all services."),
            _ => Error("not_found", message, "service",
                hint: "Call sources_status without service to list the services that have sent telemetry.")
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
            ResourceType = resourceId is null ? null : field == "trace_id" ? "trace" : "snapshot",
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
        value = CredentialRedaction.Redact(value);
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

    internal static IReadOnlyList<AttributeFilter>? ReadAttributeFilters(JsonElement input)
    {
        var sessionId = Text(input, "session_id");
        var hasArray = input.TryGetProperty("attributes", out var array) &&
                       array.ValueKind == JsonValueKind.Array &&
                       array.GetArrayLength() > 0;
        if (sessionId is null && !hasArray)
            return null;

        var list = new List<AttributeFilter>((sessionId is not null ? 1 : 0) + (hasArray ? array.GetArrayLength() : 0));
        var seen = new HashSet<(string Key, string Value)>();
        if (sessionId is not null && seen.Add((CollectorSemanticAttributeCatalog.SessionId, sessionId)))
        {
            RefuseACredential("session_id", CollectorSemanticAttributeCatalog.SessionId, sessionId);
            list.Add(new AttributeFilter
            {
                Key = CollectorSemanticAttributeCatalog.SessionId,
                Value = sessionId
            });
        }

        if (hasArray)
        {
            foreach (var item in array.EnumerateArray())
            {
                var key = RequiredText(item, "key");
                var value = RequiredText(item, "value");
                RefuseACredential("attributes", key, value);
                if (seen.Add((key, value)))
                    list.Add(new AttributeFilter { Key = key, Value = value });
            }
        }

        return list;
    }

    // An answer shows a credential redacted (ToolAnswerRedactor.Project), but a filter is compared with the stored
    // value, which a row stored before the credential stage holds as sent: matched would tell whether a guessed secret
    // is stored there. A filter whose key names a credential or whose value holds one is refused, by the request alone.
    private static void RefuseACredential(string field, string key, string value)
    {
        if (CredentialRedaction.NamesACredential(key) || !ReferenceEquals(CredentialRedaction.Redact(value), value))
            throw new ToolInputException(field, "Answers show credentials redacted, so a filter cannot name or hold one.");
    }

    internal static WindowSpec ParseWindowSpec(string value, string? service,
        IReadOnlyList<AttributeFilter>? attributes = null)
    {
        if (value.StartsWith('-') && value.Length > 2 && double.TryParse(value.AsSpan(1, value.Length - 2),
                NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) &&
            double.IsFinite(amount))
        {
            var duration = value[^1] switch
            {
                's' => TimeSpan.FromSeconds(amount),
                'm' => TimeSpan.FromMinutes(amount),
                'h' => TimeSpan.FromHours(amount),
                'd' => TimeSpan.FromDays(amount),
                _ => throw new ToolInputException("since",
                    "Relative time must use seconds (s), minutes (m), hours (h), or days (d).")
            };
            return new WindowSpec(null, duration, service, attributes);
        }

        if (ContractJson.Validate("Common.Timestamp", ContractJson.ToElement(JsonValue.Create(value))) is not null ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out var absolute))
            throw new ToolInputException("since", "Expected a past RFC 3339 timestamp or relative time such as -15m.");
        return new WindowSpec(absolute, null, service, attributes);
    }

    internal static ToolWindow BuildWindow(SnapshotHandle snapshot, WindowSpec spec) =>
        BuildWindow(snapshot.Signals, spec.ResolveStart(snapshot.CapturedAt), snapshot.CapturedAt, spec.Service,
            spec.Attributes);

    private static ToolWindow BuildWindow(IReadOnlyList<SignalWatermarkRow> signals, DateTimeOffset start,
        DateTimeOffset end, string? service, IReadOnlyList<AttributeFilter>? attributes)
    {
        var watermarks = signals.Where(s => service is null || s.ServiceName == service)
            .GroupBy(static s => s.Signal)
            .ToDictionary(static g => g.Key, static g => g.Max(s => s.WatermarkUnixNano), StringComparer.Ordinal);
        return new ToolWindow(start, end, service) { Watermarks = watermarks, Attributes = attributes };
    }

    internal static string Timestamp(ulong nanos) =>
        ContractJson.FormatTimestamp(NamiTimeConversions.NanosToDateTimeOffset(nanos));

    internal static DateTimeOffset ParseSince(string value, DateTimeOffset now)
    {
        var spec = ParseWindowSpec(value, null);
        if (spec.IsAbsoluteAfter(now))
            throw new ToolInputException("since", "Expected a past RFC 3339 timestamp or relative time such as -15m.");
        return spec.ResolveStart(now);
    }
}

internal readonly partial record struct ToolWindow
{
    internal bool HasAttributeFilters => Attributes is { Count: > 0 };

    internal bool Matches(string? service) => Service is null || Service == service;

    internal bool MatchesAttributes(string? attributesJson, string? resourceJson, string? sessionId = null) =>
        AttributeFilterMatcher.MatchesRecord(Attributes, attributesJson, resourceJson, sessionId);

    internal bool MatchesResource(string? resourceJson) =>
        AttributeFilterMatcher.MatchesResource(Attributes, resourceJson);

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

internal sealed class ToolNotFoundException(string fieldName, string resourceId)
    : Exception($"No retained {fieldName} matches {resourceId} in this project.")
{
    internal string Field => fieldName;
    internal string ResourceId => resourceId;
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
            var attributes = ToolDispatcher.ReadAttributeFilters(input);
            var windowSpec = ToolDispatcher.ParseWindowSpec(
                ToolDispatcher.Text(input, "since") ?? ToolReadInput.SinceDefault, service, attributes);

            AnalyticalQuery query = name switch
            {
                "sources_status" => new SourcesStatusQuery(windowSpec),
                "errors_recent" => new ErrorsRecentQuery(windowSpec),
                "traces_slowest" => new TracesSlowestQuery(windowSpec, ToolDispatcher.Text(input, "operation"),
                    input.TryGetProperty("limit", out var limit)
                        ? ContractJson.ReadInteger(limit)
                        : TracesSlowestInput.LimitDefault),
                // A page item is at least "{}" and a comma, so max_bytes / 3 + 2 hits are more than any page holds.
                "logs_search" => new LogsSearchQuery(windowSpec, ToolDispatcher.RequiredText(input, "query"),
                    ToolPaginator.CursorOffset(input), maxBytes / 3 + 2),
                "changes_recent" => new ChangesRecentQuery(windowSpec),
                "traces_get" => new TracesGetQuery(windowSpec, ToolDispatcher.RequiredText(input, "trace_id")),
                _ => throw new InvalidOperationException(
                    $"Tool '{name}' is in Tools but has no case in NamiToolService.InvokeAsync.")
            };

            var outcome = await store.QueryAnalyticsAsync(projectId, snapshotId, query, cancellationToken)
                .ConfigureAwait(false);

            ToolRunResult PageResult(SnapshotHandle snapshot, ToolRows rows, ToolWindow window, int? matched = null) =>
                ToolPaginator.Page(name, outputSchema, snapshot.Id, snapshot.Signals, input, rows, fields, maxBytes,
                    window, matched);

            ToolRunResult PageWithWindow(SnapshotHandle snapshot, Func<ToolWindow, ToolRows> run)
            {
                var window = ToolDispatcher.BuildWindow(snapshot, windowSpec);
                return PageResult(snapshot, run(window), window);
            }

            return outcome switch
            {
                FrozenSnapshotResult frozen => ToolDispatcher.Run(name, frozen.Snapshot, input),
                UnknownServiceResult unknown => ToolDispatcher.UnknownServiceError(unknown.Service,
                    unknown.KnownServices),
                InvalidSinceResult invalid => ToolDispatcher.Error("invalid_argument", invalid.Message, "since"),
                SourcesStatusQueryResult sources => PageWithWindow(sources.Snapshot,
                    window => SourcesStatusTool.RunFromQuery(sources, window)),
                ErrorsRecentQueryResult errors => PageWithWindow(errors.Snapshot,
                    window => ErrorsRecentTool.RunFromQuery(errors, window)),
                TracesSlowestQueryResult slowest => PageResult(slowest.Snapshot,
                    TracesSlowestTool.RunFromQuery(slowest, out var matched),
                    ToolDispatcher.BuildWindow(slowest.Snapshot, windowSpec), matched),
                LogsSearchQueryResult logs => PageWithWindow(logs.Snapshot, _ => LogsSearchTool.RunFromQuery(logs)),
                ChangesRecentQueryResult changes => PageWithWindow(changes.Snapshot,
                    window => ChangesRecentTool.RunFromQuery(changes, window)),
                TracesGetQueryResult trace => PageWithWindow(trace.Snapshot,
                    window => TracesGetTool.RunFromQuery(trace, window, ToolDispatcher.RequiredText(input, "trace_id"))),
                null => throw new InvalidOperationException("Unexpected empty analytical result.")
            };
        }
        catch (SnapshotUnavailableException error)
        {
            return ToolDispatcher.Error("not_found", error.Message, "snapshot_id", resourceId: snapshotId);
        }
        catch (Exception error) when (ToolDispatcher.TryMapException(error) is { } mapped)
        {
            return mapped;
        }
    }
}
