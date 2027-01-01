import "../common/telemetry-query.tsp";
using Nami.Api.Contracts.Common;
namespace Nami.Api.Contracts.Tools;

// The argument of errors_recent and interfaces_status; an alias of a model expression, so nothing is generated for it.
alias ChangedAtArgument = {
  @doc("When a change took effect that was to mend something, the restart or deploy, in the form since takes. It has to lie after since and not ahead of now. since_change then says of each row whether what failed between since and that moment still fails. Operations are told apart by their start. When the moment is only roughly known, name one that is surely after the change: too late costs a few operations, too early counts failures of the old program as new ones. Keep what a restart changes, such as service.version or service.instance.id, out of attributes and split_by: it parts the two sides, and nothing is left to compare. Default: no comparison.")
  @encodedName("application/json", "changed_at")
  changedAt?: TimeSpec;
};

@doc("Whether what failed before a change still fails after it, from what ran on both sides of changed_at.")
model SinceChange {
  @doc("HOLDS: it failed again after changed_at, also when it had not failed before (before.failed is 0). When last_seen or last_failure lies close behind changed_at, ask again with a later moment before you say so: the old program may have been still at work. GONE: it has not, and it ran so often since that it would have failed again with a probability of 95 percent, had nothing changed. Why it stayed away nami does not know: a change that only swallows the error, or no longer records it, looks the same. UNCLEAR: it has not failed, and too little ran to tell; unclear_because says what is missing.")
  verdict: "HOLDS" | "GONE" | "UNCLEAR";

  @doc("Only with UNCLEAR. not_run: the operation has not run since the change, so nothing was tried. failed_otherwise: it ran and failed with another error each time, so it may never have come to the place of this one. too_few: it ran fewer times than operations_needed. too_early: it ran often enough, but too_recent of these runs began more recently than the longest failure before took, so a failure of them would not have ended yet: ask again later. no_operation: the error was logged outside of a span, so nami cannot count what ran without it.")
  @encodedName("application/json", "unclear_because")
  unclearBecause?:
    | "not_run"
    | "failed_otherwise"
    | "too_few"
    | "too_early"
    | "no_operation";

  @doc("From since to the change, or from the first of three or more failures in a row right before it, when it had begun to fail each time. What failed with another error is left out.")
  before: OperationsAroundChange;

  @doc("From the change to the end of the window. What failed with another error is in operations and named in failed_otherwise.")
  after: OperationsAroundChange;

  @doc("How many operations that do not fail nami asks for after the change before it says GONE: the rarer the failure was before, the more. Absent with HOLDS and with no_operation.")
  @encodedName("application/json", "operations_needed")
  operationsNeeded?: Count;

  @doc("Only with too_early.")
  @encodedName("application/json", "too_recent")
  tooRecent?: Count;

  @doc("Which call the verdict and its numbers are about, when the errors of a group came from several: server, port and path or statement, ids and values left out. It is the one that speaks most against GONE, because a call that works proves nothing about another. Absent when there is only one.")
  @maxLength(1024)
  call?: string;
}

@doc("What ran on one side of a change.")
model OperationsAroundChange {
  since: Timestamp;

  @doc("How many operations ran. Absent with no_operation.")
  operations?: Count;

  @doc("How many of them had it. An operation that recorded one error several times counts once here and as often as count says there; an error logged outside of a span counts by itself.")
  failed: Count;

  @doc("How many of them failed with another error and show nothing about this one. Only for one kind of error after the change, absent when there are none.")
  @encodedName("application/json", "failed_otherwise")
  failedOtherwise?: Count;
}
