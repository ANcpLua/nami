using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.SemanticConventions;
using Nami.Tests.Infrastructure;
using Nami.Tools;
using OpenTelemetry.Proto.Common.V1;

namespace Nami.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
public sealed class IngestStoreTests(TestContext context)
{
    [TestMethod]
    public async Task Catalog_EmbeddedConstants_MatchRegistrySnapshot()
    {
        await using var stream =
            typeof(RegistryInfo).Assembly.GetManifestResourceStream("Nami.SemanticConventions.RegistryInventory.json");
        Assert.IsNotNull(stream);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: context.CancellationToken);
        Assert.AreEqual(RegistryInfo.CoreCommit, json.RootElement.GetProperty("core_commit").GetString());
        Assert.AreEqual(RegistryInfo.GenAiCommit, json.RootElement.GetProperty("genai_commit").GetString());
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    public async Task Watermark_BackdatedRecord_DoesNotRegress()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1))),
            context.CancellationToken);
        var before = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddDays(-2)), offset: 1),
            context.CancellationToken);
        var after = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.AreEqual(before.Signals[0].WatermarkUnixNano, after.Signals[0].WatermarkUnixNano);
        Assert.HasCount(2, after.Spans);
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    public async Task Watermark_ClockStepsBack_DoesNotRegress()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var received = TestData.Nanos(TestData.s_now);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1))),
            context.CancellationToken);
        var before = Assert.ContainsSingle(
            (await store.ReadSnapshotAsync("default", ct: context.CancellationToken)).Signals);
        Assert.AreEqual(received, before.WatermarkUnixNano);
        Assert.AreEqual(received, before.LastSeenUnixNano);

        // The system clock is set back by an hour, as a time correction does; AdjustTime moves the clock in either direction.
        clock.AdjustTime(TestData.s_now.AddHours(-1));
        Assert.AreEqual(TestData.s_now.AddHours(-1), clock.GetUtcNow());
        var read = Assert.ContainsSingle(
            (await store.ReadSnapshotAsync("default", ct: context.CancellationToken)).Signals);
        Assert.AreEqual(received, read.WatermarkUnixNano, "A read after the clock stepped back lowered the watermark.");
        Assert.AreEqual(received, read.LastSeenUnixNano);

        await StorageTestData.SeedTraces(store,
            OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), offset: 1), context.CancellationToken);
        var after = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        var signal = Assert.ContainsSingle(after.Signals);
        Assert.AreEqual(received, signal.WatermarkUnixNano,
            "An export received after the clock stepped back lowered the watermark.");
        Assert.AreEqual(received, signal.LastSeenUnixNano,
            "An export received after the clock stepped back lowered last_seen.");
        Assert.HasCount(2, after.Spans);
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    public async Task LastSeen_FutureTimestamp_UsesReceiptTime()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var skewed = TestData.s_now.AddMinutes(3);
        await StorageTestData.SeedLogs(store, OtlpData.Logs(TestData.Nanos(skewed)), clock,
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.AreEqual(TestData.Nanos(TestData.s_now), Assert.ContainsSingle(snapshot.Signals).LastSeenUnixNano);
        Assert.AreEqual(TestData.Nanos(skewed), Assert.ContainsSingle(snapshot.Logs).TimeUnixNano);
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    public async Task Ingest_DeprecatedKey_StoredUnderTheNameItWasSent()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store,
            OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)),
                attributes: new JsonArray(OtlpData.Attribute("http.method", "POST"))), context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        using var attrs = JsonDocument.Parse(Assert.ContainsSingle(snapshot.Spans).AttributesJson!);
        Assert.AreEqual("POST", attrs.RootElement.GetProperty("http.method").GetString());
        Assert.IsFalse(attrs.RootElement.TryGetProperty("http.request.method", out _), "ingest writes no successor");
        Assert.IsEmpty(snapshot.AttributeDiscoveries, "ingest renames nothing, so it records no rename");
        Assert.AreEqual("deprecated", await StabilityInTheAnswerAsync(store, snapshot, "http.method"), "the answer says what the stored key is");
    }

    /// <summary>
    ///     What traces_get says about an attribute's name: nami judges it when it answers, by the conventions it holds then,
    ///     and lists it under its status; a name that is not listed is stable.
    /// </summary>
    private async Task<string?> StabilityInTheAnswerAsync(DuckDbStore store, TelemetrySnapshot snapshot, string key)
    {
        using var input = JsonDocument.Parse($$"""{"trace_id":"{{Assert.ContainsSingle(snapshot.Spans).TraceId}}"}""");
        var answer = await new NamiToolService(store).InvokeAsync("traces_get", input.RootElement, "default", context.CancellationToken);
        Assert.IsFalse(answer.IsError, answer.Content.GetRawText());
        var trace = answer.Content.GetProperty("trace");
        var span = Assert.ContainsSingle(trace.GetProperty("spans").EnumerateArray());
        Assert.Contains(key, TraceAnswer.Attributes(trace, span).Keys);
        return trace.GetProperty("convention_status").EnumerateObject().Where(list => list.Value.EnumerateArray().Any(entry =>
            (entry.ValueKind == JsonValueKind.String ? entry : entry.GetProperty("key")).GetString() == key))
            .Select(static list => list.Name).SingleOrDefault() ?? "stable";
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    public async Task Ingest_DeprecatedKeys_SurviveRestartAsSent()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        var path = Path.Combine(
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            "discovery.duckdb");
        await using (var store = new DuckDbStore(path, timeProvider: clock))
        {
            await StorageTestData.SeedTraces(store,
                OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)),
                    attributes: new JsonArray(OtlpData.Attribute("http.method", "POST"),
                        OtlpData.Attribute("exception.escaped", "true"))), context.CancellationToken);
            _ = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        await using (var store = new DuckDbStore(path, timeProvider: clock))
        {
            var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
            Assert.IsEmpty(snapshot.AttributeDiscoveries);
            using var attrs = JsonDocument.Parse(Assert.ContainsSingle(snapshot.Spans).AttributesJson!);
            Assert.AreEqual("POST", attrs.RootElement.GetProperty("http.method").GetString());
            Assert.AreEqual("true", attrs.RootElement.GetProperty("exception.escaped").GetString(),
                "a deprecated key without a successor is stored too");
        }
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    public async Task Ingest_DeprecatedTemplate_StoredUnderTheNameItWasSent()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var metadata = new JsonObject
        {
            ["key"] = "rpc.grpc.request.metadata.x-request-id", ["value"] = new JsonObject
            {
                ["arrayValue"] = new JsonObject
                    { ["values"] = new JsonArray(new JsonObject { ["stringValue"] = "sample" }) }
            }
        };
        await StorageTestData.SeedTraces(store,
            OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), attributes: new JsonArray(metadata)),
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.IsEmpty(snapshot.AttributeDiscoveries);
        using var attrs = JsonDocument.Parse(Assert.ContainsSingle(snapshot.Spans).AttributesJson!);
        Assert.AreEqual("sample", attrs.RootElement.GetProperty("rpc.grpc.request.metadata.x-request-id")[0].GetString());
        Assert.IsFalse(attrs.RootElement.TryGetProperty("rpc.request.header.x-request-id", out _));
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    public async Task Ingest_DevelopmentKey_AnsweredWithItsStability()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        var attrs = new JsonArray(new JsonObject
            { ["key"] = "gen_ai.usage.input_tokens", ["value"] = new JsonObject { ["intValue"] = "42" } });
        await StorageTestData.SeedTraces(store,
            OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), attributes: attrs), context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.AreEqual("development", await StabilityInTheAnswerAsync(store, snapshot, "gen_ai.usage.input_tokens"));
        Assert.Contains("42", Assert.ContainsSingle(snapshot.Spans).AttributesJson!);
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    [DoNotParallelize]
    public async Task Resource_MissingServiceName_CountedNotDropped()
    {
        var missing = new long[1];
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Name == Metrics.ResourceMissingServiceName.Name)
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref missing[0], value));
        listener.Start();
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), service: null),
            context.CancellationToken);
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.HasCount(1, snapshot.Spans);
        Assert.AreEqual("unknown", snapshot.Spans[0].ServiceName);
        Assert.AreEqual(1L, Interlocked.Read(ref missing[0]));
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    public async Task Read_OtherProject_ReturnsNothing()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store,
            OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-1)), project: "tenant-a"),
            context.CancellationToken);
        var first = await store.ReadSnapshotAsync("tenant-a", ct: context.CancellationToken);
        var second = await store.ReadSnapshotAsync("tenant-b", ct: context.CancellationToken);
        Assert.HasCount(1, first.Spans);
        Assert.IsEmpty(second.Spans);
        await Assert.ThrowsExactlyAsync<SnapshotUnavailableException>(() =>
            store.ReadSnapshotAsync("tenant-b", first.Id, context.CancellationToken));
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    public async Task Snapshot_Expired_Refused()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store =
            new DuckDbStore(":memory:", timeProvider: clock, snapshotLifetime: TimeSpan.FromMinutes(1));
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsExactlyAsync<SnapshotUnavailableException>(() =>
            store.ReadSnapshotAsync("default", snapshot.Id, context.CancellationToken));
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    public async Task Retention_RemovesExpiredPreservesRecent()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddDays(-2)), offset: 0),
            context.CancellationToken);
        await StorageTestData.SeedTraces(store, OtlpData.Traces(TestData.Nanos(TestData.s_now.AddHours(-1)), offset: 1),
            context.CancellationToken);
        _ = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.AreEqual(1,
            await store.DeleteExpiredSpansBatchAsync(TestData.Nanos(TestData.s_now.AddDays(-1)), 100,
                context.CancellationToken));
        var after = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.AreEqual(2.ToString("x32", CultureInfo.InvariantCulture), Assert.ContainsSingle(after.Spans).TraceId);
    }

    [DependsOn(nameof(Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
    [TestMethod]
    public void Store_HasNoDeletePathOutsideRetention()
    {
        var methods = typeof(INamiStore).GetMethods()
            .Where(static m => m.Name.Contains("Delete", StringComparison.Ordinal)).Select(static m => m.Name).Order()
            .ToArray();
        Assert.AreSequenceEqual(["DeleteExpiredAsync", "DeleteProjectAsync"], methods);
    }
}
