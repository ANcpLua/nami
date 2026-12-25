using Microsoft.Extensions.Options;

namespace Nami.Collector.Ingestion;

/// <summary>
///     How many export requests and aggregate wire bytes nami reads, parses, converts and stores at once, in the
///     whole process. nami receiver policy: the bounds of one request (<see cref="IngestLimits" />) bound what one
///     request costs, and this bounds how many pay that at the same time via both
///     <see cref="IngestLimits.MaxConcurrentRequests" /> slots and the aggregate
///     <see cref="IngestLimits.MaxInFlightBytes" /> byte budget.
///     <para>
///         A request takes its slot and byte reservation before a byte of its body is read, so a request that waits
///         holds no buffer. It waits <see cref="IngestLimits.MaxRequestWaitSeconds" /> at most. Then it is turned
///         away with an answer an exporter retries, unlike a request over a size bound, which is refused for good:
///         OTLP/HTTP 503 with Retry-After, OTLP/gRPC UNAVAILABLE.
///     </para>
/// </summary>
internal sealed class OtlpIngestGate(IOptions<IngestLimits> limits) : IDisposable
{
    /// <summary>What a request that found no slot or byte budget in time is told, over both transports.</summary>
    internal const string BusyMessage = "The collector is ingesting as many requests as it takes at once; send the export again.";

    /// <summary>The seconds an exporter is asked to wait before it sends the export again.</summary>
    internal const int RetryAfterSeconds = 1;

    private readonly int _maxSlots = limits.Value.MaxConcurrentRequests;
    private readonly long _maxInFlightBytes = limits.Value.MaxInFlightBytes;
    private readonly long _maxRequestWireBytes = limits.Value.MaxRequestWireBytes;
    private readonly TimeSpan _wait = TimeSpan.FromSeconds(limits.Value.MaxRequestWaitSeconds);
    private readonly Lock _stateLock = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private int _activeSlots;
    private long _inFlightBytes;
    private bool _disposed;

    public void Dispose()
    {
        List<Waiter>? pending = null;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_waiters.Count > 0)
            {
                pending = [.. _waiters];
                _waiters.Clear();
            }
        }

        if (pending is null) return;
        foreach (var waiter in pending)
            waiter.Cancel();
    }

    /// <summary>
    ///     Computes the byte reservation for an incoming request from its declared <c>Content-Length</c>:
    ///     oversized single requests (&gt; <see cref="IngestLimits.MaxRequestWireBytes" />) reserve 0 bytes so they
    ///     proceed to permanent HTTP 413 refusal rather than retryable 503; unknown-length streams (chunked/gRPC)
    ///     reserve one request bound capped to <see cref="IngestLimits.MaxInFlightBytes" />.
    /// </summary>
    internal long EstimateReservationBytes(long? contentLength)
    {
        if (contentLength is null)
            return Math.Min(_maxRequestWireBytes, _maxInFlightBytes);
        if (contentLength.Value <= 0 || contentLength.Value > _maxRequestWireBytes)
            return 0;
        return Math.Min(contentLength.Value, _maxInFlightBytes);
    }

    /// <summary>A slot and byte reservation, or null when neither came free within the wait.</summary>
    internal async Task<long?> EnterAsync(long estimatedBytes, CancellationToken cancellationToken)
    {
        var required = Math.Clamp(estimatedBytes, 0L, _maxInFlightBytes);
        Waiter waiter;
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_waiters.Count == 0 && CanGrantLocked(required))
            {
                _activeSlots++;
                _inFlightBytes += required;
                return required;
            }

            if (_wait <= TimeSpan.Zero)
                return null;

            waiter = new Waiter(required);
            waiter.Node = _waiters.AddLast(waiter);
        }

        try
        {
            var granted = await waiter.Completion.Task.WaitAsync(_wait, cancellationToken).ConfigureAwait(false);
            return granted ? required : null;
        }
        catch (TimeoutException)
        {
            CleanupWaiter(waiter, required);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CleanupWaiter(waiter, required);
            throw;
        }
    }

    internal void Leave(long reservedBytes)
    {
        List<Waiter>? granted;
        lock (_stateLock)
        {
            if (_activeSlots > 0) _activeSlots--;
            _inFlightBytes = Math.Max(0L, _inFlightBytes - reservedBytes);
            granted = DrainWaitersLocked();
        }

        CompleteGranted(granted);
    }

    /// <summary>The slots no request holds at this moment.</summary>
    internal int FreeSlots
    {
        get
        {
            lock (_stateLock)
                return Math.Max(0, _maxSlots - _activeSlots);
        }
    }

    /// <summary>The aggregate in-flight wire-byte headroom currently available.</summary>
    internal long AvailableInFlightBytes
    {
        get
        {
            lock (_stateLock)
                return Math.Max(0L, _maxInFlightBytes - _inFlightBytes);
        }
    }

    private bool CanGrantLocked(long requiredBytes) =>
        _activeSlots < _maxSlots && _inFlightBytes + requiredBytes <= _maxInFlightBytes;

    private void CleanupWaiter(Waiter waiter, long requiredBytes)
    {
        List<Waiter>? granted = null;
        lock (_stateLock)
        {
            if (waiter.TryCancel())
            {
                if (waiter.Node is { List: not null } node)
                    _waiters.Remove(node);
                granted = DrainWaitersLocked();
            }
            else if (waiter.WasGranted)
            {
                // Granted right as timeout/cancellation raced; release both slot and byte budget immediately.
                if (_activeSlots > 0) _activeSlots--;
                _inFlightBytes = Math.Max(0L, _inFlightBytes - requiredBytes);
                granted = DrainWaitersLocked();
            }
        }

        CompleteGranted(granted);
    }

    private List<Waiter>? DrainWaitersLocked()
    {
        List<Waiter>? granted = null;
        while (_waiters.First is { } first)
        {
            var waiter = first.Value;
            if (!CanGrantLocked(waiter.RequiredBytes))
                break;

            _waiters.RemoveFirst();
            if (!waiter.TryMarkGranted())
                continue;

            _activeSlots++;
            _inFlightBytes += waiter.RequiredBytes;
            (granted ??= []).Add(waiter);
        }

        return granted;
    }

    private static void CompleteGranted(List<Waiter>? granted)
    {
        if (granted is null) return;
        foreach (var waiter in granted)
            waiter.Completion.TrySetResult(true);
    }

    private sealed class Waiter(long requiredBytes)
    {
        private int _state; // 0 = pending, 1 = granted, 2 = canceled
        internal long RequiredBytes { get; } = requiredBytes;
        internal TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal LinkedListNode<Waiter>? Node { get; set; }
        internal bool WasGranted => _state == 1;

        internal bool TryMarkGranted()
        {
            if (_state != 0) return false;
            _state = 1;
            return true;
        }

        internal bool TryCancel()
        {
            if (_state != 0) return false;
            _state = 2;
            return true;
        }

        internal void Cancel()
        {
            if (TryCancel())
                Completion.TrySetResult(false);
        }
    }
}

/// <summary>
///     Puts every OTLP export, over HTTP and over gRPC, through the <see cref="OtlpIngestGate" /> before its body
///     is read. For gRPC that has to be middleware: the server reads and decodes the message before an interceptor
///     or the service sees the call.
/// </summary>
internal sealed class OtlpIngestGateMiddleware(RequestDelegate next, OtlpIngestGate gate)
{
    private const string GrpcContentType = "application/grpc";
    private const string GrpcStatusUnavailable = "14";

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var grpc = HttpProtocol.IsHttp2(context.Request.Protocol) &&
                   context.Request.ContentType?.StartsWith(GrpcContentType, StringComparison.OrdinalIgnoreCase) is true &&
                   OtlpConstants.IsGrpcOtlpPath(path);
        if (!HttpMethods.IsPost(context.Request.Method) ||
            (!grpc && !OtlpConstants.IsOtlpPath(path)))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var estimatedBytes = gate.EstimateReservationBytes(context.Request.ContentLength);
        var reserved = await gate.EnterAsync(estimatedBytes, context.RequestAborted).ConfigureAwait(false);
        if (reserved is null)
        {
            await TurnAwayAsync(context, grpc).ConfigureAwait(false);
            return;
        }

        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            gate.Leave(reserved.Value);
        }
    }

    // Backpressure, which an exporter retries. gRPC: a response of trailers only, UNAVAILABLE. HTTP: 503 with
    // Retry-After and an OTLP Status in the encoding of the request.
    private static Task TurnAwayAsync(HttpContext context, bool grpc)
    {
        if (grpc)
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = GrpcContentType;
            context.Response.Headers["grpc-status"] = GrpcStatusUnavailable;
            context.Response.Headers["grpc-message"] = Uri.EscapeDataString(OtlpIngestGate.BusyMessage);
            return Task.CompletedTask;
        }

        context.Response.Headers.RetryAfter = OtlpIngestGate.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        _ = OtlpPayloadParser.TryGetEncoding(context.Request.ContentType, out var encoding);
        return OtlpHttpResult.Failure(StatusCodes.Status503ServiceUnavailable, encoding, OtlpIngestGate.BusyMessage)
            .ExecuteAsync(context);
    }
}
