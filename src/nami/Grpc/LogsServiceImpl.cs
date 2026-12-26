using Microsoft.Extensions.Options;
using Nami.ApiKeys;
using Nami.Hosting;
using OpenTelemetry.Proto.Collector.Logs.V1;

namespace Nami.Grpc;

internal sealed class LogsServiceImpl(OtlpIntake intake, IOptions<OtlpApiKeyOptions> options) : OtlpExportService
{
    public Task<ExportLogsServiceResponse> Export(ExportLogsServiceRequest request, ServerCallContext context) =>
        GrpcExport.ExecuteAsync(() => intake.AcceptAsync(request, AuthenticatedProject.ForGrpcIngest(context, options.Value),
            context.CancellationToken), "log", context.CancellationToken);
}
