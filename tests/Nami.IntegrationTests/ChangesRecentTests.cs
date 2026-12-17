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
    private async Task SeedVersionAsync(DuckDbStore store, FakeTimeProvider clock, string service, string version)
    {
        var time = TestData.Nanos(clock.GetUtcNow());
        var tracePayload = JsonNode.Parse(OtlpData.Traces(time, service: service))!;
        tracePayload["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray()
            .Add((JsonNode)OtlpData.Attribute("service.version", version));
        await StorageTestData.SeedTraces(store, tracePayload.ToJsonString(), context.CancellationToken);
    }

    private async Task<(string? From, string To)[]> RunChangesChronologicalAsync(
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
                    To: c.GetProperty("to").GetString()!))
                .Reverse()
        ];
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
        await SeedVersionAsync(store, clock, "checkout", "2.0.0");
        clock.Advance(TimeSpan.FromMinutes(19));
        await SeedVersionAsync(store, clock, "checkout", "2.0.0");
        clock.Advance(TimeSpan.FromMinutes(1));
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
    public async Task ChangesRecent_IdleServiceUpgradeAfterCoexistWindow_PreservesFrom()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        await SeedVersionAsync(store, clock, "checkout", "1.0.0");
        clock.Advance(TimeSpan.FromHours(2));
        // Same version after >15m idle must not emit a self-transition (1.0.0 -> 1.0.0).
        await SeedVersionAsync(store, clock, "checkout", "1.0.0");
        clock.Advance(TimeSpan.FromHours(2));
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
    public async Task ChangesRecent_OlderVersionSurvivesAfterNewerStops_UpdatesPriorBeforeNextUpgrade()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);

        await SeedVersionAsync(store, clock, "checkout", "1.0.0");
        clock.Advance(TimeSpan.FromMinutes(1));
        await SeedVersionAsync(store, clock, "checkout", "2.0.0");
        clock.Advance(TimeSpan.FromMinutes(9));
        await SeedVersionAsync(store, clock, "checkout", "1.0.0");
        clock.Advance(TimeSpan.FromMinutes(10));
        await SeedVersionAsync(store, clock, "checkout", "1.0.0");
        clock.Advance(TimeSpan.FromMinutes(1));
        await SeedVersionAsync(store, clock, "checkout", "3.0.0");

        var changes = await RunChangesChronologicalAsync(store, clock);
        Assert.AreSequenceEqual(
            new (string? From, string To)[]
            {
                (null, "1.0.0"),
                ("1.0.0", "2.0.0"),
                ("1.0.0", "3.0.0")
            },
            changes);
    }
}
