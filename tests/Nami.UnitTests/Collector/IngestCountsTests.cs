using System.Diagnostics.Metrics;
using Nami.Collector.Ingestion;

namespace Nami.UnitTests.Collector;

[TestClass]
[TestCategory("Fast")]
public sealed class IngestCountsTests
{
    [TestMethod]
    [DoNotParallelize]
    public void Counts_AddedToTheMeter_ReachTheirCountersWithTheRegistrysTags()
    {
        var measured = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, own) =>
        {
            if (instrument.Meter.Name == "nami.collector") own.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, count, tags, _) =>
            measured.Add(string.Join(' ', [instrument.Name, count, .. tags.ToArray().Select(static tag => tag.Key + "=" + tag.Value)])));
        listener.Start();

        var counts = new IngestCounts();
        counts.Add(new DroppedAttribute(), 2);
        counts.Add(new DroppedAttribute());
        counts.Add(new CoalescedAttribute("http"));
        counts.Add(new FailedRedaction("user.id", "processing_error"));
        counts.Add(new ReplacedValue("depth"));
        counts.Add(new RejectedRecord("future_timestamp"));
        counts.Add(new MissingServiceName());
        NamiCollectorMetrics.Add(counts);

        string[] expected =
        [
            "nami.collector.attributes.coalesced 1 nami.attribute.namespace=http",
            "nami.collector.attributes.dropped 3",
            "nami.collector.attributes.sanitization_failed 1 nami.attribute.key=user.id error.type=processing_error",
            "nami.collector.records.rejected 1 nami.record.rejection.reason=future_timestamp",
            "nami.collector.values.replaced 1 nami.value.replacement.reason=depth",
            "resource.missing_service_name 1"
        ];
        Assert.AreSequenceEqual(expected, measured.Order(StringComparer.Ordinal).ToArray());
    }

    [TestMethod]
    public void Counts_CopiedBeforeMoreIsAdded_StayAsTheyWere()
    {
        var failed = new FailedRedaction("user.id", "processing_error");
        var counts = new IngestCounts();
        counts.Add(failed);

        var before = counts;
        counts.Add(failed);

        Assert.AreEqual((1L, 2L), (before[failed], counts[failed]));
    }
}
