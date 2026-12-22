namespace Nami.Collector.Storage;

internal static partial class DuckDbStoreLog
{
    [LoggerMessage(
        EventId = 4105,
        Level = LogLevel.Error,
        Message = "DuckDB storage shutdown failed")]
    public static partial void ShutdownFailed(
        ILogger logger,
        Exception error);

    [LoggerMessage(
        EventId = 4106,
        Level = LogLevel.Error,
        Message = "DuckDB storage worker stopped unexpectedly")]
    public static partial void StorageWorkerFailed(
        ILogger logger,
        Exception error);

    [LoggerMessage(
        EventId = 4107,
        Level = LogLevel.Error,
        Message = "DuckDB shutdown gave up rolling back the transaction a cancelled job left after three attempts; the transaction may still be open")]
    public static partial void RollbackGaveUp(
        ILogger logger,
        Exception error);

    [LoggerMessage(
        EventId = 4108,
        Level = LogLevel.Warning,
        Message = "NAMI_DB_MEMORY_LIMIT '{Configured}' exceeds safe container/host headroom ({AvailableBytes} bytes available); capped DuckDB memory_limit to '{Effective}'")]
    public static partial void MemoryLimitCapped(
        ILogger logger,
        string configured,
        string effective,
        long availableBytes);

    [LoggerMessage(
        EventId = 4109,
        Level = LogLevel.Warning,
        Message = "This hosted nami is full and refuses telemetry: {UsedBytes} bytes in use of {CeilingBytes}, {FreeBytes} free on the volume. The projects that sent most this month: {LargestProjects}. NAMI_HOSTED_REMOVE deletes projects at the next start")]
    public static partial void HostedStoreFull(
        ILogger logger,
        long usedBytes,
        long ceilingBytes,
        long freeBytes,
        string largestProjects);

    [LoggerMessage(
        EventId = 4110,
        Level = LogLevel.Warning,
        Message = "The use of a hosted project, or a gap in its telemetry, could not be stored; the next round of retention tries again")]
    public static partial void ProjectNewsNotStored(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 4111,
        Level = LogLevel.Error,
        Message = "A hosted project that is being deleted could not be deleted completely; the next round of retention goes on with it")]
    public static partial void ProjectNotDeleted(ILogger logger, Exception exception);
}
