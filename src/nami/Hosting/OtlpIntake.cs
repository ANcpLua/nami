using Microsoft.Extensions.Options;
using Nami.Collector.Storage;
using Nami.Grpc;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace Nami.Hosting;

internal sealed class OtlpIntake(INamiStore store, TimeProvider clock, IOptions<IngestLimits> limits)
{
    internal async Task<ExportTraceServiceResponse> AcceptAsync(ExportTraceServiceRequest request, string? projectId,
        CancellationToken ct)
    {
        var received = ReceivedTime();
        var batch = SameOnEveryRetry(() => OtlpConverter.ConvertTraceRequest(request, received, limits.Value));
        NamiCollectorMetrics.Add(batch.Counts);
        var spans = SameOnEveryRetry(() => IngestionStorageMapper.ToSpanStorageRows(batch, projectId, limits.Value.MaxRequestStoredBytes));
        if (spans.Count > 0) await store.EnqueueAsync(new SpanBatch(spans), ct).ConfigureAwait(false);
        return OtlpExportAck.Create(batch);
    }

    internal async Task<ExportLogsServiceResponse> AcceptAsync(ExportLogsServiceRequest request, string? projectId,
        CancellationToken ct)
    {
        var received = ReceivedTime();
        var batch = SameOnEveryRetry(() => OtlpConverter.ConvertLogs(request, received, limits.Value));
        NamiCollectorMetrics.Add(batch.Counts);
        var logs = SameOnEveryRetry(() => IngestionStorageMapper.ToLogStorageRows(batch, projectId, limits.Value.MaxRequestStoredBytes));
        if (logs.Count > 0) await store.InsertLogsAsync(logs, ct).ConfigureAwait(false);
        return OtlpExportAck.Create(batch);
    }

    internal async Task<ExportMetricsServiceResponse> AcceptAsync(ExportMetricsServiceRequest request, string? projectId,
        CancellationToken ct)
    {
        var received = ReceivedTime();
        var batch = SameOnEveryRetry(() => OtlpConverter.ConvertMetrics(request, received, limits.Value));
        NamiCollectorMetrics.Add(batch.Counts);
        var rows = SameOnEveryRetry(() => MetricStorageMapper.ToStorageRows(batch, projectId, limits.Value.MaxRequestStoredBytes));
        if (rows.Observations.Count > 0)
            await store.InsertMetricsAsync(rows.Series, rows.Observations, ct).ConfigureAwait(false);
        return OtlpExportAck.Create(batch);
    }

    private ulong ReceivedTime() => NamiTimeConversions.ToUnixNanoUnsigned(clock.GetUtcNow());

    private static T SameOnEveryRetry<T>(Func<T> convert)
    {
        try
        {
            return convert();
        }
        catch (Exception defect) when (defect is not (InvalidDataException or OtlpPayloadTooLargeException or OutOfMemoryException))
        {
            throw new InvalidDataException("nami cannot convert this export.", defect);
        }
    }
}
