using Microsoft.Extensions.Options;
using Nami.ApiKeys;
using Nami.Collector.Storage;
using OpenTelemetry.Proto.Collector.Metrics.V1;

namespace Nami.Grpc;

internal sealed class MetricsServiceImpl(
    INamiStore store,
    TimeProvider timeProvider,
    IOptions<OtlpApiKeyOptions>? options = null,
    IOptions<IngestLimits>? limits = null)
    : OtlpExportService
{
    public Task<ExportMetricsServiceResponse> Export(
        ExportMetricsServiceRequest request,
        ServerCallContext context)
    {
        return GrpcExport.ExecuteAsync(async () =>
        {
            var receivedTimeUnixNano = NamiTimeConversions.ToUnixNanoUnsigned(timeProvider.GetUtcNow());
            var batch = OtlpConverter.ConvertMetrics(request, receivedTimeUnixNano, limits?.Value);
            var write = MetricStorageMapper.ToStorageRows(
                batch, AuthenticatedProject.ForGrpcIngest(context, options?.Value),
                limits?.Value.MaxRequestStoredBytes ?? IngestLimits.DefaultMaxRequestStoredBytes);

            if (write.Observations.Count > 0)
            {
                await store
                    .InsertMetricsAsync(write.Series, write.Observations, context.CancellationToken)
                    .ConfigureAwait(false);
            }

            return OtlpExportAck.Create(batch);
        }, "metric", context.CancellationToken);
    }
}
