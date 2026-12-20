using Google.Protobuf;
using Google.Protobuf.Collections;
using Nami.Collector.Ingestion.Primitives;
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

    /// <summary>Converts with the bounds given; without any, with the defaults of <see cref="IngestLimits" />.</summary>
    public static TraceIngestionBatch ConvertTraceRequest(ExportTraceServiceRequest request, TimeProvider timeProvider,
        IngestLimits? limits) =>
        new Session(limits ?? IngestLimits.Default).ConvertTraces(request, timeProvider);

    public static TraceIngestionBatch ConvertTraceRequest(ExportTraceServiceRequest request, IngestLimits? limits) =>
        ConvertTraceRequest(request, TimeProvider.System, limits);

    public static TraceIngestionBatch ConvertTraceRequest(ExportTraceServiceRequest request) =>
        ConvertTraceRequest(request, TimeProvider.System, limits: null);

    /// <inheritdoc cref="ConvertTraceRequest(ExportTraceServiceRequest, IngestLimits?)" />
    public static LogIngestionBatch ConvertLogs(ExportLogsServiceRequest otlp, TimeProvider timeProvider,
        IngestLimits? limits) =>
        new Session(limits ?? IngestLimits.Default).ConvertLogs(otlp, timeProvider);

    public static LogIngestionBatch ConvertLogs(ExportLogsServiceRequest otlp, TimeProvider timeProvider) =>
        ConvertLogs(otlp, timeProvider, limits: null);

    private static int DefinedOrZero(int value, int maximum, string warning, PartialSuccess partial)
    {
        if (value >= 0 && value <= maximum)
            return value;

        partial.Warn(warning);
        return 0;
    }

    private static string RequireId(ByteString value, int requiredBytes, string field)
    {
        if (value.Length != requiredBytes || value.Span.IndexOfAnyExcept((byte)0) < 0)
        {
            throw new InvalidDataException(
                $"OTLP field '{field}' must be a nonzero {requiredBytes}-byte identifier; got {value.Length}.");
        }

        return Convert.ToHexStringLower(value.Span);
    }

    private static string? RequireIdOrAbsent(ByteString value, int requiredBytes, string field) =>
        value.Length is 0 ? null : RequireId(value, requiredBytes, field);

    private readonly record struct ConvertedResource(
        string ServiceName,
        string? ProjectIdHint,
        NormalizedAttributes Attributes,
        IReadOnlyList<ResourceEntityRefIngestionRecord> EntityRefs,
        string? SchemaUrl,
        uint DroppedAttributesCount);

    private readonly record struct ConvertedScope(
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

        internal void Reject(long count, InvalidDataException error)
        {
            Rejected += count;
            _reasons.Add(error.Message);
        }

        internal void Warn(string warning) => _reasons.Add(warning);
    }

    private sealed partial class Session
    {
        private ulong MaxAllowedTimestamp(ulong receivedTime)
        {
            var skew = (ulong)limits.MaxFutureClockSkewSeconds * 1_000_000_000UL;
            return ulong.MaxValue - receivedTime <= skew ? ulong.MaxValue : receivedTime + skew;
        }

        internal TraceIngestionBatch ConvertTraces(ExportTraceServiceRequest request, TimeProvider timeProvider)
        {
            var spans = new List<SpanIngestionRecord>();
            var partial = new PartialSuccess();
            var maxTimestamp = MaxAllowedTimestamp(TimeConversions.ToUnixNanoUnsigned(timeProvider.GetUtcNow()));

            foreach (var resourceSpan in request.ResourceSpans)
            {
                if (!TryConvertResource(resourceSpan.Resource, resourceSpan.SchemaUrl, out var resource,
                        out var resourceError))
                {
                    partial.Reject(resourceSpan.ScopeSpans.Sum(static scope => scope.Spans.Count), resourceError);
                    continue;
                }

                foreach (var scopeSpans in resourceSpan.ScopeSpans)
                {
                    if (!TryConvertScope(scopeSpans.Scope, scopeSpans.SchemaUrl, out var scope, out var scopeError))
                    {
                        partial.Reject(scopeSpans.Spans.Count, scopeError);
                        continue;
                    }

                    foreach (var span in scopeSpans.Spans)
                    {
                        try
                        {
                            spans.Add(CreateSpanRecord(span, resource, scope, maxTimestamp, partial));
                        }
                        catch (InvalidDataException error)
                        {
                            partial.Reject(1, error);
                        }
                    }
                }
            }

            return new TraceIngestionBatch(spans)
            {
                RejectedSpans = partial.Rejected,
                RejectionMessage = partial.Message
            };
        }

        internal LogIngestionBatch ConvertLogs(ExportLogsServiceRequest otlp, TimeProvider timeProvider)
        {
            var logs = new List<LogIngestionRecord>();
            var partial = new PartialSuccess();
            var ordinal = 0;
            var receivedTime = TimeConversions.ToUnixNanoUnsigned(timeProvider.GetUtcNow());
            var maxTimestamp = MaxAllowedTimestamp(receivedTime);

            foreach (var resourceLogs in otlp.ResourceLogs)
            {
                if (!TryConvertResource(resourceLogs.Resource, resourceLogs.SchemaUrl, out var resource,
                        out var resourceError))
                {
                    var count = resourceLogs.ScopeLogs.Sum(static scope => scope.LogRecords.Count);
                    partial.Reject(count, resourceError);
                    ordinal += count;
                    continue;
                }

                foreach (var scopeLogs in resourceLogs.ScopeLogs)
                {
                    if (!TryConvertScope(scopeLogs.Scope, scopeLogs.SchemaUrl, out var scope, out var scopeError))
                    {
                        partial.Reject(scopeLogs.LogRecords.Count, scopeError);
                        ordinal += scopeLogs.LogRecords.Count;
                        continue;
                    }

                    foreach (var log in scopeLogs.LogRecords)
                    {
                        var requestOrdinal = ordinal++;
                        try
                        {
                            logs.Add(CreateLogRecord(log, resource, scope, requestOrdinal, receivedTime, maxTimestamp,
                                partial));
                        }
                        catch (InvalidDataException error)
                        {
                            partial.Reject(1, error);
                        }
                    }
                }
            }

            return new LogIngestionBatch(logs)
            {
                RejectedLogRecords = partial.Rejected,
                RejectionMessage = partial.Message
            };
        }

        private bool TryConvertResource(ProtoResource? proto, string? schemaUrl,
            out ConvertedResource converted, [NotNullWhen(false)] out InvalidDataException? error)
        {
            try
            {
                var projection = ExtractResourceProjection(proto, out var dropped);
                converted = new ConvertedResource(
                    ExtractServiceName(proto),
                    ExtractProjectIdHint(proto),
                    projection.Attributes,
                    projection.EntityRefs,
                    KeptOrNull(schemaUrl),
                    (proto?.DroppedAttributesCount ?? 0) + dropped);
                error = null;
                return true;
            }
            catch (InvalidDataException failure)
            {
                converted = default;
                error = failure;
                return false;
            }
        }

        private bool TryConvertScope(ProtoInstrumentationScope? proto, string? schemaUrl,
            out ConvertedScope converted, [NotNullWhen(false)] out InvalidDataException? error)
        {
            try
            {
                var attributes = ConvertAttributes(proto?.Attributes ?? [], NewBudget(), counted: true, out var dropped);
                converted = new ConvertedScope(
                    KeptOrNull(proto?.Name),
                    KeptOrNull(proto?.Version),
                    KeptOrNull(schemaUrl),
                    attributes,
                    (proto?.DroppedAttributesCount ?? 0) + dropped);
                error = null;
                return true;
            }
            catch (InvalidDataException failure)
            {
                converted = default;
                error = failure;
                return false;
            }
        }

        private string ExtractServiceName(ProtoResource? resource)
        {
            if (resource is null)
            {
                NamiCollectorMetrics.MissingServiceName();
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

            NamiCollectorMetrics.MissingServiceName();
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
                        attr.Value.ValueCase is not ProtoAnyValue.ValueOneofCase.StringValue ||
                        string.IsNullOrWhiteSpace(attr.Value.StringValue))
                    {
                        continue;
                    }

                    return Kept(attr.Value.StringValue);
                }
            }

            return null;
        }

        private ResourceProjection ExtractResourceProjection(ProtoResource? resource, out uint dropped)
        {
            dropped = 0;
            if (resource is null) return new ResourceProjection(new NormalizedAttributes(), []);

            if (resource.EntityRefs.Count is 0)
            {
                return new ResourceProjection(
                    ConvertAttributes(resource.Attributes, NewBudget(), counted: false, out dropped), []);
            }

            var persistedKeysByWireKey = new Dictionary<string, string>(StringComparer.Ordinal);
            var attrs = ConvertAttributes(resource.Attributes, NewBudget(), counted: false, out dropped,
                keys: persistedKeysByWireKey);
            return new ResourceProjection(attrs, ExtractResourceEntityRefs(resource, persistedKeysByWireKey, attrs));
        }

        private IReadOnlyList<ResourceEntityRefIngestionRecord> ExtractResourceEntityRefs(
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
                    throw new InvalidDataException("OTLP resource entity type must not be empty.");
                if (entityRef.IdKeys.Count is 0)
                    throw new InvalidDataException("OTLP resource entity must contain at least one id_key.");

                var idKeys = NormalizeEntityReferenceKeys(entityRef.IdKeys, persistedKeysByWireKey, "id_key");
                var descriptionKeys = NormalizeEntityReferenceKeys(
                    entityRef.DescriptionKeys,
                    persistedKeysByWireKey,
                    "description_key");
                var value = new ResourceEntityRefIngestionRecord(
                    KeptOrNull(entityRef.SchemaUrl),
                    Kept(entityRef.Type),
                    idKeys,
                    descriptionKeys);
                var identity = GetEntityReferenceIdentity(value, projectedAttributes);
                if (!identities.Add(identity))
                    throw new InvalidDataException("OTLP resource contains a duplicate entity reference.");
                entityRefs.Add((identity, value));
            }

            entityRefs.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Identity, right.Identity));
            return [.. entityRefs.Select(static item => item.Value)];
        }

        private static IReadOnlyList<string> NormalizeEntityReferenceKeys(
            RepeatedField<string> keys,
            IReadOnlyDictionary<string, string> persistedKeysByWireKey,
            string fieldName)
        {
            var normalized = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                if (string.IsNullOrWhiteSpace(key))
                    throw new InvalidDataException($"OTLP resource entity {fieldName} must not be empty.");
                if (!persistedKeysByWireKey.TryGetValue(key, out var persistedKey))
                {
                    throw new InvalidDataException(
                        $"OTLP resource entity {fieldName} does not reference a persisted resource attribute.");
                }

                if (!normalized.Add(persistedKey))
                {
                    throw new InvalidDataException(
                        $"OTLP resource entity contains a duplicate {fieldName}.");
                }
            }

            return [.. normalized.Order(StringComparer.Ordinal)];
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

        private SpanIngestionRecord CreateSpanRecord(ProtoSpan span, ConvertedResource resource, ConvertedScope scope,
            ulong maxTimestamp, PartialSuccess partial)
        {
            if (span.EndTimeUnixNano < span.StartTimeUnixNano ||
                span is { StartTimeUnixNano: 0, EndTimeUnixNano: 0 })
                throw new InvalidDataException("OTLP span requires start and end times with end >= start.");

            if (span.StartTimeUnixNano > maxTimestamp || span.EndTimeUnixNano > maxTimestamp)
            {
                NamiCollectorMetrics.RecordRejected("future_timestamp");
                throw new InvalidDataException("OTLP span timestamp exceeds allowed future clock skew.");
            }

            var budget = NewBudget();
            budget.ChargeStored(
                StoredString(CollectorSemanticAttributeCatalog.ServiceName) + 2 + StoredString(resource.ServiceName));
            var attributes = new NormalizedAttributes
            {
                [CollectorSemanticAttributeCatalog.ServiceName] = OtlpAttributeValue.FromString(resource.ServiceName)
            };
            ConvertAttributes(span.Attributes, budget, counted: true, out var dropped, attributes);
            return new SpanIngestionRecord
            {
                ProjectIdHint = resource.ProjectIdHint,
                SpanId = RequireId(span.SpanId, 8, "span_id"),
                TraceId = RequireId(span.TraceId, 16, "trace_id"),
                ParentSpanId = RequireIdOrAbsent(span.ParentSpanId, 8, "parent_span_id"),
                TraceState = KeptOrNull(span.TraceState),
                Flags = span.Flags,
                DroppedAttributesCount = span.DroppedAttributesCount + dropped,
                DroppedEventsCount = span.DroppedEventsCount,
                DroppedLinksCount = span.DroppedLinksCount,
                Name = Kept(span.Name ?? "unknown"),
                Kind = DefinedOrZero((int)span.Kind, (int)ProtoSpan.Types.SpanKind.Consumer, SpanKindWarning, partial),
                StartTimeUnixNano = span.StartTimeUnixNano,
                EndTimeUnixNano = span.EndTimeUnixNano,
                StatusCode = span.Status is not null
                    ? DefinedOrZero((int)span.Status.Code, (int)ProtoStatusCode.Error, StatusCodeWarning, partial)
                    : null,
                StatusMessage = StatusMessageOf(span.Status),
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
                Events = BuildSpanEvents(span, budget, maxTimestamp),
                Links = BuildSpanLinks(span, budget)
            };
        }

        private List<SpanEventIngest> BuildSpanEvents(ProtoSpan span, OtlpRecordBudget budget, ulong maxTimestamp)
        {
            if (span.Events.Count is 0) return [];

            var events = new List<SpanEventIngest>(span.Events.Count);
            foreach (var e in span.Events)
            {
                if (e.TimeUnixNano > maxTimestamp)
                {
                    NamiCollectorMetrics.RecordRejected("future_timestamp");
                    throw new InvalidDataException("OTLP span event timestamp exceeds allowed future clock skew.");
                }

                var attributes = ConvertAttributes(e.Attributes, budget, counted: true, out var dropped);
                events.Add(new SpanEventIngest(Kept(e.Name ?? ""), e.TimeUnixNano, attributes,
                    e.DroppedAttributesCount + dropped));
            }

            return events;
        }

        private List<SpanLinkIngest> BuildSpanLinks(ProtoSpan span, OtlpRecordBudget budget)
        {
            if (span.Links.Count is 0) return [];

            var links = new List<SpanLinkIngest>(span.Links.Count);
            foreach (var l in span.Links)
            {
                var attributes = ConvertAttributes(l.Attributes, budget, counted: true, out var dropped);
                links.Add(new SpanLinkIngest(
                    RequireId(l.TraceId, 16, "link.trace_id"),
                    RequireId(l.SpanId, 8, "link.span_id"),
                    attributes, KeptOrNull(l.TraceState), l.Flags,
                    l.DroppedAttributesCount + dropped));
            }

            return links;
        }

        private LogIngestionRecord CreateLogRecord(ProtoLogRecord log, ConvertedResource resource, ConvertedScope scope,
            int requestOrdinal, ulong receivedTime, ulong maxTimestamp, PartialSuccess partial)
        {
            if (log.TimeUnixNano > maxTimestamp || log.ObservedTimeUnixNano > maxTimestamp)
            {
                NamiCollectorMetrics.RecordRejected("future_timestamp");
                throw new InvalidDataException("OTLP log timestamp exceeds allowed future clock skew.");
            }

            var budget = NewBudget();
            var beforeBody = budget.Save();
            var body = ConvertValue(log.Body, null, budget, 0);
            var bodyDropped = 0U;
            if (budget.IsExhausted)
            {
                budget.Restore(beforeBody);
                body = OtlpAttributeValue.Empty;
                NamiCollectorMetrics.AttributeDropped();
                bodyDropped = 1;
            }

            budget.BeginValue();
            var attributes = ConvertAttributes(log.Attributes, budget, counted: true, out var dropped);
            dropped += bodyDropped;

            var severityNumber = DefinedOrZero((int)log.SeverityNumber, (int)ProtoSeverityNumber.Fatal4,
                SeverityNumberWarning, partial);

            return new LogIngestionRecord
            {
                ProjectIdHint = resource.ProjectIdHint,
                TraceId = RequireIdOrAbsent(log.TraceId, 16, "trace_id"),
                SpanId = RequireIdOrAbsent(log.SpanId, 8, "span_id"),
                EventName = KeptOrNull(log.EventName),
                Flags = log.Flags,
                DroppedAttributesCount = log.DroppedAttributesCount + dropped,
                TimeOrigin = new LogTimeOrigin
                {
                    ProducerEventTime = log.TimeUnixNano is 0 ? null : log.TimeUnixNano,
                    ProducerObservedTime = log.ObservedTimeUnixNano is 0 ? null : log.ObservedTimeUnixNano,
                    CollectorReceivedTime = receivedTime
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
