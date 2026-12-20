using Microsoft.Extensions.Options;
using Nami.Collector.Storage;
using Nami.Health;
using Nami.Retention;

namespace Nami.Hosting;

internal static class CollectorStorageExtensions
{
    public static void AddNamiCollectorStorage(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<RetentionOptions>()
            .Bind(configuration)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<RetentionOptions>, RetentionOptionsValidator>();
        services.AddSingleton(CreateStore);
        services.AddHostedService<RetentionService>();
        services.AddHealthChecks()
            .AddCheck<DuckDbHealthCheck>("duckdb", tags: ["db", "storage", "ready"]);
    }

    private static INamiStore CreateStore(IServiceProvider services)
    {
        var storage = services.GetRequiredService<IOptions<CollectorStorageOptions>>().Value;
        var ingestLimits = services.GetService<IOptions<IngestLimits>>()?.Value;
        var dataDir = Path.GetDirectoryName(storage.DataPath);
        if (!string.IsNullOrEmpty(dataDir))
            Directory.CreateDirectory(dataDir);

        return new DuckDbStore(
            storage.DataPath,
            memoryLimit: storage.MemoryLimit,
            threads: storage.Threads,
            tempDirectory: storage.TempDirectory,
            loggerFactory: services.GetRequiredService<ILoggerFactory>(),
            // The clock every other collector service takes: receipt times, watermarks and snapshot lifetimes.
            timeProvider: services.GetRequiredService<TimeProvider>(),
            maxFutureClockSkew: ingestLimits is not null
                ? TimeSpan.FromSeconds(ingestLimits.MaxFutureClockSkewSeconds)
                : null,
            lockDataDirectory: true,
            applyCgroupMemoryDefault: true);
    }
}
