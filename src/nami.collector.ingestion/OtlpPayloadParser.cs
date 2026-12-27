using System.IO.Compression;
using System.Net.Http.Headers;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace Nami.Collector.Ingestion;

internal static class OtlpPayloadParser
{
    internal const string ProtobufContentType = "application/x-protobuf";
    internal const string JsonContentType = "application/json";

    // What a body is read into before it has grown; the buffer then follows the bytes that arrive.
    private const int ReadChunkBytes = 64 * 1024;

    /// <summary>Key on <see cref="HttpContext.Items" /> holding the decompressed bytes read from an HTTP export body.</summary>
    internal static readonly object ReceivedBytes = new();

    /// <summary>Raw protobuf wire bytes read by <see cref="OtlpExportMethodProvider{TService,TRequest,TResponse}" /> for the active gRPC call.</summary>
    internal static readonly AsyncLocal<System.Runtime.CompilerServices.StrongBox<long>?> GrpcReceivedBytes = new();

    internal static void RecordGrpcReceivedBytes(long bytes)
    {
        if (GrpcReceivedBytes.Value is { } box) box.Value = bytes;
    }

    private static readonly JsonParser s_otlpJsonParser =
        new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    public static OtlpPayloadEncoding GetEncoding(string? contentType)
    {
        return TryGetEncoding(contentType, out var encoding)
            ? encoding
            : throw new OtlpUnsupportedMediaTypeException();
    }

    /// <summary>The encoding a Content-Type names; false for a missing one and for one OTLP does not define.</summary>
    public static bool TryGetEncoding(string? contentType, out OtlpPayloadEncoding encoding)
    {
        encoding = OtlpPayloadEncoding.Json;
        if (!MediaTypeHeaderValue.TryParse(contentType, out var parsed) || parsed.MediaType is null)
            return false;

        if (string.Equals(parsed.MediaType, ProtobufContentType, StringComparison.OrdinalIgnoreCase))
        {
            encoding = OtlpPayloadEncoding.Protobuf;
            return true;
        }

        return string.Equals(parsed.MediaType, JsonContentType, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Reads and decodes one OTLP/HTTP export. The body is held to <paramref name="limits" />: more than
    ///     <see cref="IngestLimits.MaxRequestWireBytes" /> on the wire or
    ///     <see cref="IngestLimits.MaxRequestDecompressedBytes" /> decompressed is an
    ///     <see cref="OtlpPayloadTooLargeException" />, thrown as soon as the excess is known.
    /// </summary>
    public static Task<ExportTraceServiceRequest> ParseTraceRequestAsync(
        HttpRequest request,
        OtlpPayloadEncoding encoding,
        IngestLimits limits,
        CancellationToken ct = default) =>
        encoding is OtlpPayloadEncoding.Protobuf
            ? ParseProtobufAsync(request, ExportTraceServiceRequest.Parser, ExportTraceServiceRequest.Descriptor,
                limits, ct)
            : ParseJsonAsync<ExportTraceServiceRequest>(request, limits, ct);

    /// <inheritdoc cref="ParseTraceRequestAsync(HttpRequest, OtlpPayloadEncoding, IngestLimits, CancellationToken)" />
    public static Task<ExportLogsServiceRequest> ParseLogsRequestAsync(
        HttpRequest request,
        OtlpPayloadEncoding encoding,
        IngestLimits limits,
        CancellationToken ct = default) =>
        encoding is OtlpPayloadEncoding.Protobuf
            ? ParseProtobufAsync(request, ExportLogsServiceRequest.Parser, ExportLogsServiceRequest.Descriptor,
                limits, ct)
            : ParseJsonAsync<ExportLogsServiceRequest>(request, limits, ct);

    /// <inheritdoc cref="ParseTraceRequestAsync(HttpRequest, OtlpPayloadEncoding, IngestLimits, CancellationToken)" />
    public static Task<ExportMetricsServiceRequest> ParseMetricsRequestAsync(
        HttpRequest request,
        OtlpPayloadEncoding encoding,
        IngestLimits limits,
        CancellationToken ct = default) =>
        encoding is OtlpPayloadEncoding.Protobuf
            ? ParseProtobufAsync(request, ExportMetricsServiceRequest.Parser, ExportMetricsServiceRequest.Descriptor,
                limits, ct)
            : ParseJsonAsync<ExportMetricsServiceRequest>(request, limits, ct);

    /// <summary>The same with the default bounds, for a caller that has no configuration.</summary>
    public static Task<ExportTraceServiceRequest> ParseTraceRequestAsync(
        HttpRequest request,
        OtlpPayloadEncoding encoding,
        CancellationToken ct = default) =>
        ParseTraceRequestAsync(request, encoding, IngestLimits.Default, ct);

    /// <inheritdoc cref="ParseTraceRequestAsync(HttpRequest, OtlpPayloadEncoding, CancellationToken)" />
    public static Task<ExportLogsServiceRequest> ParseLogsRequestAsync(
        HttpRequest request,
        OtlpPayloadEncoding encoding,
        CancellationToken ct = default) =>
        ParseLogsRequestAsync(request, encoding, IngestLimits.Default, ct);

    /// <inheritdoc cref="ParseTraceRequestAsync(HttpRequest, OtlpPayloadEncoding, CancellationToken)" />
    public static Task<ExportMetricsServiceRequest> ParseMetricsRequestAsync(
        HttpRequest request,
        OtlpPayloadEncoding encoding,
        CancellationToken ct = default) =>
        ParseMetricsRequestAsync(request, encoding, IngestLimits.Default, ct);

    /// <summary>
    ///     The value bounds first, on the bytes (<see cref="OtlpValueBounds" />), so that a structure over the cap
    ///     is never built, and the counts of messages and records, so that a request of too many is refused with
    ///     an <see cref="OtlpPayloadTooLargeException" /> before it is parsed. Then an invalid UTF-8 sequence in a
    ///     <c>string</c> field is replaced by U+FFFD on the bytes (OTLP 1.11.1, <see cref="OtlpUtf8Replacement" />),
    ///     and the strict parse runs once. Its failure stands.
    /// </summary>
    private static T ParseProtobuf<T>(MessageParser<T> parser, MessageDescriptor descriptor, Span<byte> payload,
        IngestLimits limits)
        where T : IMessage<T>
    {
        var bounded = OtlpValueBounds.BoundProtobuf(payload, descriptor, limits, out var counted);
        RefuseTooMany(counted, limits);
        // Unknown fields are not kept: Google.Protobuf would hold every one of them as an object, and the bounds
        // count what nami reads. The converter reads known fields only.
        var known = parser.WithDiscardUnknownFields(true);
        // One parse: a payload with an invalid sequence in a string field is rewritten before the parser sees it.
        var message = OtlpUtf8Replacement.TryReplaceInvalidUtf8(payload, descriptor, out var replaced)
            ? known.ParseFrom(replaced)
            : known.ParseFrom(payload);

        RefuseTooMuchToStore(message, limits);
        CountReplaced(bounded);
        return message;
    }

    /// <summary>
    ///     A gRPC message. Its bytes are copied once: small exports use a pooled buffer, larger ones an exact-sized
    ///     uninitialized array so cold-pool power-of-two rounding never inflates allocation ceilings.
    /// </summary>
    internal static T ParseProtobuf<T>(MessageParser<T> parser, MessageDescriptor descriptor,
        in ReadOnlySequence<byte> payload, IngestLimits limits)
        where T : IMessage<T>
    {
        if (payload.IsEmpty)
            return ParseProtobuf(parser, descriptor, Span<byte>.Empty, limits);

        var length = checked((int)payload.Length);
        if (length <= ReadChunkBytes)
        {
            var rented = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                payload.CopyTo(rented);
                return ParseProtobuf(parser, descriptor, rented.AsSpan(0, length), limits);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        var copy = GC.AllocateUninitializedArray<byte>(length);
        payload.CopyTo(copy);
        return ParseProtobuf(parser, descriptor, copy, limits);
    }

    /// <summary>The same with the default bounds, for a caller that has no configuration.</summary>
    internal static T ParseProtobuf<T>(MessageParser<T> parser, MessageDescriptor descriptor,
        in ReadOnlySequence<byte> payload)
        where T : IMessage<T> =>
        ParseProtobuf(parser, descriptor, payload, IngestLimits.Default);

    private static async Task<T> ParseProtobufAsync<T>(
        HttpRequest request,
        MessageParser<T> parser,
        MessageDescriptor descriptor,
        IngestLimits limits,
        CancellationToken ct)
        where T : IMessage<T>
    {
        await using var payload = await ReadBoundedPayloadAsync(request, limits, ct).ConfigureAwait(false);
        return ParseProtobuf(parser, descriptor, payload.GetBuffer().AsSpan(0, (int)payload.Length), limits);
    }

    private static async Task<T> ParseJsonAsync<T>(HttpRequest request, IngestLimits limits, CancellationToken ct)
        where T : IMessage<T>, new()
    {
        await using var payload = await ReadBoundedPayloadAsync(request, limits, ct).ConfigureAwait(false);
        return ParseJson<T>(payload.GetBuffer().AsMemory(0, (int)payload.Length), limits);
    }

    /// <summary>
    ///     The value bounds first, on the bytes, so that a structure over the cap is never built, and the counts as
    ///     for protobuf. Then the parser reads the request through <see cref="OtlpJsonIdNormalizer" />, which
    ///     normalizes what it hands over: beside the request there is the parser's own text and nothing else, where
    ///     a normalized document held whole was up to three times the request (ledger N91).
    /// </summary>
    private static T ParseJson<T>(Memory<byte> utf8Json, IngestLimits limits)
        where T : IMessage<T>, new()
    {
        var bounded = OtlpValueBounds.BoundJson(utf8Json.Span, limits, out var counted);
        RefuseTooMany(counted, limits);

        // The OTLP spec mandates hex for trace and span ids in JSON, but protojson decodes
        // bytes fields as base64 — the id fields are rewritten (and validated) as the parser reads them.
        using var normalized = OtlpJsonIdNormalizer.Read(utf8Json);
        T message;
        try
        {
            message = s_otlpJsonParser.Parse<T>(normalized);
        }
        catch (Exception) when (!normalized.Refused)
        {
            // The parser refused what it had read. What it had not read is still normalized: a document that is no
            // JSON, or holds an id that is no hex, is refused for that first, wherever the parser stopped.
            normalized.Skip();
            throw;
        }

        RefuseTooMuchToStore(message, limits);
        CountReplaced(bounded);
        return message;
    }

    // The parser builds one object per message and the store one row per record, so a request of more than either
    // bound is refused before it is parsed, whatever its size in bytes.
    private static void RefuseTooMany(OtlpRequestCounts counted, IngestLimits limits)
    {
        if (counted.Messages > limits.MaxRequestMessages)
            throw OtlpPayloadTooLargeException.TooManyMessages(limits.MaxRequestMessages);
        if (counted.Records > limits.MaxRequestRecords)
            throw OtlpPayloadTooLargeException.TooManyRecords(limits.MaxRequestRecords);
    }

    // What the request comes to in the store, where each record holds its own copy of what it shared on the wire.
    private static void RefuseTooMuchToStore(IMessage message, IngestLimits limits)
    {
        if (OtlpStoredSize.Of(message) > limits.MaxRequestStoredBytes)
            throw OtlpPayloadTooLargeException.TooMuchToStore(limits.MaxRequestStoredBytes);
    }

    // A value nested deeper than the bound was replaced by an empty value before the parse. Its attribute stays, so
    // this is no dropped attribute: it is counted in nami's own telemetry, with the reason "depth", once the
    // request has been parsed, so a refused request counts nothing. The converter counts the same way where it
    // empties such a value itself; it cannot see the ones replaced here.
    private static void CountReplaced(OtlpValueBoundsResult bounded)
    {
        if (bounded.TooDeep is 0) return;
        var counts = new IngestCounts();
        counts.Add(new ReplacedValue("depth"), bounded.TooDeep);
        NamiCollectorMetrics.Add(counts);
    }

    /// <summary>
    ///     The request body, decompressed, in one buffer. Three things keep it bounded. A declared Content-Length
    ///     over the wire bound is refused before a byte is read. The bytes that arrive are counted, on the wire and
    ///     after decompression, and the read stops with the first byte over either bound, so a body without a
    ///     Content-Length and a small gzip body that inflates without end cost no more than the bound. And the
    ///     buffer grows with the bytes that have arrived, never to a length the sender only declared (engine audit
    ///     A8: 24 idle connections that each declared 16 MiB took the memory valid exports needed).
    /// </summary>
    private static async Task<MemoryStream> ReadBoundedPayloadAsync(HttpRequest request, IngestLimits limits,
        CancellationToken ct)
    {
        var encodings = request.Headers.ContentEncoding;
        bool isIdentity;
        if (encodings.Count is 0)
        {
            isIdentity = true;
        }
        else if (encodings.Count is 1)
        {
            var value = encodings[0].AsSpan().Trim();
            isIdentity = value.IsEmpty || value.Equals("identity", StringComparison.OrdinalIgnoreCase);
            if (!isIdentity && !value.Equals("gzip", StringComparison.OrdinalIgnoreCase))
                throw new OtlpUnsupportedContentEncodingException();
        }
        else
        {
            var contentEncoding = encodings.ToString().Trim();
            isIdentity = contentEncoding.Length is 0 ||
                         string.Equals(contentEncoding, "identity", StringComparison.OrdinalIgnoreCase);
            if (!isIdentity && !string.Equals(contentEncoding, "gzip", StringComparison.OrdinalIgnoreCase))
                throw new OtlpUnsupportedContentEncodingException();
        }

        var wireLimit = limits.MaxRequestWireBytes;
        var decompressedLimit = limits.MaxRequestDecompressedBytes;
        if (request.ContentLength > wireLimit)
            throw OtlpPayloadTooLargeException.OnTheWire(wireLimit);

        if (isIdentity)
        {
            // An uncompressed body is its own decompressed form, so it is held to the smaller bound.
            if (request.ContentLength > decompressedLimit)
                throw OtlpPayloadTooLargeException.Decompressed(decompressedLimit);
            return await ReadBoundedStreamAsync(request.Body, Math.Min(wireLimit, decompressedLimit),
                request.ContentLength, wireLimit <= decompressedLimit, request.HttpContext, ct).ConfigureAwait(false);
        }

        await using var wire = new OtlpWireLimitStream(request.Body, wireLimit);
        await using var gzip = new GZipStream(wire, CompressionMode.Decompress, true);
        return await ReadBoundedStreamAsync(gzip, decompressedLimit, null, false, request.HttpContext, ct).ConfigureAwait(false);
    }

    private static async Task<MemoryStream> ReadBoundedStreamAsync(
        Stream source,
        int limit,
        long? declaredLength,
        bool limitIsOnTheWire,
        HttpContext httpContext,
        CancellationToken ct)
    {
        var payload = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(ReadChunkBytes);
        // The buffer never needs more than the bound, and no more than the sender declared.
        var ceiling = (int)Math.Min(limit, declaredLength ?? limit);
        long totalBytes = 0;

        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read is 0)
                    break;

                totalBytes += read;
                if (totalBytes > limit)
                    throw TooLarge();

                // Grow by doubling, as far as the bytes that have arrived require and no further than the ceiling.
                if (totalBytes > payload.Capacity)
                {
                    payload.Capacity = (int)Math.Max(totalBytes,
                        Math.Min(Math.Max(payload.Capacity * 2L, ReadChunkBytes), ceiling));
                }

                payload.Write(buffer, 0, read);
            }

            payload.Position = 0;
            return payload;
        }
        catch (BadHttpRequestException refused) when (refused.StatusCode is StatusCodes.Status413PayloadTooLarge)
        {
            // Kestrel's own request-body bound, where it sits at or below nami's: the same refusal.
            await payload.DisposeAsync().ConfigureAwait(false);
            throw new OtlpPayloadTooLargeException(TooLarge().Message, refused);
        }
        catch
        {
            await payload.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            httpContext.Items[ReceivedBytes] = totalBytes;
            ArrayPool<byte>.Shared.Return(buffer);
        }

        OtlpPayloadTooLargeException TooLarge() => limitIsOnTheWire
            ? OtlpPayloadTooLargeException.OnTheWire(limit)
            : OtlpPayloadTooLargeException.Decompressed(limit);
    }
}
