using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using Nami.Collector.Ingestion.Primitives;
using Nami.Collector.Storage;
using Nami.Telemetry;
using GrpcStatusCode = Grpc.Core.StatusCode;
using HttpContext = Microsoft.AspNetCore.Http.HttpContext;
using RequestDelegate = Microsoft.AspNetCore.Http.RequestDelegate;

namespace Nami.ApiKeys;

/// <summary>
///     Authenticates every OTLP export — HTTP (<c>/v1/*</c>) and gRPC (<c>*Service/Export</c>) — in ApiKey mode
///     before <see cref="OtlpIngestGateMiddleware" /> so unauthenticated requests take no ingest-gate slot or byte
///     budget. Returns 401/403/400/429 over HTTP and matching gRPC trailers-only status codes over gRPC.
/// </summary>
internal sealed class CollectorApiKeyMiddleware(
    RequestDelegate next,
    IOptions<OtlpApiKeyOptions> configured,
    SelfTelemetryCredential selfTelemetry,
    INamiStore store)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var options = configured.Value;
        var path = context.Request.Path.Value ?? "";
        var httpOtlp = OtlpConstants.IsOtlpPath(path);
        var grpcOtlp = !httpOtlp && OtlpConstants.IsGrpcOtlpPath(path);
        if (!options.IsApiKeyMode || (!httpOtlp && !grpcOtlp))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var apiKeys = context.Request.Headers[OtlpConstants.ApiKeyHeaderName];
        var supplied = apiKeys.Count == 1 ? apiKeys[0] : null;
        var credential = await OtlpApiKeyValidator.ResolveAsync(supplied, options, store).ConfigureAwait(false);
        if (httpOtlp && credential is null && context.Connection.RemoteIpAddress is { } remote &&
            IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote) &&
            selfTelemetry.Matches(supplied))
            credential = new ProjectApiKey(NamiTelemetry.ServiceName, supplied!, ApiKeyRoles.Ingest);
        const ApiKeyRoles Required = ApiKeyRoles.Ingest;
        if (credential is null || (credential.Roles & Required) == 0)
        {
            if (grpcOtlp)
            {
                await RefuseGrpcAsync(context,
                        credential is null ? GrpcStatusCode.Unauthenticated : GrpcStatusCode.PermissionDenied,
                        credential is null ? "Missing or invalid API key." : "The API key lacks the ingest role.")
                    .ConfigureAwait(false);
                return;
            }

            context.Response.Headers.WWWAuthenticate = $"{OtlpConstants.ApiKeyHeaderName} realm=\"nami\"";
            await RefuseAsync(context, credential is null ? 401 : 403, "Missing or insufficient project credential.")
                .ConfigureAwait(false);
            return;
        }

        // A project the request names must be the credential's own, across every header entry.
        if (context.Request.Headers[ProjectIdentity.HeaderName]
            .Any(requested => ProjectIdentity.Conflicts(requested, credential.ProjectId)))
        {
            if (grpcOtlp)
            {
                await RefuseGrpcAsync(context, GrpcStatusCode.InvalidArgument, "Project does not match the API key.")
                    .ConfigureAwait(false);
                return;
            }

            await RefuseAsync(context, StatusCodes.Status400BadRequest, "Project does not match the API key.")
                .ConfigureAwait(false);
            return;
        }

        // A hosted project that reached a limit is told so before a byte of its export is read.
        if (store.Projects is { } projects && projects.Find(credential.ProjectId) is { } project)
        {
            if (await store.RefuseExportAsync(project).ConfigureAwait(false) is { } refusal)
            {
                if (grpcOtlp)
                {
                    await RefuseGrpcAsync(context,
                            refusal.RetryAfterSeconds is null ? GrpcStatusCode.ResourceExhausted : GrpcStatusCode.Unavailable,
                            refusal.Message)
                        .ConfigureAwait(false);
                    return;
                }

                await RefuseAsync(context, refusal).ConfigureAwait(false);
                return;
            }

            AuthenticatedProject.Set(context, credential.ProjectId);
            if (grpcOtlp)
            {
                var grpcBytes = new StrongBox<long>();
                OtlpPayloadParser.GrpcReceivedBytes.Value = grpcBytes;
                try
                {
                    await next(context).ConfigureAwait(false);
                }
                finally
                {
                    OtlpPayloadParser.GrpcReceivedBytes.Value = null;
                    projects.CountExport(project, grpcBytes.Value);
                }

                return;
            }

            try
            {
                await next(context).ConfigureAwait(false);
            }
            finally
            {
                // Once it was unpacked: a small gzip body can hold megabytes to read.
                projects.CountExport(project, context.Items[OtlpPayloadParser.ReceivedBytes] as long? ?? context.Request.ContentLength ?? 0);
            }

            return;
        }

        AuthenticatedProject.Set(context, credential.ProjectId);
        await next(context).ConfigureAwait(false);
    }

    private static Task RefuseGrpcAsync(HttpContext context, GrpcStatusCode statusCode, string message)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/grpc";
        context.Response.Headers["grpc-status"] = ((int)statusCode).ToString(CultureInfo.InvariantCulture);
        context.Response.Headers["grpc-message"] = Uri.EscapeDataString(message);
        return Task.CompletedTask;
    }

    /// <summary>
    ///     A limit of a hosted project, as OTLP/HTTP says it (1.11, "Failures"): 429 with Retry-After, which an exporter
    ///     sends again, or 403, which it does not, when sending again does not help.
    /// </summary>
    internal static Task RefuseAsync(HttpContext context, Refusal refusal)
    {
        if (refusal.RetryAfterSeconds is { } seconds)
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return RefuseAsync(context, StatusOf(refusal), refusal.Message);
    }

    internal static int StatusOf(Refusal refusal) => refusal.RetryAfterSeconds is null
        ? StatusCodes.Status403Forbidden
        : StatusCodes.Status429TooManyRequests;

    /// <summary>
    ///     OTLP/HTTP answers a failed export with a Status in the encoding of the request: binary protobuf for
    ///     <c>application/x-protobuf</c>, JSON otherwise, which is also what the endpoints answer for a media type
    ///     OTLP does not define.
    /// </summary>
    private static Task RefuseAsync(HttpContext context, int statusCode, string message)
    {
        var encoding = OtlpPayloadParser.TryGetEncoding(context.Request.ContentType, out var requested)
            ? requested
            : OtlpPayloadEncoding.Json;
        return OtlpHttpResult.Failure(statusCode, encoding, message).ExecuteAsync(context);
    }
}
