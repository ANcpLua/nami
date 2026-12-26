using Microsoft.Extensions.Options;
using Nami.ApiKeys;
using Nami.Hosting;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace Nami.Grpc;

internal sealed class TraceServiceImpl(OtlpIntake intake, IOptions<OtlpApiKeyOptions> options) : OtlpExportService
{
    public Task<ExportTraceServiceResponse> Export(ExportTraceServiceRequest request, ServerCallContext context) =>
        GrpcExport.ExecuteAsync(() => intake.AcceptAsync(request, AuthenticatedProject.ForGrpcIngest(context, options.Value),
            context.CancellationToken), "trace", context.CancellationToken);
}
