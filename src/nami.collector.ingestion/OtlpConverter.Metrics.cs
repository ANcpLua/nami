using Google.Protobuf.Collections;
using Nami.Collector.Ingestion.Primitives;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using CommonContract = Nami.Collector.Ingestion.Models;
using ProtoExemplar = OpenTelemetry.Proto.Metrics.V1.Exemplar;
using ProtoMetric = OpenTelemetry.Proto.Metrics.V1.Metric;
using ProtoNumberDataPoint = OpenTelemetry.Proto.Metrics.V1.NumberDataPoint;
using ProtoTemporality = OpenTelemetry.Proto.Metrics.V1.AggregationTemporality;

namespace Nami.Collector.Ingestion;

internal static partial class OtlpConverter
{
    /// <inheritdoc cref="ConvertTraceRequest" />
    public static MetricIngestionBatch ConvertMetrics(ExportMetricsServiceRequest request, ulong receivedTimeUnixNano,
        IngestLimits? limits = null) =>
        new Session(limits ?? IngestLimits.Default, receivedTimeUnixNano).ConvertMetrics(request, receivedTimeUnixNano);

    private static long CountMetricPoints(ProtoMetric metric) => metric.DataCase switch
    {
        ProtoMetric.DataOneofCase.Gauge => metric.Gauge.DataPoints.Count,
        ProtoMetric.DataOneofCase.Sum => metric.Sum.DataPoints.Count,
        ProtoMetric.DataOneofCase.Histogram => metric.Histogram.DataPoints.Count,
        ProtoMetric.DataOneofCase.ExponentialHistogram => metric.ExponentialHistogram.DataPoints.Count,
        ProtoMetric.DataOneofCase.Summary => metric.Summary.DataPoints.Count,
        _ => 0
    };

    private static NormalizedContractAttributes ToContractAttributes(NormalizedAttributes attributes,
        IReadOnlyList<AttributeRename>? renames = null)
    {
        var converted = new NormalizedContractAttributes(renames ?? NormalizedAttributes.Collect(attributes), attributes.Count);
        if (attributes.Count is 0) return converted;
        foreach (var pair in attributes)
            converted.Add(new CommonContract.Attribute { Key = pair.Key, Value = pair.Value });
        if (converted.Values.Count > 1)
            converted.Values.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
        return converted;
    }

    private static bool AreFiniteAndAscending(RepeatedField<double> bounds)
    {
        var previous = double.NegativeInfinity;
        foreach (var bound in bounds)
        {
            if (!double.IsFinite(bound) || bound <= previous) return false;
            previous = bound;
        }

        return true;
    }

    private static MetricTemporality ConvertTemporality(ProtoTemporality temporality) => temporality switch
    {
        ProtoTemporality.Delta => MetricTemporality.Delta,
        ProtoTemporality.Cumulative => MetricTemporality.Cumulative,
        _ => MetricTemporality.Unspecified
    };

    private static ulong? NullIfZero(ulong value) => value is 0 ? null : value;

    private sealed partial class Session
    {
        internal MetricIngestionBatch ConvertMetrics(ExportMetricsServiceRequest request, ulong receivedTimeUnixNano)
        {
            var points = new List<MetricPointIngestionRecord>();
            var partial = new PartialSuccess();
            var maxTimestamp = MaxAllowedTimestamp(receivedTimeUnixNano);

            foreach (var resourceMetrics in request.ResourceMetrics)
            {
                if (!ConvertResource(resourceMetrics.Resource, resourceMetrics.SchemaUrl)
                        .IsKept(out var resource, out var rejection) ||
                    !MetricAttributeIdentity(resourceMetrics.Resource?.Attributes ?? [])
                        .IsKept(out var resourceIdentity, out rejection))
                {
                    partial.Reject(resourceMetrics.ScopeMetrics.Sum(static scope => scope.Metrics.Sum(CountMetricPoints)),
                        rejection);
                    continue;
                }

                foreach (var scopeMetrics in resourceMetrics.ScopeMetrics)
                {
                    if (!ConvertScope(scopeMetrics.Scope, scopeMetrics.SchemaUrl).IsKept(out var scope, out rejection) ||
                        !MetricAttributeIdentity(scopeMetrics.Scope?.Attributes ?? [])
                            .IsKept(out var scopeIdentity, out rejection))
                    {
                        partial.Reject(scopeMetrics.Metrics.Sum(CountMetricPoints), rejection);
                        continue;
                    }

                    foreach (var metric in scopeMetrics.Metrics)
                    {
                        if (ConvertMetric(metric, resource, resourceIdentity, scope, scopeIdentity, maxTimestamp, points, partial)
                            is { } wholeMetric)
                            partial.Reject(CountMetricPoints(metric), wholeMetric);
                    }
                }
            }

            return new MetricIngestionBatch(points, partial.Rejected, partial.Message) { Counts = _counts };
        }

        /// <summary>Adds the points of a metric, or says why none of them is kept.</summary>
        private Rejection? ConvertMetric(ProtoMetric metric, ConvertedResource resource, string resourceIdentity,
            ConvertedScope scope, string scopeIdentity, ulong maxTimestamp, List<MetricPointIngestionRecord> points,
            PartialSuccess partial)
        {
            if (string.IsNullOrWhiteSpace(metric.Name)) return new Rejection("OTLP metric name must not be empty.");
            var (name, unit, description) = (Kept(metric.Name), KeptOrNull(metric.Unit), KeptOrNull(metric.Description));
            if (!ConvertAttributes(metric.Metadata, NewBudget(), counted: false, out _)
                    .IsKept(out var metadata, out var rejection))
                return rejection;

            var stream = new MetricStreamMetadata(
                resource.ProjectIdHint,
                name,
                unit,
                description,
                resource.ServiceName,
                scope.SchemaUrl ?? resource.SchemaUrl,
                resource.Attributes,
                resource.EntityRefs,
                resource.SchemaUrl,
                resource.DroppedAttributesCount,
                scope.Name,
                scope.Version,
                scope.SchemaUrl,
                scope.Attributes,
                scope.DroppedAttributesCount,
                ToContractAttributes(metadata),
                resourceIdentity,
                scopeIdentity);
            switch (metric.DataCase)
            {
                case ProtoMetric.DataOneofCase.Gauge:
                    foreach (var point in metric.Gauge.DataPoints)
                        AddPoint(CreateGaugePoint(stream, point), maxTimestamp, points, partial);
                    return null;
                case ProtoMetric.DataOneofCase.Sum:
                    var sumTemporality = ConvertTemporality(metric.Sum.AggregationTemporality);
                    var isMonotonic = metric.Sum.IsMonotonic;
                    foreach (var point in metric.Sum.DataPoints)
                        AddPoint(CreateSumPoint(stream, point, sumTemporality, isMonotonic), maxTimestamp, points, partial);
                    return null;
                case ProtoMetric.DataOneofCase.Histogram:
                    var histTemporality = ConvertTemporality(metric.Histogram.AggregationTemporality);
                    foreach (var point in metric.Histogram.DataPoints)
                        AddPoint(CreateHistogramPoint(stream, point, histTemporality), maxTimestamp, points, partial);
                    return null;
                case ProtoMetric.DataOneofCase.ExponentialHistogram:
                    var expTemporality = ConvertTemporality(metric.ExponentialHistogram.AggregationTemporality);
                    foreach (var point in metric.ExponentialHistogram.DataPoints)
                        AddPoint(CreateExponentialHistogramPoint(stream, point, expTemporality), maxTimestamp, points, partial);
                    return null;
                case ProtoMetric.DataOneofCase.Summary:
                    foreach (var point in metric.Summary.DataPoints)
                        AddPoint(CreateSummaryPoint(stream, point), maxTimestamp, points, partial);
                    return null;
                case ProtoMetric.DataOneofCase.None:
                default:
                    return new Rejection("An OTLP metric carries an unknown data point set.");
            }
        }

        private void AddPoint(Converted<MetricPointIngestionRecord> converted, ulong maxTimestamp,
            List<MetricPointIngestionRecord> points, PartialSuccess partial)
        {
            if (!converted.IsKept(out var record, out var pointRejection)) partial.Reject(1, pointRejection);
            else if (WrongTime(record, maxTimestamp) is { } wrongTime) partial.Reject(1, wrongTime);
            else points.Add(record);
        }

        private Rejection? WrongTime(MetricPointIngestionRecord point, ulong maxTimestamp)
        {
            if (point.TimeUnixNano is 0)
                return new Rejection("An OTLP metric data point requires a nonzero time_unix_nano.");
            if (point.StartTimeUnixNano > point.TimeUnixNano)
                return new Rejection("OTLP metric start_time_unix_nano must not exceed time_unix_nano.");
            var latest = point.TimeUnixNano;
            foreach (var exemplar in point.Exemplars) latest = Math.Max(latest, exemplar.TimeUnixNano);
            return latest > maxTimestamp ? AheadOfTheClock("metric") : null;
        }

        private Converted<MetricPointIngestionRecord> CreateGaugePoint(MetricStreamMetadata stream,
            ProtoNumberDataPoint point) =>
            CreateRecord(stream, point.Attributes,
                new CommonContract.GaugeMetric { Data = ToNumberData(point) },
                point.TimeUnixNano, point.StartTimeUnixNano, point.Flags, point.Exemplars);

        private Converted<MetricPointIngestionRecord> CreateSumPoint(MetricStreamMetadata stream,
            ProtoNumberDataPoint point, MetricTemporality temporality, bool monotonic) =>
            CreateRecord(stream, point.Attributes,
                new CommonContract.SumMetric
                {
                    Data = ToNumberData(point),
                    Temporality = temporality,
                    IsMonotonic = monotonic
                },
                point.TimeUnixNano, point.StartTimeUnixNano, point.Flags, point.Exemplars);

        private Converted<MetricPointIngestionRecord> CreateHistogramPoint(MetricStreamMetadata stream,
            HistogramDataPoint point, MetricTemporality temporality)
        {
            if (point.BucketCounts.Count is not 0 && point.ExplicitBounds.Count + 1 != point.BucketCounts.Count)
                return new Rejection("An OTLP histogram must carry one more count than explicit bound.");
            if (!AreFiniteAndAscending(point.ExplicitBounds))
                return new Rejection("OTLP histogram explicit bounds must be finite and strictly ascending.");
            return CreateRecord(stream, point.Attributes,
                new CommonContract.HistogramMetric
                {
                    Temporality = temporality,
                    Data = new CommonContract.MetricHistogramPointData
                    {
                        Count = point.Count,
                        Sum = point.HasSum ? point.Sum : null,
                        Min = point.HasMin ? point.Min : null,
                        Max = point.HasMax ? point.Max : null,
                        ExplicitBounds = point.ExplicitBounds.ToArray(),
                        BucketCounts = point.BucketCounts.ToArray()
                    }
                },
                point.TimeUnixNano, point.StartTimeUnixNano, point.Flags, point.Exemplars);
        }

        private Converted<MetricPointIngestionRecord> CreateExponentialHistogramPoint(MetricStreamMetadata stream,
            ExponentialHistogramDataPoint point, MetricTemporality temporality) =>
            CreateRecord(stream, point.Attributes,
                new CommonContract.ExponentialHistogramMetric
                {
                    Temporality = temporality,
                    Data = new CommonContract.MetricExponentialHistogramPointData
                    {
                        Count = point.Count,
                        Sum = point.HasSum ? point.Sum : null,
                        Min = point.HasMin ? point.Min : null,
                        Max = point.HasMax ? point.Max : null,
                        Scale = point.Scale,
                        ZeroCount = point.ZeroCount,
                        ZeroThreshold = point.ZeroThreshold,
                        Positive = point.Positive is null
                            ? null
                            : new CommonContract.MetricExponentialBuckets
                            {
                                Offset = point.Positive.Offset,
                                BucketCounts = point.Positive.BucketCounts.ToArray()
                            },
                        Negative = point.Negative is null
                            ? null
                            : new CommonContract.MetricExponentialBuckets
                            {
                                Offset = point.Negative.Offset,
                                BucketCounts = point.Negative.BucketCounts.ToArray()
                            }
                    }
                },
                point.TimeUnixNano, point.StartTimeUnixNano, point.Flags, point.Exemplars);

        private Converted<MetricPointIngestionRecord> CreateSummaryPoint(MetricStreamMetadata stream,
            SummaryDataPoint point)
        {
            var quantileCount = point.QuantileValues.Count;
            var quantiles = quantileCount is 0 ? [] : new CommonContract.MetricQuantileValue[quantileCount];
            for (var i = 0; i < quantileCount; i++)
            {
                var value = point.QuantileValues[i];
                quantiles[i] = new CommonContract.MetricQuantileValue
                {
                    Quantile = value.Quantile,
                    Value = value.Value
                };
            }

            return CreateRecord(stream, point.Attributes,
                new CommonContract.SummaryMetric
                {
                    Data = new CommonContract.MetricSummaryPointData
                    {
                        Count = point.Count,
                        Sum = point.Sum,
                        QuantileValues = quantiles
                    }
                },
                point.TimeUnixNano, point.StartTimeUnixNano, point.Flags, []);
        }

        private static CommonContract.MetricNumberPointData ToNumberData(ProtoNumberDataPoint point) => new()
        {
            Value = point.ValueCase switch
            {
                ProtoNumberDataPoint.ValueOneofCase.AsInt =>
                    new CommonContract.AttributeIntValue { Value = point.AsInt },
                ProtoNumberDataPoint.ValueOneofCase.AsDouble =>
                    new CommonContract.AttributeDoubleValue { Value = point.AsDouble },
                _ => null
            }
        };

        private Converted<NormalizedMetricExemplars> ConvertExemplars(IEnumerable<ProtoExemplar> exemplars)
        {
            var converted = new NormalizedMetricExemplars();
            var budget = NewBudget();
            foreach (var exemplar in exemplars)
            {
                if (!ConvertAttributes(exemplar.FilteredAttributes, budget, counted: false, out _)
                        .IsKept(out var attributes, out var rejection))
                    return rejection;
                CommonContract.MetricNumberValue? value = exemplar.ValueCase switch
                {
                    ProtoExemplar.ValueOneofCase.AsInt =>
                        new CommonContract.AttributeIntValue { Value = exemplar.AsInt },
                    ProtoExemplar.ValueOneofCase.AsDouble =>
                        new CommonContract.AttributeDoubleValue { Value = exemplar.AsDouble },
                    _ => null
                };
                if (value is null) return new Rejection("OTLP metric exemplars require a numeric value.");
                if ((WrongOptionalId(exemplar.TraceId, 16, "exemplar.trace_id") ??
                     WrongOptionalId(exemplar.SpanId, 8, "exemplar.span_id")) is { } wrongId)
                    return wrongId;

                var renames = NormalizedAttributes.Collect(attributes);
                if (renames.Count > 0) converted.Renames.AddRange(renames);
                converted.Add(new CommonContract.MetricExemplar
                {
                    TimeUnixNano = exemplar.TimeUnixNano,
                    Value = value,
                    FilteredAttributes = ToContractAttributes(attributes, renames),
                    TraceId = HexOrNull(exemplar.TraceId),
                    SpanId = HexOrNull(exemplar.SpanId)
                });
            }

            return converted;
        }

        private Converted<MetricPointIngestionRecord> CreateRecord(MetricStreamMetadata stream,
            RepeatedField<KeyValue> attributes, CommonContract.MetricShape shape,
            ulong timeUnixNano, ulong startTimeUnixNano, uint flags, IEnumerable<ProtoExemplar> exemplars)
        {
            if (!ConvertExemplars(exemplars).IsKept(out var keptExemplars, out var rejection) ||
                !ConvertAttributes(attributes, NewBudget(), counted: false, out _)
                    .IsKept(out var keptAttributes, out rejection) ||
                !MetricAttributeIdentity(attributes).IsKept(out var identity, out rejection))
                return rejection;

            return new MetricPointIngestionRecord
            {
                ProjectIdHint = stream.ProjectIdHint,
                MetricName = stream.MetricName,
                Shape = shape,
                Unit = stream.Unit,
                Description = stream.Description,
                ServiceName = stream.ServiceName,
                SchemaUrl = stream.SchemaUrl,
                ResourceSchemaUrl = stream.ResourceSchemaUrl,
                ResourceDroppedAttributesCount = stream.ResourceDroppedAttributesCount,
                ScopeName = stream.ScopeName,
                ScopeVersion = stream.ScopeVersion,
                ScopeSchemaUrl = stream.ScopeSchemaUrl,
                ScopeAttributes = stream.ScopeAttributes,
                ScopeDroppedAttributesCount = stream.ScopeDroppedAttributesCount,
                Attributes = keptAttributes,
                ResourceAttributes = stream.ResourceAttributes,
                ResourceEntityRefs = stream.ResourceEntityRefs,
                ResourceIdentity = stream.ResourceIdentity,
                ScopeIdentity = stream.ScopeIdentity,
                AttributesIdentity = identity,
                InstrumentMetadata = stream.InstrumentMetadata,
                TimeUnixNano = timeUnixNano,
                StartTimeUnixNano = NullIfZero(startTimeUnixNano),
                Flags = flags,
                Exemplars = keptExemplars
            };
        }
    }
}
