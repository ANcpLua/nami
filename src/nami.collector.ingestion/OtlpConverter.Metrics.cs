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
    /// <inheritdoc cref="ConvertTraceRequest(OpenTelemetry.Proto.Collector.Trace.V1.ExportTraceServiceRequest, TimeProvider, IngestLimits?)" />
    public static MetricIngestionBatch ConvertMetrics(ExportMetricsServiceRequest request, TimeProvider timeProvider,
        IngestLimits? limits) =>
        new Session(limits ?? IngestLimits.Default).ConvertMetrics(request, timeProvider);

    public static MetricIngestionBatch ConvertMetrics(ExportMetricsServiceRequest request, IngestLimits? limits) =>
        ConvertMetrics(request, TimeProvider.System, limits);

    public static MetricIngestionBatch ConvertMetrics(ExportMetricsServiceRequest request) =>
        ConvertMetrics(request, TimeProvider.System, limits: null);

    private static long CountMetricPoints(ProtoMetric metric) => metric.DataCase switch
    {
        ProtoMetric.DataOneofCase.Gauge => metric.Gauge.DataPoints.Count,
        ProtoMetric.DataOneofCase.Sum => metric.Sum.DataPoints.Count,
        ProtoMetric.DataOneofCase.Histogram => metric.Histogram.DataPoints.Count,
        ProtoMetric.DataOneofCase.ExponentialHistogram => metric.ExponentialHistogram.DataPoints.Count,
        ProtoMetric.DataOneofCase.Summary => metric.Summary.DataPoints.Count,
        _ => 0
    };

    private static NormalizedContractAttributes ToContractAttributes(NormalizedAttributes attributes)
    {
        var converted = new NormalizedContractAttributes(NormalizedAttributes.Collect([attributes]));
        foreach (var pair in attributes.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            converted.Add(new CommonContract.Attribute { Key = pair.Key, Value = pair.Value });
        return converted;
    }

    private static void ValidateAscendingBounds(RepeatedField<double> bounds)
    {
        var previous = double.NegativeInfinity;
        foreach (var bound in bounds)
        {
            if (!double.IsFinite(bound) || bound <= previous)
            {
                throw new InvalidDataException(
                    "OTLP histogram explicit bounds must be finite and strictly ascending.");
            }

            previous = bound;
        }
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
        internal MetricIngestionBatch ConvertMetrics(ExportMetricsServiceRequest request, TimeProvider timeProvider)
        {
            var points = new List<MetricPointIngestionRecord>();
            var partial = new PartialSuccess();
            var maxTimestamp = MaxAllowedTimestamp(TimeConversions.ToUnixNanoUnsigned(timeProvider.GetUtcNow()));

            foreach (var resourceMetrics in request.ResourceMetrics)
            {
                if (!TryConvertMetricResource(resourceMetrics.Resource, resourceMetrics.SchemaUrl, out var resource,
                        out var resourceIdentity, out var resourceError))
                {
                    partial.Reject(resourceMetrics.ScopeMetrics.Sum(static scope => scope.Metrics.Sum(CountMetricPoints)),
                        resourceError);
                    continue;
                }

                foreach (var scopeMetrics in resourceMetrics.ScopeMetrics)
                {
                    if (!TryConvertMetricScope(scopeMetrics.Scope, scopeMetrics.SchemaUrl, out var scope,
                            out var scopeIdentity, out var scopeError))
                    {
                        partial.Reject(scopeMetrics.Metrics.Sum(CountMetricPoints), scopeError);
                        continue;
                    }

                    foreach (var metric in scopeMetrics.Metrics)
                    {
                        MetricStreamMetadata stream;
                        try
                        {
                            if (string.IsNullOrWhiteSpace(metric.Name))
                                throw new InvalidDataException("OTLP metric name must not be empty.");
                            stream = new MetricStreamMetadata(
                                resource.ProjectIdHint,
                                Kept(metric.Name),
                                KeptOrNull(metric.Unit),
                                KeptOrNull(metric.Description),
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
                                ToContractAttributes(ConvertAttributes(metric.Metadata, NewBudget(), counted: false,
                                    out _)),
                                resourceIdentity,
                                scopeIdentity);
                        }
                        catch (InvalidDataException error)
                        {
                            partial.Reject(CountMetricPoints(metric), error);
                            continue;
                        }

                        ConvertMetricPoints(metric, stream, maxTimestamp, points, partial);
                    }
                }
            }

            return new MetricIngestionBatch(points, partial.Rejected, partial.Message);
        }

        private bool TryConvertMetricResource(OpenTelemetry.Proto.Resource.V1.Resource? proto, string? schemaUrl,
            out ConvertedResource resource, out string identity, [NotNullWhen(false)] out InvalidDataException? error)
        {
            if (!TryConvertResource(proto, schemaUrl, out resource, out error))
            {
                identity = string.Empty;
                return false;
            }

            try
            {
                identity = MetricAttributeIdentity(proto?.Attributes ?? []);
                return true;
            }
            catch (InvalidDataException failure)
            {
                resource = default;
                identity = string.Empty;
                error = failure;
                return false;
            }
        }

        private bool TryConvertMetricScope(InstrumentationScope? proto, string? schemaUrl,
            out ConvertedScope scope, out string identity, [NotNullWhen(false)] out InvalidDataException? error)
        {
            if (!TryConvertScope(proto, schemaUrl, out scope, out error))
            {
                identity = string.Empty;
                return false;
            }

            try
            {
                identity = MetricAttributeIdentity(proto?.Attributes ?? []);
                return true;
            }
            catch (InvalidDataException failure)
            {
                scope = default;
                identity = string.Empty;
                error = failure;
                return false;
            }
        }

        private void ConvertMetricPoints(ProtoMetric metric, MetricStreamMetadata stream,
            ulong maxTimestamp, List<MetricPointIngestionRecord> points, PartialSuccess partial)
        {
            switch (metric.DataCase)
            {
                case ProtoMetric.DataOneofCase.Gauge:
                    AddPoints(metric.Gauge.DataPoints, point => CreateGaugePoint(stream, point));
                    break;
                case ProtoMetric.DataOneofCase.Sum:
                    var sumTemporality = ConvertTemporality(metric.Sum.AggregationTemporality);
                    AddPoints(metric.Sum.DataPoints,
                        point => CreateSumPoint(stream, point, sumTemporality, metric.Sum.IsMonotonic));
                    break;
                case ProtoMetric.DataOneofCase.Histogram:
                    var histTemporality = ConvertTemporality(metric.Histogram.AggregationTemporality);
                    AddPoints(metric.Histogram.DataPoints,
                        point => CreateHistogramPoint(stream, point, histTemporality));
                    break;
                case ProtoMetric.DataOneofCase.ExponentialHistogram:
                    var expTemporality = ConvertTemporality(metric.ExponentialHistogram.AggregationTemporality);
                    AddPoints(metric.ExponentialHistogram.DataPoints,
                        point => CreateExponentialHistogramPoint(stream, point, expTemporality));
                    break;
                case ProtoMetric.DataOneofCase.Summary:
                    AddPoints(metric.Summary.DataPoints, point => CreateSummaryPoint(stream, point));
                    break;
                case ProtoMetric.DataOneofCase.None:
                default:
                    partial.Reject(CountMetricPoints(metric),
                        new InvalidDataException("An OTLP metric carries an unknown data point set."));
                    break;
            }

            return;

            void AddPoints<T>(IEnumerable<T> source, Func<T, MetricPointIngestionRecord> convert)
            {
                foreach (var point in source)
                {
                    try
                    {
                        var record = convert(point);
                        if (record.TimeUnixNano is 0)
                        {
                            throw new InvalidDataException(
                                "An OTLP metric data point requires a nonzero time_unix_nano.");
                        }

                        if (record.StartTimeUnixNano is { } start && start > record.TimeUnixNano)
                        {
                            throw new InvalidDataException(
                                "OTLP metric start_time_unix_nano must not exceed time_unix_nano.");
                        }

                        if (record.TimeUnixNano > maxTimestamp ||
                            (record.StartTimeUnixNano is { } s && s > maxTimestamp) ||
                            record.Exemplars.Any(ex => ex.TimeUnixNano > maxTimestamp))
                        {
                            NamiCollectorMetrics.RecordRejected("future_timestamp");
                            throw new InvalidDataException(
                                "OTLP metric timestamp exceeds allowed future clock skew.");
                        }

                        points.Add(record);
                    }
                    catch (InvalidDataException error)
                    {
                        partial.Reject(1, error);
                    }
                }
            }
        }

        private MetricPointIngestionRecord CreateGaugePoint(MetricStreamMetadata stream, ProtoNumberDataPoint point) =>
            CreateRecord(stream, point.Attributes,
                new CommonContract.GaugeMetric { Data = ToNumberData(point) },
                point.TimeUnixNano, point.StartTimeUnixNano, point.Flags, ConvertExemplars(point.Exemplars));

        private MetricPointIngestionRecord CreateSumPoint(MetricStreamMetadata stream, ProtoNumberDataPoint point,
            MetricTemporality temporality, bool monotonic) =>
            CreateRecord(stream, point.Attributes,
                new CommonContract.SumMetric
                {
                    Data = ToNumberData(point),
                    Temporality = temporality,
                    IsMonotonic = monotonic
                },
                point.TimeUnixNano, point.StartTimeUnixNano, point.Flags, ConvertExemplars(point.Exemplars));

        private MetricPointIngestionRecord CreateHistogramPoint(MetricStreamMetadata stream,
            HistogramDataPoint point, MetricTemporality temporality)
        {
            if (point.BucketCounts.Count is not 0 && point.ExplicitBounds.Count + 1 != point.BucketCounts.Count)
            {
                throw new InvalidDataException(
                    "An OTLP histogram must carry one more count than explicit bound.");
            }

            ValidateAscendingBounds(point.ExplicitBounds);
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
                point.TimeUnixNano, point.StartTimeUnixNano, point.Flags, ConvertExemplars(point.Exemplars));
        }

        private MetricPointIngestionRecord CreateExponentialHistogramPoint(MetricStreamMetadata stream,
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
                point.TimeUnixNano, point.StartTimeUnixNano, point.Flags, ConvertExemplars(point.Exemplars));

        private MetricPointIngestionRecord CreateSummaryPoint(MetricStreamMetadata stream, SummaryDataPoint point) =>
            CreateRecord(stream, point.Attributes,
                new CommonContract.SummaryMetric
                {
                    Data = new CommonContract.MetricSummaryPointData
                    {
                        Count = point.Count,
                        Sum = point.Sum,
                        QuantileValues = point.QuantileValues.Select(static value =>
                            new CommonContract.MetricQuantileValue
                            {
                                Quantile = value.Quantile,
                                Value = value.Value
                            }).ToArray()
                    }
                },
                point.TimeUnixNano, point.StartTimeUnixNano, point.Flags, exemplars: null);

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

        private NormalizedMetricExemplars ConvertExemplars(IEnumerable<ProtoExemplar> exemplars)
        {
            var converted = new NormalizedMetricExemplars();
            var budget = NewBudget();
            foreach (var exemplar in exemplars)
            {
                var attributes = ConvertAttributes(exemplar.FilteredAttributes, budget, counted: false, out _);
                converted.Renames.AddRange(NormalizedAttributes.Collect([attributes]));
                converted.Add(new CommonContract.MetricExemplar
                {
                    TimeUnixNano = exemplar.TimeUnixNano,
                    Value = exemplar.ValueCase switch
                    {
                        ProtoExemplar.ValueOneofCase.AsInt =>
                            new CommonContract.AttributeIntValue { Value = exemplar.AsInt },
                        ProtoExemplar.ValueOneofCase.AsDouble =>
                            new CommonContract.AttributeDoubleValue { Value = exemplar.AsDouble },
                        ProtoExemplar.ValueOneofCase.None =>
                            throw new InvalidDataException("OTLP metric exemplars require a numeric value."),
                        _ => throw new InvalidDataException("OTLP metric exemplars require a numeric value.")
                    },
                    FilteredAttributes = ToContractAttributes(attributes),
                    TraceId = RequireIdOrAbsent(exemplar.TraceId, 16, "exemplar.trace_id"),
                    SpanId = RequireIdOrAbsent(exemplar.SpanId, 8, "exemplar.span_id")
                });
            }

            return converted;
        }

        private MetricPointIngestionRecord CreateRecord(MetricStreamMetadata stream,
            RepeatedField<KeyValue> attributes, CommonContract.MetricShape shape,
            ulong timeUnixNano, ulong startTimeUnixNano, uint flags, NormalizedMetricExemplars? exemplars) => new()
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
            Attributes = ConvertAttributes(attributes, NewBudget(), counted: false, out _),
            ResourceAttributes = stream.ResourceAttributes,
            ResourceEntityRefs = stream.ResourceEntityRefs,
            ResourceIdentity = stream.ResourceIdentity,
            ScopeIdentity = stream.ScopeIdentity,
            AttributesIdentity = MetricAttributeIdentity(attributes),
            InstrumentMetadata = stream.InstrumentMetadata,
            TimeUnixNano = timeUnixNano,
            StartTimeUnixNano = NullIfZero(startTimeUnixNano),
            Flags = flags,
            Exemplars = exemplars ?? new NormalizedMetricExemplars()
        };
    }
}
