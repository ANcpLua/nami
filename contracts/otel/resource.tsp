import "../common/types.tsp";

using Nami.Api.Contracts.Common;

namespace Nami.Api.Contracts.OTel.Resource;

@doc("The telemetry producer and its resource attributes. Attribute names and values follow the producer's semantic-convention schema; the API does not duplicate that vocabulary.")
model Resource {
  @doc("The name by which the spans of the answer point here, such as r1.")
  @encodedName("application/json", "resource_id")
  resourceId: string;

  @doc("Service name used by the Collector's service queries.")
  @encodedName("application/json", "service_name")
  serviceName: string;

  @doc("Resource attributes by key, including service, deployment, host, cloud and process metadata. Absent when there are none.")
  attributes?: Record<AttributeValue>;

  @doc("Span attributes, not resource attributes: those that every span of this resource in the trace, of two or more, carries with the same value. Each of these spans has them, and none repeats them.")
  @encodedName("application/json", "attributes_on_every_span")
  attributesOnEverySpan?: Record<AttributeValue>;

  @doc("How many entries this page leaves out of the two lists to fit max_bytes. Another page or a larger max_bytes can carry more of them. Absent when nothing is left out.")
  omitted?: ResourceOmission;

  @doc("Resource schema URL supplied by the producer.")
  @encodedName("application/json", "schema_url")
  schemaUrl?: string;

  @doc("How many resource attributes were dropped before nami stored it. Absent when none.")
  @encodedName("application/json", "dropped_attributes_count")
  droppedAttributesCount?: Count;

  @doc("Entities participating in this resource, keyed by its attributes.")
  @encodedName("application/json", "entity_refs")
  entityRefs?: EntityRef[];
}

@doc("How many entries of a resource's lists a page leaves out. Each list keeps its first entries.")
model ResourceOmission {
  attributes?: Count;

  @encodedName("application/json", "attributes_on_every_span")
  attributesOnEverySpan?: Count;
}
