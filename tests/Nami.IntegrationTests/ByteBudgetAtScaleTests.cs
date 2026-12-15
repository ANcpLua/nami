using StorageSnapshot = Nami.Collector.Storage.TelemetrySnapshot;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

/// <summary>
///     The byte budget of an answer, at a number of stored spans that makes the test the longest of the suite: about
///     30 s, two thirds of it the 500,000 spans going through the OTLP path.
///     <para>
///         It is a class of its own, and without the <c>DependsOn</c> of ToolContractTests where it was until
///         15 Dec 2026, for when it runs. MSTest 4.5.3 starts the classes that depend on another test after every
///         other parallel test, so there the test started last and the suite waited for it alone: 29 s of 221 s in
///         one run of that day and 55 s of 264 s in another, with nine of ten workers idle. Here it starts with
///         the first tests. Should the catalog test those classes depend on fail, this one runs all the same.
///     </para>
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class ByteBudgetAtScaleTests(TestContext context)
{
    /// <summary>The product's answer on the snapshot, after the oracle gave the same one (ToolOracle.cs).</summary>
    private Task<ToolRunResult> RunAsync(DuckDbStore store, StorageSnapshot snapshot, string json) =>
        ToolOracle.AnswerAsync(store, "errors_recent", snapshot, json, context.CancellationToken);

    [TestMethod]
    [Timeout(600000, CooperativeCancellation = true)]
    public async Task ErrorsRecent_FiveHundredThousandSpans_UnderMaxBytes()
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", 2, timeProvider: clock);
        const int BatchSize = 5000;
        const int Total = 500000;
        for (var offset = 0; offset < Total; offset += BatchSize)
        {
            var attrs = new JsonArray(OtlpData.Attribute("error.type",
                "Failure-" + (offset / BatchSize).ToString("D3", CultureInfo.InvariantCulture)));
            await StorageTestData.SeedTraces(store,
                OtlpData.Traces(TestData.Nanos(TestData.s_now.AddSeconds(-2)), BatchSize, offset, attributes: attrs,
                    error: true), context.CancellationToken);
            if ((offset + BatchSize) % 100000 == 0)
                context.WriteLine($"Accepted {offset + BatchSize} OTLP spans for the byte-budget proof.");
        }

        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.HasCount(Total, snapshot.Spans);
        var result = await RunAsync(store, snapshot, "{\"max_bytes\":4096}");
        Assert.IsFalse(result.IsError);
        Assert.IsLessThanOrEqualTo(4096, Encoding.UTF8.GetByteCount(result.Content.GetRawText()));
        Assert.IsTrue(result.Content.GetProperty("freshness").GetProperty("truncated").GetBoolean());
        var cursor = result.Content.GetProperty("next_cursor").GetString();
        Assert.IsNotNull(cursor);
        var all = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            foreach (var item in result.Content.GetProperty("groups").EnumerateArray())
            {
                Assert.IsTrue(all.Add(item.GetProperty("error_type").GetString()!));
                Assert.AreEqual(BatchSize, item.GetProperty("count").GetInt32());
            }

            if (!result.Content.TryGetProperty("next_cursor", out var next)) break;
            result = await RunAsync(store, snapshot,
                new JsonObject { ["max_bytes"] = 4096, ["cursor"] = next.GetString() }.ToJsonString());
            Assert.IsFalse(result.IsError);
        }

        Assert.HasCount(Total / BatchSize, all);
    }
}
