using System.Runtime;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using Nami.Collector.Storage;

namespace Nami.Hosting;

/// <summary>
///     Gives memory back on a hosted copy, where memory held is the largest part of the bill (Railway, 10 USD for each GB
///     and month, read 2026-12-22). The runtime collects when a program allocates, so an engine that has answered one large
///     question and then waits holds what the question took. Twice a minute, when enough was allocated since the last
///     time, everything unused goes back to the operating system: the collector's heap, DuckDB's buffers and, on
///     Linux, what the C library keeps for itself and what the kernel keeps of the store file. The kernel would give the
///     last up by itself when somebody needs the memory, but a container's count includes it: 460 MB beside 153 MB with 40
///     full projects (docs/specs/hosted.md).
/// </summary>
internal sealed partial class MemoryRest(
    INamiStore store,
    IOptions<CollectorStorageOptions> storage,
    TimeProvider clock,
    ILogger<MemoryRest> logger) : BackgroundService
{
    /// <summary>POSIX_FADV_DONTNEED of Linux (fcntl.h).</summary>
    private const int NotNeeded = 4;


    private const long WorthIt = 24L * 1024 * 1024;
    private static readonly TimeSpan s_round = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var rounds = new PeriodicTimer(s_round, clock);
        long before = 0;
        try
        {
            while (await rounds.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                var allocated = GC.GetTotalAllocatedBytes();
                if (allocated - before < WorthIt) continue;
                await RestAsync(stoppingToken).ConfigureAwait(false);
                before = GC.GetTotalAllocatedBytes();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The engine stops, and with it its memory.
        }
    }

    private async Task RestAsync(CancellationToken cancellationToken)
    {
        try
        {
            await store.ReleaseBuffersAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception busy) when (busy is not OperationCanceledException)
        {
            // Not worth more than a line: the next round tries again.
            LogBuffersKept(logger, OtlpFailureLog.Describe(busy));
        }

        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (!OperatingSystem.IsLinux()) return;
        _ = MallocTrim(0);
        foreach (var path in (string[])[storage.Value.DataPath, storage.Value.DataPath + ".wal"])
        {
            try
            {
                using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // Pages not written yet stay; the next round finds them written.
                _ = Advise(file, 0, 0, NotNeeded);
            }
            catch (IOException)
            {
                // DuckDB can remove or rotate the .wal file during a concurrent checkpoint.
            }
        }
    }

    [LibraryImport("libc", EntryPoint = "posix_fadvise")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Advise(SafeFileHandle file, long offset, long length, int advice);

    [LoggerMessage(EventId = 3101, Level = LogLevel.Information, Message = "The database kept its buffers: {Failure}")]
    private static partial void LogBuffersKept(ILogger logger, string failure);

    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int MallocTrim(nuint keep);
}
