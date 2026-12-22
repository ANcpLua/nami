using Microsoft.Extensions.Options;
using Nami.ApiKeys;
using Nami.Collector.Ingestion.Configuration;
using Nami.Collector.Storage;
using Nami.Retention;

namespace Nami.Hosting;

/// <summary>What a hosted copy (NAMI_HOSTED=on, docs/specs/hosted.md) takes where the operator set nothing.</summary>
internal static class HostedDefaults
{
    internal const int RetentionDays = 14;
    internal const int RequestBytes = 4 * 1024 * 1024;
    internal const int RequestStoredBytes = 8 * 1024 * 1024;
    internal const string DatabaseMemory = "128MB";
    internal const int DatabaseThreads = 2;

    /// <summary>Read from the raw configuration, because other options take their defaults from it before they are bound.</summary>
    internal static bool IsHosted(this IConfiguration configuration) =>
        string.Equals(configuration[CollectorConfigurationKeys.Hosted]?.Trim(), HostedOptions.On, StringComparison.OrdinalIgnoreCase);
}

[OptionsValidator]
internal sealed partial class HostedOptionsValidator : IValidateOptions<HostedOptions>;

/// <summary>A hosted copy needs keys on every request and an end for what it keeps; src/nami.mcp/src/main.ts asks for the rest.</summary>
internal sealed class HostedOptionsRules(IOptions<OtlpApiKeyOptions> keys, IOptions<RetentionOptions> retention)
    : IValidateOptions<HostedOptions>
{
    public ValidateOptionsResult Validate(string? name, HostedOptions options)
    {
        if (!options.IsOn)
        {
            return options.Mode.Trim() is "" || string.Equals(options.Mode.Trim(), "off", StringComparison.OrdinalIgnoreCase)
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail($"{CollectorConfigurationKeys.Hosted} must be on or off.");
        }

        if (!keys.Value.IsApiKeyMode)
            return ValidateOptionsResult.Fail($"{CollectorConfigurationKeys.Hosted}=on needs {CollectorConfigurationKeys.AuthMode}={OtlpApiKeyOptions.ApiKeyMode}.");
        return retention.Value.IsEnabled
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{CollectorConfigurationKeys.Hosted}=on needs {CollectorConfigurationKeys.RetentionDays} above 0: other people's telemetry is not kept for good.");
    }
}
