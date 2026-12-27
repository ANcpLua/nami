using Google.Protobuf;
using RpcStatus = Google.Rpc.Status;

namespace Nami.Collector.Ingestion;

internal enum OtlpPayloadEncoding
{
    Protobuf,
    Json
}

/// <summary>
///     Writes the official OTLP protobuf response envelope in the request's encoding.
/// </summary>
internal sealed class OtlpHttpResult : IResult
{
    private readonly OtlpPayloadEncoding _encoding;
    private readonly IMessage _message;
    private readonly int _statusCode;

    private OtlpHttpResult(int statusCode, OtlpPayloadEncoding encoding, IMessage message)
    {
        _statusCode = statusCode;
        _encoding = encoding;
        _message = message;
    }

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = _statusCode;

        if (_encoding is OtlpPayloadEncoding.Protobuf)
        {
            httpContext.Response.ContentType = OtlpPayloadParser.ProtobufContentType;
            var size = _message.CalculateSize();
            httpContext.Response.ContentLength = size;
            if (size is 0) return;

            var rented = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                _message.WriteTo(rented.AsSpan(0, size));
                await httpContext.Response.Body.WriteAsync(rented.AsMemory(0, size), httpContext.RequestAborted)
                    .ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            return;
        }

        httpContext.Response.ContentType = OtlpPayloadParser.JsonContentType;
        var json = JsonFormatter.Default.Format(_message);
        var jsonPayload = Encoding.UTF8.GetBytes(json);
        httpContext.Response.ContentLength = jsonPayload.Length;
        await httpContext.Response.Body.WriteAsync(jsonPayload, httpContext.RequestAborted).ConfigureAwait(false);
    }

    public static IResult Success(OtlpPayloadEncoding encoding, IMessage response) =>
        new OtlpHttpResult(StatusCodes.Status200OK, encoding, response);

    public static IResult Failure(int statusCode, OtlpPayloadEncoding encoding, string message) =>
        new OtlpHttpResult(statusCode, encoding, new RpcStatus { Message = message });
}

// The header value is the sender's text and the exception is logged: the message names the header only.
internal sealed class OtlpUnsupportedMediaTypeException(Exception? innerException)
    : NotSupportedException("Unsupported OTLP Content-Type.", innerException)
{
    public OtlpUnsupportedMediaTypeException() : this(null) { }
}

internal sealed class OtlpUnsupportedContentEncodingException(Exception? innerException)
    : NotSupportedException("Unsupported OTLP Content-Encoding.", innerException)
{
    public OtlpUnsupportedContentEncodingException() : this(null) { }
}

/// <summary>
///     An OTLP export exceeded a bound of <see cref="IngestLimits" />: the bytes of its body on the wire or
///     decompressed, or the number of messages or records it holds. The endpoint handlers answer it with
///     <see cref="HttpStatus" /> and its message as the OTLP status message; OTLP 1.11 (request size limits) makes a
///     body over the size limit a 413 Content Too Large, and no status other than 429, 502, 503 and 504 is retried.
/// </summary>
internal sealed class OtlpPayloadTooLargeException(string? message, Exception? innerException,
    int httpStatus = StatusCodes.Status413PayloadTooLarge)
    : IOException(message, innerException)
{
    /// <summary>
    ///     The HTTP status of a request of too many messages or records, in this one place. Over gRPC the answer
    ///     is RESOURCE_EXHAUSTED without RetryInfo.
    /// </summary>
    internal const int TooManyMessagesHttpStatus = StatusCodes.Status413PayloadTooLarge;

    /// <summary>The HTTP status the refusal is answered with.</summary>
    public int HttpStatus { get; } = httpStatus;

    /// <summary>The body holds more bytes than a request may hold on the wire.</summary>
    public static OtlpPayloadTooLargeException OnTheWire(int limit) =>
        new(string.Create(CultureInfo.InvariantCulture, $"OTLP payload exceeds the {limit}-byte wire limit."), null);

    /// <summary>The request holds more messages than a request may hold.</summary>
    public static OtlpPayloadTooLargeException TooManyMessages(int limit) =>
        new(string.Create(CultureInfo.InvariantCulture, $"OTLP request holds more than {limit} messages."), null,
            TooManyMessagesHttpStatus);

    /// <summary>The request holds more records (spans, log records, data points, exemplars) than a request may hold.</summary>
    public static OtlpPayloadTooLargeException TooManyRecords(int limit) =>
        new(string.Create(CultureInfo.InvariantCulture, $"OTLP request holds more than {limit} records."), null,
            TooManyMessagesHttpStatus);

    /// <summary>The request comes to more bytes in the store than a request may (<see cref="OtlpStoredSize" />).</summary>
    public static OtlpPayloadTooLargeException TooMuchToStore(int limit) =>
        new(string.Create(CultureInfo.InvariantCulture,
                $"OTLP request would store more than {limit} bytes: every record is stored with its resource and its scope. Send fewer records at once or a smaller resource."),
            null, TooManyMessagesHttpStatus);

    /// <summary>The request holds more scalar elements (repeated scalars; over JSON every scalar value) than a request may hold.</summary>
    public static OtlpPayloadTooLargeException TooManyElements(int limit) =>
        new(string.Create(CultureInfo.InvariantCulture, $"OTLP request holds more than {limit} scalar elements."), null,
            TooManyMessagesHttpStatus);

    /// <summary>The body holds, once decompressed, more bytes than a request may hold.</summary>
    public static OtlpPayloadTooLargeException Decompressed(int limit) =>
        new(string.Create(CultureInfo.InvariantCulture, $"OTLP payload exceeds the {limit}-byte decompressed limit."),
            null);
}

/// <summary>
///     The protobuf bytes of an export are not what an OTLP exporter writes: a field that cannot be read, a group
///     (OTLP defines none), or a tag or length written longer than it needs to be. Google.Protobuf reads some of
///     these differently than the bounds of <see cref="OtlpValueBounds" /> can count them, so such a request is
///     refused before it is parsed: 400 over HTTP, INVALID_ARGUMENT over gRPC.
/// </summary>
internal sealed class OtlpMalformedPayloadException(string message) : FormatException(message);
