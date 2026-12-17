using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;

namespace Nami.IntegrationTests;

/// <summary>
///     Raw OTLP/HTTP protobuf bodies, optionally gzip-encoded or without a Content-Length.
/// </summary>
internal static class OtlpHttp
{
    /// <summary>A protobuf body declaring <paramref name="encoding" />; a chunked body declares no Content-Length.</summary>
    internal static HttpContent Content(byte[] payload, string? encoding = null, bool chunked = false)
    {
        HttpContent content = chunked ? new UnknownLengthContent(payload) : new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue(OtlpMedia.Protobuf);
        if (encoding is not null) content.Headers.ContentEncoding.Add(encoding);
        return content;
    }

    internal static byte[] Compress(byte[] payload)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, true)) gzip.Write(payload);
        return buffer.ToArray();
    }

    private sealed class UnknownLengthContent(byte[] payload) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return stream.WriteAsync(payload).AsTask();
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken)
        {
            return stream.WriteAsync(payload, cancellationToken).AsTask();
        }
    }
}
