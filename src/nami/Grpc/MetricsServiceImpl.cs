using Microsoft.Extensions.Options;
using Nami.ApiKeys;
using Nami.Hosting;
using OpenTelemetry.Proto.Collector.Metrics.V1;

namespace Nami.Grpc;

internal sealed class MetricsServiceImpl(OtlpIntake intake, IOptions<OtlpApiKeyOptions> options) : OtlpExportService
{
    public Task<ExportMetricsServiceResponse> Export(ExportMetricsServiceRequest request, ServerCallContext context) =>
        GrpcExport.ExecuteAsync(() => intake.AcceptAsync(request, AuthenticatedProject.ForGrpcIngest(context, options.Value),
            context.CancellationToken), "metric", context.CancellationToken);
}
