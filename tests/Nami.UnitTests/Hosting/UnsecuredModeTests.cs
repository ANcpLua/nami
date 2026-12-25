using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nami.ApiKeys;
using Nami.Collector.Ingestion.Configuration;
using Nami.Hosting;
using Nami.Telemetry;

namespace Nami.UnitTests.Hosting;

/// <summary>
///     Unsecured mode has no credential, so the bind address is its only guard: the engine accepts it on loopback
///     alone, and only when <c>NAMI_OTLP_AUTH_MODE</c> names it.
/// </summary>
[TestClass]
[TestCategory("Fast")]
public class UnsecuredModeTests
{
    private const string Keys = """{"default":[{"key":"synthetic-read-key","roles":["read"]}]}""";

    [TestMethod]
    [DataRow("0.0.0.0", ArgumentsDisplayName = "Every IPv4 interface, as the image binds")]
    [DataRow("::", ArgumentsDisplayName = "Every IPv6 interface")]
    [DataRow("192.0.2.10", ArgumentsDisplayName = "One network interface")]
    public async Task Should_RefuseUnsecuredAndSayWhatToSet_When_TheBindAddressIsNotLoopback(string address)
    {
        var refused = await Assert.ThrowsExactlyAsync<OptionsValidationException>(() => AuthOfAsync(new()
        {
            [CollectorConfigurationKeys.AuthMode] = "Unsecured", [CollectorConfigurationKeys.BindAddress] = address
        }));

        var failure = Assert.ContainsSingle(refused.Failures);
        Assert.Contains($"'{address}'", failure);
        Assert.Contains("NAMI_BIND_ADDRESS=127.0.0.1", failure);
        Assert.Contains("NAMI_OTLP_AUTH_MODE=ApiKey", failure);
        Assert.Contains("NAMI_OTLP_PROJECT_KEYS", failure);
    }

    [TestMethod]
    [DataRow(null, ArgumentsDisplayName = "The default bind address")]
    [DataRow("127.0.0.1", ArgumentsDisplayName = "IPv4 loopback")]
    [DataRow("::1", ArgumentsDisplayName = "IPv6 loopback")]
    public async Task Should_AcceptUnsecured_When_TheBindAddressIsLoopback(string? address)
    {
        var auth = await AuthOfAsync(new()
        {
            [CollectorConfigurationKeys.AuthMode] = "Unsecured", [CollectorConfigurationKeys.BindAddress] = address
        });

        Assert.IsFalse(auth.IsApiKeyMode);
    }

    [TestMethod]
    public async Task Should_StayInApiKeyMode_When_OnlyTheEnvironmentNameIsDevelopment()
    {
        var auth = await AuthOfAsync(new() { [CollectorConfigurationKeys.ProjectKeys] = Keys }, Environments.Development);

        Assert.IsTrue(auth.IsApiKeyMode, "The environment name alone must not turn Unsecured on.");
    }

    [TestMethod]
    public async Task Should_NameBothWaysOut_When_NeitherModeNorKeysAreSet()
    {
        var refused = await Assert.ThrowsExactlyAsync<OptionsValidationException>(() =>
            AuthOfAsync(new(), Environments.Development));

        var failure = Assert.ContainsSingle(refused.Failures);
        Assert.Contains("NAMI_OTLP_PROJECT_KEYS", failure);
        Assert.Contains("NAMI_OTLP_AUTH_MODE=Unsecured", failure);
    }

    [TestMethod]
    public async Task Should_AcceptApiKeyMode_When_TheBindAddressIsEveryInterface()
    {
        var auth = await AuthOfAsync(new()
        {
            [CollectorConfigurationKeys.ProjectKeys] = Keys, [CollectorConfigurationKeys.BindAddress] = "0.0.0.0"
        });

        Assert.IsTrue(auth.IsApiKeyMode);
    }

    [TestMethod]
    public void Should_DeferInvalidBindAddressToPortValidation_When_AuthModeIsUnsecured()
    {
        // Reading IOptions<CollectorPortOptions>.Value inside OtlpApiKeyOptions validation threw early on a
        // non-IP bind address; reading IConfiguration leaves that failure to CollectorPortOptionsRules.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [CollectorConfigurationKeys.AuthMode] = "Unsecured",
                [CollectorConfigurationKeys.BindAddress] = "not-an-ip"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddNamiCollectorAuth(config);
        using var provider = services.BuildServiceProvider();

        var auth = provider.GetRequiredService<IOptions<OtlpApiKeyOptions>>().Value;
        Assert.IsFalse(auth.IsApiKeyMode);
    }

    [TestMethod]
    public void Should_DeferInvalidBindAddressAndPort_InAddNamiSelfTelemetry_ToPortValidation()
    {
        foreach (var bad in new Dictionary<string, string?>[]
                 {
                     new() { [CollectorConfigurationKeys.BindAddress] = "not-an-ip", [CollectorConfigurationKeys.OtlpPort] = "4318" },
                     new() { [CollectorConfigurationKeys.BindAddress] = "127.0.0.1", [CollectorConfigurationKeys.OtlpPort] = "not-a-port" }
                 })
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(bad).Build();
            var services = new ServiceCollection();
            services.AddNamiSelfTelemetry(config);
            using var provider = services.BuildServiceProvider();
            Assert.IsNotNull(provider.GetRequiredService<Nami.Telemetry.SelfTelemetryCredential>());
        }
    }

    [TestMethod]
    public void Should_ExcludeIngestionAndStorageCategories_FromSelfTelemetryOtlpLogger()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [CollectorConfigurationKeys.BindAddress] = "127.0.0.1",
                [CollectorConfigurationKeys.OtlpPort] = "4318"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddNamiSelfTelemetry(config);
        using var provider = services.BuildServiceProvider();

        var rules = provider.GetRequiredService<IOptions<Microsoft.Extensions.Logging.LoggerFilterOptions>>().Value.Rules;
        var otelProvider = typeof(OpenTelemetry.Logs.OpenTelemetryLoggerProvider).FullName;
        foreach (var category in new[] { "OtlpLogsEndpoint", "OtlpTracesEndpoint", "OtlpMetricsEndpoint", "Nami.Collector.Storage" })
        {
            Assert.Contains(
                rule =>
                    string.Equals(rule.ProviderName, otelProvider, StringComparison.Ordinal) &&
                    string.Equals(rule.CategoryName, category, StringComparison.Ordinal) &&
                    rule.LogLevel == Microsoft.Extensions.Logging.LogLevel.None,
                rules,
                $"Expected OpenTelemetryLoggerProvider LogLevel.None filter for {category} to prevent I18 feedback loops.");
        }
    }

    /// <summary>The auth options of a collector composed as the engine composes it; it is never started.</summary>
    private static async Task<OtlpApiKeyOptions> AuthOfAsync(Dictionary<string, string?> settings,
        string environment = "Production")
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = environment });
        _ = builder.Logging.ClearProviders();
        settings[CollectorConfigurationKeys.DataPath] = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        _ = builder.Configuration.AddInMemoryCollection(settings);
        var app = builder.BuildNamiCollector(CollectorParts.IngestOnly);
        await using (app.ConfigureAwait(false))
        {
            return app.Services.GetRequiredService<IOptions<OtlpApiKeyOptions>>().Value;
        }
    }
}
