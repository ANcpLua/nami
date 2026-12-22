namespace Nami.Collector.Storage;

/// <summary>
///     The processor time this copy has used. In a container the kernel counts it for the whole of it, the host process
///     included (cgroup v2, cpu.stat); elsewhere it is this process's own.
/// </summary>
internal static class ProcessorTime
{
    private const string ControlGroup = "/sys/fs/cgroup/cpu.stat";
    private const string UsageLine = "usage_usec ";

    internal static TimeSpan Now()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                foreach (var line in File.ReadLines(ControlGroup))
                {
                    if (line.StartsWith(UsageLine, StringComparison.Ordinal) &&
                        long.TryParse(line.AsSpan(UsageLine.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var used))
                        return TimeSpan.FromMicroseconds(used);
                }
            }
            catch (Exception unreadable) when (unreadable is IOException or UnauthorizedAccessException)
            {
                // No cgroup v2 here: this process's own time is what is left to measure.
            }
        }

        return Environment.CpuUsage.TotalTime;
    }
}
