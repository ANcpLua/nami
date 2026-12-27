using System.Buffers.Text;

namespace Nami.Collector.Storage;

/// <summary>
///     The one recipe behind the persisted log, instrument and series ids: a domain line, then the identity's
///     newline-terminated canonical segments (<see cref="CanonicalText" />), hashed with SHA-256; the id is its prefix
///     and the first 16 bytes of the hash in lowercase hex. Stored rows key on these ids, so a change to the recipe, a
///     domain or a prefix changes the key of every new row. Observation and measurement ids hash a JSON array of their
///     parts instead (<see cref="MetricObservationCodec" />).
/// </summary>
internal static class StorageIdentity
{
    private const int StackBufferBytes = 1024;
    private const int HashPrefixBytes = 16;
    private const int MaxRetainedBuilderChars = 16 * 1024;

    [ThreadStatic] private static StringBuilder? t_builder;

    internal delegate void SegmentAppender<in TState>(ref SegmentWriter writer, TState state);

    internal static string Compute<TState>(string domain, string prefix, TState state,
        SegmentAppender<TState> appendSegments)
    {
        Span<byte> stackBuffer = stackalloc byte[StackBufferBytes];
        var writer = new SegmentWriter(stackBuffer);
        try
        {
            writer.AppendLine(domain);
            appendSegments(ref writer, state);
            return HashWritten(prefix, writer.WrittenSpan);
        }
        finally
        {
            writer.Dispose();
        }
    }

    internal static string Compute(string domain, string prefix, Action<StringBuilder> appendSegments)
    {
        var builder = t_builder;
        t_builder = null;
        builder ??= new StringBuilder(512);
        try
        {
            builder.Append(domain).Append('\n');
            appendSegments(builder);

            Span<byte> stackBuffer = stackalloc byte[StackBufferBytes];
            var writer = new SegmentWriter(stackBuffer);
            try
            {
                writer.AppendChunks(builder);
                return HashWritten(prefix, writer.WrittenSpan);
            }
            finally
            {
                writer.Dispose();
            }
        }
        finally
        {
            builder.Clear();
            if (builder.Capacity <= MaxRetainedBuilderChars)
                t_builder = builder;
        }
    }

    private static string HashWritten(string prefix, ReadOnlySpan<byte> utf8)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        _ = SHA256.HashData(utf8, hash);
        HashPrefix16 first16 = default;
        hash[..HashPrefixBytes].CopyTo(first16);
        return string.Create(prefix.Length + HashPrefixBytes * 2, (prefix, first16), static (destination, state) =>
        {
            state.prefix.CopyTo(destination);
            ReadOnlySpan<byte> bytes = state.first16;
            _ = Convert.TryToHexStringLower(bytes, destination[state.prefix.Length..], out _);
        });
    }

    [InlineArray(HashPrefixBytes)]
    private struct HashPrefix16
    {
        private byte _element0;
    }

    internal ref struct SegmentWriter(Span<byte> initialBuffer)
    {
        private Span<byte> _buffer = initialBuffer;
        private byte[]? _rented;
        private int _position;

        internal readonly ReadOnlySpan<byte> WrittenSpan => _buffer[.._position];

        internal void AppendLine(string value)
        {
            AppendUtf8(value);
            AppendByte((byte)'\n');
        }

        internal void AppendSegment(string? value)
        {
            if (value is null)
            {
                AppendBytes("-1:\n"u8);
                return;
            }

            // CanonicalText.AppendSegment prefixes the UTF-16 char length (value.Length), not UTF-8 byte count.
            AppendAsciiInt(value.Length);
            AppendByte((byte)':');
            AppendUtf8(value);
            AppendByte((byte)'\n');
        }

        internal void AppendSegment(byte value)
        {
            Span<byte> digits = stackalloc byte[3];
            _ = Utf8Formatter.TryFormat(value, digits, out var length);
            AppendAsciiLengthAndDigits(digits[..length]);
        }

        internal void AppendSegment(int value)
        {
            Span<byte> digits = stackalloc byte[11];
            _ = Utf8Formatter.TryFormat(value, digits, out var length);
            AppendAsciiLengthAndDigits(digits[..length]);
        }

        internal void AppendSegment(uint value)
        {
            Span<byte> digits = stackalloc byte[10];
            _ = Utf8Formatter.TryFormat(value, digits, out var length);
            AppendAsciiLengthAndDigits(digits[..length]);
        }

        internal void AppendSegment(ulong value)
        {
            Span<byte> digits = stackalloc byte[20];
            _ = Utf8Formatter.TryFormat(value, digits, out var length);
            AppendAsciiLengthAndDigits(digits[..length]);
        }

        internal void AppendSegment(ulong? value)
        {
            if (value is { } present) AppendSegment(present);
            else AppendBytes("-1:\n"u8);
        }

        internal void AppendChunks(StringBuilder builder)
        {
            var pendingHighSurrogate = '\0';
            foreach (var chunk in builder.GetChunks())
            {
                var span = chunk.Span;
                if (span.IsEmpty) continue;

                if (pendingHighSurrogate != '\0')
                {
                    if (char.IsLowSurrogate(span[0]))
                    {
                        Span<char> pair = [pendingHighSurrogate, span[0]];
                        AppendUtf8(pair);
                        span = span[1..];
                    }
                    else
                    {
                        Span<char> lone = [pendingHighSurrogate];
                        AppendUtf8(lone);
                    }

                    pendingHighSurrogate = '\0';
                    if (span.IsEmpty) continue;
                }

                if (char.IsHighSurrogate(span[^1]))
                {
                    pendingHighSurrogate = span[^1];
                    span = span[..^1];
                }

                if (!span.IsEmpty)
                    AppendUtf8(span);
            }

            if (pendingHighSurrogate != '\0')
            {
                Span<char> lone = [pendingHighSurrogate];
                AppendUtf8(lone);
            }
        }

        private void AppendAsciiLengthAndDigits(scoped ReadOnlySpan<byte> digits)
        {
            AppendAsciiInt(digits.Length);
            AppendByte((byte)':');
            AppendBytes(digits);
            AppendByte((byte)'\n');
        }

        private void AppendAsciiInt(int value)
        {
            EnsureCapacity(11);
            _ = Utf8Formatter.TryFormat(value, _buffer[_position..], out var written);
            _position += written;
        }

        private void AppendByte(byte value)
        {
            EnsureCapacity(1);
            _buffer[_position++] = value;
        }

        private void AppendBytes(scoped ReadOnlySpan<byte> bytes)
        {
            EnsureCapacity(bytes.Length);
            bytes.CopyTo(_buffer[_position..]);
            _position += bytes.Length;
        }

        private void AppendUtf8(scoped ReadOnlySpan<char> value)
        {
            if (value.IsEmpty) return;
            var remaining = _buffer.Length - _position;
            if (value.Length <= remaining / 3 && Encoding.UTF8.GetMaxByteCount(value.Length) <= remaining)
            {
                _position += Encoding.UTF8.GetBytes(value, _buffer[_position..]);
                return;
            }

            var exactBytes = Encoding.UTF8.GetByteCount(value);
            EnsureCapacity(exactBytes);
            _position += Encoding.UTF8.GetBytes(value, _buffer[_position..]);
        }

        private void EnsureCapacity(int additional)
        {
            if (additional <= _buffer.Length - _position) return;
            var needed = checked(_position + additional);
            var nextSize = Math.Max(needed, _buffer.Length < int.MaxValue / 2 ? _buffer.Length * 2 : int.MaxValue);
            var next = ArrayPool<byte>.Shared.Rent(nextSize);
            _buffer[.._position].CopyTo(next);
            if (_rented is not null)
                ArrayPool<byte>.Shared.Return(_rented);
            _rented = next;
            _buffer = next;
        }

        internal void Dispose()
        {
            if (_rented is null) return;
            ArrayPool<byte>.Shared.Return(_rented);
            _rented = null;
        }
    }
}
