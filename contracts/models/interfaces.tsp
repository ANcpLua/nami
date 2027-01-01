import "../common/telemetry-query.tsp";
import "./since-change.tsp";
using Nami.Api.Contracts.Common;
namespace Nami.Api.Contracts.Tools;

@summary("Check calls and jobs")
@doc("Lists the interfaces of the observed programs: the calls each program makes or answers over HTTP, gRPC, a database or a queue, and the jobs it starts itself. For the questions which interface is broken right now, since when, with which error, and on which side the failure was recorded. One row is what one program recorded of one interface, so a call between two programs that both send telemetry has a row for each side. The most urgent state comes first: failing (the last operations failed, and none has succeeded since failing_since), silent (it came regularly, and now nothing comes), slow (against its own past), some_failed, no_failure_seen, nothing_in_window. recent counts the operations of the window (since, default the last hour); it reaches further back to where the present failure began, or to the last operation when the window holds none. earlier counts everything older that nami keeps. With changed_at, the moment a fix took effect, since_change says whether an interface still fails. An operation failed when its span has status error or when a log record at ERROR or FATAL was written inside that span. The conventions of OpenTelemetry say by which attributes the interfaces are told apart. This is what programs sent and no more: no_failure_seen is no proof of health, silent is no proof of a fault, a program that samples sends only a part of its operations, and no row names a cause.")
model InterfacesStatusInput extends ToolReadInput {
  @doc("Texts to look for, 1 to 64, in the service, operation, attributes and other_side of the interfaces, ignoring case: the host name of a partner from a configuration, a route, the name of a job. The answer then has only the interfaces that hold one of them; seen_elsewhere and never_seen account for the texts that none holds. Default: every interface.")
  @minItems(1)
  @maxItems(64)
  names?: InterfaceText[];

  @doc("Attribute keys, 1 to 4, of the span or its resource whose values tell interfaces further apart, for example deployment.environment.name, url.path, or quartz.job.name where a scheduler gives all of its jobs one span name. The values stand in attributes. Default: none.")
  @minItems(1)
  @maxItems(4)
  @encodedName("application/json", "split_by")
  splitBy?: SplitKey[];

  ...ChangedAtArgument;
}
@doc("A text of an interface.")
@minLength(1)
@maxLength(256)
scalar InterfaceText extends string;

@doc("An exact, case-sensitive attribute key: printable ASCII without quotation marks and backslashes.")
@minLength(1)
@maxLength(256)
@pattern("^[ !#-\\[\\]-~]+$")
scalar SplitKey extends string;

@doc("The interfaces, the most urgent first, and what nothing is known about.")
model InterfacesStatusResult extends ToolResult {
  @doc("Start of the oldest span nami keeps of the service, or of all services when none was asked for: nothing can be said about the time before. null when it keeps none.")
  @encodedName("application/json", "kept_since")
  keptSince: Timestamp | null;

  @doc("The texts of names that no span nami keeps holds, neither in its name nor in its attributes or resource: nothing of it has arrived as a span since kept_since, which is not the same as that nothing happened. Log records are not searched. Absent without names.")
  @encodedName("application/json", "never_seen")
  neverSeen?: string[];

  @doc("The texts of names by which no interface is told apart although spans hold them, with the attribute keys that do: split_by with such a key makes an interface of each of its values. Absent when there are none.")
  @encodedName("application/json", "seen_elsewhere")
  @minItems(1)
  seenElsewhere?: InterfaceTextElsewhere[];

  interfaces: ProjectedInterfaceStatus[];
}

@doc("A text that stands in spans but not in what names an interface.")
model InterfaceTextElsewhere {
  name: string;

  @doc("The keys of the span or its resource whose values hold the text, the most frequent first, at most 5; span.name stands for the name of the span, which split_by does not take.")
  @maxItems(5)
  keys: string[];
}

@doc("What one program recorded of one interface.")
model InterfaceStatus {
  @doc("The service.name of the program that recorded these operations, or unknown when it sent none.")
  service: string;

  @doc("On which side of the interface that program stands. caller: it makes the call or sends the message (span kind CLIENT or PRODUCER). called: it answers the call or handles the message (SERVER or CONSUMER). own_work: it started the work itself (a span of kind INTERNAL without a parent), as a scheduled job does, and also an app that somebody opens; telemetry does not say which.")
  side: "caller" | "called" | "own_work";

  @doc("Span name of the latest operation.")
  operation: string;

  @doc("What tells this interface from the others of the program, by the attribute keys of the OpenTelemetry conventions, older keys under their present name, and the values of split_by. Each value is the text an attribute filter takes. server.address and server.port name the other side of a caller. Absent when the operation alone names the interface.")
  attributes?: Record<string>;

  state: InterfaceState;

  @doc("Start of the first of the failures since the last success, or since kept_since when none succeeded. Absent when the latest operation did not fail.")
  @encodedName("application/json", "failing_since")
  failingSince?: Timestamp;

  @doc("How many operations have failed since then, with no success in between. Absent when the latest operation did not fail.")
  @encodedName("application/json", "failures_in_a_row")
  failuresInARow?: Count;

  @doc("Start of the latest operation that did not fail. Absent when nami keeps none.")
  @encodedName("application/json", "last_success")
  lastSuccess?: Timestamp;

  @doc("Start of the latest operation that failed. Absent when nami keeps none.")
  @encodedName("application/json", "last_failure")
  lastFailure?: Timestamp;

  @doc("What the latest failure was. Absent when nami keeps none.")
  error?: InterfaceError;

  @doc("Why the silence of the interface is unusual. Absent when it is not, or when nami has seen too little to say.")
  silence?: InterfaceSilence;

  recent: InterfaceOperations;

  @doc("The same for the operations before recent, from the first one nami keeps. Absent when it keeps none.")
  earlier?: InterfaceOperations;

  @doc("What the programs at the other end recorded of the recent operations, at most the 5 with the most operations, told by the trace that both sides share. Absent when nami keeps no span of another end: it sends no telemetry here, does not pass the trace on, or was never reached.")
  @encodedName("application/json", "other_side")
  @maxItems(5)
  otherSide?: InterfaceOtherSide[];

  @doc("Attribute keys, at most 5, by which the operations of own work differ while each value comes again: several jobs may stand behind one span name, and split_by with such a key makes a row of each. Absent when there are none, and for calls.")
  @encodedName("application/json", "varies_by")
  @maxItems(5)
  variesBy?: string[];

  @doc("Whether the interface still fails after the change at changed_at. Absent without that argument, and when no operation failed on either side of it: there was nothing to mend. An interface can be several paths of one server: split_by with url.template or url.full tells them apart.")
  @encodedName("application/json", "since_change")
  sinceChange?: SinceChange;

  @doc("Trace of the latest failure in the states failing and some_failed, otherwise of the latest operation.")
  @encodedName("application/json", "example_trace_id")
  exampleTraceId: TraceId;
}

@doc("The first that holds. failing: the latest operation failed, and either no operation of the window succeeded or the last three or more failed in a row. silent: silence says why. slow: of the operations that did not fail, three quarters of the recent ones took longer than three quarters of those before (longer than all of them when fewer than three are recent), and the median at least twice as long and a millisecond longer; five or more have to be known from before. some_failed: operations of the window failed and others did not. no_failure_seen: none of the window failed. nothing_in_window: none started in the window, the last one did not fail, and nothing says that this is unusual.")
enum InterfaceState {
  failing,
  silent,
  slow,
  someFailed: "some_failed",
  noFailureSeen: "no_failure_seen",
  nothingInWindow: "nothing_in_window",
}

@doc("Operations of an interface over a stretch of time.")
model InterfaceOperations {
  @doc("Start of the stretch. recent: the start of the window, or the start of the operation before it that recent reaches back to. earlier: the first operation nami keeps; that stretch ends where recent begins.")
  since: Timestamp;

  operations: Count;

  @doc("How many of them failed.")
  failed: Count;

  @doc("How long those took that did not fail. Absent when all failed.")
  @encodedName("application/json", "duration_ms")
  durationMs?: InterfaceDurations;
}

@doc("Durations in milliseconds: a quarter took p25 or less, half the median or less, three quarters p75 or less, the longest max.")
model InterfaceDurations {
  p25: DurationMs;
  median: DurationMs;
  p75: DurationMs;
  max: DurationMs;
}

@doc("The latest failure of an interface, as this side recorded it. It says what the program saw, not whose fault it was.")
model InterfaceError {
  @doc("error.type of the span; without it the class of the exception on the span or in the log record; without both the word error.")
  type: string;

  @doc("The message of the exception, the status message of the span or the text of the log record. Absent when there is none.")
  message?: string;

  @doc("The HTTP, gRPC or database status code on the span. For a caller it shows that the other side answered; without one no answer was recorded.")
  @encodedName("application/json", "response_status_code")
  responseStatusCode?: string;

  @doc("span: the span has status error. log: only a log record inside the span tells of the failure, and the span itself does not.")
  @encodedName("application/json", "recorded_in")
  recordedIn: "span" | "log";
}

@doc("A pause that is longer than usual for an interface, and what it was compared with. It takes three pauses of similar length over a day or more, or operations in at least three different hours of the same stretch of time a week before, counted from the end of its last operation.")
model InterfaceSilence {
  @doc("How long ago the latest operation ended.")
  @encodedName("application/json", "silent_for")
  silentFor: IsoDuration;

  @doc("The longest time between the starts of two operations before that. Absent when nami keeps fewer than two.")
  @encodedName("application/json", "longest_pause_before")
  longestPauseBefore?: IsoDuration;

  @doc("How many operations started in the same stretch of time seven days earlier.")
  @encodedName("application/json", "operations_a_week_before")
  operationsAWeekBefore: Count;

  @doc("When nami last received anything from this service. When that is no later than the latest operation, the whole service is quiet: whether it stands still or only its telemetry does not arrive, nami cannot tell.")
  @encodedName("application/json", "service_last_seen")
  serviceLastSeen?: Timestamp;
}

@doc("What one program at the other end of an interface recorded of its recent operations.")
model InterfaceOtherSide {
  service: string;

  @doc("How many of the recent operations it recorded as well. 0: it recorded earlier ones, and none of the recent ones.")
  recorded: Count;

  @doc("How many of these failed there: what this program at the other end recorded.")
  @encodedName("application/json", "failed_there")
  failedThere: Count;

  @doc("How many of these failed here: what the program of this row recorded.")
  @encodedName("application/json", "failed_here")
  failedHere: Count;

  @doc("The median duration it recorded for them. Absent when there are none.")
  @encodedName("application/json", "median_ms")
  medianMs?: DurationMs;
}

@doc("A field projection of InterfaceStatus; omitted members were not requested.")
model ProjectedInterfaceStatus {
  ...OptionalProperties<InterfaceStatus>;
}
