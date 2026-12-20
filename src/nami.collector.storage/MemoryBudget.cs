namespace Nami.Collector.Storage;

/// <summary>
///     Resolves and validates DuckDB <c>memory_limit</c> against Linux cgroup v2/v1 limits and host RAM so an
///     operator typo fails loudly at startup and an oversized setting cannot OOM-kill a memory-capped container.
/// </summary>
internal static class MemoryBudget
{
    private const string DefaultCgroupV2MemoryMax = "/sys/fs/cgroup/memory.max";
    private const string DefaultCgroupV1MemoryLimit = "/sys/fs/cgroup/memory/memory.limit_in_bytes";
    private const long UnlimitedSentinelBytes = 1L << 60;
    private const long MinimumCeilingBytes = 64L * 1024 * 1024;
    private const double DuckDbHeadroomFraction = 0.75;

    internal readonly record struct ResolvedMemoryLimit(
        string? EffectiveLiteral,
        bool WasCapped,
        bool AutoFromCgroup,
        long EffectiveAvailableBytes);

    internal static ResolvedMemoryLimit ResolveForCurrentHost(string? configured, bool applyCgroupDefault = false)
    {
        long? cgroupLimit = TryReadCgroupLimitBytes(DefaultCgroupV2MemoryMax, DefaultCgroupV1MemoryLimit, out var cgroup)
            ? cgroup
            : null;
        var hostAvailable = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return Resolve(configured, cgroupLimit, hostAvailable, applyCgroupDefault);
    }

    internal static ResolvedMemoryLimit Resolve(
        string? configured,
        long? cgroupLimitBytes,
        long hostAvailableBytes,
        bool applyCgroupDefault = false)
    {
        var effectiveAvailable = cgroupLimitBytes is > 0
            ? hostAvailableBytes > 0 ? Math.Min(cgroupLimitBytes.Value, hostAvailableBytes) : cgroupLimitBytes.Value
            : hostAvailableBytes;

        var safeCeiling = SafeDuckDbCeilingBytes(effectiveAvailable);

        if (string.IsNullOrWhiteSpace(configured))
        {
            // Inside a cgroup-capped container, leave 25% headroom for .NET NativeAOT + nami-mcp instead of letting
            // DuckDB default to 80% of detected RAM. Outside cgroups (or direct test opens), preserve DuckDB's default.
            if (applyCgroupDefault && cgroupLimitBytes is > 0 && safeCeiling > 0)
                return new ResolvedMemoryLimit(FormatMiB(safeCeiling), WasCapped: false, AutoFromCgroup: true,
                    effectiveAvailable);

            return new ResolvedMemoryLimit(EffectiveLiteral: null, WasCapped: false, AutoFromCgroup: false,
                effectiveAvailable);
        }

        var trimmed = configured.Trim();
        if (!TryParseDuckDbBytes(trimmed, effectiveAvailable, out var requestedBytes))
        {
            throw new ArgumentException(
                $"Invalid NAMI_DB_MEMORY_LIMIT '{configured}': expected a positive DuckDB size such as '512MB', '1GB', '1GiB', or '50%'.",
                nameof(configured));
        }

        if (safeCeiling > 0 && requestedBytes > safeCeiling)
            return new ResolvedMemoryLimit(FormatMiB(safeCeiling), WasCapped: true, AutoFromCgroup: false,
                effectiveAvailable);

        return new ResolvedMemoryLimit(trimmed, WasCapped: false, AutoFromCgroup: false, effectiveAvailable);
    }

    internal static long SafeDuckDbCeilingBytes(long availableBytes)
    {
        if (availableBytes <= 0) return 0;
        var scaled = (long)(availableBytes * DuckDbHeadroomFraction);
        return availableBytes <= MinimumCeilingBytes ? availableBytes : Math.Max(MinimumCeilingBytes, scaled);
    }

    internal static bool TryReadCgroupLimitBytes(string? cgroupV2Path, string? cgroupV1Path, out long limitBytes)
    {
        if (TryReadPositiveLimitFile(cgroupV2Path, out limitBytes))
            return true;
        return TryReadPositiveLimitFile(cgroupV1Path, out limitBytes);
    }

    internal static bool TryParseDuckDbBytes(string text, long availableBytes, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var span = text.AsSpan().Trim();
        var split = 0;
        while (split < span.Length && (char.IsAsciiDigit(span[split]) || span[split] == '.'))
            split++;
        if (split == 0) return false;

        if (!double.TryParse(span[..split], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                out var magnitude) || !double.IsFinite(magnitude) || magnitude <= 0)
            return false;

        var unit = span[split..].Trim();
        if (unit.SequenceEqual("%"))
        {
            if (magnitude > 100 || availableBytes <= 0) return false;
            bytes = (long)(availableBytes * (magnitude / 100.0));
            return bytes > 0;
        }

        double multiplier = unit.ToString().ToUpperInvariant() switch
        {
            "" or "B" or "BYTE" or "BYTES" => 1d,
            "K" or "KB" => 1_000d,
            "KI" or "KIB" => 1024d,
            "M" or "MB" => 1_000_000d,
            "MI" or "MIB" => 1024d * 1024d,
            "G" or "GB" => 1_000_000_000d,
            "GI" or "GIB" => 1024d * 1024d * 1024d,
            "T" or "TB" => 1_000_000_000_000d,
            "TI" or "TIB" => 1024d * 1024d * 1024d * 1024d,
            _ => -1d
        };
        if (multiplier <= 0) return false;

        var computed = magnitude * multiplier;
        if (!double.IsFinite(computed) || computed < 1 || computed > long.MaxValue)
            return false;

        bytes = (long)computed;
        return true;
    }

    private static bool TryReadPositiveLimitFile(string? path, out long limitBytes)
    {
        limitBytes = 0;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        try
        {
            var text = File.ReadAllText(path).Trim();
            if (text.Length == 0 || string.Equals(text, "max", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return false;
            if (parsed <= 0 || parsed >= UnlimitedSentinelBytes)
                return false;
            limitBytes = parsed;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string FormatMiB(long bytes)
    {
        var mib = Math.Max(1L, bytes / (1024L * 1024L));
        return string.Create(CultureInfo.InvariantCulture, $"{mib}MiB");
    }
}
