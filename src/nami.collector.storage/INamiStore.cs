namespace Nami.Collector.Storage;

internal sealed class NamiStoreUnavailableException(string? message, Exception? innerException)
    : InvalidOperationException(message, innerException)
{
    public NamiStoreUnavailableException(string? message) : this(message, null) { }
}

/// <summary>A question that needs more memory than the store may use for one.</summary>
internal sealed class QuestionTooLargeException(Exception? innerException)
    : InvalidOperationException("The question needs more memory than the database may use.", innerException);

internal sealed class NamiSchemaMismatchException(string? message, Exception? innerException)
    : InvalidOperationException(message, innerException)
{
    public NamiSchemaMismatchException(string? message) : this(message, null) { }
}

internal interface INamiStore : IAsyncDisposable
{
    /// <summary>
    ///     What one tool reads on a snapshot: the one named, or a new one when <paramref name="snapshotId" /> is
    ///     null. Every tool answer comes from here.
    /// </summary>
    Task<AnalyticalResult> QueryAnalyticsAsync(string projectId, string? snapshotId, AnalyticalQuery query,
        CancellationToken ct = default);

    ValueTask EnqueueAsync(SpanBatch batch, CancellationToken ct = default);
    Task InsertLogsAsync(IReadOnlyList<LogStorageRow> logs, CancellationToken ct = default);

    Task InsertMetricsAsync(IReadOnlyList<MetricSeriesRow> series,
        IReadOnlyList<MetricObservationRow> observations, CancellationToken ct = default);

    /// <summary>
    ///     Removes every record older than the cutoff, in the order and the number of passes the schema needs, and
    ///     reclaims the space when anything was removed, within a bounded time if shutdown cancels the sweep.
    ///     Beside it only the deletion of a hosted project removes recorded telemetry (<see cref="DeleteProjectAsync" />), and the
    ///     next value of a metric stream of such a project the one before it (<see cref="InsertMetricsAsync" />).
    /// </summary>
    Task<(long Logs, long Spans, long MetricPoints, long MetricSeries)> DeleteExpiredAsync(ulong cutoffUnixNano,
        CancellationToken ct = default);

    /// <summary>
    ///     The failure that stopped the writer, or null while it runs. Reads of a file store go on after it, on
    ///     their own connections, so a read that succeeds says nothing about writes.
    /// </summary>
    Exception? WriterFailure => null;

    /// <summary>The projects strangers created on this copy, with their limits; null on every copy but a hosted one.</summary>
    HostedProjects? Projects => null;

    /// <summary>Creates a hosted project whose keys have these hashes, the sample or somebody's own, or says why nami takes no more.</summary>
    Task<(HostedProject? Project, Refusal? Refusal)> CreateProjectAsync(string readKeyHash, string ingestKeyHash, bool sample = false,
        CancellationToken ct = default) => throw new NotSupportedException();

    /// <summary>The hosted project a key opens, by the key's hash, or null. Whoever comes with a key uses the project.</summary>
    ValueTask<ProjectKey?> OpenProjectAsync(string keyHash) => new((ProjectKey?)null);

    /// <summary>What stands in the way of an export of a hosted project; the start of a gap is stored before this answers.</summary>
    ValueTask<Refusal?> RefuseExportAsync(HostedProject project) => new((Refusal?)null);

    /// <summary>Deletes a hosted project with everything in it; its keys open nothing from the first moment on.</summary>
    Task DeleteProjectAsync(HostedProject project, CancellationToken ct = default) => throw new NotSupportedException();

    /// <summary>Gives the database's buffers back to the operating system; the next read fills them again.</summary>
    Task ReleaseBuffersAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>The hourly round of a hosted copy; does nothing on every other one.</summary>
    Task<int> SweepProjectsAsync(CancellationToken ct = default) => Task.FromResult(0);

    /// <summary>Persists the current running time and UTC timestamp for a hosted copy; does nothing on every other one.</summary>
    Task RecordRunningTimeAsync(CancellationToken ct = default) => Task.CompletedTask;

    StorageFileMetrics GetStorageFileMetrics();
    Task<StorageStats> GetStorageStatsAsync(string projectId, CancellationToken ct = default);
}
