namespace Nami.Collector.Storage;

/// <summary>One caller at a time, in the order they came, and at most so many in all.</summary>
internal sealed class Turns(int most)
{
    private readonly Lock _gate = new();
    private readonly Queue<TaskCompletionSource> _next = new();
    private int _callers;
    private bool _taken;

    /// <summary>Waits for the turn; false at once when as many callers as may be here are here.</summary>
    internal async Task<bool> EnterAsync(CancellationToken cancellationToken)
    {
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_callers >= most) return false;
            _callers++;
            if (!_taken)
            {
                _taken = true;
                return true;
            }

            _next.Enqueue(turn);
        }

        await using var left = cancellationToken.Register(() => turn.TrySetCanceled(cancellationToken)).ConfigureAwait(false);
        try
        {
            await turn.Task.ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            lock (_gate) _callers--;
            throw;
        }
    }

    internal void Leave()
    {
        lock (_gate)
        {
            _callers--;
            // A caller that went away while it waited is passed over.
            while (_next.TryDequeue(out var turn))
                if (turn.TrySetResult()) return;
            _taken = false;
        }
    }
}
