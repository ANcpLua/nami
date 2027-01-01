using Google.Protobuf;
using Microsoft.Extensions.Options;
using Nami.ApiKeys;
using Nami.Collector.Storage;
using Nami.Grpc;

namespace Nami.Hosting;

internal static class CollectorEndpointExtensions
{
    public static void MapNamiCollectorEndpoints(this WebApplication app)
    {
        app.MapGrpcService<TraceServiceImpl>();
        app.MapGrpcService<LogsServiceImpl>();
        app.MapGrpcService<MetricsServiceImpl>();

        var otlp = app.MapGroup("/v1");
        otlp.MapPost("/traces", IngestOtlpTracesAsync);
        otlp.MapPost("/logs", IngestOtlpLogsAsync);
        otlp.MapPost("/metrics", IngestOtlpMetricsAsync);
    }

    private static Task<IResult> IngestOtlpTracesAsync(HttpContext context, OtlpIntake intake, CancellationToken ct) =>
        IngestOtlpAsync(context, "traces", OtlpPayloadParser.ParseTraceRequestAsync, intake.AcceptAsync,
            OtlpTracesLog.FailedToProcessPayload, ct);

    internal static Task<IResult> IngestOtlpLogsAsync(HttpContext context, OtlpIntake intake, CancellationToken ct) =>
        IngestOtlpAsync(context, "logs", OtlpPayloadParser.ParseLogsRequestAsync, intake.AcceptAsync,
            OtlpLogsLog.FailedToProcessPayload, ct);

    private static Task<IResult> IngestOtlpMetricsAsync(HttpContext context, OtlpIntake intake, CancellationToken ct) =>
        IngestOtlpAsync(context, "metrics", OtlpPayloadParser.ParseMetricsRequestAsync, intake.AcceptAsync,
            OtlpMetricsLog.FailedToProcessPayload, ct);

    /// <summary>
    ///     One OTLP/HTTP export of any signal: an undecodable body is 413 over a size or message bound, 415 for a media type or
    ///     content encoding OTLP does not define, the transport's own status (e.g. 400 or 408) for an incomplete or timed-out
    ///     request body, 503 when the collector has no memory to read or decode it, and 400 otherwise; a decoded export the
    ///     converter or the storage mapper rejects or dies of is 400, and one the store cannot persist is a retryable 503.
    /// </summary>
    private static async Task<IResult> IngestOtlpAsync<TRequest, TResponse>(
        HttpContext context,
        string signal,
        Func<HttpRequest, OtlpPayloadEncoding, IngestLimits, CancellationToken, Task<TRequest>> parse,
        Func<TRequest, string?, CancellationToken, Task<TResponse>> accept,
        Action<ILogger, string> logFailure,
        CancellationToken ct)
        where TResponse : IMessage
    {
        var encoding = OtlpPayloadEncoding.Json;
        TRequest request;
        try
        {
            encoding = OtlpPayloadParser.GetEncoding(context.Request.ContentType);
            var limits = context.RequestServices.GetRequiredService<IOptions<IngestLimits>>().Value;
            request = await parse(context.Request, encoding, limits, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or BadHttpRequestException && ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OtlpPayloadTooLargeException ex)
        {
            // OTLP 1.11 (request size limits): a body over the wire or the decompressed bound is 413, never 400.
            // A request of too many messages carries its own status (OtlpPayloadTooLargeException).
            return Failure(ex, ex.HttpStatus, ex.Message);
        }
        catch (BadHttpRequestException ex)
        {
            OtlpTransportLog.IncompleteRequestBody(CreateEndpointLogger(), signal, ex.StatusCode);
            return OtlpHttpResult.Failure(ex.StatusCode, encoding,
                $"The OTLP {signal} request body was incomplete or timed out.");
        }
        catch (Exception ex) when (ex is OtlpUnsupportedMediaTypeException or OtlpUnsupportedContentEncodingException)
        {
            return Failure(
                ex,
                StatusCodes.Status415UnsupportedMediaType,
                "Content-Type must be application/x-protobuf or application/json; Content-Encoding must be gzip, identity, or absent.");
        }
        catch (OutOfMemoryException ex)
        {
            return Failure(ex, StatusCodes.Status503ServiceUnavailable,
                $"The collector has no memory for this OTLP {signal} request now.");
        }
        catch (Exception ex)
        {
            return Failure(ex, StatusCodes.Status400BadRequest, $"The OTLP {signal} payload could not be decoded.");
        }

        try
        {
            return OtlpHttpResult.Success(encoding, await accept(request, AuthenticatedProject.ForHttpIngest(context), ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OtlpPayloadTooLargeException ex)
        {
            // Its rows came to more than the request may store; the parser's own count is of what was sent.
            return Failure(ex, ex.HttpStatus, ex.Message);
        }
        catch (ProjectLimitException limit)
        {
            // Not a failure of nami's and nothing for its log: the sender is told which limit it is.
            if (limit.Refusal.RetryAfterSeconds is { } seconds)
                context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            return OtlpHttpResult.Failure(CollectorApiKeyMiddleware.StatusOf(limit.Refusal), encoding, limit.Message);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            // A record storage cannot encode as JSON fails the same way on every retry: never a retryable 503.
            return Failure(ex, StatusCodes.Status400BadRequest, $"The OTLP {signal} payload is invalid.");
        }
        catch (Exception ex)
        {
            return Failure(ex, StatusCodes.Status503ServiceUnavailable,
                $"The collector could not persist the OTLP {signal} payload.");
        }

        ILogger CreateEndpointLogger()
        {
            var category = $"Otlp{char.ToUpperInvariant(signal[0])}{signal[1..]}Endpoint";
            return context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(category);
        }

        IResult Failure(Exception exception, int statusCode, string message)
        {
            logFailure(CreateEndpointLogger(), OtlpFailureLog.Describe(exception));
            return OtlpHttpResult.Failure(statusCode, encoding, message);
        }
    }
}

internal static class OtlpFailureLog
{
    /// <summary>
    ///     What nami's log says of a failed export: the type of the exception and its stack frames, and the same for
    ///     every exception inside it, each member of an <see cref="AggregateException" /> included. Frames name
    ///     code. The message is left out: it, and those of the libraries below, can repeat what was sent
    ///     (Google.Protobuf: "Value out of range: " and the number), and nami's log is nami's own. So never
    ///     <see cref="Exception.ToString" /> and never <see cref="Exception.Message" />.
    /// </summary>
    internal static string Describe(Exception exception)
    {
        var text = new System.Text.StringBuilder();
        // Depth first, in the order the exceptions are held: an exception, then what is inside it.
        var inside = new Stack<Exception>();
        inside.Push(exception);
        while (inside.TryPop(out var current))
        {
            if (text.Length > 0) text.Append(Environment.NewLine).Append(" ---> ");
            text.Append(current.GetType().FullName ?? current.GetType().Name);
            if (current.StackTrace is { Length: > 0 } frames) text.Append(Environment.NewLine).Append(frames);

            // InnerException is only the first of the exceptions an AggregateException holds.
            if (current is AggregateException several)
                for (var i = several.InnerExceptions.Count - 1; i >= 0; i--) inside.Push(several.InnerExceptions[i]);
            else if (current.InnerException is { } inner)
                inside.Push(inner);
        }

        return text.ToString();
    }
}

internal static partial class OtlpLogsLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to process OTLP logs payload: {Failure}")]
    public static partial void FailedToProcessPayload(ILogger logger, string failure);
}

internal static partial class OtlpMetricsLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to process OTLP metrics payload: {Failure}")]
    public static partial void FailedToProcessPayload(ILogger logger, string failure);
}

internal static partial class OtlpTracesLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to process OTLP traces payload: {Failure}")]
    public static partial void FailedToProcessPayload(ILogger logger, string failure);
}

internal static partial class OtlpTransportLog
{
    [LoggerMessage(Level = LogLevel.Debug, Message = "OTLP {Signal} request body was incomplete or timed out (HTTP {StatusCode})")]
    public static partial void IncompleteRequestBody(ILogger logger, string signal, int statusCode);
}
