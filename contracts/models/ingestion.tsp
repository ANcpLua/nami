import "../common/values.tsp";
import "../emitters/csharp";
using Nami.Api.Schema.Emit.CSharp;
namespace Nami.Models.Ingestion;
@slotValue
union OtlpAttributeValue {
  Empty: null,
  String: string,
  Bool: boolean,
  Int: Nami.Models.Values.AttributeInt64,
  Double: float64,
  Bytes: bytes,
  Array: OtlpAttributeValue[],
  KeyValueList: Record<OtlpAttributeValue>,
}
@csharpType("Nami.Collector.Ingestion.Models.Attribute")
model AttributeReference {}
@csharpType("Nami.Collector.Ingestion.Models.MetricExemplar")
model ExemplarReference {}
model NormalizedAttributes {
  @csharpType("Dictionary<string, OtlpAttributeValue>")
  values: Record<OtlpAttributeValue> = #{};
}
model NormalizedContractAttributes {
  @csharpType("List<Nami.Collector.Ingestion.Models.Attribute>")
  values: AttributeReference[] = #[];
}
model NormalizedMetricExemplars {
  @csharpType("List<Nami.Collector.Ingestion.Models.MetricExemplar>")
  values: ExemplarReference[] = #[];
}
model LogTimeOrigin {
  producerEventTime?: Nami.Models.Values.UnixNanos;
  producerObservedTime?: Nami.Models.Values.UnixNanos;
  collectorReceivedTime?: Nami.Models.Values.UnixNanos;
}
