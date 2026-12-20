namespace Nami.Collector.Storage;

/// <summary>
///     Exclusive OS-level lockfile(s) held for the lifetime of a file-backed <see cref="DuckDbStore" /> before
///     DuckDB opens the database file. On Unix, <see cref="FileShare.None" /> acquires a kernel advisory
///     <c>flock(LOCK_EX | LOCK_NB)</c> on the open file description (excluding both other processes and duplicate
///     in-process opens); on Windows it holds an exclusive share lock.
/// </summary>
internal sealed class DataDirectoryLock : IDisposable
{
    private readonly List<FileStream> _handles;

    private DataDirectoryLock(List<FileStream> handles) => _handles = handles;

    internal static DataDirectoryLock Acquire(string databasePath, string? tempDirectory, bool lockDataDirectory)
    {
        var fullDbPath = Path.GetFullPath(databasePath);
        var lockPaths = new List<string>(3) { fullDbPath + ".lock" };
        if (lockDataDirectory && Path.GetDirectoryName(fullDbPath) is { Length: > 0 } dataDir)
            lockPaths.Add(Path.Combine(dataDir, ".nami.lock"));
        if (!string.IsNullOrWhiteSpace(tempDirectory))
        {
            var fullTemp = Path.GetFullPath(tempDirectory);
            Directory.CreateDirectory(fullTemp);
            lockPaths.Add(Path.Combine(fullTemp, ".nami-temp.lock"));
        }

        // Deterministic acquisition order prevents A-B / B-A lock inversions when two processes contend.
        var ordered = lockPaths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var acquired = new List<FileStream>(ordered.Length);
        try
        {
            foreach (var lockPath in ordered)
            {
                if (Path.GetDirectoryName(lockPath) is { Length: > 0 } parent)
                    Directory.CreateDirectory(parent);

                FileStream? handle = null;
                try
                {
                    handle = OpenLockFile(lockPath);
                    // Record the owner PID for operator diagnostics; failure to update metadata is not fatal once locked.
                    try
                    {
                        handle.SetLength(0);
                        var bytes = Encoding.UTF8.GetBytes(
                            string.Create(CultureInfo.InvariantCulture, $"pid={Environment.ProcessId}\n"));
                        handle.Write(bytes, 0, bytes.Length);
                        handle.Flush();
                    }
                    catch (IOException)
                    {
                        // Lock handle remains valid even if metadata write is unsupported on a special filesystem.
                    }

                    acquired.Add(handle);
                    handle = null;
                }
                finally
                {
                    handle?.Dispose();
                }
            }

            return new DataDirectoryLock(acquired);
        }
        catch
        {
            foreach (var handle in acquired)
                handle.Dispose();
            throw;
        }
    }

    private static FileStream OpenLockFile(string lockPath)
    {
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            // Keep the "Could not set lock on file" phrasing checked by container_smoke.sh and operators.
            throw new IOException(
                $"Could not set lock on file '{lockPath}': another nami process already owns this store.",
                ex);
        }
    }

    public void Dispose()
    {
        for (var i = _handles.Count - 1; i >= 0; i--)
            _handles[i].Dispose();
    }
}
