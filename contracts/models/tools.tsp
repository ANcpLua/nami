import "../common/telemetry-query.tsp";
import "../otel/span.tsp";
import "./since-change.tsp";
using Nami.Api.Contracts.Common;
using TypeSpec.JsonSchema;
namespace Nami.Api.Contracts.Tools;

@summary("List telemetry sources")
@doc("Lists every service that has sent telemetry to nami and, for each of its three signals (traces, metrics, logs), whether it is active or silent. For the questions which services exist, and whether telemetry is missing because nothing was sent. A signal is active when something arrived at or after since (default: the last hour) and silent otherwise; a silent signal carries silent_for and, if it was ever seen, last_seen. Active says that something arrived, not that all went well: error_records of traces and of logs counts the records of the window that tell of an error, because the spans of a program can be clean while its logs are not. personal_numbers names the places where a program wrote numbers of people into its telemetry. With session_id or attributes, lists only services and signals with matching telemetry; without them, no service means that nothing has arrived at all. nami stores metrics but returns no metric values. Rows are ordered by service name.")
@jsonSchema
model SourcesStatusInput extends ToolReadInput {}
@doc("Recorded service and signal activity.")
@jsonSchema
model SourcesStatusResult extends ToolResult {
  services: ProjectedSourceStatus[];
}
@doc("A service's telemetry signals.")
model SourceStatus {
  service: string;
  signals: SignalStatus[];

  @doc("Where the traces and logs of the window held numbers of people that can be checked by calculation: an Austrian social security number, an IBAN or the number of a payment card. nami keeps none of them: each was replaced on arrival by a text such as [REDACTED:iban], and searching the logs for [REDACTED: shows the lines. The program that wrote them still does, and may write them elsewhere too. The 20 places with the most records, those first. Absent when there are none, and with session_id or attributes.")
  @encodedName("application/json", "personal_numbers")
  @minItems(1)
  @maxItems(20)
  personalNumbers?: PersonalNumbersFound[];
}
@doc("Numbers of people of one kind in one place.")
model PersonalNumbersFound {
  kind: "at_social_security_number" | "iban" | "payment_card";
  signal: "traces" | "logs";

  @doc("The key of the attribute, on the record, its resource or an event of the span; or log body, log event name, span name or span status message.")
  place: string;

  @doc("How many records had at least one there.")
  records: Count;
}
// Spread into both signal states; an alias of a model expression, so nothing is generated for it.
alias SignalStatusFields = {
  signal: TelemetrySignal;
};
model ActiveSignalStatus {
  ...SignalStatusFields;
  kind: "active";
  @encodedName("application/json", "last_seen") lastSeen: Timestamp;

  @doc("How many records of the window tell of an error: spans with status error or an exception event; log records at ERROR or FATAL, or with an exception unless at DEBUG or TRACE. One error can stand in several records and in both signals. Given in the list of services, for traces and logs; absent there when nothing that arrived touches the window by its own time, which says nothing about errors.")
  @encodedName("application/json", "error_records")
  errorRecords?: Count;
}
model SilentSignalStatus {
  ...SignalStatusFields;
  kind: "silent";
  @encodedName("application/json", "last_seen") lastSeen?: Timestamp;
  @encodedName("application/json", "silent_for") silentFor: IsoDuration;
}
@doc("The latest receipt time for one signal, or how long it has been silent.")
@discriminated(#{ envelope: "none", discriminatorPropertyName: "kind" })
union SignalStatus {
  active: ActiveSignalStatus,
  silent: SilentSignalStatus,
}

@summary("Group recent errors")
@doc("Groups the errors recorded in the window (since, default the last hour) by service, error type and operation, most frequent first, with first and last occurrence, a count and one example trace ID. Without service the answer covers every program that sends to this project, and service of a group names the one its errors come from. For the questions what fails, since when and how often, and whether a fix helped: with changed_at, the moment it took effect, since_change says of each group whether the error still comes (HOLDS), has stayed away long enough (GONE) or was not tried often enough to tell (UNCLEAR). An error is an exception the program recorded, on a span or in a log record, also one it caught and went on from. An exception logged at DEBUG or TRACE is no error. A failed span (status error) always counts: as the exception it failed with where one is recorded, otherwise by itself, beside whatever else was logged inside it. The same exception on a span and in the logs written inside it is one error; one that passes through several spans or services is one in each, so different groups can tell of the same failed request. No group means that no error was recorded, not that nothing failed: a line at ERROR or FATAL that carries no exception is in no group but counted in error_logs_without_exception, and freshness.examined says how many spans and log records of the window match the arguments, 0 when none arrived. Stack traces are not returned: where source is span_event, the exception event of the example trace holds one, and where it is log_event, the log record does. operation is the span name, or log when the log record has no span or its span has not arrived.")
@jsonSchema
model ErrorsRecentInput extends ToolReadInput {
  ...ChangedAtArgument;
}
@doc("Groups of errors from log records, span events and error-status spans.")
@jsonSchema
model ErrorsRecentResult extends ToolResult {
  @doc("How many log records of the window have severity ERROR or FATAL and carry no exception. They are in no group, so while there are any, an empty or short list of groups does not say that all went well.")
  @encodedName("application/json", "error_logs_without_exception")
  errorLogsWithoutException: Count;

  groups: ProjectedErrorGroup[];
}
@doc("A deduplicated error group and one correlated example when available.")
model ErrorGroup {
  @doc("The service.name of the program that recorded these errors, or unknown when it sent none.")
  service: string;

  @encodedName("application/json", "error_type") errorType: string;
  operation: string;
  @encodedName("application/json", "first_seen") firstSeen: Timestamp;
  @encodedName("application/json", "last_seen") lastSeen: Timestamp;

  @doc("How many errors. The same exception (class and message) on a span and in the logs written inside it is one error, or as many as the one place, a logger or the span, that recorded it most often: nami cannot tell n failures alike from one that was logged n times. Outside of a span every log record counts. An error that passes through several spans or services counts in the group of each.")
  count: Count;

  @doc("The highest severity of these errors: that of a log record that carried one, and at least ERROR for what a failed span (status error) failed with. WARN or INFO: the program recorded the exception, and no log record or failed span that matches the arguments calls it an error. Absent when nothing says how bad they are.")
  severity?: "INFO" | "WARN" | "ERROR" | "FATAL";

  @encodedName("application/json", "example_trace_id") exampleTraceId?: TraceId;

  @doc("Where the errors were recorded, the first that applies to any of them: log_event, a log record that carries an exception; span_event, an exception event on a span; span_status, a failed span (status error) with no exception on it and none that explains it in the logs of the window.")
  source: "log_event" | "span_event" | "span_status";

  @doc("Whether this error still comes after the change at changed_at. Absent without that argument.")
  @encodedName("application/json", "since_change")
  sinceChange?: SinceChange;
}

@summary("Read one trace")
@doc("Returns one trace by its 32-character lowercase hex trace ID: its root span, duration, services, error flag and every span with attributes, events (including exception events) and links. Spans that have stored child spans carry self_time_ns: time within the span not covered by any direct child span across the full trace before pagination. For the question what happened inside one request, once its trace ID is known. What spans have in common stands once: resource_id and scope_id of a span name its entry in resources (the service instance that sent it) and in scopes (the library that recorded it), and an attribute that every span of a resource carries with the same value stands in attributes_on_every_span of that resource, not on the spans. convention_status lists the attribute keys that are deprecated, removed, unknown or still in development; a key that is not listed is stable. The trace is read whole whatever since says, up to the snapshot; with service, session_id or attributes, it is found only when one of its spans matches them. Spans are ordered by start time and paged: next_cursor is present while more follow. fields without spans, for example [\"trace_id\",\"root_span\",\"span_count\",\"duration_ns\",\"has_error\"], keeps the answer small. A span too large for a page of its own is returned shortened, and so are the entries it points to: each cut value names its size, and omitted counts the entries left out.")
@jsonSchema
model TracesGetInput extends ToolReadInput {
  @encodedName("application/json", "trace_id") traceId: TraceId;
}
@doc("A projected trace. An omitted field was not requested; it is not a fabricated value.")
model ProjectedTrace {
  ...OptionalProperties<Nami.Api.Contracts.OTel.Traces.Trace>;
}
@doc("The requested trace and evidence completeness.")
@jsonSchema
model TracesGetResult extends ToolResult {
  trace: ProjectedTrace;
}

@summary("Rank the slowest traces")
@doc("Ranks the traces that started in the window (since, default the last hour) by duration, longest first, and returns up to limit of them (default 10, at most 100) with trace ID, root operation, duration in milliseconds, start time and status (error if any span failed). For questions about latency and slow requests, and why one is slow: repeated_call names the call to a database, a service or a queue that a trace made ten times or more, how often, and how much of its duration that took. service keeps any trace that contains at least one span from that service. operation keeps only traces whose root span has exactly this name (case-sensitive).")
@jsonSchema
model TracesSlowestInput extends ToolReadInput {
  @doc("Exact, case-sensitive name of the trace's root span, for example GET /orders/{id}. Omit for all operations.")
  @minLength(1)
  @maxLength(1024)
  operation?: string;

  @doc("How many of the slowest traces to return, 1 to 100; default 10. freshness.matched still counts every matching trace, and truncated is true when the limit left some out.")
  @minValue(1)
  @maxValue(100)
  limit?: int32 = 10;
}
@doc("Traces ranked by descending duration.")
@jsonSchema
model TracesSlowestResult extends ToolResult {
  traces: ProjectedSlowTrace[];
}
@doc("One trace in a duration ranking.")
model SlowTrace {
  @encodedName("application/json", "trace_id") traceId: TraceId;
  operation: string;
  @encodedName("application/json", "duration_ms") durationMs: DurationMs;
  @encodedName("application/json", "started_at") startedAt: Timestamp;

  @doc("error when any span of the trace has status error, otherwise ok when any has status ok, otherwise unset.")
  status: "unset" | "ok" | "error";

  @doc("True when no stored span of the trace is without a parent and the span that names the trace has a parent that has not arrived: the trace is still running or incomplete, so operation and duration_ms cover only what arrived. Omitted otherwise.")
  @encodedName("application/json", "root_missing")
  rootMissing?: boolean;

  @doc("Count of parentless spans (parent_span_id absent) in this trace when more than one exists: multiple roots share one trace_id, so duration_ms (computed from the earliest start to the latest end across all stored spans in the trace) may span unrelated operations rather than one slow request. Omitted when 0 or 1.")
  @encodedName("application/json", "root_count")
  rootCount?: Count;

  @doc("The call this trace made over and over, as a loop does that asks the database once for every row. Absent when it made none ten times. Of several, the one that took the most of its time.")
  @encodedName("application/json", "repeated_call")
  repeatedCall?: RepeatedCall;
}

@doc("Calls of one trace that are alike: the same program, span name and server, and the same target once the values in it are left out.")
model RepeatedCall {
  @doc("The service.name of the program that made the calls, or unknown when it sent none.")
  service: string;

  @doc("The name of the spans (kind CLIENT or PRODUCER).")
  operation: string;

  @doc("server.address of the calls, and server.port behind a colon when they have one. Absent when they have no address.")
  server?: string;

  @doc("What they asked for: the statement (db.query.text), else the template of the URL (url.template), else the path of the URL (url.full). Values are left out, so calls that differ only in them are alike: numbers, ids, parameters, texts in single quotes and lists of them in a statement are ?, a part of a path that has a digit in it is *, unless it is a version such as v2. Cut after 512 characters. Absent when the spans have none of the three.")
  @maxLength(512)
  target?: string;

  @doc("How often the trace made the call. A span inside another that asks the same is one call, recorded by two libraries.")
  count: Count;

  @doc("How many of them failed (status error). Many of them mean that the program tried again and again, which is another fault than a loop over rows. Absent when none did.")
  failed?: Count;

  @doc("For how long at least one of these calls was running; calls at the same time count once. The rest of duration_ms went elsewhere.")
  @encodedName("application/json", "covered_ms")
  coveredMs: DurationMs;
}

@summary("Search logs")
@doc("Finds log records, newest first, in the window (since, default the last hour). query is literal, case-sensitive text (not a regular expression, no wildcards) that stands in the body of a record or in the exception it carries: its type, message or stack trace. min_severity leaves the less severe records out. For finding a message by a distinctive part of its text, such as an error code or an exception class name, and for reading every line at ERROR. Other attributes and the service name are not searched; service, session_id and attributes narrow the records. Each record has its timestamp, severity, body, service and, when the log was written inside a span, trace_id and span_id; one that carries an exception has exception_type and exception_message, and exception_stacktrace when fields names it; structured log attributes are returned when fields names attributes.")
@jsonSchema
model LogsSearchInput extends ToolReadInput {
  @doc("Literal, case-sensitive text to find, 1 to 4096 characters, for example OutOfMemoryException or order 4711. Default: every record the other arguments leave.")
  @minLength(1)
  @maxLength(4096)
  query?: string;

  @doc("Only records of this severity and above: by the severity number or, where the program sent only a text such as Warning, by that text. Records whose severity is missing or unknown are left out. Default: all.")
  @encodedName("application/json", "min_severity")
  minSeverity?: "TRACE" | "DEBUG" | "INFO" | "WARN" | "ERROR" | "FATAL";
}
@doc("Log records that match the arguments.")
@jsonSchema
model LogsSearchResult extends ToolResult {
  records: ProjectedLogHit[];
}
@doc("How many entries of a log record's attributes a page leaves out. The first entries stay.")
model LogHitOmission {
  attributes?: Count;
}
@doc("A matching log with optional trace correlation.")
model LogHit {
  timestamp: Timestamp;

  @doc("The severity text as the program sent it, or, without one, the name of the severity number; UNSPECIFIED when it sent neither.")
  severity: string;

  body: string;

  @doc("The class of the exception this record carries, as the program sent it; without one, its error.type, or the word exception. Groups of errors are named by it. Absent when the record carries no exception.")
  @encodedName("application/json", "exception_type")
  exceptionType?: string;

  @doc("The message of that exception.")
  @encodedName("application/json", "exception_message")
  exceptionMessage?: string;

  @doc("The stack trace of that exception. It is long, so it comes only when fields names it.")
  @encodedName("application/json", "exception_stacktrace")
  exceptionStacktrace?: string;

  @doc("Structured attributes of this log record by key, as stored. They can be large, so they come only when fields names attributes, and are absent when the record has none.")
  attributes?: Record<AttributeValue>;

  @doc("How many entries this page leaves out of attributes to fit max_bytes. A larger max_bytes returns more of them, up to its maximum. Absent when nothing is left out.")
  omitted?: LogHitOmission;

  @encodedName("application/json", "trace_id") traceId?: TraceId;
  @encodedName("application/json", "span_id") spanId?: SpanId;
  service: string;
}

@summary("List recent deploys and version changes")
@doc("Lists the deploy-like changes nami saw in the resource attributes services send, newest first, in the window (since, default the last hour): a new commit (vcs.ref.head.revision), a new service.version, a new deployment.environment.name, or a changed cicd.* attribute. For the question whether something changed shortly before errors or latency began. It reads only what the services reported, not a deployment system. from is absent when this is the first value nami saw for that service, which is not necessarily a deploy. Values seen at most 15 minutes apart count as instances running side by side, as in a rolling upgrade, and taking turns is no change; a switch back to an earlier value is listed once the other value has been unseen for more than 15 minutes, dated when it happened, so a later call can list a change an earlier call did not.")
@jsonSchema
model ChangesRecentInput extends ToolReadInput {}
@doc("Observed revision, version, environment and pipeline changes.")
@jsonSchema
model ChangesRecentResult extends ToolResult {
  changes: ProjectedChange[];
}
@doc("A resource attribute transition observed on ingestion.")
model Change {
  @encodedName("application/json", "observed_at") observedAt: Timestamp;
  service: string;

  @doc("The resource attribute that changed, named in source_key: revision is vcs.ref.head.revision, version is service.version, environment is deployment.environment.name, pipeline is any cicd.* attribute.")
  kind: "revision" | "version" | "environment" | "pipeline";

  from?: string;
  to: string;
  @encodedName("application/json", "source_key") sourceKey: string;
}

@doc("An exact, case-sensitive attribute key, metric name, span type or event name.")
@minLength(1)
@maxLength(256)
scalar ConventionText extends string;

@doc("A calendar day in UTC.")
@pattern("^[0-9]{4}-[0-9]{2}-[0-9]{2}$")
scalar CalendarDay extends string;

@summary("Check OpenTelemetry names")
@doc("Checks OpenTelemetry attribute keys, metric names, span types and event names against the semantic conventions, which rename and remove names between releases. For writing, reading or correcting instrumentation. With names, says for each one whether it is current, deprecated, removed or unknown, which valid name replaces it (replaced_by), the release that changed it and its definition. Without names, lists the deprecated and removed attribute keys and metric names the services of this project sent in the window (since, default the last hour), with service and count. specifications states how old the conventions behind the answer are: superseded means a newer release exists, check_upstream means the state is so old that one has to be expected, and changes_url shows every change since. unknown means this state does not define the name: it is custom, misspelled or newer.")
@jsonSchema
model ConventionsCheckInput extends ToolReadInput {
  @doc("Names to look up, 1 to 64, for example [\"gen_ai.system\", \"http.server.duration\"]. Omit to check what the services sent.")
  @minItems(1)
  @maxItems(64)
  names?: ConventionText[];
}
@doc("Names judged by the conventions nami carries, and how old those are.")
@jsonSchema
model ConventionsCheckResult extends ToolResult {
  specifications: SpecificationState[];

  @doc("How many distinct names were judged: without names, the attribute keys and metric names the services sent in the window; with names, the distinct names asked for.")
  @encodedName("application/json", "checked_count")
  checkedCount?: Count;

  names: ProjectedCheckedName[];
}
@doc("One set of conventions at the state this nami was built with.")
model SpecificationState {
  @doc("core: OpenTelemetry semantic conventions. genai: the GenAI conventions, with agents, tools and MCP.")
  specification: "core" | "genai";

  version: string;

  @doc("The day of the pinned commit, which changes_url names. Nothing later is in the answer.")
  @encodedName("application/json", "as_of")
  asOf: CalendarDay;

  @encodedName("application/json", "age_days")
  @minValue(0)
  ageDays: int32;

  @doc("superseded: newer_version exists. check_upstream: no newer release was known when this nami was built, but the state is older than these conventions usually stay unchanged. current: neither.")
  status: "current" | "check_upstream" | "superseded";

  @encodedName("application/json", "newer_version")
  newerVersion?: string;

  @encodedName("application/json", "newer_since")
  newerSince?: CalendarDay;

  @doc("Shows every upstream change since this state: a compare from the pinned commit, abbreviated to 12 hex digits, to main.")
  @encodedName("application/json", "changes_url")
  changesUrl: string;
}
@doc("What a name means in that state. A name can have one row for each kind.")
model CheckedName {
  name: string;
  kind?: "attribute" | "metric" | "span" | "event";
  status: "current" | "deprecated" | "removed" | "unknown";

  @doc("The valid name to use instead. Absent when the conventions declare none or more than one; note then says what they do say.")
  @encodedName("application/json", "replaced_by")
  replacedBy?: string;

  @doc("The core release that renamed it, or the day of the GenAI state that no longer had it.")
  @encodedName("application/json", "changed_in")
  changedIn?: string;

  @doc("The conventions' own words about the change.")
  note?: string;

  @doc("Of a current name: stable names do not change any more, all others still may.")
  stability?: "stable" | "development" | "alpha" | "beta" | "release_candidate";

  specification?: "core" | "genai" | "nami";
  brief?: string;

  @doc("Value type of an attribute; enum lists its members in values.")
  type?: string;

  values?: string[];

  @doc("The services of this project that sent the name in the window. Absent when none did.")
  @encodedName("application/json", "sent_by")
  sentBy?: NameUse[];

  @doc("How many entries of sent_by this page leaves out to fit max_bytes. Absent when none.")
  @encodedName("application/json", "sent_by_omitted")
  sentByOmitted?: Count;
}
@doc("How often one service sent a name in one signal.")
model NameUse {
  service: string;
  signal: TelemetrySignal;

  @doc("Spans, log records or metric series that carried it.")
  count: Count;

  @encodedName("application/json", "last_seen") lastSeen: Timestamp;
}

@summary("Check instrumentation coverage")
@doc("Reports one service's instrumentation coverage as observed over OTLP in the window (since, default the last hour): per-signal activity (traces, metrics, logs), observed telemetry SDKs, distinct instrumentation scopes with counts, metric instrument counts and sample names, what the service's own build reported about its coverage (build_diagnostics), and coverage_limits naming silent signals, ingestion lag and what the build report does not cover. For the question whether an expected library or signal is missing because it is not instrumented. service is required (exact, case-sensitive service.name). signal and scope_prefix narrow the scopes; session_id and attributes filter the records. Scopes are ordered by signal (traces, metrics, logs), then record_count descending, and paged: next_cursor is present while more follow.")
@jsonSchema
model InstrumentationStatusInput {
  ...OmitProperties<ToolReadInput, "service">;

  @doc("Exact, case-sensitive service.name to inspect. An unknown name is refused, with the known names when there are at most 20.")
  @minLength(1)
  @maxLength(256)
  service: string;

  @doc("Restrict coverage.signals, coverage.scopes, coverage.resource_sdks, signal coverage_limits, and freshness to one signal.")
  signal?: TelemetrySignal;

  @doc("Exact, case-sensitive literal prefix filter on scope_name (no wildcards; unnamed scopes do not match). Narrows coverage.scopes and coverage.scope_count without altering coverage.signals, coverage.resource_sdks, or freshness.examined.")
  @minLength(1)
  @maxLength(256)
  @encodedName("application/json", "scope_prefix")
  scopePrefix?: string;
}

@doc("Observed OTLP instrumentation coverage for one service and evidence completeness.")
@jsonSchema
model InstrumentationStatusResult extends ToolResult {
  coverage: ProjectedServiceCoverage;
}

@doc("Observed OTLP instrumentation coverage for one service in the requested window.")
model ServiceCoverage {
  service: string;

  @doc("Total distinct matching scopes before max_bytes pagination.")
  @encodedName("application/json", "scope_count")
  scopeCount: Count;

  @doc("Per-signal activity for the queried signals, in the same states as in the list of services on the same snapshot.")
  signals: SignalStatus[];

  @doc("Distinct non-empty telemetry SDK and service.version tuples observed for the service, sorted ordinally (nulls last) and capped at 16 entries.")
  @encodedName("application/json", "resource_sdks")
  @maxItems(16)
  resourceSdks: ObservedSdk[];

  @doc("True when more than 16 distinct non-empty SDK tuples exist for the service; omitted otherwise.")
  @encodedName("application/json", "resource_sdks_truncated")
  resourceSdksTruncated?: boolean;

  @doc("Distinct observed instrumentation scopes ordered by signal (traces, metrics, logs), record_count descending, then scope_name, scope_version, and scope_schema_url ascending (nulls last).")
  scopes: ObservedScope[];

  @doc("What the service's own build reported about nami's coverage (diagnostics of Nami.Instrumentation, for the application itself NAMI001, NAMI002 and NAMI005), as carried by the service's latest resource before the snapshot; omitted when that resource carries no build report, and coverage_limits then holds build_diagnostics_unavailable. Where the report leaves projects out, coverage_limits holds build_projects_unchecked.")
  @encodedName("application/json", "build_diagnostics")
  buildDiagnostics?: BuildDiagnostics;

  @doc("Machine-readable disclosures of silent signals, ingestion lag, clock-skewed window mismatches, and build-time diagnostics unavailable over OTLP.")
  @encodedName("application/json", "coverage_limits")
  coverageLimits: CoverageLimit[];
}

@doc("The build report a service sent on its resource: the resource attributes nami.build.*, which Nami.Instrumentation reads from the compiler's error logs of the application project and the projects it references. NuGet packages, prebuilt assemblies and projects of the solution the application does not reference are not in it.")
model BuildDiagnostics {
  @doc("When nami received the resource that carried the report: the service's latest resource observation before the snapshot.")
  @encodedName("application/json", "observed_at")
  observedAt: Timestamp;

  @doc("telemetry.distro.version of that resource: the Nami.Instrumentation version the service was built with, when it says so.")
  @encodedName("application/json", "instrumentation_version")
  instrumentationVersion?: string;

  @doc("How many diagnostics the build reported in the checked projects, suppressed ones left out; 0 means it reported none there. Can exceed the number of entries in diagnostics.")
  count: Count;

  @doc("The first diagnostics as the compiler reported them, the application's own first, then by project and location (those without a location first); at most 10.")
  @maxItems(10)
  diagnostics: BuildDiagnostic[];

  @doc("How many projects the build spoke of: the application project and every project it references, also through another one. Omitted when the report does not say.")
  @encodedName("application/json", "project_count")
  projectCount?: Count;

  @doc("The application project first, then the projects nothing is known about, those with diagnostics and the clean ones; at most 20. Omitted when the report does not say which projects it covers.")
  @maxItems(20)
  projects?: BuildProject[];
}

@doc("One diagnostic of nami's instrumentation analyzer in the service's build.")
model BuildDiagnostic {
  @doc("The diagnostic id, such as NAMI002.")
  id: string;

  @doc("The project it was reported in, as named in projects; omitted when the report does not say.")
  project?: string;

  @doc("Where the compiler reported it, as file(line,column) with the file relative to the directory of its project; omitted for a diagnostic without a location, such as NAMI001.")
  location?: string;

  @doc("warning, error or info, as the compiler reported it.")
  level: string;

  @doc("The compiler's message, at most 512 characters together with its location, level, id and project.")
  message: string;
}

@doc("One project of a service's build, and whether nami's instrumentation analyzer looked at it.")
model BuildProject {
  @doc("The project's file name without its extension.")
  name: string;

  @doc("Whether the build left proof that nami's analyzer ran in the compile that made this project's assembly. false: nothing is known about its instrumentation gaps, which is not the same as none.")
  checked: boolean;

  @doc("How many diagnostics the build reported in this project; omitted when it was not checked. NAMI005 is looked for in executables only, so a library's 0 says nothing about loggers the library builds itself.")
  count?: Count;
}

@doc("One distinct telemetry SDK and service.version tuple observed in resource attributes.")
model ObservedSdk {
  @encodedName("application/json", "telemetry_sdk_name")
  telemetrySdkName?: string;

  @encodedName("application/json", "telemetry_sdk_version")
  telemetrySdkVersion?: string;

  @encodedName("application/json", "telemetry_sdk_language")
  telemetrySdkLanguage?: string;

  @encodedName("application/json", "service_version")
  serviceVersion?: string;
}

@doc("One distinct instrumentation scope observed in a signal within the requested window.")
model ObservedScope {
  signal: TelemetrySignal;

  @encodedName("application/json", "scope_name")
  scopeName?: string;

  @encodedName("application/json", "scope_version")
  scopeVersion?: string;

  @encodedName("application/json", "scope_schema_url")
  scopeSchemaUrl?: string;

  @doc("Spans, active metric series, or log records observed for this scope in the window.")
  @encodedName("application/json", "record_count")
  recordCount: Count;

  @doc("Distinct metric instruments observed for this scope; present only on metrics rows.")
  @encodedName("application/json", "instrument_count")
  instrumentCount?: Count;

  @encodedName("application/json", "last_seen")
  lastSeen: Timestamp;

  @doc("Up to 3 most frequent non-empty span names, metric names, or log event names in the window; omitted when none exist.")
  @encodedName("application/json", "sample_names")
  @minItems(1)
  @maxItems(3)
  sampleNames?: string[];
}

@doc("Machine-readable reason why observed OTLP coverage is incomplete or stops short of build-time diagnostics.")
enum CoverageLimitKind {
  signalNeverSeen: "signal_never_seen",
  signalSilentInWindow: "signal_silent_in_window",
  signalNoMatchingEventsInWindow: "signal_no_matching_events_in_window",
  signalFilteredEmpty: "signal_filtered_empty",
  signalWatermarkBehind: "signal_watermark_behind",
  signalActiveNoWindowRecords: "signal_active_no_window_records",
  buildDiagnosticsUnavailable: "build_diagnostics_unavailable",
  buildProjectsUnchecked: "build_projects_unchecked",
}

@doc("One machine-readable disclosure of why observed OTLP coverage is incomplete or stops short of build-time diagnostics.")
model CoverageLimit {
  kind: CoverageLimitKind;
  signal?: TelemetrySignal;
  message: string;
}

@doc("A field projection of SourceStatus; omitted members were not requested.")
model ProjectedSourceStatus {
  ...OptionalProperties<SourceStatus>;
}

@doc("A field projection of ErrorGroup; omitted members were not requested.")
model ProjectedErrorGroup {
  ...OptionalProperties<ErrorGroup>;
}

@doc("A field projection of SlowTrace; omitted members were not requested.")
model ProjectedSlowTrace {
  ...OptionalProperties<SlowTrace>;
}

@doc("A field projection of LogHit; omitted members were not requested.")
model ProjectedLogHit {
  ...OptionalProperties<LogHit>;
}

@doc("A field projection of Change; omitted members were not requested.")
model ProjectedChange {
  ...OptionalProperties<Change>;
}

@doc("A field projection of CheckedName; omitted members were not requested.")
model ProjectedCheckedName {
  ...OptionalProperties<CheckedName>;
}

@doc("A field projection of ServiceCoverage; omitted members were not requested.")
model ProjectedServiceCoverage {
  ...OptionalProperties<ServiceCoverage>;
}
