using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;

namespace Nami.Collector.Ingestion;

/// <summary>
///     How many bytes a parsed export comes to once every record holds its own copy of the resource, the scope and,
///     for a data point, the metric it belongs to: OTLP sends each of them once for all its records, and the store
///     writes them into every row. The other bounds count what was sent, so they let through what multiplies here:
///     on 2026-12-22 an export of 1.1 MB, one resource of 0.9 MB and 3,000 small log records, held the engine for more
///     than 50 seconds and took the memory of the whole machine. Counted right after the parse, before any row exists.
///     <para>
///         This is what was sent, times its copies. A row can hold more: JSON writes a quote as six bytes, and some values
///         have a column of their own beside the document. <see cref="StoredRowBudget" /> counts the rows themselves while
///         they are made, against the same bound, and stops at the first one over it.
///     </para>
///     <para>
///         An entity of the resource multiplies too: it names attributes by their keys, and what tells two entities or two
///         log records apart is the values under those keys (OtlpConverter, IngestionStorageMapper). A reference of ten
///         bytes to a value of 200 KB is 200 KB for each record.
///     </para>
/// </summary>
internal static class OtlpStoredSize
{
    internal static long Of(IMessage request) => request switch
    {
        ExportTraceServiceRequest traces => Of(traces),
        ExportLogsServiceRequest logs => Of(logs),
        ExportMetricsServiceRequest metrics => Of(metrics),
        _ => request.CalculateSize()
    };

    private static long Of(ExportTraceServiceRequest request)
    {
        long size = request.CalculateSize();
        foreach (var resource in request.ResourceSpans)
        {
            long records = 0;
            foreach (var scope in resource.ScopeSpans)
            {
                records += scope.Spans.Count;
                size += Copies(scope.Spans.Count, scope.Scope, scope.SchemaUrl);
            }

            size += Copies(records, resource.Resource, resource.SchemaUrl) + Entities(resource.Resource) * Math.Max(1, records);
        }

        return size;
    }

    private static long Of(ExportLogsServiceRequest request)
    {
        long size = request.CalculateSize();
        foreach (var resource in request.ResourceLogs)
        {
            long records = 0;
            foreach (var scope in resource.ScopeLogs)
            {
                records += scope.LogRecords.Count;
                size += Copies(scope.LogRecords.Count, scope.Scope, scope.SchemaUrl);
            }

            size += Copies(records, resource.Resource, resource.SchemaUrl) + Entities(resource.Resource) * Math.Max(1, records);
        }

        return size;
    }

    private static long Of(ExportMetricsServiceRequest request)
    {
        long size = request.CalculateSize();
        foreach (var resource in request.ResourceMetrics)
        {
            long records = 0;
            foreach (var scope in resource.ScopeMetrics)
            {
                long points = 0;
                foreach (var metric in scope.Metrics)
                {
                    var own = Points(metric);
                    points += own;
                    if (own < 2) continue;
                    long described = Encoding.UTF8.GetByteCount(metric.Name) +
                                     Encoding.UTF8.GetByteCount(metric.Description) +
                                     Encoding.UTF8.GetByteCount(metric.Unit);
                    foreach (var entry in metric.Metadata) described += entry.CalculateSize();
                    size += described * (own - 1);
                }

                records += points;
                size += Copies(points, scope.Scope, scope.SchemaUrl);
            }

            size += Copies(records, resource.Resource, resource.SchemaUrl) + Entities(resource.Resource) * Math.Max(1, records);
        }

        return size;
    }

    private static int Points(Metric metric) => metric.DataCase switch
    {
        Metric.DataOneofCase.Gauge => metric.Gauge.DataPoints.Count,
        Metric.DataOneofCase.Sum => metric.Sum.DataPoints.Count,
        Metric.DataOneofCase.Histogram => metric.Histogram.DataPoints.Count,
        Metric.DataOneofCase.ExponentialHistogram => metric.ExponentialHistogram.DataPoints.Count,
        Metric.DataOneofCase.Summary => metric.Summary.DataPoints.Count,
        Metric.DataOneofCase.None => 0,
        _ => 0
    };

    /// <summary>The bytes of the attribute values the resource's entities name with their id_keys, as often as they name them.</summary>
    private static long Entities(Resource? resource)
    {
        if (resource is null || resource.EntityRefs.Count is 0) return 0;
        var sizes = new Dictionary<string, long>(resource.Attributes.Count, StringComparer.Ordinal);
        foreach (var attribute in resource.Attributes) sizes[attribute.Key] = attribute.CalculateSize();
        long size = 0;
        foreach (var entity in resource.EntityRefs)
            foreach (var key in entity.IdKeys)
                size += sizes.GetValueOrDefault(key);
        return size;
    }

    // The request itself holds the first copy.
    private static long Copies(long records, IMessage? shared, string schemaUrl) =>
        records < 2 ? 0 : ((shared?.CalculateSize() ?? 0) + (long)Encoding.UTF8.GetByteCount(schemaUrl)) * (records - 1);
}
