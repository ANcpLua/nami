// =============================================================================
// OpenTelemetry span JSON projection
// =============================================================================
// Distributed tracing span representation following OTel specification.
// =============================================================================

import "@typespec/http";
import "@typespec/openapi";
import "../common/types.tsp";
import "./enums.tsp";
import "./resource.tsp";

using Nami.Api.Contracts.Common;
using Nami.Api.Contracts.OTel.Enums;

namespace Nami.Api.Contracts.OTel.Traces;

// =============================================================================
// Span Model
// =============================================================================

@doc("One operation of a trace. The trace ID stands on the trace, and what sent the span stands once in resources and scopes.")
model Span {
  @doc("Unique span identifier (16 hex chars)")
  @encodedName("application/json", "span_id")
  spanId: SpanId;

  @doc("Which entry of resources sent this span.")
  @encodedName("application/json", "resource_id")
  resourceId: string;

  @doc("Which entry of scopes, that is which instrumentation library, recorded this span. Absent when the sender named none.")
  @encodedName("application/json", "scope_id")
  scopeId?: string;

  @doc("Parent span identifier (absent on root spans)")
  @encodedName("application/json", "parent_span_id")
  parentSpanId?: SpanId;

  @doc("W3C trace state")
  @encodedName("application/json", "trace_state")
  traceState?: TraceState;

  @doc("Human-readable span name")
  @minLength(1)
  name: string;

  @doc("Span kind as its OTLP number: 0 unspecified, 1 internal, 2 server, 3 client, 4 producer, 5 consumer.")
  kind: SpanKind;

  @doc("Start timestamp in nanoseconds since epoch")
  @encodedName("application/json", "start_time_unix_nano")
  startTimeUnixNano: UnixNanos;

  @doc("End timestamp in nanoseconds since epoch")
  @encodedName("application/json", "end_time_unix_nano")
  endTimeUnixNano: UnixNanos;

  @doc("Time within this span not covered by any direct child span stored in the trace, in nanoseconds (overlapping child intervals are merged and clipped to this span's bounds). Computed across all stored spans of the trace before pagination. Absent on leaf spans with no stored child spans.")
  @encodedName("application/json", "self_time_ns")
  selfTimeNs?: DurationNs;

  @doc("Attributes of this span by key. One that every span of its resource carries with the same value stands in attributes_on_every_span of that resource instead. Absent when none is left.")
  attributes?: Record<AttributeValue>;

  @doc("How many attributes were dropped before nami stored the span. Absent when none.")
  @encodedName("application/json", "dropped_attributes_count")
  droppedAttributesCount?: Count;

  @doc("Span events (logs attached to span)")
  events?: SpanEvent[];

  @doc("How many events were dropped before nami stored the span. Absent when none.")
  @encodedName("application/json", "dropped_events_count")
  droppedEventsCount?: Count;

  @doc("Links to other spans")
  links?: SpanLink[];

  @doc("How many entries this page leaves out of the span's lists to fit max_bytes. A larger max_bytes returns more of them, up to its maximum. Absent when nothing is left out.")
  omitted?: SpanOmission;

  @doc("How many links were dropped before nami stored the span. Absent when none.")
  @encodedName("application/json", "dropped_links_count")
  droppedLinksCount?: Count;

  @doc("Span status")
  status: SpanStatus;

  @doc("Span flags")
  flags?: OtlpFlags;
}

@doc("How many entries of a span's lists a page leaves out. Each list keeps its first entries, and events their exceptions before others.")
model SpanOmission {
  attributes?: Count;
  events?: Count;
  links?: Count;
}

@doc("Span status")
model SpanStatus {
  @doc("Status code as its OTLP number: 0 unset, 1 ok, 2 error.")
  code: SpanStatusCode;

  @doc("Status message (only for ERROR status)")
  message?: string;
}

@doc("Event occurring during a span's lifetime")
model SpanEvent {
  @doc("Event name")
  @minLength(1)
  name: string;

  @doc("Event timestamp in nanoseconds since epoch")
  @encodedName("application/json", "time_unix_nano")
  timeUnixNano: UnixNanos;

  @doc("Event attributes by key. Absent when there are none.")
  attributes?: Record<AttributeValue>;

  @doc("How many attributes were dropped before nami stored them. Absent when none.")
  @encodedName("application/json", "dropped_attributes_count")
  droppedAttributesCount?: Count;
}

@doc("Link to another span (e.g., batch processing)")
model SpanLink {
  @doc("Linked trace ID")
  @encodedName("application/json", "trace_id")
  traceId: TraceId;

  @doc("Linked span ID")
  @encodedName("application/json", "span_id")
  spanId: SpanId;

  @doc("Trace state of the linked span")
  @encodedName("application/json", "trace_state")
  traceState?: TraceState;

  @doc("Link attributes by key. Absent when there are none.")
  attributes?: Record<AttributeValue>;

  @doc("How many attributes were dropped before nami stored them. Absent when none.")
  @encodedName("application/json", "dropped_attributes_count")
  droppedAttributesCount?: Count;

  @doc("Link flags")
  flags?: OtlpFlags;
}

// =============================================================================
// Trace Model (Collection of Spans)
// =============================================================================

@doc("Which span a trace starts with.")
model RootSpan {
  @encodedName("application/json", "span_id")
  spanId: SpanId;

  name: string;

  @doc("The service that sent it.")
  service: string;
}

@doc("An attribute key that OpenTelemetry has given up.")
model OutdatedKey {
  key: string;

  @doc("The valid key to use instead, when the conventions declare one successor.")
  @encodedName("application/json", "replaced_by")
  replacedBy?: string;
}

@doc("What nami's state of the OpenTelemetry conventions says about attribute keys, each once. A key that is not listed is stable.")
model ConventionStatus {
  @doc("Still defined, not to be used any more.")
  deprecated?: OutdatedKey[];

  @doc("No longer defined.")
  removed?: OutdatedKey[];

  @doc("Not defined in that state: custom, misspelled or newer.")
  `unknown`?: string[];

  @doc("Current, and may still change.")
  development?: string[];

  alpha?: string[];
  beta?: string[];

  @encodedName("application/json", "release_candidate")
  releaseCandidate?: string[];

  @doc("How many keys this page leaves out of the lists to fit max_bytes; they are not stable either. Absent when nothing is left out.")
  omitted?: ConventionStatusOmission;
}

@doc("How many keys of each list a page leaves out.")
model ConventionStatusOmission {
  deprecated?: Count;
  removed?: Count;
  `unknown`?: Count;
  development?: Count;
  alpha?: Count;
  beta?: Count;

  @encodedName("application/json", "release_candidate")
  releaseCandidate?: Count;
}

@doc("Trace summary without the full span collection")
model TraceSummary {
  @doc("Trace identifier")
  @encodedName("application/json", "trace_id")
  traceId: TraceId;

  @doc("The span the trace starts with. Its times, attributes and events stand with the other spans.")
  @encodedName("application/json", "root_span")
  rootSpan?: RootSpan;

  @doc("Total span count")
  @encodedName("application/json", "span_count")
  spanCount: int32;

  @doc("Trace duration in nanoseconds")
  @encodedName("application/json", "duration_ns")
  durationNs: DurationNs;

  @doc("Trace start time")
  @encodedName("application/json", "start_time")
  startTime: Nami.Api.Contracts.Common.Timestamp;

  @doc("Trace end time")
  @encodedName("application/json", "end_time")
  endTime: Nami.Api.Contracts.Common.Timestamp;

  @doc("Services involved in this trace")
  services: string[];

  @doc("Whether trace contains errors")
  @encodedName("application/json", "has_error")
  hasError: boolean;
}

@doc("Complete trace containing all related spans")
model Trace extends TraceSummary {
  @doc("The attribute keys on this page that are not stable in the OpenTelemetry conventions; for the whole trace when spans are not requested. Absent when every key is stable, and when fields is given without it.")
  @encodedName("application/json", "convention_status")
  conventionStatus?: ConventionStatus;

  @doc("What sent the spans of this page, each once and with the same resource_id on every page; of the whole trace when spans are not requested. They come with the spans whether or not fields names them.")
  resources: Nami.Api.Contracts.OTel.Resource.Resource[];

  @doc("The instrumentation libraries that recorded the spans of this page, in the same way as resources. Absent when no span names one.")
  scopes?: InstrumentationScope[];

  @doc("All spans in this trace, by start time")
  spans: Span[];

  @doc("True when no stored span of the trace is without a parent and the span named by root_span has a parent that has not arrived: the trace is still running or incomplete, so its duration and root_span cover only what arrived. Omitted otherwise.")
  @encodedName("application/json", "root_missing")
  rootMissing?: boolean;

  @doc("Count of parentless spans (parent_span_id absent) in this trace when more than one exists: multiple roots share one trace_id, so duration_ns (computed from the earliest start to the latest end across all stored spans in the trace) may span unrelated operations rather than one slow request. Omitted when 0 or 1.")
  @encodedName("application/json", "root_count")
  rootCount?: Count;
}
