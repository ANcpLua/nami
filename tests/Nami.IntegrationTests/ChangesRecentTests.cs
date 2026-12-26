using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
public sealed class ChangesRecentTests(TestContext context)
{
    // Storage keeps a resource row only when the service's resource differs from its last one, so a seed that
    // repeats the last resource of its service leaves no row. Instances tell side-by-side processes apart.
    private async Task SeedVersionAsync(DuckDbStore store, FakeTimeProvider clock, string service, string? version,
        string? instance = null)
    {
        var time = TestData.Nanos(clock.GetUtcNow());
        var tracePayload = JsonNode.Parse(OtlpData.Traces(time, service: service))!;
        var attributes = tracePayload["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray();
        if (version is not null) attributes.Add((JsonNode)OtlpData.Attribute("service.version", version));
        if (instance is not null) attributes.Add((JsonNode)OtlpData.Attribute("service.instance.id", instance));
        await StorageTestData.SeedTraces(store, tracePayload.ToJsonString(), context.CancellationToken);
    }

    private async Task<(string? From, string To)[]> RunChangesChronologicalAsync(
        DuckDbStore store, FakeTimeProvider clock, string json = "{}") =>
        [.. (await RunChangesDatedAsync(store, clock, json)).Select(static c => (c.From, c.To))];

    private async Task<(string? From, string To, DateTimeOffset ObservedAt)[]> RunChangesDatedAsync(
        DuckDbStore store, FakeTimeProvider clock, string json = "{}")
    {
        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var result = await ToolOracle.AnswerAsync(store, "changes_recent", snapshot, json, context.CancellationToken);
        Assert.IsFalse(result.IsError, result.Content.GetRawText());
        return
        [
            .. result.Content.GetProperty("changes").EnumerateArray()
                .Select(static c => (
                    From: c.TryGetProperty("from", out var from) && from.ValueKind != JsonValueKind.Null
                        ? from.GetString()
                        : null,
                    To: c.GetProperty("to").GetString()!,
                    ObservedAt: DateTimeOffset.Parse(c.GetProperty("observed_at").GetString()!,
                        CultureInfo.InvariantCulture)))
                .Reverse()
        ];
    }

    [TestMethod]
    public async Task ChangesRecent_ChangesOfOneMoment_AreInTheOrderOfServiceThenKey()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        foreach (var service in new[] { "payments", "checkout" })
        {
            var export = JsonNode.Parse(OtlpData.Metrics(TestData.Nanos(clock.GetUtcNow()), service: service))!;
            var attributes = export["resourceMetrics"]![0]!["resource"]!["attributes"]!.AsArray();
            attributes.Add((JsonNode)OtlpData.Attribute("service.version", "2.0.0"));
            attributes.Add((JsonNode)OtlpData.Attribute("cicd.pipeline.name", "release"));
            await StorageTestData.SeedMetrics(store, export.ToJsonString(), context.CancellationToken);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var answer = await ToolOracle.AnswerAsync(store, "changes_recent", snapshot, "{}", context.CancellationToken);

        Assert.AreEqual("checkout cicd.pipeline.name, checkout service.version, payments cicd.pipeline.name, payments service.version",
            string.Join(", ", answer.Content.GetProperty("changes").EnumerateArray()
                .Select(static change => $"{change.GetProperty("service")} {change.GetProperty("source_key")}")));
    }

    [TestMethod]
    public async Task ChangesRecent_ConcurrentRollingUpgradeVersions_EmitsSingleTransitionWithoutFlapping()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        for (var i = 0; i < 20; i++)
        {
            var version = i % 2 == 0 ? "2.1.347" : "2.1.348";
            await SeedVersionAsync(store, clock, "claude-code", version);
            clock.Advance(TimeSpan.FromSeconds(15));
        }

        await SeedVersionAsync(store, clock, "claude-code", "2.1.349");

        var changes = await RunChangesChronologicalAsync(store, clock);
        Assert.AreSequenceEqual(
            new (string? From, string To)[]
            {
                (null, "2.1.347"),
                ("2.1.347", "2.1.348"),
                ("2.1.348", "2.1.349")
            },
            changes);
    }

    [TestMethod]
    public async Task ChangesRecent_RealRollbackAfterCoexistWindow_EmitsRollbackChange()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        await SeedVersionAsync(store, clock, "checkout", "1.0.0");
        clock.Advance(TimeSpan.FromMinutes(1));
        // 2.0.0 alone for 20 minutes: its exports repeat its resource and leave no further row.
        await SeedVersionAsync(store, clock, "checkout", "2.0.0");
        clock.Advance(TimeSpan.FromMinutes(20));
        await SeedVersionAsync(store, clock, "checkout", "1.0.0");

        var changes = await RunChangesChronologicalAsync(store, clock);
        Assert.AreSequenceEqual(
            new (string? From, string To)[]
            {
                (null, "1.0.0"),
                ("1.0.0", "2.0.0"),
                ("2.0.0", "1.0.0")
            },
            changes);
    }

    [TestMethod]
    public async Task ChangesRecent_VersionBackAfterResourceWithoutIt_EmitsNoSelfTransition()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        await SeedVersionAsync(store, clock, "checkout", "1.0.0");
        clock.Advance(TimeSpan.FromMinutes(1));
        // A resource without service.version for two hours: 1.0.0 is last seen here and leaves the window.
        await SeedVersionAsync(store, clock, "checkout", null);
        clock.Advance(TimeSpan.FromHours(2));
        // The same version again is no change (1.0.0 -> 1.0.0).
        await SeedVersionAsync(store, clock, "checkout", "1.0.0");
        clock.Advance(TimeSpan.FromHours(1));
        await SeedVersionAsync(store, clock, "checkout", "2.0.0");

        var changes = await RunChangesChronologicalAsync(store, clock, "{\"since\":\"-5h\"}");
        Assert.AreSequenceEqual(
            new (string? From, string To)[]
            {
                (null, "1.0.0"),
                ("1.0.0", "2.0.0")
            },
            changes);
    }

    [TestMethod]
    public async Task ChangesRecent_SteadyVersionThenRollingUpgrade_EmitsOneUpgradeAndTheNextFromIt()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        // One row for an hour of 1.0.0: it is seen until the next row, not only when it first appeared.
        await SeedVersionAsync(store, clock, "checkout", "1.0.0", "a");
        clock.Advance(TimeSpan.FromHours(1));
        await SeedVersionAsync(store, clock, "checkout", "2.0.0", "b");
        clock.Advance(TimeSpan.FromSeconds(10));
        await SeedVersionAsync(store, clock, "checkout", "1.0.0", "a");
        clock.Advance(TimeSpan.FromSeconds(10));
        // Instance a stops; b's exports repeat its resource until 3.0.0 arrives.
        await SeedVersionAsync(store, clock, "checkout", "2.0.0", "b");
        clock.Advance(TimeSpan.FromHours(2));
        await SeedVersionAsync(store, clock, "checkout", "3.0.0", "c");

        var changes = await RunChangesChronologicalAsync(store, clock, "{\"since\":\"-5h\"}");
        Assert.AreSequenceEqual(
            new (string? From, string To)[]
            {
                (null, "1.0.0"),
                ("1.0.0", "2.0.0"),
                ("2.0.0", "3.0.0")
            },
            changes);
    }

    [TestMethod]
    public async Task ChangesRecent_SwitchBackWithinCoexistWindow_IsReportedOnceTheWindowPasses()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        await SeedVersionAsync(store, clock, "checkout", "main");
        clock.Advance(TimeSpan.FromMinutes(1));
        await SeedVersionAsync(store, clock, "checkout", "feature");
        clock.Advance(TimeSpan.FromMinutes(4));
        var back = clock.GetUtcNow();
        await SeedVersionAsync(store, clock, "checkout", "main");

        // Within the window a switch back is not told from instances side by side.
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.AreSequenceEqual(
            new (string? From, string To)[] { (null, "main"), ("main", "feature") },
            await RunChangesChronologicalAsync(store, clock));

        clock.Advance(TimeSpan.FromMinutes(20));
        var changes = await RunChangesDatedAsync(store, clock);
        Assert.AreSequenceEqual(
            new (string? From, string To)[] { (null, "main"), ("main", "feature"), ("feature", "main") },
            changes.Select(static c => (c.From, c.To)).ToArray());
        // Dated when main came back, not when the window passed.
        Assert.AreEqual(back, changes[2].ObservedAt);

        clock.Advance(TimeSpan.FromMinutes(5));
        await SeedVersionAsync(store, clock, "checkout", "release");
        Assert.AreSequenceEqual(
            new (string? From, string To)[]
                { (null, "main"), ("main", "feature"), ("feature", "main"), ("main", "release") },
            await RunChangesChronologicalAsync(store, clock));
    }

    [TestMethod]
    public async Task ChangesRecent_NewerVersionStopsWhileOlderRuns_ReportsTheReturnBeforeTheNextUpgrade()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        await SeedVersionAsync(store, clock, "checkout", "1.0.0", "a");
        clock.Advance(TimeSpan.FromMinutes(1));
        await SeedVersionAsync(store, clock, "checkout", "2.0.0", "b");
        clock.Advance(TimeSpan.FromSeconds(15));
        // Instance b stops; a's exports repeat its resource for 20 minutes.
        await SeedVersionAsync(store, clock, "checkout", "1.0.0", "a");
        clock.Advance(TimeSpan.FromMinutes(20));
        await SeedVersionAsync(store, clock, "checkout", "3.0.0", "c");

        var changes = await RunChangesChronologicalAsync(store, clock);
        Assert.AreSequenceEqual(
            new (string? From, string To)[]
            {
                (null, "1.0.0"),
                ("1.0.0", "2.0.0"),
                ("2.0.0", "1.0.0"),
                ("1.0.0", "3.0.0")
            },
            changes);
    }

    [TestMethod]
    public async Task ChangesRecent_SettledValueGoneWhileKeyIsMissing_ReportsTheValueSeenLast()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        await SeedVersionAsync(store, clock, "checkout", "1.0.0");
        clock.Advance(TimeSpan.FromMinutes(1));
        await SeedVersionAsync(store, clock, "checkout", "2.0.0");
        clock.Advance(TimeSpan.FromMinutes(4));
        var back = clock.GetUtcNow();
        await SeedVersionAsync(store, clock, "checkout", "1.0.0");
        clock.Advance(TimeSpan.FromMinutes(5));
        // From here no row carries service.version: 1.0.0 is seen last, 2.0.0 leaves the window first.
        await SeedVersionAsync(store, clock, "checkout", null);
        clock.Advance(TimeSpan.FromMinutes(11));
        await SeedVersionAsync(store, clock, "checkout", "3.0.0");

        var changes = await RunChangesDatedAsync(store, clock);
        Assert.AreSequenceEqual(
            new (string? From, string To)[]
            {
                (null, "1.0.0"),
                ("1.0.0", "2.0.0"),
                ("2.0.0", "1.0.0"),
                ("1.0.0", "3.0.0")
            },
            changes.Select(static c => (c.From, c.To)).ToArray());
        Assert.AreEqual(back, changes[2].ObservedAt);
    }
}
