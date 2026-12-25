import "../common/telemetry-query.tsp";
import "../otel/span.tsp";
import "./storage-persistence.tsp";
using Nami.Api.Schema.Emit.CSharp;
namespace Nami.Models.Tools.Runtime;

@csharpType("System.Text.Json.Nodes.JsonObject")
model ProjectedJsonObject {}
@csharpType("Nami.Tools.TraceTables")
model TraceTablesRef {}
@csharpForm("internal readonly record struct")
model ToolRunResult {
  content: unknown;
  isError: boolean;
}
@csharpForm("internal sealed record")
model ToolRows {
  member: string;
  items: ProjectedJsonObject[];
  examined: int64;
  signals: string[];
  allowedFields: string[];
  single: boolean = false;

  /** The lists of a single item whose rows are paged, in the order in which the pages carry them. */
  pagedLists: string[] | null = null;

  /** The member of a single item that `<member>_note` explains; the note comes with it, asked for or not. */
  noted: string | null = null;

  /** Further members of the answer beside the rows; every page carries them. */
  context: ProjectedJsonObject | null = null;

  /** What the spans of a trace point to; every page carries the entries of its own spans. */
  tables: TraceTablesRef | null = null;
}
@csharpForm("internal readonly partial record struct")
model ToolWindow {
  start: utcDateTime;
  end: utcDateTime;
  service: string | null;
  watermarks?: Record<uint64>;
  attributes?: Nami.Api.Contracts.Common.AttributeFilter[];
}

// Computed beside the stored row: ids and maps the answer makes, and counts that are left out when they are 0.
model SpanApiValues {
  resourceId: Nami.Api.Contracts.OTel.Traces.Span.resourceId;
  scopeId: Nami.Api.Contracts.OTel.Traces.Span.scopeId | null;
  kind: Nami.Api.Contracts.OTel.Traces.Span.kind;
  selfTimeNs: Nami.Api.Contracts.OTel.Traces.Span.selfTimeNs | null;
  attributes: Nami.Api.Contracts.OTel.Traces.Span.attributes | null;
  droppedAttributesCount:
    | Nami.Api.Contracts.OTel.Traces.Span.droppedAttributesCount
    | null;
  droppedEventsCount:
    | Nami.Api.Contracts.OTel.Traces.Span.droppedEventsCount
    | null;
  droppedLinksCount:
    | Nami.Api.Contracts.OTel.Traces.Span.droppedLinksCount
    | null;
  status: Nami.Api.Contracts.OTel.Traces.Span.status;
  events: Nami.Api.Contracts.OTel.Traces.Span.events | null;
  links: Nami.Api.Contracts.OTel.Traces.Span.links | null;

  /** null for a stored span: only the page that has to shorten a span sets it. */
  omitted: Nami.Api.Contracts.OTel.Traces.Span.omitted | null;
}
model ResourceApiValues {
  resourceId: Nami.Api.Contracts.OTel.Resource.Resource.resourceId;
  serviceName: Nami.Api.Contracts.OTel.Resource.Resource.serviceName;
  attributes: Nami.Api.Contracts.OTel.Resource.Resource.attributes | null;

  /** null here: only the trace knows what all its spans share. */
  attributesOnEverySpan:
    | Nami.Api.Contracts.OTel.Resource.Resource.attributesOnEverySpan
    | null;

  omitted: Nami.Api.Contracts.OTel.Resource.Resource.omitted | null;
  droppedAttributesCount:
    | Nami.Api.Contracts.OTel.Resource.Resource.droppedAttributesCount
    | null;
  entityRefs: Nami.Api.Contracts.OTel.Resource.Resource.entityRefs | null;
}
model ScopeApiValues {
  scopeId: Nami.Api.Contracts.Common.InstrumentationScope.scopeId;
  scopeAttributes:
    | Nami.Api.Contracts.Common.InstrumentationScope.scopeAttributes
    | null;
  omitted: Nami.Api.Contracts.Common.InstrumentationScope.omitted | null;
  droppedAttributesCount:
    | Nami.Api.Contracts.Common.InstrumentationScope.droppedAttributesCount
    | null;
}
model EventApiValues {
  attributes: Nami.Api.Contracts.OTel.Traces.SpanEvent.attributes | null;
  droppedAttributesCount:
    | Nami.Api.Contracts.OTel.Traces.SpanEvent.droppedAttributesCount
    | null;
}
model LinkApiValues {
  attributes: Nami.Api.Contracts.OTel.Traces.SpanLink.attributes | null;
  droppedAttributesCount:
    | Nami.Api.Contracts.OTel.Traces.SpanLink.droppedAttributesCount
    | null;
}
