using System.Data;
using System.Data.Common;
using System.Globalization;
using DuckDB.NET.Data;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using ThreadState = System.Threading.ThreadState;

namespace Nami.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
public sealed class StorageLifetimeTests(TestContext context)
{
    [TestMethod]
    [DataRow(0, 1, 1, "jobQueueCapacity", ArgumentsDisplayName = "Invalid writer capacity")]
    [DataRow(1, 0, 1, "maxConcurrentReads", ArgumentsDisplayName = "Invalid reader count")]
    [DataRow(1, 1, 0, "readQueueCapacity", ArgumentsDisplayName = "Invalid reader capacity")]
    public void Open_InvalidCapacity_DoesNotAcquireConnections(
        int writes, int readers, int reads, string parameter)
    {
        var connections = new Connections();

        var failure = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            DuckDbStore.CreateForTesting(connections.Create, DatabasePath("invalid.duckdb"), writes, readers, reads));

        Assert.AreEqual(parameter, failure.ParamName);
        Assert.IsEmpty(connections.Items);
    }

    /// <summary>
    ///     NAMI_DATA_PATH is a path of the file system, not a piece of a connection string: characters that
    ///     separate or quote the parts of a connection string are part of the path.
    /// </summary>
    [TestMethod]
    [DataRow("semi;colon", ArgumentsDisplayName = "Semicolon")]
    [DataRow("equals=sign", ArgumentsDisplayName = "Equals sign")]
    [DataRow("single'quote", ArgumentsDisplayName = "Single quote")]
    [DataRow("all;of='them'", ArgumentsDisplayName = "Semicolon, equals sign and quotes")]
    public async Task Open_PathWithConnectionStringCharacters_StoresInThatFile(string directory)
    {
        var path = Path.Combine(DatabasePath(directory), "nami.duckdb");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var store = new DuckDbStore(path))
            await SeedTrace(store, context.CancellationToken);

        Assert.IsTrue(File.Exists(path), path);
        await using var reopened = new DuckDbStore(path);
        Assert.ContainsSingle((await reopened.ReadSnapshotAsync("default", ct: context.CancellationToken)).Spans);
    }

    /// <summary>
    ///     The helpers that read a store's file for other tests take a path as the store does: a separator or a
    ///     quote of a connection string in it is part of the path.
    /// </summary>
    [TestMethod]
    public async Task TestHelpers_PathWithConnectionStringCharacters_ReadThatFile()
    {
        var path = Path.Combine(DatabasePath("all;of='them'"), "nami.duckdb");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var store = new DuckDbStore(path))
            await SeedTrace(store, context.CancellationToken);

        Assert.ContainsSingle(StoreDump.Read(path)["spans"]);
        Assert.AreEqual("1", Assert.ContainsSingle(
            ClaudeCode.StoredRows.Rows(path, "SELECT count(*)::VARCHAR FROM spans"))[0]);
    }

    /// <summary>
    ///     The store that the collector's own registration builds takes the registered clock, as the endpoints and
    ///     retention do: a capture time, a receipt time and a snapshot's lifetime are read from one clock.
    /// </summary>
    [TestMethod]
    public async Task Open_ByTheCollectorRegistration_ReadsTheRegisteredClock()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var host = await CollectorHost.StartAsync(DatabasePath("registered-clock.duckdb"),
            context.CancellationToken, clock: clock);

        var first = await host.Store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        clock.Advance(TimeSpan.FromHours(1));
        var second = await host.Store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        Assert.AreEqual(TestData.s_now, first.CapturedAt);
        Assert.AreEqual(TestData.s_now.AddHours(1), second.CapturedAt);
    }

    [TestMethod]
    public async Task Open_SecondReaderFails_DisposesEveryAcquiredConnection()
    {
        var path = DatabasePath("failed-open.duckdb");
        var expected = new InvalidOperationException("Injected reader-open failure.");
        var connections = new Connections { FailOpenAt = 2, OpenFailure = expected };

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() =>
            DuckDbStore.CreateForTesting(connections.Create, path, maxConcurrentReads: 3));

        Assert.AreSame(expected, failure);
        Assert.HasCount(3, connections.Items);
        foreach (var connection in connections.Items)
        {
            Assert.AreEqual(1, connection.DisposeCalls);
            Assert.AreEqual(ConnectionState.Closed, connection.State);
        }

        await using var reopened = new DuckDbStore(path);
        Assert.AreEqual(0L, (await reopened.GetStorageStatsAsync("default", context.CancellationToken)).SpanCount);
    }

    [TestMethod]
    public async Task Reads_AfterIdle_StayOnTheSameDedicatedThread()
    {
        var connections = new Connections();
        await using var store = DuckDbStore.CreateForTesting(connections.Create,
            DatabasePath("reader-thread.duckdb"), maxConcurrentReads: 1);
        var reader = connections.Items[1];
        Thread? originalThread = null;

        for (var cycle = 0; cycle < 3; cycle++)
        {
            var stats = await store.GetStorageStatsAsync("default", context.CancellationToken);
            Assert.AreEqual(0L, stats.SpanCount);
            var thread = reader.LastReadThread;
            Assert.IsNotNull(thread);
            Assert.IsFalse(thread.IsThreadPoolThread);
            originalThread ??= thread;
            Assert.AreSame(originalThread, thread);

            // Observe the worker returning to its empty-channel wait before submitting again.
            // The old async loop instead left this dedicated thread in the Stopped state.
            Assert.IsTrue(SpinWait.SpinUntil(() =>
                    (thread.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0,
                TimeSpan.FromSeconds(10)), "Reader did not reach an idle state.");
            Assert.AreNotEqual(ThreadState.Stopped, thread.ThreadState & ThreadState.Stopped);
        }
    }

    [TestMethod]
    public async Task Reads_CanceledWhileQueueIsFull_DoNotExecuteOrShareTheConnection()
    {
        var connections = new Connections();
        using var gate = new ReadGate(context.CancellationToken);
        await using var store = DuckDbStore.CreateForTesting(connections.Create,
            DatabasePath("reader-queue.duckdb"), maxConcurrentReads: 1, readQueueCapacity: 1);
        connections.Items[1].BeforeRead = gate.BlockFirstRead;

        var first = store.GetStorageStatsAsync("default", context.CancellationToken);
        try
        {
            await gate.Entered.WaitAsync(context.CancellationToken);
            var second = store.GetStorageStatsAsync("default", context.CancellationToken);
            using var cancellation = new CancellationTokenSource();
            var rejected = store.GetStorageStatsAsync("default", cancellation.Token);
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(second.IsCompleted);
            await cancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => rejected);
            Assert.AreEqual(1, gate.Executions);

            gate.Release();
            Assert.AreEqual(0L, (await first).SpanCount);
            Assert.AreEqual(0L, (await second).SpanCount);
            Assert.AreEqual(2, gate.Executions);
        }
        finally
        {
            gate.Release();
        }
    }

    [TestMethod]
    public async Task Checkpoint_WithActiveMvccReader_QuiescesAndCompletesWithoutAbortingRead()
    {
        var connections = new Connections();
        using var gate = new ReadGate(context.CancellationToken);
        await using var store = DuckDbStore.CreateForTesting(connections.Create,
            DatabasePath("checkpoint-quiesce.duckdb"), maxConcurrentReads: 1,
            timeProvider: new FakeTimeProvider(TestData.s_now));
        await SeedTrace(store, context.CancellationToken);

        // Hold an active MVCC reader transaction open while CheckpointAsync runs on the writer.
        connections.Items[1].BeforeRead = gate.BlockFirstRead;
        var readTask = store.QueryAnalyticsAsync("default", null,
            new SourcesStatusQuery(new WindowSpec(null, TimeSpan.FromHours(1), null)),
            context.CancellationToken);
        Task? checkpointTask = null;
        try
        {
            await gate.Entered.WaitAsync(context.CancellationToken);
            checkpointTask = store.CheckpointAsync(context.CancellationToken);

            // Checkpoint waits for the active reader instead of failing with DuckDBException or aborting it.
            await Task.Delay(TimeSpan.FromMilliseconds(50), context.CancellationToken);
            Assert.IsFalse(checkpointTask.IsCompleted, "CHECKPOINT should wait until active MVCC reader finishes.");
        }
        finally
        {
            gate.Release();
        }

        var readResult = await readTask;
        Assert.IsTrue(readResult is SourcesStatusQueryResult, $"Expected SourcesStatusQueryResult, got {readResult}.");
        Assert.IsNotNull(checkpointTask);
        await checkpointTask;
        Assert.IsGreaterThanOrEqualTo(1, connections.Items[0].CheckpointCalls);
    }

    [TestMethod]
    public async Task CreateLiveSnapshot_WhenIngestQueueIsFull_BypassesIngestAndMaintenanceQueues()
    {
        var gate = new WriteGate();
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(DatabasePath("priority-snapshot.duckdb"),
            jobQueueCapacity: 1, maxConcurrentReads: 1, beforeWrite: gate.WaitAsync, timeProvider: clock);

        var firstWrite = SeedTrace(store, context.CancellationToken);
        try
        {
            await gate.Entered.Task.WaitAsync(context.CancellationToken);
            // Fill the single-slot ingest queue and prove a third ingest write is refused.
            var secondWrite = SeedTrace(store, context.CancellationToken);
            await Assert.ThrowsExactlyAsync<NamiStoreUnavailableException>(() =>
                SeedTrace(store, context.CancellationToken));

            // Queue a maintenance checkpoint behind ingest, then issue a live MCP analytical read (CreateLiveSnapshot).
            var checkpoint = store.CheckpointAsync(context.CancellationToken);
            var analytics = store.QueryAnalyticsAsync("default", null,
                new SourcesStatusQuery(new WindowSpec(null, TimeSpan.FromHours(1), null)),
                context.CancellationToken);

            gate.Release();
            var result = await analytics;
            Assert.IsTrue(result is SourcesStatusQueryResult, $"Expected SourcesStatusQueryResult, got {result}.");
            await secondWrite;
            await checkpoint;
        }
        finally
        {
            gate.Release();
            await firstWrite.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [TestMethod]
    public async Task Dispose_ActiveWorkersOutliveTimeout_RetainsConnectionsUntilBothStop()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        var connections = new Connections();
        var writeGate = new WriteGate();
        using var readGate = new ReadGate(context.CancellationToken);
        var store = DuckDbStore.CreateForTesting(connections.Create, DatabasePath("shutdown.duckdb"),
            maxConcurrentReads: 1, beforeWrite: writeGate.WaitAsync, timeProvider: clock);
        connections.Items[1].BeforeRead = readGate.BlockRead;

        var write = SeedTrace(store, context.CancellationToken);
        Task<StorageStats> read;
        try
        {
            await writeGate.Entered.Task.WaitAsync(context.CancellationToken);
            read = store.GetStorageStatsAsync("default", context.CancellationToken);
            await readGate.Entered.WaitAsync(context.CancellationToken);
            var firstDisposal = store.DisposeAsync().AsTask();
            var concurrentDisposal = store.DisposeAsync().AsTask();
            await writeGate.Canceled.Task.WaitAsync(context.CancellationToken);
            clock.Advance(TimeSpan.FromMilliseconds(4999));
            Assert.IsFalse(firstDisposal.IsCompleted);
            Assert.IsFalse(concurrentDisposal.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));

            var failure = await Assert.ThrowsExactlyAsync<AggregateException>(() => firstDisposal);
            Assert.IsInstanceOfType<TimeoutException>(Assert.ContainsSingle(failure.InnerExceptions));
            await Assert.ThrowsExactlyAsync<AggregateException>(() => concurrentDisposal);
            foreach (var connection in connections.Items)
            {
                Assert.AreEqual(ConnectionState.Open, connection.State);
                Assert.AreEqual(0, connection.DisposeCalls);
                Assert.AreEqual(0, connection.CheckpointCalls);
            }
        }
        finally
        {
            writeGate.Release();
            readGate.Release();
            await store.DisposeAsync();
        }

        await Assert.ThrowsAsync<OperationCanceledException>(() => write);
        await Assert.ThrowsAsync<OperationCanceledException>(() => read);
        await Task.WhenAll(store.DisposeAsync().AsTask(), store.DisposeAsync().AsTask());
        foreach (var connection in connections.Items)
        {
            Assert.AreEqual(ConnectionState.Closed, connection.State);
            Assert.AreEqual(1, connection.DisposeCalls);
        }
        Assert.AreEqual(1, connections.Items[0].CheckpointCalls);
    }

    [TestMethod]
    public async Task Dispose_CheckpointFailsAfterTimeout_RetainsFailureAndDisposesAllConnections()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        var connections = new Connections();
        var gate = new WriteGate();
        var store = DuckDbStore.CreateForTesting(connections.Create, DatabasePath("failed-checkpoint.duckdb"),
            maxConcurrentReads: 1, beforeWrite: gate.WaitAsync, timeProvider: clock);
        var expected = new InvalidOperationException("Injected final checkpoint failure.");
        connections.Items[0].BeforeNonQuery = command =>
        {
            if (command.CommandText == "CHECKPOINT") throw expected;
        };
        var write = SeedTrace(store, context.CancellationToken);
        try
        {
            await gate.Entered.Task.WaitAsync(context.CancellationToken);
            var disposal = store.DisposeAsync().AsTask();
            await gate.Canceled.Task.WaitAsync(context.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(5));
            await Assert.ThrowsExactlyAsync<AggregateException>(() => disposal);
        }
        finally
        {
            gate.Release();
        }

        var failure = await Assert.ThrowsExactlyAsync<AggregateException>(() => store.DisposeAsync().AsTask());
        var checkpointFailure = Assert.ContainsSingle(failure.InnerExceptions);
        Assert.AreSame(expected, checkpointFailure.InnerException);
        var repeated = await Assert.ThrowsExactlyAsync<AggregateException>(() => store.DisposeAsync().AsTask());
        Assert.AreSame(checkpointFailure, Assert.ContainsSingle(repeated.InnerExceptions));
        await Assert.ThrowsAsync<OperationCanceledException>(() => write);
        foreach (var connection in connections.Items)
        {
            Assert.AreEqual(1, connection.DisposeCalls);
            Assert.AreEqual(ConnectionState.Closed, connection.State);
        }
    }

    /// <summary>
    ///     The thread pool may start the writer late. A write is queued, DisposeAsync completes the queue and cancels
    ///     the store's token, and only then does the writer reach its first read. That read ends at once, so the
    ///     queued job is ended by the drain in the writer's finally and by nothing else. Without the drain the caller
    ///     waits for ever behind a DisposeAsync that reported success.
    /// </summary>
    [TestMethod]
    public async Task Dispose_WriterStartsAfterShutdown_EndsTheQueuedWrite()
    {
        var connections = new Connections();
        // The fake clock never advances, so DisposeAsync waits for shutdown itself and not for its 5-second deadline.
        var store = DuckDbStore.CreateForTesting(connections.Create, ":memory:",
            timeProvider: new FakeTimeProvider(TestData.s_now), beforeWriterLoop: UntilShutdown);
        var write = SeedTrace(store, context.CancellationToken);
        Assert.IsFalse(write.IsCompleted);

        await store.DisposeAsync();

        Assert.IsTrue(await EndsBeforeDeadline(write),
            "DisposeAsync reported success while a write that was queued before it never completed.");
        await Assert.ThrowsAsync<OperationCanceledException>(() => write);
        var writer = Assert.ContainsSingle(connections.Items);
        Assert.AreEqual(1, writer.DisposeCalls);
        Assert.AreEqual(ConnectionState.Closed, writer.State);
    }

    /// <summary>
    ///     Only the writer runs a queued job. When the writer loop itself fails, a job that was queued before the
    ///     failure and every call made after it end with that failure; none is accepted into a queue that nothing
    ///     reads any more.
    /// </summary>
    [TestMethod]
    public async Task WriterFails_QueuedAndLaterCallsEndWithTheFailure()
    {
        var expected = new InvalidOperationException("Injected writer failure.");
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = DuckDbStore.CreateForTesting(new Connections().Create, ":memory:",
            timeProvider: new FakeTimeProvider(TestData.s_now), beforeWriterLoop: async _ =>
            {
                await fail.Task;
                throw expected;
            });
        try
        {
            var queued = SeedTrace(store, context.CancellationToken);
            Assert.IsFalse(queued.IsCompleted);
            fail.SetResult();
            Assert.IsTrue(await EndsBeforeDeadline(queued), "A write queued before the writer failed never completed.");

            // The queued write has ended, so the writer is past the point where it stops accepting work.
            var later = SeedTrace(store, context.CancellationToken);
            Assert.IsTrue(await EndsBeforeDeadline(later),
                "A write accepted after the writer had stopped never completed.");

            Task[] calls =
            [
                queued, later, store.CheckpointAsync(context.CancellationToken),
                store.GetStorageStatsAsync("default", context.CancellationToken),
                store.ReadSnapshotAsync("default", ct: context.CancellationToken)
            ];
            foreach (var call in calls)
            {
                var refusal = await Assert.ThrowsExactlyAsync<NamiStoreUnavailableException>(() => call);
                Assert.AreSame(expected, refusal.InnerException);
            }
        }
        finally
        {
            // WriterFails_DisposeReportsTheFailure asserts what DisposeAsync reports.
            await store.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    ///     A transaction that DuckDB still holds open and aborted on the writer's connection, begun here with a
    ///     plain BEGIN TRANSACTION under a job, so that DuckDB.NET keeps no transaction object for it. After a
    ///     cancelled job the writer ends it and the next write is stored; in any case shutdown ends it before its
    ///     CHECKPOINT. Before, DisposeAsync failed with "Current transaction is aborted". This is the DuckDB half of
    ///     what an interrupted ROLLBACK leaves; the DuckDB.NET half, which this cannot repair, is
    ///     <see cref="InterruptedRollback_StopsTheWriterAndIsReported" />.
    /// </summary>
    [TestMethod]
    [DataRow(true, ArgumentsDisplayName = "The job was cancelled: the writer goes on")]
    [DataRow(false, ArgumentsDisplayName = "Left until shutdown: the CHECKPOINT still runs")]
    public async Task WriterLeftInAnAbortedTransaction_IsRolledBack(bool cancelled)
    {
        var connections = new Connections();
        var path = DatabasePath("aborted.duckdb");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        var store = DuckDbStore.CreateForTesting(connections.Create, path, maxConcurrentReads: 1,
            timeProvider: new FakeTimeProvider(TestData.s_now));
        var disposed = false;
        try
        {
            var writer = connections.Items[0];
            writer.AfterNonQuery = command =>
            {
                if (command.CommandText != "CHECKPOINT") return;
                writer.AfterNonQuery = null;
                using var leave = writer.CreateCommand();
                leave.CommandText = "BEGIN TRANSACTION";
                leave.ExecuteNonQuery();
                leave.CommandText = "SELECT error('left by a job') FROM range(3)";
                Assert.ThrowsExactly<DuckDBException>(() => leave.ExecuteNonQuery());
                leave.CommandText = "SELECT count(*) FROM spans";
                Assert.Contains("Current transaction is aborted",
                    Assert.ThrowsExactly<DuckDBException>(() => leave.ExecuteNonQuery()).Message);
                if (cancelled) cancellation.Cancel();
            };
            await store.CheckpointAsync(cancellation.Token);

            if (cancelled)
                await SeedTrace(store, context.CancellationToken);
            disposed = true;
            await store.DisposeAsync();
        }
        finally
        {
            if (!disposed)
                await store.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await using var reopened = new DuckDbStore(path);
        Assert.HasCount(cancelled ? 1 : 0,
            (await reopened.ReadSnapshotAsync("default", ct: context.CancellationToken)).Spans);
    }

    /// <summary>
    ///     The real state (evaluator-18): an interrupt lands on the ROLLBACK inside DuckDBTransaction.Dispose. The
    ///     store's own jobs end their interrupts before their transaction ends; this test delivers the interrupt
    ///     itself, under a job. DuckDB.NET then refuses every later BeginTransaction on the writer with "Already in
    ///     a transaction.", so no write can succeed again. The store says so: the writer stops, later writes are
    ///     refused as such, the health check is Unhealthy and DisposeAsync reports the failure. Before, every write
    ///     failed with that InvalidOperationException while the health check stayed Healthy.
    /// </summary>
    [TestMethod]
    public async Task InterruptedRollback_StopsTheWriterAndIsReported()
    {
        var connections = new Connections();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        var armed = false;
        var hit = false;
        ValueTask InterruptTheRollback(CancellationToken token)
        {
            if (!armed) return ValueTask.CompletedTask;
            var writer = connections.Items[0];
            var transaction = writer.BeginTransaction();
            using (var insert = writer.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO interrupted SELECT range FROM range(3000)";
                insert.ExecuteNonQuery();
            }

            // DuckDB forgets an interrupt when a statement starts, so they are delivered until the ROLLBACK is over.
            var stop = 0;
            using var running = new ManualResetEventSlim();
            var interrupter = new Thread(() =>
            {
                running.Set();
                while (Volatile.Read(ref stop) is 0) writer.NativeConnection.Interrupt();
            });
            interrupter.Start();
            running.Wait(token);
            try
            {
                transaction.Dispose();
            }
            catch (Exception)
            {
                hit = true;
            }

            Volatile.Write(ref stop, 1);
            interrupter.Join();
            // The interrupt stands for the job's cancellation: the job is cancelled.
            if (hit) cancellation.Cancel();
            return ValueTask.CompletedTask;
        }

        var store = DuckDbStore.CreateForTesting(connections.Create, DatabasePath("interrupted.duckdb"),
            maxConcurrentReads: 1, beforeWrite: InterruptTheRollback, timeProvider: new FakeTimeProvider(TestData.s_now));
        try
        {
            using (var create = connections.Items[0].CreateCommand())
            {
                create.CommandText = "CREATE TABLE interrupted (i BIGINT)";
                create.ExecuteNonQuery();
            }

            armed = true;
            for (var round = 0; round < 500 && !hit; round++)
                await store.CheckpointAsync(cancellation.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            armed = false;
            if (!hit) Assert.Inconclusive("No interrupt landed on the ROLLBACK in 500 rounds.");

            var refusal = await Assert.ThrowsExactlyAsync<NamiStoreUnavailableException>(() =>
                SeedTrace(store, context.CancellationToken));
            Assert.Contains("Already in a transaction", refusal.InnerException?.InnerException?.Message ?? "");
            Assert.AreSame(refusal.InnerException, store.WriterFailure);
            // The writer has stopped: a second write is refused the same way, without reaching the connection.
            Assert.AreSame(store.WriterFailure, (await Assert.ThrowsExactlyAsync<NamiStoreUnavailableException>(() =>
                SeedTrace(store, context.CancellationToken))).InnerException);

            var check = new Nami.Health.DuckDbHealthCheck(store,
                Options.Create(new Nami.Retention.RetentionOptions { StorageMinimumFreeMegabytes = 0 }));
            var health = await check.CheckHealthAsync(new HealthCheckContext(), context.CancellationToken);
            Assert.AreEqual(HealthStatus.Unhealthy, health.Status, health.Description);

            // The writer's failure is what shutdown reports; its CHECKPOINT still ran.
            var shutdown = await Assert.ThrowsExactlyAsync<AggregateException>(() => store.DisposeAsync().AsTask());
            Assert.Contains("cannot end", Assert.ContainsSingle(shutdown.InnerExceptions).Message);
        }
        finally
        {
            await store.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    ///     A write that finds the writer's connection unusable is refused after the store has recorded why. The
    ///     writer answered the write first and recorded its stop after: for that moment the write was refused and the
    ///     health check said Healthy (ledger N127). Here the writer is held where it reports its stop to the log,
    ///     which is where it was before it recorded anything.
    /// </summary>
    [TestMethod]
    public async Task WriterStops_TheFailureIsRecordedBeforeTheWriteIsRefused()
    {
        var connections = new Connections();
        using var log = new HeldWorkerFailureLog();
        DuckDBTransaction? left = null;
        var store = DuckDbStore.CreateForTesting(connections.Create, DatabasePath("stopped.duckdb"),
            maxConcurrentReads: 1, loggerFactory: log, timeProvider: new FakeTimeProvider(TestData.s_now),
            // A transaction that DuckDB.NET counts on the writer's connection: it refuses the job's own.
            beforeWrite: _ =>
            {
                left ??= connections.Items[0].BeginTransaction();
                return ValueTask.CompletedTask;
            });
        try
        {
            var refusal = await Assert.ThrowsExactlyAsync<NamiStoreUnavailableException>(() =>
                SeedTrace(store, context.CancellationToken));

            Assert.Contains("Already in a transaction", refusal.InnerException?.InnerException?.Message ?? "");
            Assert.AreSame(refusal.InnerException, store.WriterFailure);
            var check = new Nami.Health.DuckDbHealthCheck(store,
                Options.Create(new Nami.Retention.RetentionOptions { StorageMinimumFreeMegabytes = 0 }));
            var health = await check.CheckHealthAsync(new HealthCheckContext(), context.CancellationToken);
            Assert.AreEqual(HealthStatus.Unhealthy, health.Status, health.Description);
        }
        finally
        {
            // The writer goes on from the log and ends; it does not use its connection again.
            log.Release();
            left?.Dispose();
            await store.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    ///     The rollback of the transaction a cancelled job left is tried three times. When an interrupt ended every
    ///     attempt it is given up, and the answer is the last failure: before, the writer went on as if the
    ///     transaction had ended (ledger N125). An attempt that ends the transaction is no failure, whatever came
    ///     before it.
    /// </summary>
    [TestMethod]
    [DataRow(3, true, ArgumentsDisplayName = "Three interrupted attempts: given up, with the last failure")]
    [DataRow(2, false, ArgumentsDisplayName = "The third attempt ends the transaction")]
    [DataRow(0, false, ArgumentsDisplayName = "The first attempt ends the transaction")]
    public void RollBackLeftTransaction_ThreeInterruptedAttempts_AreReported(int interrupted, bool givenUp)
    {
        var attempts = 0;

        var failure = DuckDbStore.RollBackLeftTransaction(() =>
        {
            attempts++;
            if (attempts <= interrupted) throw new OperationCanceledException("interrupt " + (uint)attempts);
        });

        Assert.AreEqual(Math.Min(interrupted + 1, 3), attempts);
        Assert.AreEqual(givenUp ? "interrupt 3" : null, failure?.Message);
    }

    /// <summary>
    ///     A rollback that was given up stops the writer, as a connection that refuses a new transaction does: the
    ///     transaction may still be open, and the next statement on the connection would meet it. The cancelled job
    ///     is answered with the stop, later writes are refused as such, the health check is Unhealthy and DisposeAsync
    ///     reports the failure (ledger N125). Here every ROLLBACK of the writer is interrupted.
    /// </summary>
    [TestMethod]
    public async Task RollbackGivenUp_StopsTheWriterAndIsReported()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        var rollbacks = 0;
        var store = DuckDbStore.CreateForTesting(new Connections().Create, DatabasePath("given-up.duckdb"),
            maxConcurrentReads: 1, timeProvider: new FakeTimeProvider(TestData.s_now),
            // The job is cancelled while it runs on the writer.
            beforeWrite: _ =>
            {
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            },
            rollBack: _ =>
            {
                rollbacks++;
                throw new OperationCanceledException("interrupt " + (uint)rollbacks);
            });
        try
        {
            var stopped = await Assert.ThrowsExactlyAsync<NamiStoreUnavailableException>(() =>
                store.CheckpointAsync(cancellation.Token));

            Assert.AreEqual(3, rollbacks);
            Assert.AreEqual("interrupt 3", stopped.InnerException?.InnerException?.Message);
            Assert.AreSame(stopped.InnerException, store.WriterFailure);
            // The writer has stopped: a write is refused, without reaching the connection.
            Assert.AreSame(store.WriterFailure, (await Assert.ThrowsExactlyAsync<NamiStoreUnavailableException>(() =>
                SeedTrace(store, context.CancellationToken))).InnerException);
            Assert.AreEqual(3, rollbacks);
            var check = new Nami.Health.DuckDbHealthCheck(store,
                Options.Create(new Nami.Retention.RetentionOptions { StorageMinimumFreeMegabytes = 0 }));
            var health = await check.CheckHealthAsync(new HealthCheckContext(), context.CancellationToken);
            Assert.AreEqual(HealthStatus.Unhealthy, health.Status, health.Description);

            var shutdown = await Assert.ThrowsExactlyAsync<AggregateException>(() => store.DisposeAsync().AsTask());
            Assert.Contains("cannot end", Assert.ContainsSingle(shutdown.InnerExceptions).Message);
        }
        finally
        {
            await store.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    ///     Free space is that of the volume the store's directory is on, also when the configured path reaches it
    ///     through a link. The number decides the health check's Degraded verdict.
    /// </summary>
    [TestMethod]
    public async Task FileMetrics_DataPathThroughALinkToAnotherVolume_ReportThatVolume()
    {
        const string Volume = "/dev/shm";
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("needs /dev/shm as a second volume; Linux only");
        if (!Directory.Exists(Volume)) Assert.Inconclusive("Needs a second volume at a known place: /dev/shm.");
        var target = Directory.CreateDirectory(Path.Combine(Volume, "nami-" + Guid.NewGuid().ToString("N")));
        try
        {
            var link = DatabasePath("linked");
            Directory.CreateSymbolicLink(link, target.FullName);
            await using var store = new DuckDbStore(Path.Combine(link, "nami.duckdb"));

            var free = store.GetStorageFileMetrics().StorageFreeBytes;
            var linked = new DriveInfo(Volume).AvailableFreeSpace;
            var own = new DriveInfo(Path.GetDirectoryName(link)!).AvailableFreeSpace;

            const long Tolerance = 64L * 1024 * 1024;
            if (Math.Abs(linked - own) < 4 * Tolerance)
                Assert.Inconclusive($"The two volumes have nearly the same free space ({linked} and {own}).");
            Assert.IsLessThan(Tolerance, Math.Abs(free - linked),
                $"reported {free}; the linked volume has {linked}, the link's own volume {own}");
        }
        finally
        {
            target.Delete(recursive: true);
        }
    }

    /// <summary>
    ///     A call that passed the disposed check and reaches the queue after DisposeAsync has closed it is told
    ///     that the store is disposed, as a call a moment later is. Before, a write was told that the queue is at
    ///     capacity, and a maintenance write got the channel's own ChannelClosedException.
    /// </summary>
    [TestMethod]
    [DataRow(false, ArgumentsDisplayName = "A write")]
    [DataRow(true, ArgumentsDisplayName = "A maintenance write")]
    public async Task Dispose_ClosesTheQueueUnderACall_TheCallEndsAsDisposed(bool maintenance)
    {
        DuckDbStore? created = null;
        var store = DuckDbStore.CreateForTesting(new Connections().Create, ":memory:",
            timeProvider: new FakeTimeProvider(TestData.s_now),
            // The call is between its disposed check and the queue: the whole shutdown runs here.
            beforeQueue: () => created!.DisposeAsync());
        created = store;
        try
        {
            var call = maintenance
                ? store.CheckpointAsync(context.CancellationToken)
                : SeedTrace(store, context.CancellationToken);

            var refusal = await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => call);
            Assert.AreEqual(typeof(DuckDbStore).FullName, refusal.ObjectName);
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() =>
                SeedTrace(store, context.CancellationToken));
        }
        finally
        {
            await store.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    ///     A file store reads on its own connections, so a read still succeeds when the writer has stopped and
    ///     every write is refused. The health check reports the writer, not the read.
    /// </summary>
    [TestMethod]
    public async Task WriterFails_HealthCheckIsUnhealthyWithTheFailure()
    {
        var expected = new InvalidOperationException("Injected writer failure.");
        var store = DuckDbStore.CreateForTesting(new Connections().Create, DatabasePath("unhealthy.duckdb"),
            maxConcurrentReads: 1, timeProvider: new FakeTimeProvider(TestData.s_now),
            beforeWriterLoop: _ => ValueTask.FromException(expected));
        try
        {
            // A write that has ended with the failure: the writer is past the point where it stops.
            var refusal = await Assert.ThrowsExactlyAsync<NamiStoreUnavailableException>(() =>
                SeedTrace(store, context.CancellationToken));
            Assert.AreSame(expected, refusal.InnerException);
            Assert.AreEqual(0L, (await store.GetStorageStatsAsync("default", context.CancellationToken)).SpanCount);

            var check = new Nami.Health.DuckDbHealthCheck(store,
                Options.Create(new Nami.Retention.RetentionOptions { StorageMinimumFreeMegabytes = 0 }));
            var result = await check.CheckHealthAsync(new HealthCheckContext(), context.CancellationToken);

            Assert.AreEqual(HealthStatus.Unhealthy, result.Status, result.Description);
            Assert.AreSame(expected, result.Exception);
        }
        finally
        {
            await store.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [TestMethod]
    public async Task WriterFails_DisposeReportsTheFailure()
    {
        var expected = new InvalidOperationException("Injected writer failure.");
        var connections = new Connections();
        var store = DuckDbStore.CreateForTesting(connections.Create, DatabasePath("failed-writer.duckdb"),
            maxConcurrentReads: 1, timeProvider: new FakeTimeProvider(TestData.s_now),
            beforeWriterLoop: _ => ValueTask.FromException(expected));

        var disposal = store.DisposeAsync().AsTask();

        var failure = await Assert.ThrowsExactlyAsync<AggregateException>(() => disposal);
        Assert.AreSame(expected, Assert.ContainsSingle(failure.InnerExceptions));
        var repeated = await Assert.ThrowsExactlyAsync<AggregateException>(() => store.DisposeAsync().AsTask());
        Assert.AreSame(expected, Assert.ContainsSingle(repeated.InnerExceptions));
        // The failure is reported after the whole teardown, not instead of it.
        Assert.HasCount(2, connections.Items);
        foreach (var connection in connections.Items)
        {
            Assert.AreEqual(1, connection.DisposeCalls);
            Assert.AreEqual(ConnectionState.Closed, connection.State);
        }
        Assert.AreEqual(1, connections.Items[0].CheckpointCalls);
    }

    [TestMethod]
    public async Task Snapshot_CanceledAfterInsert_RollsBackSnapshotAndWatermark()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        var connections = new Connections();
        using var gate = new ReadGate(context.CancellationToken);
        await using var store = DuckDbStore.CreateForTesting(connections.Create, ":memory:", timeProvider: clock);
        await SeedTrace(store, context.CancellationToken);
        clock.Advance(TimeSpan.FromMinutes(1));
        var writer = connections.Items[0];
        writer.AfterNonQuery = gate.BlockSnapshotInsert;
        using var cancellation = new CancellationTokenSource();
        var snapshot = store.ReadSnapshotAsync("default", ct: cancellation.Token);
        try
        {
            await gate.Entered.WaitAsync(context.CancellationToken);
            await cancellation.CancelAsync();
        }
        finally
        {
            gate.Release();
        }

        await Assert.ThrowsAsync<OperationCanceledException>(() => snapshot);
        Assert.IsTrue(snapshot.IsCanceled);
        writer.AfterNonQuery = null;
        await using (var probe = writer.Duplicate())
        {
            probe.Open();
            await using var command = probe.CreateCommand();
            command.CommandText = """
                                  SELECT (SELECT count(*) FROM read_snapshots),
                                         (SELECT CAST(watermark_unix_nano AS VARCHAR) FROM signal_watermarks LIMIT 1)
                                  """;
            await using var rows = command.ExecuteReader();
            Assert.IsTrue(rows.Read());
            Assert.AreEqual(0L, rows.GetInt64(0));
            Assert.AreEqual(TestData.Nanos(TestData.s_now).ToString(CultureInfo.InvariantCulture), rows.GetString(1));
        }

        var subsequent = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.ContainsSingle(subsequent.Spans);
        Assert.AreEqual(subsequent.Id,
            (await store.ReadSnapshotAsync("default", subsequent.Id, context.CancellationToken)).Id);
    }

    [TestMethod]
    public async Task Snapshot_CanceledDuringNativeQuery_InterruptsAndAllowsNextOperation()
    {
        var connections = new Connections();
        using var gate = new ReadGate(context.CancellationToken);
        await using var store = DuckDbStore.CreateForTesting(connections.Create, ":memory:");
        await SeedTrace(store, context.CancellationToken);
        var writer = connections.Items[0];
        Action waitForRelease = gate.Wait;
        writer.RegisterScalarFunction<int, int>("hold_snapshot", (_, output, count) =>
        {
            waitForRelease();
            for (ulong row = 0; row < count; row++) output.WriteValue(1, row);
        }, new ScalarFunctionOptions { IsPureFunction = false });
        OperationCanceledException? nativeFailure = null;
        writer.BeforeRead = command =>
        {
            if (!command.CommandText.Contains(" FROM spans_at(", StringComparison.Ordinal)) return;
            using var nativeQuery = new DuckDBCommand(
                "SELECT sum(hold_snapshot(i::INTEGER)) FROM range(10000) AS t(i)", writer);
            try
            {
                nativeQuery.ExecuteScalar();
            }
            catch (OperationCanceledException error)
            {
                nativeFailure = error;
                throw;
            }
        };
        using var cancellation = new CancellationTokenSource();
        var snapshot = store.ReadSnapshotAsync("default", ct: cancellation.Token);
        try
        {
            await gate.Entered.WaitAsync(context.CancellationToken);
            await cancellation.CancelAsync();
        }
        finally
        {
            gate.Release();
        }

        await Assert.ThrowsAsync<OperationCanceledException>(() => snapshot);
        Assert.IsNotNull(nativeFailure, "The real native query must observe the connection interrupt.");
        writer.BeforeRead = null;
        Assert.ContainsSingle((await store.ReadSnapshotAsync("default", ct: context.CancellationToken)).Spans);
    }

    [TestMethod]
    [DataRow("spans", ArgumentsDisplayName = "Spans duplicate-key retry")]
    [DataRow("logs", ArgumentsDisplayName = "Logs duplicate-key retry")]
    [DataRow("metrics", ArgumentsDisplayName = "Metrics duplicate-key retry")]
    public async Task DuplicateKeyRetry_ShutdownDuringNativeQuery_ResumesInterruptAndStopsCleanly(string signal)
    {
        var connections = new Connections();
        using var gate = new ReadGate(context.CancellationToken);
        var shutdownToken = CancellationToken.None;
        var store = DuckDbStore.CreateForTesting(connections.Create, DatabasePath($"dup-retry-{signal}.duckdb"),
            beforeWrite: token =>
            {
                shutdownToken = token;
                return ValueTask.CompletedTask;
            });

        var spanRow = new SpanStorageRow
        {
            ProjectId = ProjectScope.DefaultProjectId,
            TraceId = "0123456789abcdef0123456789abcdef",
            SpanId = "0123456789abcdef",
            Name = "initial",
            Kind = 1,
            StartTimeUnixNano = 1_000_000_000UL,
            EndTimeUnixNano = 2_000_000_000UL,
            DurationNs = 1_000_000_000UL,
            StatusCode = 0,
            ServiceName = "shop",
            ResourceJson = """{"service.name":"shop"}"""
        };
        var logRow = new LogStorageRow
        {
            ProjectId = ProjectScope.DefaultProjectId,
            LogId = "dup-log-1",
            TimeUnixNano = 1_000_000_000UL,
            ObservedTimeUnixNano = 1_000_000_000UL,
            SeverityNumber = 9,
            Body = "\"initial\"",
            ServiceName = "shop",
            ResourceJson = """{"service.name":"shop"}"""
        };
        var metricBatch = OtlpConverter.ConvertMetrics(
            ExportMetricsServiceRequest.Parser.ParseJson(TestData.ProtobufJson(OtlpData.Metrics(TestData.Nanos(TestData.s_now)))), TestData.AnyReceivedTime);
        var metricRows = MetricStorageMapper.ToStorageRows(metricBatch);
        var metricObservation = metricRows.Observations[0];
        var metricSeries = metricRows.Series.Single(s => s.SeriesId == metricObservation.SeriesId);

        Task WriteOnce(CancellationToken ct) => signal switch
        {
            "spans" => store.EnqueueAsync(new SpanBatch([spanRow]), ct).AsTask(),
            "logs" => store.InsertLogsAsync([logRow], ct),
            "metrics" => store.InsertMetricsAsync([metricSeries], [metricObservation], ct),
            _ => throw new ArgumentOutOfRangeException(nameof(signal), signal, null)
        };

        await WriteOnce(context.CancellationToken);
        Assert.IsTrue(shutdownToken.CanBeCanceled);

        // Register before the retry write starts: CancellationToken invokes callbacks LIFO, so the
        // retry write's WriterInterrupt.Deliver callback runs before shutdownObserved completes.
        var shutdownObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = shutdownToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(), shutdownObserved);

        var writer = connections.Items[0];
        Action waitForRelease = gate.Wait;
        writer.RegisterScalarFunction<int, int>("hold_retry", (_, output, count) =>
        {
            waitForRelease();
            for (ulong row = 0; row < count; row++) output.WriteValue(1, row);
        }, new ScalarFunctionOptions { IsPureFunction = false });

        var expectedConflictSql = signal switch
        {
            "spans" => SpanStorageRow.InsertSql,
            "logs" => LogStorageRow.InsertSql,
            "metrics" => MetricObservationRow.InsertSql,
            _ => throw new ArgumentOutOfRangeException(nameof(signal), signal, null)
        };
        OperationCanceledException? nativeFailure = null;
        writer.BeforeNonQuery = command =>
        {
            if (!string.Equals(command.CommandText, expectedConflictSql, StringComparison.Ordinal))
            {
                return;
            }

            using var nativeQuery = new DuckDBCommand(
                "SELECT sum(hold_retry(i::INTEGER)) FROM range(10000) AS t(i)", writer);
            try
            {
                nativeQuery.ExecuteScalar();
            }
            catch (OperationCanceledException error)
            {
                nativeFailure = error;
                throw;
            }
        };

        Task? disposal = null;
        try
        {
            var retry = WriteOnce(context.CancellationToken);
            try
            {
                await gate.Entered.WaitAsync(context.CancellationToken);
                disposal = store.DisposeAsync().AsTask();
                await shutdownObserved.Task.WaitAsync(context.CancellationToken);
            }
            finally
            {
                gate.Release();
            }

            await Assert.ThrowsAsync<OperationCanceledException>(() => retry);
            Assert.IsNotNull(nativeFailure, "WriterInterrupt.Resume() must re-arm native interrupts on duplicate-key retries.");
        }
        finally
        {
            writer.BeforeNonQuery = null;
            await (disposal ?? store.DisposeAsync().AsTask());
        }

        Assert.AreEqual(1, writer.CheckpointCalls);
        Assert.AreEqual(1, writer.DisposeCalls);
        Assert.AreEqual(ConnectionState.Closed, writer.State);
    }

    [TestMethod]
    public async Task Snapshot_CanceledBeforeClaim_DoesNotExecute()
    {
        var connections = new Connections();
        var gate = new WriteGate();
        await using var store = DuckDbStore.CreateForTesting(connections.Create, ":memory:",
            beforeWrite: gate.WaitAsync);
        var write = SeedTrace(store, context.CancellationToken);
        try
        {
            await gate.Entered.Task.WaitAsync(context.CancellationToken);
            using var cancellation = new CancellationTokenSource();
            var snapshot = store.ReadSnapshotAsync("default", ct: cancellation.Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => snapshot);
        }
        finally
        {
            gate.Release();
        }

        await write;
        Assert.AreEqual(1, gate.Calls);
        var result = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.ContainsSingle(result.Spans);
        Assert.AreEqual(2, gate.Calls);
    }

    [TestMethod]
    public async Task Maintenance_CanceledAfterClaim_ObservesRequestCancellation()
    {
        var gate = new WriteGate();
        await using var store = new DuckDbStore(":memory:", beforeWrite: gate.WaitAsync);
        using var cancellation = new CancellationTokenSource();
        var checkpoint = store.CheckpointAsync(cancellation.Token);
        try
        {
            var operationToken = await gate.Entered.Task.WaitAsync(context.CancellationToken);
            await cancellation.CancelAsync();
            Assert.IsTrue(operationToken.IsCancellationRequested);
        }
        finally
        {
            gate.Release();
        }

        await Assert.ThrowsAsync<OperationCanceledException>(() => checkpoint);
        await store.CheckpointAsync(context.CancellationToken);
        Assert.AreEqual(2, gate.Calls);
    }

    [TestMethod]
    public async Task Ingestion_CallerCancelsAfterClaim_CommitsAcceptedBatch()
    {
        var gate = new WriteGate();
        await using var store = new DuckDbStore(":memory:", beforeWrite: gate.WaitAsync);
        using var cancellation = new CancellationTokenSource();
        var ingestion = SeedTrace(store, cancellation.Token);
        try
        {
            var operationToken = await gate.Entered.Task.WaitAsync(context.CancellationToken);
            await cancellation.CancelAsync();
            Assert.IsFalse(operationToken.IsCancellationRequested);
        }
        finally
        {
            gate.Release();
        }

        await ingestion;
        Assert.IsTrue(ingestion.IsCompletedSuccessfully);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.ContainsSingle(snapshot.Spans);
    }

    /// <summary>
    ///     A caller told "cancelled" may send the batch again, so a batch cancelled before the writer took it is never
    ///     written. The writer passes it by and goes on: it is not stopped by the job it did not run.
    /// </summary>
    [TestMethod]
    public async Task Ingestion_CanceledBeforeClaim_IsNotCommitted()
    {
        var gate = new WriteGate();
        await using var store = new DuckDbStore(DatabasePath("ingest-cancel.duckdb"), beforeWrite: gate.WaitAsync);
        var running = SeedTrace(store, context.CancellationToken);
        try
        {
            await gate.Entered.Task.WaitAsync(context.CancellationToken);
            using var cancellation = new CancellationTokenSource();
            var queued = StorageTestData.SeedTraces(store,
                OtlpData.Traces(TestData.Nanos(TestData.s_now), offset: 1), cancellation.Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued);
        }
        finally
        {
            gate.Release();
        }

        await running;
        Assert.ContainsSingle((await store.ReadSnapshotAsync("default", ct: context.CancellationToken)).Spans);
        Assert.AreEqual(2, gate.Calls, "Only the first batch and the snapshot may reach the writer's connection.");
        Assert.IsNull(store.WriterFailure);
    }

    /// <summary>
    ///     Jobs still in the queue when disposal starts get an answer, none commits, and disposal ends. The answer is
    ///     "cancelled", the one for shutdown, and not the refusal of a writer that stopped after a failure.
    /// </summary>
    [TestMethod]
    public async Task Dispose_QueuedJobs_EndCanceledAndUncommitted()
    {
        var gate = new WriteGate();
        var path = DatabasePath("queued-dispose.duckdb");
        var store = new DuckDbStore(path, beforeWrite: gate.WaitAsync);
        var running = SeedTrace(store, context.CancellationToken);
        Task queuedWrite;
        Task queuedRead;
        try
        {
            await gate.Entered.Task.WaitAsync(context.CancellationToken);
            queuedWrite = StorageTestData.SeedTraces(store,
                OtlpData.Traces(TestData.Nanos(TestData.s_now), offset: 1), context.CancellationToken);
            queuedRead = store.ReadSnapshotAsync("default", ct: context.CancellationToken);
            Assert.IsFalse(queuedWrite.IsCompleted);
            Assert.IsFalse(queuedRead.IsCompleted);
            var disposal = store.DisposeAsync().AsTask();
            await gate.Canceled.Task.WaitAsync(context.CancellationToken);
            gate.Release();
            await disposal;
        }
        finally
        {
            gate.Release();
        }

        Assert.IsNull(store.WriterFailure);
        await Assert.ThrowsAsync<OperationCanceledException>(() => running);
        Assert.IsTrue(await EndsBeforeDeadline(Task.WhenAll(queuedWrite, queuedRead)),
            "DisposeAsync reported success while a job that was queued before it never completed.");
        await Assert.ThrowsAsync<OperationCanceledException>(() => queuedWrite);
        await Assert.ThrowsAsync<OperationCanceledException>(() => queuedRead);
        await using var reopened = new DuckDbStore(path);
        Assert.AreEqual(0L, (await reopened.GetStorageStatsAsync("default", context.CancellationToken)).SpanCount);
    }

    private static Task SeedTrace(DuckDbStore store, CancellationToken token) =>
        StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now)), token);

    private string DatabasePath(string name) =>
        Path.Combine(context.TestTempDirectory ?? throw new InvalidOperationException("No test directory"), name);

    /// <summary>Holds the writer before its first read until shutdown has cancelled the store's token.</summary>
    private static async ValueTask UntilShutdown(CancellationToken shutdown)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = shutdown.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(), cancelled);
        await cancelled.Task;
    }

    /// <summary>
    ///     Whether a call has ended, with any outcome, 10 seconds after the store let go of it. A call that passes
    ///     ends at once; the deadline is only how long a call that never ends is waited for.
    /// </summary>
    private static async Task<bool> EndsBeforeDeadline(Task call)
    {
        try
        {
            await call.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException) when (!call.IsCompleted)
        {
            return false;
        }
        catch (Exception) when (call.IsCompleted)
        {
            // The outcome is the caller's to assert.
        }

        return true;
    }

    private sealed class ReadGate(CancellationToken cancellationToken) : IDisposable
    {
        private readonly ManualResetEventSlim _released = new();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _executions;

        public Task Entered => _entered.Task;
        public int Executions => Volatile.Read(ref _executions);

        public void BlockFirstRead(DuckDBCommand _)
        {
            if (Interlocked.Increment(ref _executions) != 1) return;
            BlockRead(_);
        }

        public void BlockRead(DuckDBCommand _)
        {
            _entered.SetResult();
            _released.Wait(cancellationToken);
        }

        public void BlockSnapshotInsert(DuckDBCommand command)
        {
            if (!command.CommandText.StartsWith("INSERT", StringComparison.Ordinal) ||
                !command.CommandText.Contains("read_snapshots", StringComparison.Ordinal)) return;
            BlockRead(command);
        }

        public void Wait()
        {
            _entered.TrySetResult();
            _released.Wait(cancellationToken);
        }

        public void Release() => _released.Set();
        public void Dispose() => _released.Dispose();
    }

    private sealed class WriteGate
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public TaskCompletionSource<CancellationToken> Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Canceled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => Volatile.Read(ref _calls);

        public async ValueTask WaitAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref _calls) != 1) return;
            await using var registration = token.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), Canceled);
            Entered.SetResult(token);
            await _released.Task;
        }

        public void Release() => _released.TrySetResult();
    }

    /// <summary>A log that holds whoever writes "DuckDB storage worker stopped unexpectedly" until it is released.</summary>
    private sealed class HeldWorkerFailureLog : ILoggerFactory, ILogger
    {
        private readonly ManualResetEventSlim _released = new();

        public void Release() => _released.Set();

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose() => _released.Dispose();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id is 4106) _released.Wait();
        }
    }

    private sealed class Connections
    {
        public List<ObservedConnection> Items { get; } = [];
        public int? FailOpenAt { get; init; }
        public Exception? OpenFailure { get; init; }

        public ObservedConnection Create(string connectionString)
        {
            var connection = new ObservedConnection(connectionString)
            {
                OpenFailure = Items.Count == FailOpenAt ? OpenFailure : null
            };
            Items.Add(connection);
            return connection;
        }
    }

    private sealed class ObservedConnection(string connectionString) : DuckDBConnection(connectionString)
    {
        private int _disposeCalls;
        private int _checkpointCalls;

        public Exception? OpenFailure { get; init; }
        public Action<DuckDBCommand>? BeforeRead { get; set; }
        public Action<DuckDBCommand>? BeforeNonQuery { get; set; }
        public Action<DuckDBCommand>? AfterNonQuery { get; set; }
        public Thread? LastReadThread { get; private set; }
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);
        public int CheckpointCalls => Volatile.Read(ref _checkpointCalls);

        private void RecordCheckpoint() => Interlocked.Increment(ref _checkpointCalls);

        public override void Open()
        {
            if (OpenFailure is { } error) throw error;
            base.Open();
        }

        public override DuckDBCommand CreateCommand()
        {
            using var command = base.CreateCommand();
            return new ObservedCommand(this, command.Transaction);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Interlocked.Increment(ref _disposeCalls);
            base.Dispose(disposing);
        }

        private sealed class ObservedCommand : DuckDBCommand
        {
            private readonly ObservedConnection _owner;

            public ObservedCommand(ObservedConnection owner, DbTransaction? transaction)
            {
                _owner = owner;
                Connection = owner;
                Transaction = transaction;
            }

            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            {
                _owner.LastReadThread = Thread.CurrentThread;
                _owner.BeforeRead?.Invoke(this);
                return base.ExecuteDbDataReader(behavior);
            }

            public override int ExecuteNonQuery()
            {
                if (CommandText == "CHECKPOINT") _owner.RecordCheckpoint();
                _owner.BeforeNonQuery?.Invoke(this);
                var result = base.ExecuteNonQuery();
                _owner.AfterNonQuery?.Invoke(this);
                return result;
            }
        }
    }
}
