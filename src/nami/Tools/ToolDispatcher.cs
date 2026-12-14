using System.Text;
using System.Text.Json.Nodes;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Common;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;

namespace Nami.Tools;

/// <summary>Pure, deterministic analysis over an immutable project snapshot.</summary>
internal static class ToolDispatcher
{
    private static IReadOnlyList<string> Tools => ContractTypes.Tools;

    public static IReadOnlyList<string> Names => Tools;

    public static string? SnapshotId(JsonElement input)
    {
        var explicitId = Text(input, "snapshot_id");
        if (Text(input, "cursor") is not { } cursor) return explicitId;
        var parts = DecodeCursor(cursor);
        if (explicitId is not null && explicitId != parts[0])
            throw new ToolInputException("cursor", "Cursor belongs to a different snapshot.");
        return parts[0];
    }

    public static ToolRunResult Run(string name, TelemetrySnapshot snapshot, JsonElement input)
    {
        try
        {
            // The immutable snapshot carries the clock; a replay must ignore elapsed wall time.
            if (!Tools.Contains(name, StringComparer.Ordinal))
                return Error("not_found", "Unknown tool.", "name", Tools);
            var contracts = ContractTypes.Analysis(name);
            if (ContractJson.Validate(contracts.Input, input) is { } issue)
                return InvalidArgument(issue);
            // Relative inputs are interpreted against the captured clock, including after a restart.
            var end = snapshot.CapturedAt;
            var start = ParseSince(Text(input, "since") ?? ToolReadInput.SinceDefault, end);
            var service = Text(input, "service");
            if (service is not null && UnknownService(snapshot, service) is { } unknown) return unknown;
            var watermarks = snapshot.Signals.Where(s => service is null || s.ServiceName == service)
                .GroupBy(static s => s.Signal).ToDictionary(static g => g.Key,
                    static g => g.Max(s => s.WatermarkUnixNano), StringComparer.Ordinal);
            var window = new ToolWindow(start, end, service) { Watermarks = watermarks };
            var maxBytes = input.TryGetProperty("max_bytes", out var budget)
                ? ContractJson.ReadInteger(budget)
                : ToolReadInput.MaxBytesDefault;
            var fields = input.TryGetProperty("fields", out var projection)
                ? projection.EnumerateArray().Select(static f => f.GetString()!).ToArray()
                : [];
            if (fields.Any(static field => field is "profiles" or "baggage"))
            {
                return Error("data_unavailable", "Profiles and baggage are not recorded signals in this collector.",
                    "fields");
            }

            int? matched = null;
            var result = name switch
            {
                "sources_status" => SourcesStatusTool.Run(snapshot, window),
                "errors_recent" => ErrorsRecentTool.Run(snapshot, window),
                "traces_slowest" => TracesSlowestTool.Run(snapshot, window, Text(input, "operation"),
                    input.TryGetProperty("limit", out var limit)
                        ? ContractJson.ReadInteger(limit)
                        : TracesSlowestInput.LimitDefault, out matched),
                "logs_search" => LogsSearchTool.Run(snapshot, window, Text(input, "query")!),
                "changes_recent" => ChangesRecentTool.Run(snapshot, window),
                "traces_get" => TracesGetTool.Run(snapshot, window, Text(input, "trace_id")!),
                _ => throw new InvalidOperationException($"Tool '{name}' is in Tools but has no case in ToolDispatcher.Run.")
            };
            return Page(name, contracts.Output, snapshot.Id, snapshot.Signals, input, result, fields, maxBytes, window,
                matched);
        }
        catch (ToolInputException error)
        {
            return Error("invalid_argument", error.Message, error.Field, error.Allowed);
        }
        catch (ToolNotFoundException error)
        {
            return Error("not_found", error.Message, error.Field, null, error.ResourceId);
        }
        catch (FormatException)
        {
            return Error("invalid_argument", "Malformed cursor or timestamp.", "cursor");
        }
        catch (OverflowException)
        {
            return Error("invalid_argument", "Timestamp or count is outside its supported range.", "since");
        }
        catch (ArgumentOutOfRangeException)
        {
            return Error("invalid_argument", "Timestamp is outside its supported range.", "since");
        }
        catch (JsonException)
        {
            // A retained value nested past the JSON readers' depth, stored before ingest bounded nesting, cannot be
            // rendered; the read is refused instead of failing the engine call.
            return Error("data_unavailable", "A retained record is nested too deeply to render.");
        }
    }

    // The most recorded services a refusal names; a longer list is left to sources_status.
    private const int MaxServicesNamed = 20;

    // A service nothing was sent under would be answered with silent signals by sources_status and with an empty
    // page by every other tool, which reads as "it went quiet" or "nothing happened". It is refused instead, with
    // the names that would have matched.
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

    internal static ToolRunResult InvalidArgument(ContractIssue issue)
    {
        return Error("invalid_argument", issue.Message, issue.Field, issue.Allowed,
            hint: issue.Hint ?? $"Constraint: {issue.Keyword}.");
    }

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
            var current = value["message"]!.GetValue<string>();
            value["message"] = BoundedEcho(current, Math.Max(3, current.Length / 2));
            output = ContractJson.Serialize("Common.ToolError", ContractJson.ToElement(value));
        }

        return new ToolRunResult(output, true);
    }

    private static string BoundedEcho(string value, int encodedByteLimit)
    {
        // A refusal echoes what the caller sent; it passes the credential stage like every other string of an answer.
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

    internal static ToolRunResult Page(string name, string schema, string snapshotId,
        IReadOnlyList<SignalWatermarkRow> snapshotSignals, JsonElement input,
        ToolRows result,
        string[] fields, int maxBytes, ToolWindow window, int? matched = null)
    {
        // A tool with a row limit pages the rows up to its limit and says how many matched before it: the rows the
        // limit left out are matching items that no page returns, so every page of such an answer is truncated.
        var matches = matched ?? result.Items.Count;
        var limited = matches > result.Items.Count;
        foreach (var field in fields)
        {
            if (!result.AllowedFields.Contains(field, StringComparer.Ordinal))
                throw new ToolInputException("fields", "Unknown projected field: " + field, result.AllowedFields);
        }

        var offset = 0;
        var queryHash = QueryHash(input);
        if (Text(input, "cursor") is { } cursor)
        {
            var parts = DecodeCursor(cursor);
            if (parts[0] != snapshotId || parts[1] != name || parts[3] != queryHash ||
                !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out offset) || offset < 0 ||
                offset > (result.Single && result.Items[0]["spans"] is JsonArray traceSpans
                    ? traceSpans.Count
                    : result.Items.Count))
                throw new ToolInputException("cursor", "Cursor does not match this snapshot, tool, or query.");
        }

        var watermarks = result.Signals.Select(signal =>
            snapshotSignals.Where(s => s.Signal == signal && window.Matches(s.ServiceName))
                .Select(static s => s.WatermarkUnixNano).DefaultIfEmpty(0UL).Max()).ToArray();
        var watermark = watermarks.Length == 0 ? 0 : watermarks.Min();
        var freshness = ToolValues.Json(new Freshness
        {
            Watermark = Timestamp(watermark),
            Complete = NamiTimeConversions.ToUnixNanoUnsigned(window.End) <= watermark,
            Examined = result.Examined,
            Matched = matches,
            Returned = 0,
            Truncated = limited
        });
        var envelope = new JsonObject { ["snapshot_id"] = snapshotId, ["freshness"] = freshness };
        var page = new JsonArray();
        if (result.Single)
        {
            var item = Project(result.Items[0], fields);
            envelope[result.Member] = item;
            freshness["returned"] = 1;
            if (item["spans"] is JsonArray spans)
            {
                var source = spans.Select(static node => node?.DeepClone()).ToArray();
                spans.Clear();
                var baseBytes = Encoding.UTF8.GetByteCount(envelope.ToJsonString());
                var estimatedBytes = baseBytes + 160;
                for (var i = offset; i < source.Length; i++)
                {
                    var spanNode = source[i];
                    var itemBytes = spanNode is null ? 4 : Encoding.UTF8.GetByteCount(spanNode.ToJsonString()) + (spans.Count > 0 ? 1 : 0);
                    spans.Add(spanNode);
                    estimatedBytes += itemBytes;
                    var hasMore = i + 1 < source.Length;
                    freshness["truncated"] = hasMore;
                    if (hasMore) envelope["next_cursor"] = EncodeCursor(snapshotId, name, i + 1, queryHash);
                    else envelope.Remove("next_cursor");
                    if (estimatedBytes <= maxBytes) continue;
                    var actualBytes = Encoding.UTF8.GetByteCount(envelope.ToJsonString());
                    if (actualBytes <= maxBytes)
                    {
                        estimatedBytes = actualBytes + 16;
                        continue;
                    }

                    spans.RemoveAt(spans.Count - 1);
                    freshness["truncated"] = true;
                    envelope["next_cursor"] = EncodeCursor(snapshotId, name, i, queryHash);
                    if (spans.Count == 0)
                    {
                        return Error("invalid_argument", "max_bytes cannot fit a span; request fewer fields.", "fields",
                            result.AllowedFields);
                    }

                    break;
                }
            }

            var serialized = ContractJson.ValidateAndSerialize(schema, envelope);
            if (Encoding.UTF8.GetByteCount(serialized.GetRawText()) > maxBytes)
            {
                return Error("invalid_argument", "Projected trace exceeds max_bytes; request fewer fields.", "fields",
                    result.AllowedFields);
            }

            return new ToolRunResult(serialized, false);
        }

        envelope[result.Member] = page;
        var pageBaseBytes = Encoding.UTF8.GetByteCount(envelope.ToJsonString());
        var pageEstimatedBytes = pageBaseBytes + 160;
        for (var i = offset; i < result.Items.Count; i++)
        {
            var projected = Project(result.Items[i], fields);
            var itemBytes = Encoding.UTF8.GetByteCount(projected.ToJsonString()) + (page.Count > 0 ? 1 : 0);
            page.Add((JsonNode)projected);
            pageEstimatedBytes += itemBytes;
            var hasMore = i + 1 < result.Items.Count;
            freshness["returned"] = page.Count;
            freshness["truncated"] = limited || hasMore;
            if (hasMore) envelope["next_cursor"] = EncodeCursor(snapshotId, name, i + 1, queryHash);
            else envelope.Remove("next_cursor");
            if (pageEstimatedBytes <= maxBytes) continue;
            var actualBytes = Encoding.UTF8.GetByteCount(envelope.ToJsonString());
            if (actualBytes <= maxBytes)
            {
                pageEstimatedBytes = actualBytes + 16;
                continue;
            }

            page.RemoveAt(page.Count - 1);
            freshness["returned"] = page.Count;
            freshness["truncated"] = true;
            envelope["next_cursor"] = EncodeCursor(snapshotId, name, i, queryHash);
            break;
        }

        if (page.Count == 0 && offset < result.Items.Count)
        {
            return Error("invalid_argument",
                "max_bytes cannot fit one result item; increase it or project fewer fields.", "max_bytes");
        }

        var output = ContractJson.ValidateAndSerialize(schema, envelope);
        return Encoding.UTF8.GetByteCount(output.GetRawText()) > maxBytes ? Error("invalid_argument", "max_bytes is smaller than the result envelope.", "max_bytes") : new ToolRunResult(output, false);
    }

    // Every item of every tool's answer is built here, on its way into a page, before the page is measured against
    // max_bytes. So this is where an answer passes the credential stage: rows stored before the stage ran at ingest
    // stay as they are (ruled: no migration), and no tool returns a credential out of them.
    private static JsonObject Project(JsonObject item, string[] fields)
    {
        var projected = fields.Length == 0
            ? (item.Parent is null ? item : (JsonObject)item.DeepClone())
            : new JsonObject(item.Where(p => fields.Contains(p.Key, StringComparer.Ordinal))
                .Select(static p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
        RedactCredentials(projected);
        return projected;
    }

    // The same stage as at ingest (CredentialRedaction), over every value of the item, for rows stored before the
    // stage or before one of its rules: each string; bytes that are text holding a credential; and, for an attribute
    // ({"key", "value"}) or a member of a key-value list whose own name is a credential name, the whole value,
    // whatever it is and however deep. In a list the item after a credential flag goes too. A value that changes is
    // replaced in place; an ordinary string costs the stage's scans and no allocation.
    private static void RedactCredentials(JsonNode node)
    {
        switch (node)
        {
            case JsonObject item:
                var named = item["key"] is JsonValue key && key.GetValueKind() == JsonValueKind.String &&
                            CredentialRedaction.NamesACredential(key.GetValue<string>());
                var members = KindOf(item) == "kvlist";
                foreach (var (name, value) in item.ToArray())
                {
                    if (value is null) continue;
                    if (named && name == "value")
                    {
                        if (AsCredential(value) is var replaced && !ReferenceEquals(replaced, value)) item[name] = replaced;
                    }
                    else if (members && name == "values" && value is JsonObject map) RedactMembers(map, false);
                    else if (Redacted(value) is { } text) item[name] = text;
                    else RedactCredentials(value);
                }

                break;
            case JsonArray list:
                var arguments = new CredentialRedaction.ArgumentList();
                for (var index = 0; index < list.Count; index++)
                {
                    if (list[index] is not { } value) continue;
                    var isString = value is JsonValue candidate && candidate.GetValueKind() == JsonValueKind.String;
                    if (arguments.IsCredential(isString ? value.GetValue<string>() : null))
                    {
                        if (AsCredential(value) is var replaced && !ReferenceEquals(replaced, value)) list[index] = replaced;
                    }
                    else if (Redacted(value) is { } text) list[index] = text;
                    else RedactCredentials(value);
                }

                break;
        }
    }

    private static string? KindOf(JsonObject item) =>
        item["kind"] is JsonValue kind && kind.GetValueKind() == JsonValueKind.String ? kind.GetValue<string>() : null;

    // The members of a key-value list: the member's name is a key the sender chose.
    private static void RedactMembers(JsonObject map, bool credential)
    {
        foreach (var (name, value) in map.ToArray())
        {
            var kept = CredentialRedaction.Redact(name);
            JsonNode? redacted = null;
            if (value is not null)
            {
                if (credential || CredentialRedaction.NamesACredential(name)) redacted = AsCredential(value);
                else if (Redacted(value) is { } text) redacted = text;
                else RedactCredentials(value);
            }

            if (ReferenceEquals(kept, name))
            {
                if (redacted is not null && !ReferenceEquals(redacted, value)) map[name] = redacted;
                continue;
            }

            map.Remove(name);
            map[kept] = redacted ?? value;
        }
    }

    // The value under a name that is a credential name, as ingest treats it: a string, a number and bytes become the
    // replacement; a list and a map keep their shape and lose every value in them. Returns the node to store, which
    // is the value itself when it was changed in place or holds nothing to remove.
    private static JsonNode AsCredential(JsonNode value)
    {
        switch (value)
        {
            case JsonValue leaf:
                return leaf.GetValueKind() switch
                {
                    JsonValueKind.String when leaf.GetValue<string>().Length > 0 => JsonValue.Create(CredentialRedaction.Replacement),
                    JsonValueKind.Number => JsonValue.Create(CredentialRedaction.Replacement),
                    _ => value
                };
            case JsonArray list:
                for (var index = 0; index < list.Count; index++)
                {
                    if (list[index] is not { } item) continue;
                    var kept = AsCredential(item);
                    if (!ReferenceEquals(kept, item)) list[index] = kept;
                }

                return value;
            case JsonObject item when KindOf(item) is "int" or "double" or "bytes":
                return JsonValue.Create(CredentialRedaction.Replacement);
            case JsonObject item when KindOf(item) == "kvlist" && item["values"] is JsonObject map:
                RedactMembers(map, true);
                return value;
            case JsonObject item:
                foreach (var (name, member) in item.ToArray())
                {
                    if (member is null || name == "kind") continue;
                    var kept = AsCredential(member);
                    if (!ReferenceEquals(kept, member)) item[name] = kept;
                }

                return value;
            default:
                return value;
        }
    }

    // The longest string an answer carries, in UTF-8 bytes. Ingest keeps up to 256 KiB of a value and an answer is
    // 32 KiB by default, so a longer value is shortened here, in the answer only, and says so.
    internal const int MaxAnswerValueUtf8Bytes = 4096;

    // The string an answer carries for a string node, or null when the node is no string or is carried as stored:
    // through the credential stage, then shortened to what an answer carries, with a marker that names the stored
    // length.
    private static JsonValue? Redacted(JsonNode node)
    {
        // Bytes that are text holding a credential: ingest drops such an attribute; an answer cannot, so the value
        // goes whole.
        if (node is JsonObject bytes && KindOf(bytes) == "bytes" && bytes["base64"] is JsonValue encoded &&
            encoded.GetValueKind() == JsonValueKind.String)
        {
            Span<byte> decoded = new byte[encoded.GetValue<string>().Length];
            return Convert.TryFromBase64String(encoded.GetValue<string>(), decoded, out var length) &&
                   CredentialRedaction.HoldsACredential(decoded[..length])
                ? JsonValue.Create(CredentialRedaction.Replacement)
                : null;
        }

        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String) return null;
        var text = value.GetValue<string>();
        var redacted = CredentialRedaction.Redact(text);
        var shortened = Shortened(redacted);
        return ReferenceEquals(shortened, text) ? null : JsonValue.Create(shortened);
    }

    private static string Shortened(string text)
    {
        if (text.Length <= MaxAnswerValueUtf8Bytes / 3) return text;
        var stored = Encoding.UTF8.GetByteCount(text);
        if (stored <= MaxAnswerValueUtf8Bytes) return text;
        var marker = string.Create(CultureInfo.InvariantCulture, $"...[shortened in this answer: {stored} bytes stored]");
        var budget = MaxAnswerValueUtf8Bytes - marker.Length;
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > budget) break;
            budget -= rune.Utf8SequenceLength;
            length += rune.Utf16SequenceLength;
        }

        return string.Concat(text.AsSpan(0, length), marker);
    }

    private static string QueryHash(JsonElement input)
    {
        var normalized = new JsonObject();
        foreach (var p in input.EnumerateObject().Where(static p => p.Name is not ("cursor" or "snapshot_id"))
                     .OrderBy(static p => p.Name, StringComparer.Ordinal))
            normalized[p.Name] = JsonNode.Parse(p.Value.GetRawText());
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized.ToJsonString())));
    }

    private static string EncodeCursor(string snapshot, string name, int offset, string hash)
    {
        return Convert
            .ToBase64String(Encoding.UTF8.GetBytes(string.Join('|', snapshot, name,
                offset.ToString(CultureInfo.InvariantCulture), hash))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string[] DecodeCursor(string cursor)
    {
        var encoded = cursor.Replace('-', '+').Replace('_', '/');
        var parts = Encoding.UTF8
            .GetString(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='))).Split('|');
        return parts.Length != 4 ? throw new FormatException("Malformed cursor.") : parts;
    }

    internal static string? Text(JsonElement value, string name)
    {
        return value.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    internal static WindowSpec ParseWindowSpec(string value, string? service)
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
            return new WindowSpec(null, duration, service);
        }

        if (ContractJson.Validate("Common.Timestamp", ContractJson.ToElement(JsonValue.Create(value))) is not null ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out var absolute))
            throw new ToolInputException("since", "Expected a past RFC 3339 timestamp or relative time such as -15m.");
        return new WindowSpec(absolute, null, service);
    }

    internal static ToolWindow BuildWindow(SnapshotHandle snapshot, WindowSpec spec)
    {
        var end = snapshot.CapturedAt;
        var start = spec.ResolveStart(end);
        var service = spec.Service;
        var watermarks = snapshot.Signals.Where(s => service is null || s.ServiceName == service)
            .GroupBy(static s => s.Signal).ToDictionary(static g => g.Key,
                static g => g.Max(s => s.WatermarkUnixNano), StringComparer.Ordinal);
        return new ToolWindow(start, end, service) { Watermarks = watermarks };
    }

    internal static string Timestamp(ulong nanos)
    {
        return ContractJson.FormatTimestamp(NamiTimeConversions.NanosToDateTimeOffset(nanos));
    }

    internal static DateTimeOffset ParseSince(string value, DateTimeOffset now)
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
            var relative = now - duration;
            return relative < DateTimeOffset.UnixEpoch ? DateTimeOffset.UnixEpoch : relative;
        }

        if (ContractJson.Validate("Common.Timestamp", ContractJson.ToElement(JsonValue.Create(value))) is not null ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out var absolute) || absolute > now)
            throw new ToolInputException("since", "Expected a past RFC 3339 timestamp or relative time such as -15m.");
        return absolute < DateTimeOffset.UnixEpoch ? DateTimeOffset.UnixEpoch : absolute;
    }
}

internal readonly partial record struct ToolWindow
{
    internal bool Matches(string? service)
    {
        return Service is null || Service == service;
    }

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
            if (!ToolDispatcher.Names.Contains(name, StringComparer.Ordinal))
                return ToolDispatcher.Error("not_found", "Unknown tool.", "name", ToolDispatcher.Names);
            var contracts = ContractTypes.Analysis(name);
            if (ContractJson.Validate(contracts.Input, input) is { } issue)
                return ToolDispatcher.InvalidArgument(issue);
            snapshotId = ToolDispatcher.SnapshotId(input);

            var fields = input.TryGetProperty("fields", out var projection)
                ? projection.EnumerateArray().Select(static f => f.GetString()!).ToArray()
                : [];
            if (fields.Any(static field => field is "profiles" or "baggage"))
            {
                return ToolDispatcher.Error("data_unavailable",
                    "Profiles and baggage are not recorded signals in this collector.", "fields");
            }

            var maxBytes = input.TryGetProperty("max_bytes", out var budget)
                ? ContractJson.ReadInteger(budget)
                : ToolReadInput.MaxBytesDefault;
            var service = ToolDispatcher.Text(input, "service");
            var windowSpec = ToolDispatcher.ParseWindowSpec(
                ToolDispatcher.Text(input, "since") ?? ToolReadInput.SinceDefault, service);

            AnalyticalQuery query = name switch
            {
                "sources_status" => new SourcesStatusQuery(windowSpec),
                "errors_recent" => new ErrorsRecentQuery(windowSpec),
                "traces_slowest" => new TracesSlowestQuery(windowSpec, ToolDispatcher.Text(input, "operation"),
                    input.TryGetProperty("limit", out var limit)
                        ? ContractJson.ReadInteger(limit)
                        : TracesSlowestInput.LimitDefault),
                "logs_search" => new LogsSearchQuery(windowSpec, ToolDispatcher.Text(input, "query")!),
                "changes_recent" => new ChangesRecentQuery(windowSpec),
                "traces_get" => new TracesGetQuery(windowSpec, ToolDispatcher.Text(input, "trace_id")!),
                _ => throw new InvalidOperationException(
                    $"Tool '{name}' is in Tools but has no case in NamiToolService.InvokeAsync.")
            };

            var outcome = await store.QueryAnalyticsAsync(projectId, snapshotId, query, cancellationToken)
                .ConfigureAwait(false);

            switch (outcome)
            {
                case FrozenSnapshotResult frozen:
                    return ToolDispatcher.Run(name, frozen.Snapshot, input);
                case UnknownServiceResult unknown:
                    return ToolDispatcher.UnknownServiceError(unknown.Service, unknown.KnownServices);
                case InvalidSinceResult invalid:
                    return ToolDispatcher.Error("invalid_argument", invalid.Message, "since");
                case SourcesStatusQueryResult sources:
                {
                    var window = ToolDispatcher.BuildWindow(sources.Snapshot, windowSpec);
                    var rows = SourcesStatusTool.RunFromQuery(sources, window);
                    return ToolDispatcher.Page(name, contracts.Output, sources.Snapshot.Id, sources.Snapshot.Signals,
                        input, rows, fields, maxBytes, window);
                }
                case ErrorsRecentQueryResult errors:
                {
                    var window = ToolDispatcher.BuildWindow(errors.Snapshot, windowSpec);
                    var rows = ErrorsRecentTool.RunFromQuery(errors, window);
                    return ToolDispatcher.Page(name, contracts.Output, errors.Snapshot.Id, errors.Snapshot.Signals,
                        input, rows, fields, maxBytes, window);
                }
                case TracesSlowestQueryResult slowest:
                {
                    var window = ToolDispatcher.BuildWindow(slowest.Snapshot, windowSpec);
                    var rows = TracesSlowestTool.RunFromQuery(slowest, out var matched);
                    return ToolDispatcher.Page(name, contracts.Output, slowest.Snapshot.Id, slowest.Snapshot.Signals,
                        input, rows, fields, maxBytes, window, matched);
                }
                case LogsSearchQueryResult logs:
                {
                    var window = ToolDispatcher.BuildWindow(logs.Snapshot, windowSpec);
                    var rows = LogsSearchTool.RunFromQuery(logs, ToolDispatcher.Text(input, "query")!);
                    return ToolDispatcher.Page(name, contracts.Output, logs.Snapshot.Id, logs.Snapshot.Signals,
                        input, rows, fields, maxBytes, window);
                }
                case ChangesRecentQueryResult changes:
                {
                    var window = ToolDispatcher.BuildWindow(changes.Snapshot, windowSpec);
                    var rows = ChangesRecentTool.RunFromQuery(changes, window);
                    return ToolDispatcher.Page(name, contracts.Output, changes.Snapshot.Id, changes.Snapshot.Signals,
                        input, rows, fields, maxBytes, window);
                }
                case TracesGetQueryResult trace:
                {
                    var window = ToolDispatcher.BuildWindow(trace.Snapshot, windowSpec);
                    var rows = TracesGetTool.RunFromQuery(trace, window, ToolDispatcher.Text(input, "trace_id")!);
                    return ToolDispatcher.Page(name, contracts.Output, trace.Snapshot.Id, trace.Snapshot.Signals,
                        input, rows, fields, maxBytes, window);
                }
                default:
                    throw new InvalidOperationException("Unexpected empty analytical result.");
            }
        }
        catch (SnapshotUnavailableException error)
        {
            return ToolDispatcher.Error("not_found", error.Message, "snapshot_id", resourceId: snapshotId);
        }
        catch (ToolInputException error)
        {
            return ToolDispatcher.Error("invalid_argument", error.Message, error.Field, error.Allowed);
        }
        catch (ToolNotFoundException error)
        {
            return ToolDispatcher.Error("not_found", error.Message, error.Field, null, error.ResourceId);
        }
        catch (FormatException)
        {
            return ToolDispatcher.Error("invalid_argument", "Malformed cursor or timestamp.", "cursor");
        }
        catch (OverflowException)
        {
            return ToolDispatcher.Error("invalid_argument", "Timestamp or count is outside its supported range.",
                "since");
        }
        catch (ArgumentOutOfRangeException)
        {
            return ToolDispatcher.Error("invalid_argument", "Timestamp is outside its supported range.", "since");
        }
        catch (JsonException)
        {
            // A retained value nested past the JSON readers' depth, stored before ingest bounded nesting, cannot be
            // rendered; the read is refused instead of failing the engine call.
            return ToolDispatcher.Error("data_unavailable", "A retained record is nested too deeply to render.");
        }
    }
}
