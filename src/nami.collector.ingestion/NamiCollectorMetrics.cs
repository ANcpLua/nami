using System.Diagnostics.Metrics;

namespace Nami.Collector.Ingestion;

internal static class NamiCollectorMetrics
{
    private static readonly Meter s_meter = new(CollectorSemanticAttributeCatalog.InstrumentationScope);

    private static readonly Counter<long> s_dropped =
        s_meter.CreateCounter<long>(CollectorSemanticAttributeCatalog.AttributesDroppedMetric, "{attribute}");

    private static readonly Counter<long> s_coalesced =
        s_meter.CreateCounter<long>(CollectorSemanticAttributeCatalog.AttributesCoalescedMetric, "{attribute}");

    private static readonly Counter<long> s_failed =
        s_meter.CreateCounter<long>(CollectorSemanticAttributeCatalog.SanitizationFailedMetric, "{attribute}");

    private static readonly Counter<long> s_replaced =
        s_meter.CreateCounter<long>(CollectorSemanticAttributeCatalog.ValuesReplacedMetric, "{value}");

    private static readonly Counter<long> s_rejected =
        s_meter.CreateCounter<long>(Metrics.NamiCollectorRecordsRejected.Name, "{record}");

    private static readonly Counter<long> s_missingService =
        s_meter.CreateCounter<long>(CollectorSemanticAttributeCatalog.MissingServiceNameMetric, "{resource}");

    internal static void Add(IngestCounts counts)
    {
        foreach (var (counted, count) in counts.All)
        {
            switch (counted)
            {
                case DroppedAttribute:
                    s_dropped.Add(count);
                    break;
                case CoalescedAttribute coalesced:
                    s_coalesced.Add(count, Tag(CollectorSemanticAttributeCatalog.NamiAttributeNamespace, coalesced.Namespace));
                    break;
                case FailedRedaction failed:
                    s_failed.Add(count, Tag(CollectorSemanticAttributeCatalog.NamiAttributeKey, failed.RegistryKey),
                        Tag(ErrorAttributes.Type, failed.Category));
                    break;
                case ReplacedValue replaced:
                    s_replaced.Add(count, Tag(CollectorSemanticAttributeCatalog.NamiValueReplacementReason, replaced.Reason));
                    break;
                case RejectedRecord rejected:
                    s_rejected.Add(count, Tag(NamiAttributes.RecordRejectionReason, rejected.Reason));
                    break;
                case MissingServiceName:
                    s_missingService.Add(count);
                    break;
            }
        }
    }

    private static KeyValuePair<string, object?> Tag(string name, string value) => new(name, value);
}
