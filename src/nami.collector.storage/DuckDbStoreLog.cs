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
}
