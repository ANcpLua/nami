using Google.Protobuf;
using Google.Protobuf.Collections;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using ProtoAnyValue = OpenTelemetry.Proto.Common.V1.AnyValue;
using ProtoInstrumentationScope = OpenTelemetry.Proto.Common.V1.InstrumentationScope;
using ProtoLogRecord = OpenTelemetry.Proto.Logs.V1.LogRecord;
using ProtoResource = OpenTelemetry.Proto.Resource.V1.Resource;
using ProtoSeverityNumber = OpenTelemetry.Proto.Logs.V1.SeverityNumber;
using ProtoSpan = OpenTelemetry.Proto.Trace.V1.Span;
using ProtoStatusCode = OpenTelemetry.Proto.Trace.V1.Status.Types.StatusCode;

namespace Nami.Collector.Ingestion;

internal static partial class OtlpConverter
{
    private const string SpanKindWarning = "OTLP span kind outside 0-5 is recorded as SPAN_KIND_UNSPECIFIED (0).";
    private const string StatusCodeWarning = "OTLP span status code outside 0-2 is recorded as STATUS_CODE_UNSET (0).";
    private const string SeverityNumberWarning =
        "OTLP log severity_number outside 0-24 is recorded as SEVERITY_NUMBER_UNSPECIFIED (0).";

    /// <summary>
    ///     Converts an export received at <paramref name="receivedTimeUnixNano" />, which bounds how far ahead a record may be
    ///     dated (<see cref="IngestLimits.MaxFutureClockSkewSeconds" />) and which every log record keeps. The converter reads
    ///     no clock: the endpoint does, once per request. Without <paramref name="limits" /> it takes the defaults of
    ///     <see cref="IngestLimits" />.
    /// </summary>
    public static TraceIngestionBatch ConvertTraceRequest(ExportTraceServiceRequest request, ulong receivedTimeUnixNano,
        IngestLimits? limits = null) =>
        new Session(limits ?? IngestLimits.Default).ConvertTraces(request, receivedTimeUnixNano);

    /// <inheritdoc cref="ConvertTraceRequest" />
    public static LogIngestionBatch ConvertLogs(ExportLogsServiceRequest otlp, ulong receivedTimeUnixNano,
        IngestLimits? limits = null) =>
        new Session(limits ?? IngestLimits.Default).ConvertLogs(otlp, receivedTimeUnixNano);

    private static int DefinedOrZero(int value, int maximum, string warning, PartialSuccess partial)
    {
        if (value >= 0 && value <= maximum)
            return value;

        partial.Warn(warning);
        return 0;
    }

    private static Rejection? WrongId(ByteString value, int requiredBytes, string field) =>
        value.Length == requiredBytes && value.Span.ContainsAnyExcept((byte)0)
            ? null
            : new Rejection($"OTLP field '{field}' must be a nonzero {requiredBytes}-byte identifier; got {value.Length}.");

    private static Rejection? WrongOptionalId(ByteString value, int requiredBytes, string field) =>
        value.IsEmpty ? null : WrongId(value, requiredBytes, field);

    private static string Hex(ByteString id) => Convert.ToHexStringLower(id.Span);

    private static string? HexOrNull(ByteString id) => id.IsEmpty ? null : Hex(id);

    private sealed record ConvertedResource(
        string ServiceName,
        string? ProjectIdHint,
        NormalizedAttributes Attributes,
        IReadOnlyList<ResourceEntityRefIngestionRecord> EntityRefs,
        string? SchemaUrl,
        uint DroppedAttributesCount);

    private sealed record ConvertedScope(
        string? Name,
        string? Version,
        string? SchemaUrl,
        NormalizedAttributes Attributes,
        uint DroppedAttributesCount);

    private sealed class PartialSuccess
    {
        private readonly SortedSet<string> _reasons = new(StringComparer.Ordinal);

        internal long Rejected { get; private set; }
        internal string? Message => _reasons.Count is 0 ? null : string.Join("; ", _reasons);

        internal void Reject(long count, Rejection rejection)
        {
            Rejected += count;
            _reasons.Add(rejection.Reason);
        }

        internal void Warn(string warning) => _reasons.Add(warning);
    }

    private sealed partial class Session
    {
        private ulong MaxAllowedTimestamp(ulong receivedTimeUnixNano)
        {
            var skew = (ulong)limits.MaxFutureClockSkewSeconds * 1_000_000_000UL;
            return ulong.MaxValue - receivedTimeUnixNano <= skew ? ulong.MaxValue : receivedTimeUnixNano + skew;
        }

        private Rejection AheadOfTheClock(string what)
        {
            _counts.Add(new RejectedRecord("future_timestamp"));
            return new Rejection($"OTLP {what} timestamp exceeds allowed future clock skew.");
        }

        internal TraceIngestionBatch ConvertTraces(ExportTraceServiceRequest request, ulong receivedTimeUnixNano)
        {
            var spans = new List<SpanIngestionRecord>();
            var partial = new PartialSuccess();
            var maxTimestamp = MaxAllowedTimestamp(receivedTimeUnixNano);

            foreach (var resourceSpan in request.ResourceSpans)
            {
                if (!ConvertResource(resourceSpan.Resource, resourceSpan.SchemaUrl).IsKept(out var resource, out var rejection))
                {
                    partial.Reject(resourceSpan.ScopeSpans.Sum(static scope => scope.Spans.Count), rejection);
                    continue;
                }

                foreach (var scopeSpans in resourceSpan.ScopeSpans)
                {
                    if (!ConvertScope(scopeSpans.Scope, scopeSpans.SchemaUrl).IsKept(out var scope, out rejection))
                    {
                        partial.Reject(scopeSpans.Spans.Count, rejection);
                        continue;
                    }

                    foreach (var span in scopeSpans.Spans)
                    {
                        if (CreateSpanRecord(span, resource, scope, maxTimestamp, partial).IsKept(out var record, out rejection))
                            spans.Add(record);
                        else
                            partial.Reject(1, rejection);
                    }
                }
            }

            return new TraceIngestionBatch(spans)
            {
                RejectedSpans = partial.Rejected,
                RejectionMessage = partial.Message,
                Counts = _counts
            };
        }

        internal LogIngestionBatch ConvertLogs(ExportLogsServiceRequest otlp, ulong receivedTimeUnixNano)
        {
            var logs = new List<LogIngestionRecord>();
            var partial = new PartialSuccess();
            var ordinal = 0;
            var maxTimestamp = MaxAllowedTimestamp(receivedTimeUnixNano);

            foreach (var resourceLogs in otlp.ResourceLogs)
            {
                if (!ConvertResource(resourceLogs.Resource, resourceLogs.SchemaUrl).IsKept(out var resource, out var rejection))
                {
                    var count = resourceLogs.ScopeLogs.Sum(static scope => scope.LogRecords.Count);
                    partial.Reject(count, rejection);
                    ordinal += count;
                    continue;
                }

                foreach (var scopeLogs in resourceLogs.ScopeLogs)
                {
                    if (!ConvertScope(scopeLogs.Scope, scopeLogs.SchemaUrl).IsKept(out var scope, out rejection))
                    {
                        partial.Reject(scopeLogs.LogRecords.Count, rejection);
                        ordinal += scopeLogs.LogRecords.Count;
                        continue;
                    }

                    foreach (var log in scopeLogs.LogRecords)
                    {
                        var requestOrdinal = ordinal++;
                        if (CreateLogRecord(log, resource, scope, requestOrdinal, receivedTimeUnixNano, maxTimestamp, partial)
                            .IsKept(out var record, out rejection))
                            logs.Add(record);
                        else
                            partial.Reject(1, rejection);
                    }
                }
            }

            return new LogIngestionBatch(logs)
            {
                RejectedLogRecords = partial.Rejected,
                RejectionMessage = partial.Message,
                Counts = _counts
            };
        }

        private Converted<ConvertedResource> ConvertResource(ProtoResource? proto, string? schemaUrl) =>
            ExtractResourceProjection(proto, out var dropped).IsKept(out var projection, out var rejection)
                ? new ConvertedResource(
                    ExtractServiceName(proto),
                    ExtractProjectIdHint(proto),
                    projection.Attributes,
                    projection.EntityRefs,
                    KeptOrNull(schemaUrl),
                    (proto?.DroppedAttributesCount ?? 0) + dropped)
                : rejection;

        private Converted<ConvertedScope> ConvertScope(ProtoInstrumentationScope? proto, string? schemaUrl) =>
            ConvertAttributes(proto?.Attributes ?? [], NewBudget(), counted: true, out var dropped)
                .IsKept(out var attributes, out var rejection)
                ? new ConvertedScope(
                    KeptOrNull(proto?.Name),
                    KeptOrNull(proto?.Version),
                    KeptOrNull(schemaUrl),
                    attributes,
                    (proto?.DroppedAttributesCount ?? 0) + dropped)
                : rejection;

        private string ExtractServiceName(ProtoResource? resource)
        {
            if (resource is null)
            {
                _counts.Add(new MissingServiceName());
                return "unknown";
            }

            foreach (var attr in resource.Attributes)
            {
                if (attr is not
                    {
                        Key: CollectorSemanticAttributeCatalog.ServiceName,
                        Value.ValueCase: ProtoAnyValue.ValueOneofCase.StringValue
                    })
                    continue;
                if (!string.IsNullOrWhiteSpace(attr.Value.StringValue)) return Kept(attr.Value.StringValue);
                break;
            }

            _counts.Add(new MissingServiceName());
            return "unknown";
        }

        private string? ExtractProjectIdHint(ProtoResource? resource)
        {
            if (resource is null) return null;

            foreach (var key in AttributeKeySets.ProjectIdResourceKeyPrecedence)
            {
                foreach (var attr in resource.Attributes)
                {
                    if (!string.Equals(attr.Key, key, StringComparison.Ordinal) ||
                        attr.Value?.ValueCase is not ProtoAnyValue.ValueOneofCase.StringValue ||
                        string.IsNullOrWhiteSpace(attr.Value.StringValue))
                    {
                        continue;
                    }

                    return Kept(attr.Value.StringValue);
                }
            }

            return null;
        }

        private Converted<ResourceProjection> ExtractResourceProjection(ProtoResource? resource, out uint dropped)
        {
            dropped = 0;
            if (resource is null) return new ResourceProjection(new NormalizedAttributes(), []);

            var persistedKeysByWireKey = resource.EntityRefs.Count is 0
                ? null
                : new Dictionary<string, string>(StringComparer.Ordinal);
            if (!ConvertAttributes(resource.Attributes, NewBudget(), counted: false, out dropped, persistedKeysByWireKey)
                    .IsKept(out var attributes, out var rejection))
                return rejection;
            if (persistedKeysByWireKey is null) return new ResourceProjection(attributes, []);
            return ExtractResourceEntityRefs(resource, persistedKeysByWireKey, attributes)
                .IsKept(out var entityRefs, out rejection)
                ? new ResourceProjection(attributes, entityRefs)
                : rejection;
        }

        private Converted<ResourceEntityRefIngestionRecord[]> ExtractResourceEntityRefs(
            ProtoResource resource,
            IReadOnlyDictionary<string, string> persistedKeysByWireKey,
            NormalizedAttributes projectedAttributes)
        {
            var entityRefs = new List<(string Identity, ResourceEntityRefIngestionRecord Value)>(
                resource.EntityRefs.Count);
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entityRef in resource.EntityRefs)
            {
                if (string.IsNullOrWhiteSpace(entityRef.Type))
                    return new Rejection("OTLP resource entity type must not be empty.");
                if (entityRef.IdKeys.Count is 0)
                    return new Rejection("OTLP resource entity must contain at least one id_key.");
                if (!NormalizeEntityReferenceKeys(entityRef.IdKeys, persistedKeysByWireKey, "id_key")
                        .IsKept(out var idKeys, out var rejection) ||
                    !NormalizeEntityReferenceKeys(entityRef.DescriptionKeys, persistedKeysByWireKey, "description_key")
                        .IsKept(out var descriptionKeys, out rejection))
                    return rejection;

                var value = new ResourceEntityRefIngestionRecord(
                    KeptOrNull(entityRef.SchemaUrl),
                    Kept(entityRef.Type),
                    idKeys,
                    descriptionKeys);
                var identity = GetEntityReferenceIdentity(value, projectedAttributes);
                if (!identities.Add(identity))
                    return new Rejection("OTLP resource contains a duplicate entity reference.");
                entityRefs.Add((identity, value));
            }

            entityRefs.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Identity, right.Identity));
            return entityRefs.Select(static item => item.Value).ToArray();
        }

        private static Converted<string[]> NormalizeEntityReferenceKeys(
            RepeatedField<string> keys,
            IReadOnlyDictionary<string, string> persistedKeysByWireKey,
            string fieldName)
        {
            var normalized = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                if (string.IsNullOrWhiteSpace(key))
                    return new Rejection($"OTLP resource entity {fieldName} must not be empty.");
                if (!persistedKeysByWireKey.TryGetValue(key, out var persistedKey))
                    return new Rejection($"OTLP resource entity {fieldName} does not reference a persisted resource attribute.");
                if (!normalized.Add(persistedKey))
                    return new Rejection($"OTLP resource entity contains a duplicate {fieldName}.");
            }

            return normalized.Order(StringComparer.Ordinal).ToArray();
        }

        private static string GetEntityReferenceIdentity(
            ResourceEntityRefIngestionRecord entityRef,
            NormalizedAttributes resourceAttributes)
        {
            var builder = new StringBuilder();
            builder.AppendSegment(entityRef.Type);
            builder.Append(entityRef.IdKeys.Count.ToString(CultureInfo.InvariantCulture)).Append(':');
            foreach (var key in entityRef.IdKeys)
            {
                builder.AppendSegment(key);
                builder.AppendSegment(resourceAttributes[key].ToStableString());
            }

            return builder.ToString();
        }

        private Converted<SpanIngestionRecord> CreateSpanRecord(ProtoSpan span, ConvertedResource resource,
            ConvertedScope scope, ulong maxTimestamp, PartialSuccess partial)
        {
            if (span.EndTimeUnixNano < span.StartTimeUnixNano ||
                span is { StartTimeUnixNano: 0, EndTimeUnixNano: 0 })
                return new Rejection("OTLP span requires start and end times with end >= start.");
            if (span.StartTimeUnixNano > maxTimestamp || span.EndTimeUnixNano > maxTimestamp)
                return AheadOfTheClock("span");

            var budget = NewBudget();
            budget.ChargeStored(
                StoredString(CollectorSemanticAttributeCatalog.ServiceName) + 2 + StoredString(resource.ServiceName));
            if (!ConvertAttributes(span.Attributes, budget, counted: true, out var dropped)
                    .IsKept(out var attributes, out var rejection))
                return rejection;
            attributes.Values.TryAdd(CollectorSemanticAttributeCatalog.ServiceName,
                OtlpAttributeValue.FromString(resource.ServiceName));
            if ((WrongId(span.SpanId, 8, "span_id") ?? WrongId(span.TraceId, 16, "trace_id") ??
                 WrongOptionalId(span.ParentSpanId, 8, "parent_span_id")) is { } wrongId)
                return wrongId;

            var traceState = KeptOrNull(span.TraceState);
            var name = Kept(span.Name ?? "unknown");
            var kind = DefinedOrZero((int)span.Kind, (int)ProtoSpan.Types.SpanKind.Consumer, SpanKindWarning, partial);
            int? statusCode = span.Status is null
                ? null
                : DefinedOrZero((int)span.Status.Code, (int)ProtoStatusCode.Error, StatusCodeWarning, partial);
            var statusMessage = StatusMessageOf(span.Status);
            if (!BuildSpanEvents(span, budget, maxTimestamp).IsKept(out var events, out rejection) ||
                !BuildSpanLinks(span, budget).IsKept(out var links, out rejection))
                return rejection;

            return new SpanIngestionRecord
            {
                ProjectIdHint = resource.ProjectIdHint,
                SpanId = Hex(span.SpanId),
                TraceId = Hex(span.TraceId),
                ParentSpanId = HexOrNull(span.ParentSpanId),
                TraceState = traceState,
                Flags = span.Flags,
                DroppedAttributesCount = span.DroppedAttributesCount + dropped,
                DroppedEventsCount = span.DroppedEventsCount,
                DroppedLinksCount = span.DroppedLinksCount,
                Name = name,
                Kind = kind,
                StartTimeUnixNano = span.StartTimeUnixNano,
                EndTimeUnixNano = span.EndTimeUnixNano,
                StatusCode = statusCode,
                StatusMessage = statusMessage,
                ServiceName = resource.ServiceName,
                Attributes = attributes,
                ResourceAttributes = resource.Attributes,
                ResourceEntityRefs = resource.EntityRefs,
                SchemaUrl = scope.SchemaUrl ?? resource.SchemaUrl,
                ScopeName = scope.Name,
                ScopeVersion = scope.Version,
                ScopeSchemaUrl = scope.SchemaUrl,
                ScopeAttributes = scope.Attributes,
                ScopeDroppedAttributesCount = scope.DroppedAttributesCount,
                ResourceSchemaUrl = resource.SchemaUrl,
                ResourceDroppedAttributesCount = resource.DroppedAttributesCount,
                Events = events,
                Links = links
            };
        }

        private Converted<List<SpanEventIngest>> BuildSpanEvents(ProtoSpan span, OtlpRecordBudget budget,
            ulong maxTimestamp)
        {
            var events = new List<SpanEventIngest>(span.Events.Count);
            foreach (var e in span.Events)
            {
                if (e.TimeUnixNano > maxTimestamp) return AheadOfTheClock("span event");
                if (!ConvertAttributes(e.Attributes, budget, counted: true, out var dropped)
                        .IsKept(out var attributes, out var rejection))
                    return rejection;
                events.Add(new SpanEventIngest(Kept(e.Name ?? ""), e.TimeUnixNano, attributes,
                    e.DroppedAttributesCount + dropped));
            }

            return events;
        }

        private Converted<List<SpanLinkIngest>> BuildSpanLinks(ProtoSpan span, OtlpRecordBudget budget)
        {
            var links = new List<SpanLinkIngest>(span.Links.Count);
            foreach (var l in span.Links)
            {
                if (!ConvertAttributes(l.Attributes, budget, counted: true, out var dropped)
                        .IsKept(out var attributes, out var rejection))
                    return rejection;
                if ((WrongId(l.TraceId, 16, "link.trace_id") ?? WrongId(l.SpanId, 8, "link.span_id")) is { } wrongId)
                    return wrongId;
                links.Add(new SpanLinkIngest(Hex(l.TraceId), Hex(l.SpanId), attributes, KeptOrNull(l.TraceState), l.Flags,
                    l.DroppedAttributesCount + dropped));
            }

            return links;
        }

        private Converted<LogIngestionRecord> CreateLogRecord(ProtoLogRecord log, ConvertedResource resource,
            ConvertedScope scope, int requestOrdinal, ulong receivedTimeUnixNano, ulong maxTimestamp,
            PartialSuccess partial)
        {
            if (log.TimeUnixNano > maxTimestamp || log.ObservedTimeUnixNano > maxTimestamp) return AheadOfTheClock("log");

            var budget = NewBudget();
            var beforeBody = budget.Save();
            var body = ConvertValue(log.Body, null, budget, 0);
            if (budget.Rejection is { } wrongBody) return wrongBody;
            var bodyDropped = 0U;
            if (budget.IsExhausted)
            {
                budget.Restore(beforeBody);
                body = OtlpAttributeValue.Empty;
                _counts.Add(new DroppedAttribute());
                bodyDropped = 1;
            }

            budget.BeginValue();
            if (!ConvertAttributes(log.Attributes, budget, counted: true, out var dropped)
                    .IsKept(out var attributes, out var rejection))
                return rejection;
            dropped += bodyDropped;

            var severityNumber = DefinedOrZero((int)log.SeverityNumber, (int)ProtoSeverityNumber.Fatal4,
                SeverityNumberWarning, partial);
            if ((WrongOptionalId(log.TraceId, 16, "trace_id") ?? WrongOptionalId(log.SpanId, 8, "span_id")) is { } wrongId)
                return wrongId;

            return new LogIngestionRecord
            {
                ProjectIdHint = resource.ProjectIdHint,
                TraceId = HexOrNull(log.TraceId),
                SpanId = HexOrNull(log.SpanId),
                EventName = KeptOrNull(log.EventName),
                Flags = log.Flags,
                DroppedAttributesCount = log.DroppedAttributesCount + dropped,
                TimeOrigin = new LogTimeOrigin
                {
                    ProducerEventTime = log.TimeUnixNano is 0 ? null : log.TimeUnixNano,
                    ProducerObservedTime = log.ObservedTimeUnixNano is 0 ? null : log.ObservedTimeUnixNano,
                    CollectorReceivedTime = receivedTimeUnixNano
                },
                SeverityNumber = severityNumber,
                SeverityText = Kept(log.SeverityText),
                Body = body,
                ServiceName = resource.ServiceName,
                Attributes = attributes,
                ResourceAttributes = resource.Attributes,
                ResourceEntityRefs = resource.EntityRefs,
                RequestOrdinal = requestOrdinal,
                ScopeName = scope.Name,
                ScopeVersion = scope.Version,
                ScopeSchemaUrl = scope.SchemaUrl,
                ScopeAttributes = scope.Attributes,
                ScopeDroppedAttributesCount = scope.DroppedAttributesCount,
                ResourceSchemaUrl = resource.SchemaUrl,
                ResourceDroppedAttributesCount = resource.DroppedAttributesCount
            };
        }
    }
}
