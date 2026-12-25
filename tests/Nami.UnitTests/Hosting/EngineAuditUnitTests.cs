using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.Telemetry;
using Nami.Tools;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Metrics.V1;
using ProtoMetric = OpenTelemetry.Proto.Metrics.V1.Metric;

namespace Nami.UnitTests.Hosting;

/// <summary>
///     Targeted unit regressions for self-telemetry export cadence, <see cref="SessionClaimCheck.StartOf" />,
///     <see cref="RecordedErrors.ClassName" />, and <see cref="MetricStorageMapper" /> row-budget charging.
/// </summary>
[TestClass]
[TestCategory("Fast")]
public sealed class EngineAuditUnitTests
{
    [TestMethod]
    [DataRow(null, NamiSelfTelemetry.DefaultMetricExportIntervalMs, ArgumentsDisplayName = "Default interval is 30 seconds")]
    [DataRow("5000", 5000, ArgumentsDisplayName = "Explicit OTEL_METRIC_EXPORT_INTERVAL override is respected")]
    public void SelfTelemetry_MetricExportInterval_DefaultsToThirtySecondsAndRespectsOverride(
        string? configuredInterval, int expectedMs)
    {
        var settings = new Dictionary<string, string?>
        {
            ["NAMI_OTLP_PORT"] = "4318"
        };
        if (configuredInterval is not null)
            settings["OTEL_METRIC_EXPORT_INTERVAL"] = configuredInterval;

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddNamiSelfTelemetry(configuration);

        using var provider = services.BuildServiceProvider();
        // Force MeterProvider construction so all AddOtlpExporter configure callbacks are registered and exercised.
        var readerOptions = provider.GetRequiredService<IOptionsMonitor<MetricReaderOptions>>()
            .Get(Options.DefaultName);

        Assert.AreEqual(expectedMs, readerOptions.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds);
    }

    [TestMethod]
    public async Task SelfTelemetry_SourceRegistrationSelfCheck_VerifiesRegisteredSourcesAndDetectsMissing()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NAMI_OTLP_PORT"] = "4318" })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddNamiSelfTelemetry(configuration);

        await using var provider = services.BuildServiceProvider();
        var checks = provider.GetServices<IHostedService>().ToArray();
        Assert.IsNotEmpty(checks);
        foreach (var check in checks)
            await check.StartAsync(CancellationToken.None);

        var tracerProvider = provider.GetRequiredService<TracerProvider>();
        Assert.IsNotNull(tracerProvider);
        Assert.IsEmpty(NamiSelfTelemetry.FindUnregisteredSources(NamiTelemetry.ActivitySources),
            "Every ActivitySource declared by NamiTelemetry must have an active listener when self-telemetry is enabled.");
        Assert.IsTrue(NamiTelemetry.Source.HasListeners());

        using var orphan = new ActivitySource($"nami.unregistered.{Guid.NewGuid():N}");
        var missing = NamiSelfTelemetry.FindUnregisteredSources([.. NamiTelemetry.ActivitySources, orphan]);
        Assert.AreEqual(orphan.Name, Assert.ContainsSingle(missing));

        foreach (var check in checks)
            await check.StopAsync(CancellationToken.None);
    }

    [TestMethod]
    [DataRow(200d, 1_000_000_000UL, 800_000_000UL, ArgumentsDisplayName = "Normal positive duration")]
    [DataRow(0d, 1_000_000_000UL, 1_000_000_000UL, ArgumentsDisplayName = "Zero duration")]
    [DataRow(-50d, 1_000_000_000UL, 1_000_000_000UL, ArgumentsDisplayName = "Negative duration clamps to call timestamp")]
    [DataRow(double.NaN, 1_000_000_000UL, 0UL, ArgumentsDisplayName = "NaN duration returns 0")]
    [DataRow(double.PositiveInfinity, 1_000_000_000UL, 0UL, ArgumentsDisplayName = "PositiveInfinity duration returns 0")]
    [DataRow(double.NegativeInfinity, 1_000_000_000UL, 0UL, ArgumentsDisplayName = "NegativeInfinity duration returns 0")]
    [DataRow(1e305, 1_000_000_000UL, 0UL, ArgumentsDisplayName = "Duration overflowing double*1e6 returns 0")]
    [DataRow(1e20, 1_000_000_000UL, 0UL, ArgumentsDisplayName = "Duration exceeding TimeUnixNano returns 0")]
    public void SessionClaimCheck_StartOf_GuardsNegativeNaNInfinityAndOverflow(
        double durationMs, ulong endTimeUnixNano, ulong expectedStart)
    {
        var call = new ClaudeCodeSessionAnalyzer.ObservedToolResult(
            "log-1", endTimeUnixNano, true, 0, "toolu_1", "Bash", "dotnet test",
            true, null, durationMs, null, null, null, false, null, null, null, false);

        Assert.AreEqual(expectedStart, SessionClaimCheck.StartOf(call));
    }

    [TestMethod]
    [DataRow(double.NaN, 0, ArgumentsDisplayName = "NaN duration on test run is undecided")]
    [DataRow(double.PositiveInfinity, 0, ArgumentsDisplayName = "PositiveInfinity duration on test run is undecided")]
    [DataRow(double.NegativeInfinity, 0, ArgumentsDisplayName = "NegativeInfinity duration on test run is undecided")]
    [DataRow(-100d, 1, ArgumentsDisplayName = "Negative finite duration on test run does not wrap and keeps valid claim")]
    public void SessionClaimCheck_Evaluate_NonFiniteAndNegativeDurationOnTestRun_IsHandledSafely(
        double durationMs, int expectedClaims)
    {
        const string commit = "a000000000000000000000000000000000000001";
        ClaudeCodeSessionAnalyzer.ObservedToolResult[] calls =
        [
            new("log-0", 1_000_000_000UL, true, 0, "toolu_0", "Edit", null, true, null, 100d,
                null, null, null, false, null, null, null, false),
            new("log-1", 2_000_000_000UL, true, 1, "toolu_1", "Bash", "dotnet test", true, null, durationMs,
                null, null, null, false, null, null, null, false),
            new("log-2", 3_000_000_000UL, true, 2, "toolu_2", "Bash", "git commit -am x", true, null, 100d,
                null, null, null, false, null, commit, null, true)
        ];

        var (claims, _) = SessionClaimCheck.Evaluate(calls);
        Assert.HasCount(expectedClaims, claims);
    }

    [TestMethod]
    [DataRow("Shop.StockMissingException", "StockMissingException", ArgumentsDisplayName = "Namespace-qualified class")]
    [DataRow("Shop.Outer+Inner", "Inner", ArgumentsDisplayName = "Nested class")]
    [DataRow("Shop.Failed`1[System.Int32]", "Failed", ArgumentsDisplayName = "Generic class with type arguments")]
    [DataRow("Failed`1", "Failed", ArgumentsDisplayName = "Unqualified generic class")]
    [DataRow("foo.", "foo.", ArgumentsDisplayName = "Trailing dot preserved")]
    [DataRow("bar.", "bar.", ArgumentsDisplayName = "Distinct trailing dot does not collapse with foo.")]
    [DataRow("baz+", "baz+", ArgumentsDisplayName = "Trailing plus preserved")]
    [DataRow(".", ".", ArgumentsDisplayName = "Bare dot preserved")]
    [DataRow("Foo.`1", "Foo.`1", ArgumentsDisplayName = "Trailing dot before generic backtick preserved")]
    public void RecordedErrors_ClassName_PreservesTrailingSeparatorsInsteadOfCollapsingToEmpty(
        string input, string expected)
    {
        Assert.AreEqual(expected, RecordedErrors.ClassName(input));
    }

    [TestMethod]
    public void MetricStorageMapper_LongerDescriptionOnSameSeries_ChargesBudgetDelta()
    {
        var request = new ExportMetricsServiceRequest
        {
            ResourceMetrics =
            {
                new ResourceMetrics
                {
                    ScopeMetrics =
                    {
                        new ScopeMetrics
                        {
                            Metrics =
                            {
                                new ProtoMetric
                                {
                                    Name = "orders.count",
                                    Description = "",
                                    Gauge = new Gauge
                                    {
                                        DataPoints = { new NumberDataPoint { TimeUnixNano = 1_000_000_000UL, AsInt = 1 } }
                                    }
                                },
                                new ProtoMetric
                                {
                                    Name = "orders.count",
                                    Description = new string('d', 20_000),
                                    Gauge = new Gauge
                                    {
                                        DataPoints = { new NumberDataPoint { TimeUnixNano = 2_000_000_000UL, AsInt = 2 } }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        };

        var batch = OtlpConverter.ConvertMetrics(request);
        var unbounded = MetricStorageMapper.ToStorageRows(batch);
        Assert.HasCount(1, unbounded.Series);
        Assert.AreEqual(20_000, unbounded.Series[0].Description!.Length);
        var exactBytes = checked((int)(
            MetricSeriesRow.StoredBytes(unbounded.Series[0]) +
            unbounded.Observations.Sum(MetricObservationRow.StoredBytes)));

        // One byte under the merged stored size (including the 20 KB description growth) must be refused.
        var refused = Assert.ThrowsExactly<OtlpPayloadTooLargeException>(() =>
            MetricStorageMapper.ToStorageRows(batch, mostBytes: exactBytes - 1));
        Assert.Contains((exactBytes - 1).ToString(CultureInfo.InvariantCulture), refused.Message);

        // At the exact merged stored size it succeeds.
        var accepted = MetricStorageMapper.ToStorageRows(batch, mostBytes: exactBytes);
        Assert.HasCount(1, accepted.Series);
        Assert.AreEqual(20_000, accepted.Series[0].Description!.Length);
    }
}
