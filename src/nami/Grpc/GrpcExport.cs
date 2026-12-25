using Nami.Collector.Storage;

using StatusCode = Grpc.Core.StatusCode;

namespace Nami.Grpc;

internal static class GrpcExport
{
    /// <summary>A limit of a hosted project: UNAVAILABLE, which an exporter sends again, or RESOURCE_EXHAUSTED without
    /// RetryInfo, which it does not (OTLP 1.11, "Failures").</summary>
    internal static RpcException Refused(Refusal refusal) => new(new Status(
        refusal.RetryAfterSeconds is null ? StatusCode.ResourceExhausted : StatusCode.Unavailable, refusal.Message));

    // Single source of truth for the OTLP gRPC export error contract: cancellation -> Cancelled,
    // shutdown or a post-decode processing failure -> Unavailable so exporters retry;
    // malformed payload (bad id lengths) -> InvalidArgument so exporters do not retry.
    public static async Task<T> ExecuteAsync<T>(Func<Task<T>> export, string dataKind,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await export().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "Request was cancelled"));
        }
        catch (ObjectDisposedException)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Service is shutting down"));
        }
        catch (OtlpPayloadTooLargeException refused)
        {
            // Like a message over a size bound, and without RetryInfo: the same request would be refused again.
            throw new RpcException(new Status(StatusCode.ResourceExhausted, refused.Message));
        }
        catch (ProjectLimitException limit)
        {
            throw Refused(limit.Refusal);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            // Deliberately no exception detail: collector responses never carry exception messages.
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Malformed {dataKind} payload."));
        }
        catch (Exception)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"Failed to process {dataKind} data."));
        }
    }
}
