using DuckDB.NET.Data;
using Microsoft.Extensions.Logging.Abstractions;
using static System.Threading.Volatile;

namespace Nami.Collector.Storage;

internal sealed partial class DuckDbStore : INamiStore
{
    private static readonly StagedInsert<SpanStorageRow> s_spanStage = new(SpanStorageRow.StageTableName,
        SpanStorageRow.CreateStageSql, SpanStorageRow.StageKeyOccurrencesSql, SpanStorageRow.MergeStageSql,
        SpanStorageRow.MergeStageOccurrenceSql, SpanStorageRow.DropStageSql, SpanStorageRow.AppendStageRow,
        SpanStorageRow.InsertSql, SpanStorageRow.AddParameters, SpanStorageRow.InsertPlainSql,
        SpanStorageRow.MergePlainStageSql, SpanStorageRow.AppendStageBatchArrow,
        new RowVersions<SpanStorageRow>(VersionedTable.Spans, static (row, sequence) => row.StampIngest(sequence)),
        static row => row.TraceId);

    private static readonly StagedInsert<LogStorageRow> s_logStage = new(LogStorageRow.StageTableName,
        LogStorageRow.CreateStageSql, LogStorageRow.StageKeyOccurrencesSql, LogStorageRow.MergeStageSql,
        LogStorageRow.MergeStageOccurrenceSql, LogStorageRow.DropStageSql, LogStorageRow.AppendStageRow,
        LogStorageRow.InsertSql, LogStorageRow.AddParameters, LogStorageRow.InsertPlainSql,
        LogStorageRow.MergePlainStageSql, LogStorageRow.AppendStageBatchArrow,
        new RowVersions<LogStorageRow>(VersionedTable.Logs, static (row, sequence) => row.StampIngest(sequence)),
        static row => row.TraceId);

    private const int ArrowBatchThreshold = 64;

    private const int PriorityJobQueueCapacity = 256;
    private const int MaintenanceJobQueueCapacity = 64;

    private static readonly TimeSpan s_shutdownTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_defaultMaxFutureClockSkew = TimeSpan.FromMinutes(5);
    private readonly Func<ValueTask>? _beforeQueue;
    private readonly Func<CancellationToken, ValueTask>? _beforeWrite;
    private readonly Func<CancellationToken, ValueTask>? _beforeWriterLoop;
    private readonly Action<DuckDBConnection> _rollBack;

    private readonly CancellationTokenSource _cts;
    private readonly string _databasePath;
    private readonly DataDirectoryLock? _directoryLock;
    private readonly bool _isInMemory;
    private readonly Channel<WriteJob> _priorityJobs;
    private readonly Channel<WriteJob> _jobs;
    private readonly Channel<WriteJob> _maintenanceJobs;
    private readonly SemaphoreSlim _writerSignal = new(0);
    private readonly Lock _readerStateLock = new();
    private readonly ManualResetEventSlim _checkpointClear = new(initialState: true);
    private readonly ILogger<DuckDbStore> _logger;
    private readonly TimeSpan _maxFutureClockSkew;
    private readonly DuckDBConnection[] _readerConnections;
    private readonly Task[] _readerTasks;
    private readonly Channel<IReadJob>? _reads;
    private readonly Lock _shutdownLock = new();
    private readonly TimeSpan _snapshotLifetime;
    private readonly TimeProvider _timeProvider;
    private readonly Task _writerTask;
    private Task<List<Exception>?>? _shutdownTask;
    private Exception? _writerFailure;
    private int _activeReaders;
    private int _checkpointWaiting;
    private TaskCompletionSource? _readersDrained;
    private int _disposed;
    private ulong _earliestSnapshotExpiryUnixNano;

    public DuckDbStore(
        string databasePath,
        int jobQueueCapacity = 1000,
        int maxConcurrentReads = 8,
        int readQueueCapacity = 1000,
        string? memoryLimit = null,
        int? threads = null,
        string? tempDirectory = null,
        Func<CancellationToken, ValueTask>? beforeWrite = null,
        ILoggerFactory? loggerFactory = null,
        TimeProvider? timeProvider = null,
        TimeSpan? snapshotLifetime = null,
        TimeSpan? maxFutureClockSkew = null,
        bool lockDataDirectory = false,
        bool applyCgroupMemoryDefault = false,
        HostedOptions? hosted = null)
        : this(static value => new DuckDBConnection(value), databasePath, jobQueueCapacity, maxConcurrentReads,
            readQueueCapacity, memoryLimit, threads, tempDirectory, beforeWrite, loggerFactory, timeProvider,
            snapshotLifetime, maxFutureClockSkew, lockDataDirectory, applyCgroupMemoryDefault,
            beforeWriterLoop: null, beforeQueue: null, rollBack: null, hosted)
    {
    }

    internal static DuckDbStore CreateForTesting(
        Func<string, DuckDBConnection> connectionFactory,
        string databasePath,
        int jobQueueCapacity = 1000,
        int maxConcurrentReads = 8,
        int readQueueCapacity = 1000,
        string? memoryLimit = null,
        int? threads = null,
        string? tempDirectory = null,
        Func<CancellationToken, ValueTask>? beforeWrite = null,
        ILoggerFactory? loggerFactory = null,
        TimeProvider? timeProvider = null,
        TimeSpan? snapshotLifetime = null,
        Func<CancellationToken, ValueTask>? beforeWriterLoop = null,
        Func<ValueTask>? beforeQueue = null,
        Action<DuckDBConnection>? rollBack = null,
        TimeSpan? maxFutureClockSkew = null,
        bool lockDataDirectory = false,
        bool applyCgroupMemoryDefault = false,
        HostedOptions? hosted = null) =>
        new(connectionFactory, databasePath, jobQueueCapacity, maxConcurrentReads, readQueueCapacity,
            memoryLimit, threads, tempDirectory, beforeWrite, loggerFactory, timeProvider, snapshotLifetime,
            maxFutureClockSkew, lockDataDirectory, applyCgroupMemoryDefault, beforeWriterLoop, beforeQueue, rollBack, hosted);

    private DuckDbStore(
        Func<string, DuckDBConnection> connectionFactory,
        string databasePath,
        int jobQueueCapacity,
        int maxConcurrentReads,
        int readQueueCapacity,
        string? memoryLimit,
        int? threads,
        string? tempDirectory,
        Func<CancellationToken, ValueTask>? beforeWrite,
        ILoggerFactory? loggerFactory,
        TimeProvider? timeProvider,
        TimeSpan? snapshotLifetime,
        TimeSpan? maxFutureClockSkew,
        bool lockDataDirectory,
        bool applyCgroupMemoryDefault,
        Func<CancellationToken, ValueTask>? beforeWriterLoop,
        Func<ValueTask>? beforeQueue,
        Action<DuckDBConnection>? rollBack,
        HostedOptions? hosted = null)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(jobQueueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentReads);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(readQueueCapacity);
        if (maxFutureClockSkew is { Ticks: < 0 })
            throw new ArgumentOutOfRangeException(nameof(maxFutureClockSkew), maxFutureClockSkew,
                "Future clock skew bound must be non-negative.");
        var resolvedMemoryLimit = MemoryBudget.ResolveForCurrentHost(memoryLimit, applyCgroupMemoryDefault);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _snapshotLifetime = snapshotLifetime ?? TimeSpan.FromMinutes(30);
        _maxFutureClockSkew = maxFutureClockSkew ?? s_defaultMaxFutureClockSkew;
        var resolvedLoggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = resolvedLoggerFactory.CreateLogger<DuckDbStore>();
        _isInMemory = databasePath == ":memory:";
        _databasePath = _isInMemory ? databasePath : Path.GetFullPath(databasePath);
        // The builder quotes a path that holds a separator of the connection string, such as ';' or '='.
        var connectionString = new DuckDBConnectionStringBuilder
        {
            DataSource = _databasePath
        }.ConnectionString;
        _beforeWrite = beforeWrite;
        _beforeWriterLoop = beforeWriterLoop;
        _beforeQueue = beforeQueue;
        // Test seam: the ROLLBACK that ends a transaction a cancelled job left (RollBackLeftTransaction).
        _rollBack = rollBack ?? RollBack;
        _priorityJobs = Channel.CreateBounded<WriteJob>(new BoundedChannelOptions(PriorityJobQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
        _jobs = Channel.CreateBounded<WriteJob>(new BoundedChannelOptions(jobQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
        _maintenanceJobs = Channel.CreateBounded<WriteJob>(new BoundedChannelOptions(MaintenanceJobQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        // DuckDB.NET's *Async methods are synchronous-over-async: the embedded engine has no IO to
        // await, so every read blocks its calling thread for the full query. To keep that blocking
        // off the shared thread pool (Kestrel), reads run on a dedicated set of OS threads, each with
        // its own connection. DuckDB.NET caches one native database instance per file path, so every
        // connection to that file shares the instance and reads are MVCC-concurrent with the writer.
        // In-memory mode has no shared on-disk instance, so its reads are serialized through the
        // single writer connection instead.
        if (_isInMemory)
        {
            _readerConnections = [];
            _readerTasks = [];
            _reads = null;
        }
        else
        {
            _reads = Channel.CreateBounded<IReadJob>(new BoundedChannelOptions(readQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false
            });

            _readerConnections = new DuckDBConnection[maxConcurrentReads];
            _readerTasks = new Task[maxConcurrentReads];
        }

        _cts = new CancellationTokenSource();
        var acquiredConnections = new List<DuckDBConnection>();
        var startedWorkers = new List<Task>();
        try
        {
            if (!_isInMemory)
                _directoryLock = DataDirectoryLock.Acquire(_databasePath, tempDirectory, lockDataDirectory);
            Connection = OpenConnection();
            ConfigureDatabase(Connection, memoryLimit, resolvedMemoryLimit, threads, tempDirectory, _logger);
            // What a question does not fit into memory goes to files on the volume; on a hosted copy strangers ask.
            if (hosted is not null) ExecutePragma(Connection, HostedLimits.SpillSql);
            var resetDerived = InitializeSchema(Connection);
            if (resetDerived || MetricProjectionsNeedRebuild(Connection))
                RebuildMetricProjections(Connection);
            ReadVersionState(Connection);
            if (hosted is not null) Projects = OpenProjects(Connection, hosted);

            // Reader connections use the same connection string as the writer on purpose: DuckDB.NET
            // keys its native-instance cache by file path alone, so an ACCESS_MODE=READ_ONLY token
            // here would be silently ignored on reuse (the writer already opened the instance
            // read-write). Sharing that one instance is exactly what makes these reads MVCC-concurrent.
            // Open every reader connection up front (on this thread) so a failure surfaces loudly and
            // immediately as a startup error, not asynchronously on a background thread.
            for (var i = 0; i < _readerConnections.Length; i++)
                _readerConnections[i] = OpenConnection();

            // No worker may outlive a failed connection initialization.
            _writerTask = Task.Run(WriterLoopAsync, CancellationToken.None);
            startedWorkers.Add(_writerTask);
            for (var i = 0; i < _readerTasks.Length; i++)
            {
                _readerTasks[i] = Task.Factory.StartNew(
                        static state =>
                        {
                            var owner = ((DuckDbStore Store, DuckDBConnection Connection))state!;
                            owner.Store.ReaderLoop(owner.Connection);
                        },
                        (Store: this, Connection: _readerConnections[i]),
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default);
                startedWorkers.Add(_readerTasks[i]);
            }
        }
        catch (Exception error)
        {
            // This also covers a worker-start failure after all connections opened.
            var errors = new List<Exception> { error };
            CompleteWriteChannels();
            _reads?.Writer.TryComplete();
            try { _cts.Cancel(); }
            catch (Exception cancellationError) { errors.Add(cancellationError); }
            foreach (var worker in startedWorkers)
            {
                try { worker.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    // Startup rollback intentionally cancels every already-started worker.
                }
                catch (Exception workerError) { errors.Add(workerError); }
            }
            foreach (var connection in acquiredConnections)
            {
                try { connection.Dispose(); }
                catch (Exception disposalError) { errors.Add(disposalError); }
            }
            try { _directoryLock?.Dispose(); }
            catch (Exception lockError) { errors.Add(lockError); }
            _checkpointClear.Dispose();
            _writerSignal.Dispose();
            _cts.Dispose();
            if (errors.Count > 1)
                throw new AggregateException("DuckDB store initialization and cleanup failed.", errors);
            throw;
        }

        DuckDBConnection OpenConnection()
        {
            var connection = connectionFactory(connectionString);
            acquiredConnections.Add(connection);
            connection.Open();
            return connection;
        }
    }


    private DuckDBConnection Connection { get; }

    public Exception? WriterFailure => Read(ref _writerFailure);

    public async ValueTask DisposeAsync()
    {
        Task<List<Exception>?> shutdown;
        lock (_shutdownLock)
        {
            Write(ref _disposed, 1);
            shutdown = _shutdownTask ??= ShutdownAsync();
        }

        List<Exception>? shutdownErrors;
        try
        {
            shutdownErrors = await shutdown.WaitAsync(s_shutdownTimeout, _timeProvider).ConfigureAwait(false);
        }
        catch (TimeoutException error)
        {
            // The retained task still owns every connection and observes/logs cleanup errors.
            // A later DisposeAsync joins that same task instead of disposing underneath it.
            var timeout = new TimeoutException("DuckDB workers did not stop before shutdown timeout.", error);
            DuckDbStoreLog.ShutdownFailed(_logger, timeout);
            throw new AggregateException("DuckDB store did not shut down cleanly.", timeout);
        }

        if (shutdownErrors is { Count: > 0 })
            throw new AggregateException("DuckDB store did not shut down cleanly.", shutdownErrors);
    }

    private async Task<List<Exception>?> ShutdownAsync()
    {
        // Always dispatch cleanup to the thread pool before touching native resources. The
        // retained task owns cleanup even when DisposeAsync stops waiting after its deadline.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        List<Exception>? shutdownErrors = null;

        CompleteWriteChannels();
        _reads?.Writer.TryComplete();
        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AddShutdownError(ref shutdownErrors, ex);
        }

        var workers = new[] { _writerTask }.Concat(_readerTasks).ToArray();
        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch
        {
            foreach (var worker in workers)
                if (worker.Exception is { } failure)
                    foreach (var error in failure.InnerExceptions)
                        AddShutdownError(ref shutdownErrors, error);
        }

        if (_reads is not null)
        {
            while (_reads.Reader.TryRead(out var leftover))
                leftover.Cancel();
        }

        // Flush the WAL into the main database file and truncate it so the next start is a clean,
        // fast open instead of a WAL replay. Pointless for an in-memory database.
        if (!_isInMemory)
        {
            try
            {
                // No job runs any more; a transaction one of them left open would refuse the checkpoint.
                if (RollBackLeftTransaction(() => _rollBack(Connection)) is { } gaveUp)
                    DuckDbStoreLog.RollbackGaveUp(_logger, gaveUp);
                if (Projects is { } projects && StoreLastCounts(Connection, projects) is { } lost)
                    AddShutdownError(ref shutdownErrors, lost);
                await using var checkpoint = Connection.CreateCommand();
                checkpoint.CommandText = "CHECKPOINT";
                checkpoint.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                // A failed final checkpoint is not data loss (the WAL is replayed on next open), but
                // it must surface and must not abort the rest of teardown — route it into the
                // shutdown AggregateException instead of throwing past Connection.Dispose().
                AddShutdownError(
                    ref shutdownErrors,
                    new InvalidOperationException("DuckDB shutdown CHECKPOINT failed.", ex));
            }
        }

        foreach (var connection in _readerConnections.Append(Connection))
        {
            try { connection.Dispose(); }
            catch (Exception error) { AddShutdownError(ref shutdownErrors, error); }
        }
        try { _directoryLock?.Dispose(); }
        catch (Exception lockError) { AddShutdownError(ref shutdownErrors, lockError); }
        _checkpointClear.Dispose();
        _writerSignal.Dispose();
        _cts.Dispose();
        return shutdownErrors;
    }


    public async ValueTask EnqueueAsync(SpanBatch batch, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (ct.IsCancellationRequested)
            await ValueTask.FromCanceled(ct).ConfigureAwait(false);
        if (batch.Spans.Count is 0)
        {
            return;
        }

        // The store is the last place that holds this rule for every writer; a reader subtracts the unsigned bounds.
        // The batch is refused whole, before it is queued, and the same way on every retry.
        for (var i = 0; i < batch.Spans.Count; i++)
        {
            var span = batch.Spans[i];
            if (span.EndTimeUnixNano < span.StartTimeUnixNano)
                throw new InvalidDataException("Span end time must not precede its start.");
            // duration_ns is stored beside the bounds it is derived from; the tools compute from the bounds
            // (ToolValues.Elapsed). A row whose three numbers disagree would answer differently by column.
            if (span.DurationNs != span.EndTimeUnixNano - span.StartTimeUnixNano)
                throw new InvalidDataException("Span duration must equal its end time minus its start time.");
        }

        var weight = Weigh(batch.Spans, SpanStorageRow.StoredBytes, static row => (row.ProjectId, row.ServiceName));
        await ExecuteWriteAsync(
                (con, token) => WriteBatchInternalAsync(con, batch, weight, token),
                ct)
            .ConfigureAwait(false);
    }


    public Task<StorageStats> GetStorageStatsAsync(
        string projectId,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        return ExecuteReadAsync(con =>
        {
            using var cmd = con.CreateCommand();
            // A session is a session.id that a span or a log record (an event) carries. A trace without one is not a
            // session, and a sender that exports events without traces, as Claude Code does unless its tracing beta
            // is on, still has sessions.
            cmd.CommandText = """
                              SELECT
                                  (SELECT COUNT(*) FROM spans WHERE project_id = $1) as span_count,
                                  (SELECT COUNT(*) FROM (
                                       SELECT session_id FROM spans WHERE project_id = $1 AND session_id IS NOT NULL
                                       UNION
                                       SELECT session_id FROM logs WHERE project_id = $1 AND session_id IS NOT NULL
                                   )) as session_count
                              """;
            cmd.Parameters.Add(new DuckDBParameter { Value = projectId });

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return new StorageStats
                {
                    SpanCount = DuckDbValueReader.Read<long>(reader, 0, 0),
                    SessionCount = DuckDbValueReader.Read<long>(reader, 1, 0)
                };
            }

            return new StorageStats();
        }, ct);
    }

    public async Task InsertLogsAsync(IReadOnlyList<LogStorageRow> logs, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (logs.Count is 0)
            return;

        var knownTimes = logs.Any(static row => row.TimeUnixNano == 0 || row.ObservedTimeUnixNano == 0)
            ? logs.Select(static row => row with
            {
                TimeUnixNano = row.TimeUnixNano is > 0 ? row.TimeUnixNano : null,
                ObservedTimeUnixNano = row.ObservedTimeUnixNano is > 0 ? row.ObservedTimeUnixNano : null
            }).ToArray()
            : logs;
        var weight = Weigh(knownTimes, LogStorageRow.StoredBytes, static row => (row.ProjectId, row.ServiceName));
        var uniqueInBatch = HasUniqueLogKeys(knownTimes);
        await ExecuteWriteAsync(async (con, token) =>
        {
            if (uniqueInBatch)
            {
                try
                {
                    await WriteLogsTransactionAsync(con, knownTimes, weight, useConflictPath: false, token)
                        .ConfigureAwait(false);
                    return;
                }
                catch (DuckDBException error) when (IsPrimaryKeyViolation(error))
                {
                    token.ThrowIfCancellationRequested();
                    WriterInterrupt.Resume();
                }
            }

            await WriteLogsTransactionAsync(con, knownTimes, weight, useConflictPath: true, token)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async ValueTask WriteLogsTransactionAsync(DuckDBConnection con, IReadOnlyList<LogStorageRow> knownTimes,
        WriteWeight weight, bool useConflictPath, CancellationToken token)
    {
        await using var tx = await con.BeginTransactionAsync(token).ConfigureAwait(false);
        using var rollbackUninterrupted = WriterInterrupt.EndBeforeTheTransactionDoes();
        var charge = Charge(con, tx, weight);
        var version = BeginWrite();
        var kept = useConflictPath
            ? InsertRowsStaged(con, tx, knownTimes, s_logStage, token, version: version)
            : InsertRowsPlain(con, tx, knownTimes, s_logStage, token, version);
        var resources = RecordIngestion(con, tx, "logs", version.Sequence,
            knownTimes.Select(static row => new ArrivingResource(row.ProjectId, row.ServiceName, row.ResourceJson)), token);
        await tx.CommitAsync(token).ConfigureAwait(false);
        CommitWrite(version, kept);
        CommitCharge(charge);
        CommitLatestResources(resources);
    }

    private static bool HasUniqueLogKeys(IReadOnlyList<LogStorageRow> rows)
    {
        if (rows.Count is 1) return rows[0].ProjectId is not null && rows[0].LogId is not null;
        var seen = new HashSet<(string ProjectId, string LogId)>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.ProjectId is null || row.LogId is null || !seen.Add((row.ProjectId, row.LogId)))
                return false;
        }

        return true;
    }


    private async Task<T> ExecuteReadAsync<T>(Func<DuckDBConnection, T> read, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        // In-memory mode shares the single writer connection (not safe for concurrent use), so its
        // reads are serialized through the writer queue rather than the dedicated reader pool.
        if (_reads is null)
            return await ExecuteWriteAsync((con, _) => new ValueTask<T>(read(con)),
                cancelAfterClaim: true, ct).ConfigureAwait(false);

        var job = new ReadJob<T>(read, ct);
        await _reads.Writer.WriteAsync(job, ct).ConfigureAwait(false);
        return await job.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<T> ExecutePriorityWriteAsync<T>(
        Func<DuckDBConnection, CancellationToken, ValueTask<T>> operation,
        bool cancelAfterClaim = false,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        var job = new WriteJob<T>(operation, cancelAfterClaim, ct);
        if (_beforeQueue is not null) await _beforeQueue().ConfigureAwait(false);
        try
        {
            await _priorityJobs.Writer.WriteAsync(job, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw QueueClosed();
        }

        SignalWriter();
        job.ArmCancellation();
        return await job.Task.ConfigureAwait(false);
    }

    private async Task<T> ExecuteWriteAsync<T>(Func<DuckDBConnection, CancellationToken, ValueTask<T>> operation,
        bool cancelAfterClaim = false, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        var job = new WriteJob<T>(operation, cancelAfterClaim, ct);
        if (_beforeQueue is not null) await _beforeQueue().ConfigureAwait(false);
        if (!_jobs.Writer.TryWrite(job))
            throw WriteRefused();
        SignalWriter();
        job.ArmCancellation();
        return await job.Task.ConfigureAwait(false);
    }

    private async Task ExecuteWriteAsync(Func<DuckDBConnection, CancellationToken, ValueTask> operation,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        var job = new WriteJob<int>(async (con, token) =>
        {
            await operation(con, token).ConfigureAwait(false);
            return 0;
        }, cancelAfterClaim: false, ct);
        if (_beforeQueue is not null) await _beforeQueue().ConfigureAwait(false);
        if (!_jobs.Writer.TryWrite(job))
            throw WriteRefused();
        SignalWriter();
        job.ArmCancellation();
        try
        {
            await job.Task.ConfigureAwait(false);
        }
        catch (ProjectLimitException refused) when (refused.GapOf is { } project)
        {
            // The refusal rolled back the write it stood in, so the gap needs one of its own.
            await StoreNewsAsync(project).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<T> ExecuteMaintenanceWriteAsync<T>(
        Func<DuckDBConnection, CancellationToken, ValueTask<T>> operation,
        CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        var job = new WriteJob<T>(operation, cancelAfterClaim: true, ct);
        if (_beforeQueue is not null) await _beforeQueue().ConfigureAwait(false);
        try
        {
            await _maintenanceJobs.Writer.WriteAsync(job, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            // Only a failed writer and DisposeAsync close the queue; a caller that raced either is told which.
            throw QueueClosed();
        }

        SignalWriter();
        job.ArmCancellation();
        return await job.Task.ConfigureAwait(false);
    }

    private void CompleteWriteChannels(Exception? error = null)
    {
        _priorityJobs.Writer.TryComplete(error);
        _jobs.Writer.TryComplete(error);
        _maintenanceJobs.Writer.TryComplete(error);
        SignalWriter();
    }

    private void SignalWriter()
    {
        try
        {
            _writerSignal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Store shutdown already disposed the signal after completing the channels.
        }
    }

    private ulong MaxFutureUnixNano()
    {
        var now = NamiTimeConversions.ToUnixNanoUnsigned(_timeProvider.GetUtcNow());
        var skewNanos = checked((ulong)_maxFutureClockSkew.Ticks) * 100UL;
        return ulong.MaxValue - now <= skewNanos ? ulong.MaxValue : now + skewNanos;
    }

    // TryWrite refuses a full queue and a closed one alike. DisposeAsync marks the store disposed before it closes
    // the queue, and a failed writer records its failure before it does, so the state tells the two apart.
    private Exception WriteRefused() =>
        Read(ref _writerFailure) is not null || Read(ref _disposed) is not 0
            ? QueueClosed()
            : new NamiStoreUnavailableException("DuckDB write queue is at capacity.");

    // What a call gets that arrives after the writer failed or after DisposeAsync: the same, whether it arrived
    // before the queue was closed or while it was.
    private Exception QueueClosed() =>
        Read(ref _writerFailure) is { } failure
            ? WriterStopped(failure)
            : new ObjectDisposedException(GetType().FullName);

    private static NamiStoreUnavailableException WriterStopped(Exception failure) =>
        new("DuckDB writer stopped after a failure; the store accepts no further work.", failure);


    /// <summary>
    ///     Ends a transaction that a cancelled job left on the writer's connection. A job's transaction is rolled
    ///     back when the job disposes it, but the interrupt of the job's cancellation can end that ROLLBACK itself.
    ///     An interrupt can also still be pending here, so the statement is tried again; DuckDB's refusal of a
    ///     ROLLBACK without a transaction is the usual answer and means there is nothing to do. Three attempts that
    ///     all failed are the end: the answer is the last failure. The writer stops on it, because the transaction
    ///     may still be open and the next statement on the connection would meet it (ledger N125); shutdown logs it
    ///     and goes on to its CHECKPOINT, whose failure it reports.
    /// </summary>
    internal static Exception? RollBackLeftTransaction(Action rollback)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                rollback();
                return null;
            }
            catch (DuckDBException error) when (error.Message.Contains("no transaction is active",
                                                    StringComparison.Ordinal))
            {
                return null;
            }
            catch (Exception error) when (error is DuckDBException or OperationCanceledException)
            {
                // Interrupted: once more.
                last = error;
            }
        }

        return last;
    }

    private static void RollBack(DuckDBConnection con)
    {
        using var rollback = con.CreateCommand();
        rollback.CommandText = "ROLLBACK";
        rollback.ExecuteNonQuery();
    }

    private void AddShutdownError(ref List<Exception>? errors, Exception error)
    {
        errors ??= [];
        errors.Add(error);
        DuckDbStoreLog.ShutdownFailed(_logger, error);
    }

    /// <summary>What the generated row type of one table gives a batch: its temporary table and the statements on it.</summary>
    private readonly record struct StagedInsert<T>(
        string StageTable,
        string CreateSql,
        string KeyOccurrencesSql,
        string MergeSql,
        string MergeOccurrenceSql,
        string DropSql,
        Action<IDuckDBAppenderRow, T, long> Append,
        string InsertSql,
        Action<DuckDBCommand, T> AddParameters,
        string InsertPlainSql,
        string MergePlainStageSql,
        Action<DuckDBConnection, IReadOnlyList<T>, CancellationToken>? AppendArrow = null,
        RowVersions<T>? Versions = null,
        Func<T, string?>? TraceIdOf = null);

    /// <summary>
    ///     What a <see cref="VersionedTable" /> adds to its batch: the write's number on every row.
    /// </summary>
    private sealed record RowVersions<T>(
        VersionedTable Table,
        Action<T, ulong> Stamp);

    private const int MaxTraceIdIndexLookups = 64;

    private static bool IsPrimaryKeyViolation(DuckDBException error) =>
        error.Message.Contains("Duplicate key", StringComparison.OrdinalIgnoreCase) ||
        error.Message.Contains("violates primary key constraint", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Fast path for batches whose primary keys are all new (the common ingest case): runs a plain INSERT with no
    ///     ON CONFLICT clause, which DuckDB 2.0.1 executes as a direct Batch Insert checked against the primary-key ART
    ///     index without scanning the target table. Throws a DuckDB constraint error if any key already exists, in which
    ///     case the caller rolls back the aborted transaction and retries through <see cref="InsertRowsStaged{T}" />.
    ///     Always returns 0 kept history rows because no existing row was replaced.
    /// </summary>
    private static long InsertRowsPlain<T>(DuckDBConnection con, DbTransaction tx, IReadOnlyList<T> rows,
        in StagedInsert<T> stage, CancellationToken ct, WriteVersion version = default)
    {
        if (rows.Count is 0) return 0;
        if (stage.Versions is { } versions)
            for (var i = 0; i < rows.Count; i++) versions.Stamp(rows[i], version.Sequence);
        using var command = con.CreateCommand();
        command.Transaction = tx;
        // CA2100: every statement below is a constant of the generated row type; the rows are bound parameters or go
        // through the appender.
        if (rows.Count is 1)
        {
            command.CommandText = stage.InsertPlainSql;
            stage.AddParameters(command, rows[0]);
            command.ExecuteNonQuery();
            return 0;
        }

        StageRows(con, command, rows, stage, ct);
        command.CommandText = stage.MergePlainStageSql;
        command.ExecuteNonQuery();
        command.CommandText = stage.DropSql;
        command.ExecuteNonQuery();
        return 0;
    }

    private static void StageRows<T>(DuckDBConnection con, DuckDBCommand command, IReadOnlyList<T> rows,
        in StagedInsert<T> stage, CancellationToken ct)
    {
        // CA2100: CreateSql is a constant of the generated row type.
        command.CommandText = stage.CreateSql;
        command.ExecuteNonQuery();
        if (rows.Count >= ArrowBatchThreshold && stage.AppendArrow is { } appendArrow)
        {
            appendArrow(con, rows, ct);
        }
        else
        {
            using var appender = con.CreateAppender("temp", "main", stage.StageTable);
            for (var i = 0; i < rows.Count; i++)
            {
                if ((i & 0xFF) is 0) ct.ThrowIfCancellationRequested();
                stage.Append(appender.CreateRow(), rows[i], i);
            }
        }
    }

    /// <summary>
    ///     Writes a batch with conflict handling in the caller's transaction: DuckDB's Arrow appender (for batches
    ///     &gt;= 64 on Arrow-eligible tables) or row appender fills a temporary table of the writer's connection, and
    ///     one statement moves the rows into the table, in the order of the batch and under the table's conflict rule.
    ///     A batch that holds a key more than once is moved one occurrence after the other, so a later row meets the
    ///     earlier one as it would in a later batch. When the transaction is rolled back, the temporary table goes with
    ///     it. A batch of one row without active snapshot versioning is one prepared INSERT of bound parameters.
    ///     <para>
    ///         While a snapshot is live, a <see cref="VersionedTable" /> copies any colliding rows visible to a live
    ///         snapshot into its history table (narrowed by <c>trace_id</c> index scan where available), merges with
    ///         <c>RETURNING</c>, and removes unchanged history rows from the history table directly without re-scanning
    ///         the main table. Returns how many rows remain kept.
    ///     </para>
    /// </summary>
    private static long InsertRowsStaged<T>(DuckDBConnection con, DbTransaction tx, IReadOnlyList<T> rows,
        in StagedInsert<T> stage, CancellationToken ct, bool keysUniqueInBatch = false, WriteVersion version = default)
    {
        if (rows.Count is 0) return 0;
        var versions = stage.Versions;
        if (versions is not null)
            for (var i = 0; i < rows.Count; i++) versions.Stamp(rows[i], version.Sequence);
        var keeps = versions is not null && version.KeepsHistory;
        using var command = con.CreateCommand();
        command.Transaction = tx;
        // CA2100: every statement below is a constant of the generated row type; the rows are bound parameters or go
        // through the appender.
        if (rows.Count is 1 && !keeps)
        {
            command.CommandText = stage.InsertSql;
            stage.AddParameters(command, rows[0]);
            command.ExecuteNonQuery();
            return 0;
        }

        StageRows(con, command, rows, stage, ct);

        long occurrences = 1;
        if (!keysUniqueInBatch && stage.KeyOccurrencesSql.Length > 0)
        {
            command.CommandText = stage.KeyOccurrencesSql;
            occurrences = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        long kept = 0;
        if (keeps)
            kept = KeepStagedRows(con, tx, rows, stage, versions!.Table, version, ct);

        List<object[]>? unchangedKeys = null;
        if (occurrences <= 1)
        {
            if (kept > 0)
            {
                command.CommandText = stage.MergeSql + versions!.Table.ReturningKeyVersionSql;
                unchangedKeys = ReadUnchangedKeys(command, versions.Table.KeyColumnCount, version.Sequence, ct);
            }
            else
            {
                command.CommandText = stage.MergeSql;
                command.ExecuteNonQuery();
            }
        }
        else if (kept > 0)
        {
            var keyCount = versions!.Table.KeyColumnCount;
            var unchangedByKey = new Dictionary<object[], bool>(KeyTupleComparer.Instance);
            command.CommandText = stage.MergeOccurrenceSql + versions.Table.ReturningKeyVersionSql;
            command.Prepare();
            var occurrence = new DuckDBParameter();
            command.Parameters.Add(occurrence);
            for (long current = 1; current <= occurrences; current++)
            {
                ct.ThrowIfCancellationRequested();
                occurrence.Value = current;
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var key = new object[keyCount];
                    for (var k = 0; k < keyCount; k++) key[k] = reader.GetValue(k);
                    var resultingSeq = DuckDbValueReader.Read<ulong>(reader, keyCount, 0);
                    unchangedByKey[key] = resultingSeq != version.Sequence;
                }
            }

            command.Parameters.Clear();
            foreach (var (key, unchanged) in unchangedByKey)
            {
                if (unchanged) (unchangedKeys ??= []).Add(key);
            }
        }
        else
        {
            command.CommandText = stage.MergeOccurrenceSql;
            command.Prepare();
            var occurrence = new DuckDBParameter();
            command.Parameters.Add(occurrence);
            for (long current = 1; current <= occurrences; current++)
            {
                ct.ThrowIfCancellationRequested();
                occurrence.Value = current;
                command.ExecuteNonQuery();
            }

            command.Parameters.Clear();
        }

        command.CommandText = stage.DropSql;
        command.ExecuteNonQuery();
        // A record that came again and changed nothing left its row as it was: remove its kept copy from history
        // directly by key without touching the main table.
        if (kept > 0 && unchangedKeys is { Count: > 0 })
            kept -= UnkeepKeys(con, tx, versions!.Table, version.Sequence, unchangedKeys, ct);
        return kept;
    }

    private static long KeepStagedRows<T>(DuckDBConnection con, DbTransaction tx, IReadOnlyList<T> rows,
        in StagedInsert<T> stage, VersionedTable table, WriteVersion version, CancellationToken ct)
    {
        if (table.KeepStagedByTraceIdSql is { } byTraceSql && stage.TraceIdOf is { } traceIdOf)
        {
            var traceIds = new HashSet<string>(StringComparer.Ordinal);
            var canUseTraceIndex = true;
            for (var i = 0; i < rows.Count; i++)
            {
                var traceId = traceIdOf(rows[i]);
                if (traceId is null || (traceIds.Add(traceId) && traceIds.Count > MaxTraceIdIndexLookups))
                {
                    canUseTraceIndex = false;
                    break;
                }
            }

            if (canUseTraceIndex && traceIds.Count > 0)
            {
                using var command = con.CreateCommand();
                command.Transaction = tx;
                // CA2100: VersionedTable builds KeepStagedByTraceIdSql from generated row-type constants.
                command.CommandText = byTraceSql;
                var writeParam = new DuckDBParameter { Value = version.Sequence };
                var snapshotParam = new DuckDBParameter { Value = version.NewestLiveSnapshot };
                var traceParam = new DuckDBParameter();
                command.Parameters.Add(writeParam);
                command.Parameters.Add(snapshotParam);
                command.Parameters.Add(traceParam);
                command.Prepare();
                long kept = 0;
                foreach (var traceId in traceIds)
                {
                    ct.ThrowIfCancellationRequested();
                    traceParam.Value = traceId;
                    kept += command.ExecuteNonQuery();
                }

                return kept;
            }
        }

        return Execute(con, tx, table.KeepStagedSql, version.Sequence, version.NewestLiveSnapshot);
    }

    private static List<object[]>? ReadUnchangedKeys(DuckDBCommand command, int keyCount, ulong writeSequence,
        CancellationToken ct)
    {
        List<object[]>? unchanged = null;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (DuckDbValueReader.Read<ulong>(reader, keyCount, 0) == writeSequence)
                continue;
            var key = new object[keyCount];
            for (var k = 0; k < keyCount; k++) key[k] = reader.GetValue(k);
            (unchanged ??= []).Add(key);
        }

        return unchanged;
    }

    private static long UnkeepKeys(DuckDBConnection con, DbTransaction tx, VersionedTable table, ulong writeSequence,
        List<object[]> unchangedKeys, CancellationToken ct)
    {
        using var command = con.CreateCommand();
        command.Transaction = tx;
        // CA2100: VersionedTable builds UnkeepKeySql from generated row-type constants.
        command.CommandText = table.UnkeepKeySql;
        var seqParam = new DuckDBParameter { Value = writeSequence };
        command.Parameters.Add(seqParam);
        var keyParams = new DuckDBParameter[table.KeyColumnCount];
        for (var k = 0; k < keyParams.Length; k++)
        {
            keyParams[k] = new DuckDBParameter();
            command.Parameters.Add(keyParams[k]);
        }

        command.Prepare();
        long removed = 0;
        for (var i = 0; i < unchangedKeys.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var key = unchangedKeys[i];
            for (var k = 0; k < keyParams.Length; k++) keyParams[k].Value = key[k];
            removed += command.ExecuteNonQuery();
        }

        return removed;
    }

    private sealed class KeyTupleComparer : IEqualityComparer<object[]>
    {
        internal static readonly KeyTupleComparer Instance = new();

        public bool Equals(object[]? x, object[]? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null || x.Length != y.Length) return false;
            for (var i = 0; i < x.Length; i++)
            {
                if (!Equals(x[i], y[i])) return false;
            }

            return true;
        }

        public int GetHashCode(object[] obj)
        {
            var hash = new HashCode();
            for (var i = 0; i < obj.Length; i++) hash.Add(obj[i]);
            return hash.ToHashCode();
        }
    }

    private async Task WriterLoopAsync()
    {
        try
        {
            // Test seam: holds the writer before its first read, which is where the thread pool leaves a writer
            // that it starts late. It receives the token that shutdown cancels.
            if (_beforeWriterLoop is not null)
                await _beforeWriterLoop(_cts.Token).ConfigureAwait(false);
            while (true)
            {
                if (!TryDequeueWriteJob(out var job))
                {
                    if (_priorityJobs.Reader.Completion.IsCompleted &&
                        _jobs.Reader.Completion.IsCompleted &&
                        _maintenanceJobs.Reader.Completion.IsCompleted)
                        break;
                    await _writerSignal.WaitAsync(_cts.Token).ConfigureAwait(false);
                    continue;
                }

                if (!job.TryClaim())
                    continue;
                try
                {
                    await job.ExecuteAsync(Connection, _beforeWrite, _rollBack, _cts.Token).ConfigureAwait(false);
                }
                catch (WriterConnectionUnusableException unusable)
                {
                    // Recorded before the job's caller is answered: whoever sees the refusal sees a store that says
                    // it is stopped, the health check included. Answering first left a moment in which the write was
                    // refused and the store still called itself healthy (ledger N127).
                    Write(ref _writerFailure, unusable);
                    CompleteWriteChannels(unusable);
                    job.OnAborted(WriterStopped(unusable));
                    throw;
                }
                catch (Exception ex)
                {
                    job.OnAborted(ex);
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Store disposal cancels the worker; that is the expected exit path.
        }
        catch (Exception error)
        {
            DuckDbStoreLog.StorageWorkerFailed(_logger, error);
            // No other code runs a queued job. Close the queues before the drain below, so that no job is accepted
            // after it, and keep the task faulted: ShutdownAsync reports the failure of a worker through DisposeAsync.
            Write(ref _writerFailure, error);
            CompleteWriteChannels(error);
            throw;
        }
        finally
        {
            var failure = Read(ref _writerFailure);
            DrainWriteChannel(_priorityJobs.Reader, failure);
            DrainWriteChannel(_jobs.Reader, failure);
            DrainWriteChannel(_maintenanceJobs.Reader, failure);
        }
    }

    private bool TryDequeueWriteJob(out WriteJob job) =>
        _priorityJobs.Reader.TryRead(out job!) ||
        _jobs.Reader.TryRead(out job!) ||
        _maintenanceJobs.Reader.TryRead(out job!);

    private static void DrainWriteChannel(ChannelReader<WriteJob> reader, Exception? failure)
    {
        while (reader.TryRead(out var leftover))
        {
            leftover.OnAborted(failure is null
                ? new OperationCanceledException("Store is shutting down.")
                : WriterStopped(failure));
        }
    }

    // The channel wait and query both stay on this dedicated thread. Shutdown joins
    // every worker before disposing its connection.
    private void ReaderLoop(DuckDBConnection con)
    {
        var reader = _reads!.Reader;
        try
        {
            while (reader.WaitToReadAsync(_cts.Token).AsTask().GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var job))
                {
                    EnterReaderGate();
                    try
                    {
                        job.Execute(con, _cts.Token);
                    }
                    catch (OperationCanceledException oce)
                    {
                        job.Abort(oce);
                    }
                    catch (Exception ex)
                    {
                        job.Abort(ex);
                    }
                    finally
                    {
                        ExitReaderGate();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Store disposal cancels idle readers and active native operations.
        }
    }

    private void EnterReaderGate()
    {
        while (true)
        {
            _checkpointClear.Wait(_cts.Token);
            lock (_readerStateLock)
            {
                if (_checkpointWaiting > 0)
                    continue;
                _activeReaders++;
                return;
            }
        }
    }

    private void ExitReaderGate()
    {
        TaskCompletionSource? drained = null;
        lock (_readerStateLock)
        {
            if (--_activeReaders == 0 && _readersDrained is not null)
            {
                drained = _readersDrained;
                _readersDrained = null;
            }
        }

        drained?.TrySetResult();
    }

    private async ValueTask WriteBatchInternalAsync(
        DuckDBConnection con,
        SpanBatch batch,
        WriteWeight weight,
        CancellationToken ct)
    {
        if (batch.Spans.Count is 0)
            return;

        var folded = FoldRepeatedSpans(batch.Spans);
        try
        {
            await WriteSpansTransactionAsync(con, batch, folded, weight, useConflictPath: false, ct)
                .ConfigureAwait(false);
            return;
        }
        catch (DuckDBException error) when (IsPrimaryKeyViolation(error))
        {
            ct.ThrowIfCancellationRequested();
            WriterInterrupt.Resume();
        }

        await WriteSpansTransactionAsync(con, batch, folded, weight, useConflictPath: true, ct)
            .ConfigureAwait(false);
    }

    private async ValueTask WriteSpansTransactionAsync(
        DuckDBConnection con,
        SpanBatch batch,
        IReadOnlyList<SpanStorageRow> folded,
        WriteWeight weight,
        bool useConflictPath,
        CancellationToken ct)
    {
        await using var tx = await con.BeginTransactionAsync(ct).ConfigureAwait(false);
        using var rollbackUninterrupted = WriterInterrupt.EndBeforeTheTransactionDoes();

        var charge = Charge(con, tx, weight);
        var version = BeginWrite();
        var kept = useConflictPath
            ? InsertRowsStaged(con, tx, folded, s_spanStage, ct, keysUniqueInBatch: true, version)
            : InsertRowsPlain(con, tx, folded, s_spanStage, ct, version);
        var resources = RecordIngestion(con, tx, "traces", version.Sequence,
            batch.Spans.Select(static row => new ArrivingResource(row.ProjectId, row.ServiceName, row.ResourceJson)), ct);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        CommitWrite(version, kept);
        CommitCharge(charge);
        CommitLatestResources(resources);
    }

    /// <summary>
    ///     One row a span: a batch that holds a span more than once is folded to what its occurrences store when they
    ///     are applied one after the other under the table's conflict rule. Every column takes the later occurrence's
    ///     value, and the service name that of the last occurrence that has one. The row keeps the first occurrence's
    ///     place in the batch. The stage moves one occurrence a statement, each over the whole batch: 80 s for the
    ///     3,000 occurrences of one span a request may hold, and the writer served nobody else in that time.
    /// </summary>
    private static IReadOnlyList<SpanStorageRow> FoldRepeatedSpans(IReadOnlyList<SpanStorageRow> rows)
    {
        if (rows.Count < 2) return rows;
        var places = new Dictionary<(string ProjectId, string TraceId, string SpanId), int>(rows.Count);
        List<SpanStorageRow>? folded = null;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var key = (row.ProjectId, row.TraceId, row.SpanId);
            if (!places.TryGetValue(key, out var place))
            {
                places.Add(key, folded?.Count ?? i);
                folded?.Add(row);
                continue;
            }

            // Up to the first repeat the batch is its own folding, and a batch without one is never copied.
            folded ??= [.. rows.Take(i)];
            var earlier = folded[place];
            folded[place] = row.ServiceName is null && earlier.ServiceName is not null
                ? row with { ServiceName = earlier.ServiceName }
                : row;
        }

        return folded ?? rows;
    }

    private static void ConfigureDatabase(
        DuckDBConnection con,
        string? configuredMemoryLimit,
        MemoryBudget.ResolvedMemoryLimit resolvedMemoryLimit,
        int? threads,
        string? tempDirectory,
        ILogger logger)
    {
        // Tuning for a write-heavy embedded store. preserve_insertion_order=false drops the
        // bookkeeping that keeps physical row order — telemetry never needs it — which cuts ingest
        // memory and lifts bulk-write throughput. memory_limit / threads / temp_directory are
        // operator-supplied (trusted config); when unset outside a cgroup-capped container, DuckDB's own
        // defaults apply. Inside a cgroup-capped container, MemoryBudget reserves 25% headroom for .NET
        // NativeAOT + nami-mcp, and an operator limit exceeding safe headroom is capped with a warning.
        ExecutePragma(con, "SET preserve_insertion_order = false");

        if (resolvedMemoryLimit.WasCapped &&
            !string.IsNullOrWhiteSpace(configuredMemoryLimit) &&
            !string.IsNullOrWhiteSpace(resolvedMemoryLimit.EffectiveLiteral))
        {
            DuckDbStoreLog.MemoryLimitCapped(
                logger,
                configuredMemoryLimit.Trim(),
                resolvedMemoryLimit.EffectiveLiteral,
                resolvedMemoryLimit.EffectiveAvailableBytes);
        }

        if (!string.IsNullOrWhiteSpace(resolvedMemoryLimit.EffectiveLiteral))
            ExecutePragma(con, $"SET memory_limit = '{EscapeSqlLiteral(resolvedMemoryLimit.EffectiveLiteral)}'");

        if (threads is > 0)
            ExecutePragma(con, $"SET threads = {threads.Value.ToString(CultureInfo.InvariantCulture)}");

        if (!string.IsNullOrWhiteSpace(tempDirectory))
            ExecutePragma(con, $"SET temp_directory = '{EscapeSqlLiteral(tempDirectory)}'");
    }

    private static void ExecutePragma(DuckDBConnection con, string sql)
    {
        using var cmd = con.CreateCommand();
        // CA2100: the SET statements ConfigureDatabase writes from operator config; strings go through EscapeSqlLiteral.
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // SET ... pragmas take no bound parameters, so operator-supplied values are interpolated.
    // The values are trusted config, but escape single quotes anyway so a stray quote can't break
    // the statement.
    private static string EscapeSqlLiteral(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static bool InitializeSchema(DuckDBConnection con)
    {
        using var transaction = con.BeginTransaction();
        var bootstrapMismatches = FindSchemaMismatches(con, transaction, DuckDbGeneratedSchema.BootstrapTables);
        if (bootstrapMismatches.Count > 0)
        {
            if (HasRows(con, transaction, DuckDbGeneratedSchema.BootstrapTableNames) ||
                HasRows(con, transaction, DuckDbGeneratedSchema.AuthoritativeTableNames))
                throw new NamiSchemaMismatchException("Persisted data has incompatible or missing schema metadata. Use a new database.");
            DropTables(con, transaction, DuckDbGeneratedSchema.BootstrapTableNames);
        }
        CreateSchema(con, transaction, DuckDbGeneratedSchema.BootstrapDdl);

        var stored = ReadSchemaIdentity(con, transaction);
        if (stored is null && HasRows(con, transaction, DuckDbGeneratedSchema.AuthoritativeTableNames))
            throw new NamiSchemaMismatchException("Persisted data has no current schema identity. Use a new database.");
        IReadOnlyList<string> authoritativeMismatches = FindSchemaMismatches(
            con,
            transaction,
            DuckDbGeneratedSchema.AuthoritativeTables, true);
        if (stored is { AuthoritativeSchemaHash: not DuckDbGeneratedSchema.AuthoritativeHash })
            authoritativeMismatches = DuckDbGeneratedSchema.AuthoritativeTableNames;

        var derivedMismatches = FindSchemaMismatches(
            con,
            transaction,
            DuckDbGeneratedSchema.DerivedTables);
        var resetDerived = authoritativeMismatches.Count > 0 || derivedMismatches.Count > 0 ||
                           stored is { DerivedSchemaHash: not DuckDbGeneratedSchema.DerivedHash };

        if (authoritativeMismatches.Count > 0)
        {
            if (HasRows(
                    con,
                    transaction,
                    DuckDbGeneratedSchema.AuthoritativeTableNames))
            {
                var difference = stored is { AuthoritativeSchemaHash: not DuckDbGeneratedSchema.AuthoritativeHash }
                    ? $"stored authoritative DDL hash {stored.AuthoritativeSchemaHash} does not match " +
                      DuckDbGeneratedSchema.AuthoritativeHash
                    : $"incompatible tables: {string.Join(", ", authoritativeMismatches)}";
                throw new NamiSchemaMismatchException(
                    "The authoritative DuckDB schema differs from this build while persisted data exists, " +
                    "and this private build does not migrate earlier schemas. Use a new database; nami will not rewrite or delete " +
                    $"that data automatically. Difference: {difference}");
            }

            // No authoritative rows exist: recreate the whole owned schema and its sequences.
            DropExpectedIndexes(con, transaction, DuckDbGeneratedSchema.AuthoritativeTables);
            DropTables(con, transaction, DuckDbGeneratedSchema.AuthoritativeTableNames);
            CreateSchema(con, transaction, DuckDbGeneratedSchema.DropAuthoritativeSequencesDdl);
        }
        CreateSchema(con, transaction, DuckDbGeneratedSchema.AuthoritativeDdl);
        if (resetDerived)
        {
            DropExpectedIndexes(con, transaction, DuckDbGeneratedSchema.DerivedTables);
            DropTables(con, transaction, DuckDbGeneratedSchema.DerivedTableNames);
        }

        CreateSchema(con, transaction, DuckDbGeneratedSchema.DerivedDdl);
        WriteSchemaIdentity(con, transaction);
        transaction.Commit();

        VerifyPersistedPrimaryKeys(con);
        return resetDerived;
    }

    private static SchemaMetadataRow? ReadSchemaIdentity(DuckDBConnection con, DbTransaction transaction)
    {
        using var command = con.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT " + SchemaMetadataRow.SelectColumnList + " FROM " + SchemaMetadataRow.TableName +
                              " WHERE singleton = 0";
        using var reader = command.ExecuteReader();
        return reader.Read() ? SchemaMetadataRow.MapFromReader(reader) : null;
    }

    private static void WriteSchemaIdentity(DuckDBConnection con, DbTransaction transaction)
    {
        using var command = con.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SchemaMetadataRow.InsertSql;
        SchemaMetadataRow.AddParameters(command, new SchemaMetadataRow
        {
            AuthoritativeSchemaHash = DuckDbGeneratedSchema.AuthoritativeHash,
            DerivedSchemaHash = DuckDbGeneratedSchema.DerivedHash
        });
        command.ExecuteNonQuery();
    }

    private static List<string> FindSchemaMismatches(
        DuckDBConnection con,
        DbTransaction transaction,
        IReadOnlyList<DuckDbExpectedTable> expectedTables,
        bool allowMissingNonUniqueIndexes = false)
    {
        var mismatches = new List<string>();
        foreach (var table in expectedTables)
        {
            var actual = ReadColumns(con, transaction, table.Name);
            var tableMatches = actual.Count == table.Columns.Length;
            for (var ordinal = 0; tableMatches && ordinal < actual.Count; ordinal++)
                tableMatches = ColumnMatches(actual[ordinal], table.Columns[ordinal]);

            if (!tableMatches || !IndexesMatch(con, transaction, table, allowMissingNonUniqueIndexes))
                mismatches.Add(table.Name);
        }

        return mismatches;
    }

    private static List<ActualColumn> ReadColumns(
        DuckDBConnection con,
        DbTransaction transaction,
        string table)
    {
        var columns = new List<ActualColumn>();
        using var command = con.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              SELECT column_name, data_type, is_nullable, column_default
                              FROM duckdb_columns()
                              WHERE schema_name = 'main' AND table_name = $1
                              ORDER BY column_index
                              """;
        AddParameters(command, table);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            columns.Add(new ActualColumn(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetBoolean(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return columns;
    }

    private static bool ColumnMatches(ActualColumn actual, DuckDbExpectedColumn expected) =>
        string.Equals(actual.Name, expected.Name, StringComparison.Ordinal) &&
        string.Equals(
            NormalizeDuckDbType(actual.Type),
            NormalizeDuckDbType(expected.SqlType),
            StringComparison.Ordinal) &&
        actual.Nullable != expected.Required &&
        DefaultsMatch(actual.Default, expected.DefaultSql);

    private static bool IndexesMatch(
        DuckDBConnection con,
        DbTransaction transaction,
        DuckDbExpectedTable table,
        bool allowMissingNonUniqueIndexes = false)
    {
        var actualIndexes = new Dictionary<
            string,
            (string Table, bool Unique, string[] Columns)>(StringComparer.Ordinal);
        using (var command = con.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                                  SELECT index_name, table_name, is_unique, expressions
                                  FROM duckdb_indexes()
                                  WHERE schema_name = 'main' AND table_name = $1
                                  """;
            AddParameters(command, table.Name);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!actualIndexes.TryAdd(
                        reader.GetString(0),
                        (reader.GetString(1),
                            reader.GetBoolean(2),
                            ParseDuckDbIndexExpressions(reader.GetString(3)))))
                {
                    return false;
                }
            }
        }

        if (actualIndexes.Count > table.Indexes.Length ||
            (!allowMissingNonUniqueIndexes && actualIndexes.Count != table.Indexes.Length) ||
            actualIndexes.Keys.Any(name => table.Indexes.All(expected => expected.Name != name))) return false;

        foreach (var expected in table.Indexes)
        {
            if (!actualIndexes.TryGetValue(expected.Name, out var actual))
            {
                // Declared nonunique indexes contain no authoritative facts. Missing ones
                // are recreated by the normal generated DDL before exposing the store.
                if (allowMissingNonUniqueIndexes && !expected.Unique) continue;
                return false;
            }

            if (!string.Equals(actual.Table, table.Name, StringComparison.Ordinal) ||
                actual.Unique != expected.Unique ||
                !actual.Columns.SequenceEqual(expected.Columns, StringComparer.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string[] ParseDuckDbIndexExpressions(string expressions)
    {
        var value = expressions.Trim();
        if (value is ['[', _, ..] && value[^1] == ']')
            value = value[1..^1];
        if (value.Length is 0)
            return [];

        // DuckDB lists a keyword column (e.g. saved_queries.name) as a string literal of the
        // quoted identifier, '"name"', so both quote layers come off.
        return [.. value.Split(',')
            .Select(static column => column.Trim().Trim('\'').Trim('"'))];
    }

    private static string NormalizeDuckDbType(string value)
    {
        var normalized = value.Trim().ToUpperInvariant();
        if (normalized.StartsWith("VARCHAR", StringComparison.Ordinal))
            return "VARCHAR";
        return normalized switch
        {
            "TIMESTAMP WITH TIME ZONE" => "TIMESTAMPTZ",
            "TIMESTAMP WITHOUT TIME ZONE" => "TIMESTAMP",
            _ => normalized
        };
    }

    private static bool DefaultsMatch(string? actual, string? expected)
    {
        if (actual is null || expected is null)
            return actual is null && expected is null;

        return string.Equals(Normalize(actual), Normalize(expected), StringComparison.Ordinal);

        // The rewrite runs before the parentheses are trimmed: trimming first cut the closing
        // parenthesis off CAST(...) so the rewrite could never match.
        static string Normalize(string value) => string.Concat(
                value.Where(static character => !char.IsWhiteSpace(character)))
            .ToUpperInvariant()
            .Replace("\"", "", StringComparison.Ordinal)
            // DuckDB reports a uuid()::varchar default as CAST(uuid() AS VARCHAR).
            .Replace("CAST(UUID()ASVARCHAR)", "UUID()::VARCHAR", StringComparison.Ordinal)
            .Trim('(', ')');
    }

    private static bool HasRows(
        DuckDBConnection con,
        DbTransaction transaction,
        IReadOnlyList<string> tables)
    {
        foreach (var table in tables)
        {
            if (!TableExists(con, transaction, table))
                continue;

            using var command = con.CreateCommand();
            command.Transaction = transaction;
            // CA2100: the table name is one of the generated schema's tables, quoted by QuoteIdentifier.
            command.CommandText = string.Concat(
                "SELECT EXISTS (SELECT 1 FROM ",
                QuoteIdentifier(table),
                " LIMIT 1)");
            if (command.ExecuteScalar() is true)
                return true;
        }

        return false;
    }

    private static bool TableExists(
        DuckDBConnection con,
        DbTransaction transaction,
        string table)
    {
        using var command = con.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              SELECT count(*)
                              FROM duckdb_tables()
                              WHERE schema_name = 'main' AND table_name = $1
                              """;
        AddParameters(command, table);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) is 1;
    }

    private static void CreateSchema(
        DuckDBConnection con,
        DbTransaction transaction,
        IEnumerable<string> statements)
    {
        foreach (var statement in statements)
            ExecuteSchemaSql(con, transaction, statement);
    }

    private static void DropTables(
        DuckDBConnection con,
        DbTransaction transaction,
        IEnumerable<string> tables)
    {
        foreach (var table in tables)
            ExecuteSchemaSql(con, transaction, $"DROP TABLE IF EXISTS {QuoteIdentifier(table)}");
    }

    private static void DropExpectedIndexes(
        DuckDBConnection con,
        DbTransaction transaction,
        IEnumerable<DuckDbExpectedTable> tables)
    {
        foreach (var index in tables.SelectMany(static table => table.Indexes))
            ExecuteSchemaSql(con, transaction, $"DROP INDEX IF EXISTS {QuoteIdentifier(index.Name)}");
    }

    private static void ExecuteSchemaSql(
        DuckDBConnection con,
        DbTransaction transaction,
        string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return;
        using var command = con.CreateCommand();
        command.Transaction = transaction;
        // CA2100: sql is the generated schema's DDL (DuckDbGeneratedSchema); nothing from a request reaches it.
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void AddParameters(DuckDBCommand command, params object[] values)
    {
        foreach (var value in values)
            command.Parameters.Add(new DuckDBParameter { Value = value });
    }

    private static string QuoteIdentifier(string value) =>
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static void VerifyPersistedPrimaryKeys(DuckDBConnection con)
    {
        foreach (var table in DuckDbGeneratedSchema.AuthoritativeTables
                     .Concat(DuckDbGeneratedSchema.DerivedTables))
        {
            var columns = table.Columns
                .Where(static column => column.PrimaryKeyOrdinal >= 0)
                .OrderBy(static column => column.PrimaryKeyOrdinal)
                .Select(static column => column.Name);
            VerifyPersistedPrimaryKey(con, table.Name, string.Join(',', columns));
        }
    }

    private static void VerifyPersistedPrimaryKey(DuckDBConnection con, string table, string expectedCsv)
    {
        if (expectedCsv.Length is 0)
            return;

        var expected = expectedCsv.Split(',').ToHashSet(StringComparer.Ordinal);
        var actual = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
                          SELECT unnest(constraint_column_names)
                          FROM duckdb_constraints()
                          WHERE table_name = $1 AND constraint_type = 'PRIMARY KEY'
                          """;
        cmd.Parameters.Add(new DuckDBParameter { Value = table });
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            actual.Add(reader.GetString(0));

        if (!expected.SetEquals(actual))
        {
            throw new InvalidOperationException(
                $"Persisted table '{table}' has primary key ({string.Join(", ", actual.Order(StringComparer.Ordinal))}); " +
                $"this build requires ({string.Join(", ", expected.Order(StringComparer.Ordinal))}).");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Read(ref _disposed) is not 0, this);

    private sealed record ActualColumn(string Name, string Type, bool Nullable, string? Default);


    private abstract class WriteJob
    {
        public abstract bool TryClaim();

        public abstract ValueTask ExecuteAsync(DuckDBConnection con, Func<CancellationToken, ValueTask>? beforeWrite,
            Action<DuckDBConnection> rollBack, CancellationToken ct);

        public virtual void OnAborted(Exception error)
        {
        }
    }

    private sealed class WriteJob<TResult>(
        Func<DuckDBConnection, CancellationToken, ValueTask<TResult>> action,
        bool cancelAfterClaim,
        CancellationToken cancellationToken)
        : WriteJob
    {
        private readonly TaskCompletionSource<TResult> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private CancellationTokenRegistration _cancellationRegistration;
        private int _state;

        public Task<TResult> Task => _tcs.Task;

        public void ArmCancellation()
        {
            _cancellationRegistration = cancellationToken.Register(
                static state => ((WriteJob<TResult>)state!).CancelBeforeClaim(),
                this);
            if (Read(ref _state) is not 0)
                _cancellationRegistration.Dispose();
        }

        public override bool TryClaim()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) is not 0)
            {
                _cancellationRegistration.Dispose();
                return false;
            }

            _cancellationRegistration.Dispose();
            return true;
        }

        public override async ValueTask ExecuteAsync(DuckDBConnection con, Func<CancellationToken, ValueTask>? beforeWrite,
            Action<DuckDBConnection> rollBack, CancellationToken ct)
        {
            // Accepted ingestion finishes independently of the caller; reads and maintenance
            // retain request cancellation while they own the writer connection.
            using var linkedCancellation = cancelAfterClaim
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken)
                : null;
            var token = linkedCancellation?.Token ?? ct;
            WriterConnectionUnusableException? unusable = null;
            try
            {
                var delivery = WriterInterrupt.Begin(con);
                var interrupt = token.Register(delivery.Deliver);
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (beforeWrite is not null)
                        await beforeWrite(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var result = await action(con, token).ConfigureAwait(false);
                    _tcs.TrySetResult(result);
                }
                finally
                {
                    // An action ends its interrupts before its transaction ends (WriterInterrupt), so none should
                    // land on the ROLLBACK. If one did, DuckDB's transaction is still open and aborted: this ends it
                    // for DuckDB, so that the shutdown CHECKPOINT runs. It does not repair DuckDB.NET, whose
                    // connection still counts the transaction as its own and refuses the next BeginTransaction; that
                    // refusal stops the writer (below).
                    await interrupt.DisposeAsync().ConfigureAwait(false);
                    WriterInterrupt.End();
                    // Given up: the transaction may still be open and aborted, so the next statement on this
                    // connection would meet it. Like the refused BeginTransaction below this is not one failed job:
                    // the writer stops and says why (ledger N125).
                    if (token.IsCancellationRequested && RollBackLeftTransaction(() => rollBack(con)) is { } gaveUp)
                        unusable = new WriterConnectionUnusableException(gaveUp);
                }
            }
            catch (InvalidOperationException ex) when (ex.Message == "Already in a transaction.")
            {
                // DuckDB.NET's refusal of BeginTransaction on a connection that an interrupted ROLLBACK left with a
                // transaction it can no longer end. No later write can succeed on this connection, so this is not
                // one failed job: the writer stops, as it does when its loop fails. The loop answers the caller, after
                // it has recorded why.
                unusable = new WriterConnectionUnusableException(ex);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                // After a rollback that was given up the loop answers the caller, once it has recorded why the writer
                // stops.
                if (unusable is null) _tcs.TrySetCanceled(token);
            }
            catch (OperationCanceledException oce)
            {
                _tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
            finally
            {
                await _cancellationRegistration.DisposeAsync().ConfigureAwait(false);
            }

            if (unusable is not null)
                throw unusable;
        }

        public override void OnAborted(Exception error)
        {
            _cancellationRegistration.Dispose();
            if (error is OperationCanceledException oce)
                _tcs.TrySetCanceled(oce.CancellationToken);
            else
                _tcs.TrySetException(error);
        }

        private void CancelBeforeClaim()
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) is 0)
                _tcs.TrySetCanceled(cancellationToken);
        }
    }

    /// <summary>The writer's connection refuses a new transaction; the writer loop ends with this failure.</summary>
    private sealed class WriterConnectionUnusableException(Exception inner) : InvalidOperationException(
        "The writer's connection was left in a transaction that it cannot end; the writer stops.", inner);

    /// <summary>
    ///     The interrupt of the job that runs on the writer. A job's cancellation interrupts the statement in
    ///     flight; it must not interrupt the ROLLBACK that ends the job's transaction, because DuckDB.NET then keeps
    ///     a transaction it can neither end nor replace. An action declares
    ///     <see cref="EndBeforeTheTransactionDoes" /> right after its transaction, so that it is disposed first: from
    ///     then on no interrupt is delivered, and one that is being delivered has returned. DuckDB forgets an
    ///     interrupt when the next statement starts.
    /// </summary>
    private sealed class WriterInterrupt(DuckDBConnection con)
    {
        private static readonly AsyncLocal<WriterInterrupt?> s_current = new();
        private readonly Lock _gate = new();
        private bool _ended;

        internal static WriterInterrupt Begin(DuckDBConnection con) => s_current.Value = new WriterInterrupt(con);

        internal static void End() => s_current.Value = null;

        internal static Ending EndBeforeTheTransactionDoes() => new(s_current.Value);

        internal static void Resume() => s_current.Value?.ResumeDelivery();

        internal void Deliver()
        {
            lock (_gate)
            {
                if (!_ended) con.NativeConnection.Interrupt();
            }
        }

        private void EndDelivery()
        {
            lock (_gate) _ended = true;
        }

        private void ResumeDelivery()
        {
            lock (_gate) _ended = false;
        }

        internal readonly struct Ending(WriterInterrupt? interrupt) : IDisposable
        {
            public void Dispose() => interrupt?.EndDelivery();
        }
    }

    private interface IReadJob
    {
        void Execute(DuckDBConnection con, CancellationToken shutdownToken);
        void Cancel();
        void Abort(Exception error);
    }

    private sealed class ReadJob<TResult>(Func<DuckDBConnection, TResult> read, CancellationToken ct) : IReadJob
    {
        private readonly TaskCompletionSource<TResult> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TResult> Task => _tcs.Task;

        // Runs on a dedicated reader thread. RunContinuationsAsynchronously guarantees the awaiting
        // caller's continuation resumes on the thread pool, never inline on this reader thread.
        public void Execute(DuckDBConnection con, CancellationToken shutdownToken)
        {
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdownToken);
            var token = linkedCancellation.Token;
            try
            {
                using var interrupt = token.Register(con.NativeConnection.Interrupt);
                token.ThrowIfCancellationRequested();
                var result = read(con);
                token.ThrowIfCancellationRequested();
                _tcs.TrySetResult(result);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                _tcs.TrySetCanceled(token);
            }
            catch (OperationCanceledException oce)
            {
                _tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }

        public void Cancel() => _tcs.TrySetCanceled();

        public void Abort(Exception error)
        {
            if (error is OperationCanceledException oce)
                _tcs.TrySetCanceled(oce.CancellationToken);
            else
                _tcs.TrySetException(error);
        }
    }
}
