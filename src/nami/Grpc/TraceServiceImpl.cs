using Microsoft.Extensions.Options;
using Nami.ApiKeys;
using Nami.Collector.Storage;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace Nami.Grpc;

internal sealed class TraceServiceImpl(
    INamiStore store,
    TimeProvider timeProvider,
    IOptions<OtlpApiKeyOptions>? options = null,
    IOptions<IngestLimits>? limits = null)
    : OtlpExportService
{
    public Task<ExportTraceServiceResponse> Export(
        ExportTraceServiceRequest request,
        ServerCallContext context)
    {
        return GrpcExport.ExecuteAsync(async () =>
        {
            var receivedTimeUnixNano = NamiTimeConversions.ToUnixNanoUnsigned(timeProvider.GetUtcNow());
            var traceBatch = OtlpConverter.ConvertTraceRequest(request, receivedTimeUnixNano, limits?.Value);
            var spans = IngestionStorageMapper.ToSpanStorageRows(
                traceBatch, AuthenticatedProject.ForGrpcIngest(context, options?.Value),
                limits?.Value.MaxRequestStoredBytes ?? IngestLimits.DefaultMaxRequestStoredBytes);

            if (spans.Count <= 0) return OtlpExportAck.Create(traceBatch);

            await store.EnqueueAsync(new SpanBatch(spans), context.CancellationToken).ConfigureAwait(false);

            return OtlpExportAck.Create(traceBatch);
        }, "trace", context.CancellationToken);
    }
}
