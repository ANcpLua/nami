import "./types.tsp";
namespace Nami.Api.Contracts.Common;

@doc("Absolute RFC 3339 instant or a negative relative duration such as -15m, -2h, -7d or -30s.")
@minLength(1)
@maxLength(256)
scalar TimeSpec extends string;

@doc("Opaque, project-scoped identity of an immutable telemetry snapshot.")
@minLength(1)
@maxLength(256)
scalar SnapshotId extends string;

// Signal names shared by freshness and tool contracts; alias emits no separate type.
alias TelemetrySignal = "traces" | "metrics" | "logs";

@doc("Evidence completeness for the requested window. Unknown counts and an unobserved watermark remain null.")
model Freshness {
  @doc("Ingest is complete through this instant for every observed signal read, or null when none of the read signals have arrived yet.")
  watermark: Timestamp | null;

  @doc("True only when every signal read has been observed and the requested window ends at or before the watermark.")
  complete: boolean;

  @doc("Signals this tool reads that have never sent telemetry in scope (nothing arrived). Omitted when every read signal has been observed.")
  @encodedName("application/json", "unobserved_signals")
  @minItems(1)
  unobservedSignals?: TelemetrySignal[];

  @doc("Observed signals this tool reads whose watermark is still behind the end of the requested window. Omitted when no observed signal lags.")
  @encodedName("application/json", "lagging_signals")
  @minItems(1)
  laggingSignals?: TelemetrySignal[];

  @doc("Records examined, or null when unknown.")
  examined: Count | null;

  @doc("Matching records, or null when the read was cut short.")
  matched: Count | null;

  @doc("Items returned, or null when unknown.")
  returned: Count | null;

  @doc("True when a row limit, page limit or byte budget omitted matching items.")
  truncated: boolean;
}

@doc("Exact, case-sensitive key-value predicate matched against record or resource attributes.")
model AttributeFilter {
  @doc("Exact, case-sensitive attribute key, for example session.id, gen_ai.agent.name, or http.request.method.")
  @minLength(1)
  @maxLength(256)
  key: string;

  @doc("Exact, case-sensitive attribute value matched against the attribute's text form (plain text for strings, booleans and numbers; canonical JSON for arrays, maps and bytes).")
  @maxLength(4096)
  value: string;
}

@doc("Arguments shared by every read-only tool.")
model ToolReadInput {
  @doc("Only telemetry from the service with exactly this service.name (case-sensitive). sources_status lists the names; an unknown name is refused with the known ones.")
  @minLength(1)
  @maxLength(256)
  service?: string;

  @doc("Only telemetry carrying this session.id or gen_ai.conversation.id on the record or its resource (so sessions listed by sessions_search, including GenAI span sessions, pivot cleanly to traces, errors, logs and coverage). Combined with attributes when both are passed.")
  @encodedName("application/json", "session_id")
  sessionId?: SessionId;

  @doc("Only telemetry whose record or resource attributes match every key-value pair (exact, case-sensitive AND; at most 32 pairs). Spans, logs and metrics check record and resource attributes; changes_recent checks resource attributes; sources_status reports services and signals with matching telemetry.")
  @maxItems(32)
  attributes?: AttributeFilter[];

  @doc("Start of the window: a negative duration relative to now (-30s, -15m, -2h, -7d) or a past RFC 3339 time (2026-11-22T13:00:00Z). The window ends now (when the snapshot was taken). Default -60m. traces_get reads a trace whole whatever since says.")
  since?: TimeSpec = "-60m";

  @doc("Return only these members of each result row (of the trace for traces_get). Default: all members. Unknown fields are refused with the allowed field names.")
  @maxItems(128)
  fields?: string[];

  @doc("Size budget for one page, in UTF-8 bytes of JSON, 1024 to 262144, default 32768. Rows that do not fit move to the next page (see next_cursor). Raise it only when a single row or span does not fit.")
  @minValue(1024)
  @maxValue(262144)
  @encodedName("application/json", "max_bytes")
  maxBytes?: int32 = 32768;

  @doc("ID of the frozen view of the data an earlier answer returned. Pass it to get byte-identical answers across tools in one investigation. Expires 30 minutes after it was taken; then call without it. With cursor, snapshot_id is optional: the cursor carries its snapshot.")
  @encodedName("application/json", "snapshot_id")
  snapshotId?: SnapshotId;

  @doc("Opaque next_cursor from the preceding page; keep all other arguments unchanged.")
  cursor?: Cursor;
}

@doc("Evidence metadata returned with every successful tool result.")
model ToolResult {
  freshness: Freshness;

  @encodedName("application/json", "snapshot_id")
  snapshotId: SnapshotId;

  @encodedName("application/json", "next_cursor")
  nextCursor?: Cursor;
}
