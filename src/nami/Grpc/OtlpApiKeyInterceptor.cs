using Grpc.Core.Interceptors;
using Nami.Collector.Storage;
using Microsoft.Extensions.Options;
using Nami.ApiKeys;
using Nami.Collector.Ingestion.Primitives;

namespace Nami.Grpc;

/// <summary>
///     The gRPC mirror of <see cref="Nami.ApiKeys.CollectorApiKeyMiddleware" />: in ApiKey
///     mode every OTLP export call must carry a valid <c>x-otlp-api-key</c> metadata entry with the
///     <c>ingest</c> role — the same project bindings and fixed-time validation, <c>Unauthenticated</c>
///     instead of 401, <c>PermissionDenied</c> instead of 403, and <c>InvalidArgument</c> instead of
///     400 when <c>x-nami-project</c> names another project.
///     All OTLP export methods are unary, so the unary handler is the whole boundary.
/// </summary>
internal sealed class OtlpApiKeyInterceptor(IOptions<OtlpApiKeyOptions> configured, INamiStore store) : Interceptor
{
    private readonly OtlpApiKeyOptions _options = configured.Value;

    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request,
        ServerCallContext context,
        UnaryServerMethod<TRequest, TResponse> continuation)
    {
        if (!_options.IsApiKeyMode)
            return await continuation(request, context).ConfigureAwait(false);

        // CollectorApiKeyMiddleware already authenticated HTTP/2 OTLP gRPC calls before the ingest gate and
        // accounts for raw wire bytes; reuse its authenticated project without double-counting.
        if (AuthenticatedProject.TryGetFromHttp(context.GetHttpContext(), out var authenticated))
        {
            AuthenticatedProject.Set(context, authenticated);
            return await continuation(request, context).ConfigureAwait(false);
        }

        var supplied = SingleApiKey(context.RequestHeaders);
        if (await OtlpApiKeyValidator.ResolveAsync(supplied, _options, store).ConfigureAwait(false) is not { } credential)
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Missing or invalid API key."));

        if ((credential.Roles & ApiKeyRoles.Ingest) is ApiKeyRoles.None)
            throw new RpcException(new Status(StatusCode.PermissionDenied, "The API key lacks the ingest role."));

        if (context.RequestHeaders.Any(entry =>
                !entry.IsBinary &&
                string.Equals(entry.Key, ProjectIdentity.HeaderName, StringComparison.OrdinalIgnoreCase) &&
                ProjectIdentity.Conflicts(entry.Value, credential.ProjectId)))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Project does not match the API key."));

        if (store.Projects is { } projects && projects.Find(credential.ProjectId) is { } project)
        {
            if (await store.RefuseExportAsync(project).ConfigureAwait(false) is { } refusal) throw GrpcExport.Refused(refusal);
            projects.CountExport(project, request is Google.Protobuf.IMessage message ? message.CalculateSize() : 0);
        }

        AuthenticatedProject.Set(context, credential.ProjectId);

        return await continuation(request, context).ConfigureAwait(false);
    }

    private static string? SingleApiKey(Metadata headers)
    {
        string? supplied = null;
        var count = 0;
        foreach (var entry in headers)
        {
            if (entry.IsBinary || !string.Equals(entry.Key, OtlpConstants.ApiKeyHeaderName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (++count > 1) return null;
            supplied = entry.Value;
        }

        return supplied;
    }
}
