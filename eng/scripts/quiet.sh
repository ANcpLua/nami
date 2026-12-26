#!/usr/bin/env bash
# Runs build steps quietly. The terminal gets one line per step (for a Fallout run, its target
# table), then PASS or FAIL with the total time as the last line. A failing step adds its last 60
# lines (for a Fallout run, the failing target's). The warning and error lines of the run's own
# output are printed once, directly above the verdict, which names their number: the verdict
# counts nothing it does not print, and nothing another command recorded. Such a line fails the
# run, also when every step passed, unless eng/accepted-warnings.json accepts it: an accepted line
# is printed with its reason, and a run with no other line passes. The whole output goes to
# external current diagnostic state. The exit code is the failing step's, else 1 for a line that
# is not accepted, else 0. NAMI_VERBOSE=1 streams everything to the terminal instead and judges
# nothing but the steps' exit codes.
#
#   eng/scripts/quiet.sh <name> '<command>' ['<command>' ...]  each command through bash, in order,
#                                                         stopping at the first failure
#   eng/scripts/quiet.sh <name> -- <program> [<argument> ...]  one step with exactly this argv
#
# mise diagnostics is the stable status entry; old current-slot data is replaced.
# Everything runs inside main, which bash parses whole before running, so editing this file
# while a build runs cannot change the running build.
set -uo pipefail

duration() {
  if (($1 >= 60)); then printf '%dm%02ds' $(($1 / 60)) $(($1 % 60)); else printf '%ds' "$1"; fi
}

# Drops colour and cursor sequences, keeps the last state of a carriage-return progress line,
# turns Fallout's no-break spaces into spaces and drops its zero-width ones.
plain() {
  perl -pe 'BEGIN { $| = 1 } s/\e\[[0-?]*[ -\/]*[@-~]//g; s/\e\][^\a\e]*(?:\a|\e\\)//g; s/^.*\r(?=.)//; s/\r$//; s/\xc2\xa0/ /g; s/\xe2\x80\x8b//g'
}

# The warning and error lines of a log, each once. A step's header (run_step writes it, with the
# step's command) is not output of the run, whatever words the command contains. A line counts in
# one of five shapes: the word with a code that has digits (warning CS0168:, error MSB4019:), the
# bare word (ld: warning:, error:), the word with the id of a Rider inspection, as
# `ref warnings --gate` prints it (File.cs:12: warning UnusedMember.Local:), the word with a
# code of the TypeSpec compiler (main.tsp:40:10 - error invalid-ref:), and the word with a code of
# `ref effects` (File.cs(12,9): error effects-non-determinism:). An id or such a code has no
# digit to tell it from a word of a sentence, so these three shapes are read in the case and at the
# place tools write them. The third: the word in lower case, at the line's start or after a colon,
# then an id that starts with a capital letter. The fourth: the word in lower case after a file's
# name with its extension, line and column and " - ", then the code; or, for a finding that has
# no place (error emitter-not-found:), at the line's start, then a code with a hyphen or a slash.
# The fifth: the word in lower case, at the line's start or after a colon, then a code that starts
# with effects-.
# "Error messages:", "error messages:" and "12:30:45 - error handling:" are no such line.
diagnostic_lines() {
  perl -ne 'next if /^===== /;
    s/^\d{2}:\d{2}:\d{2} \[[A-Z]+\] //;
    s/^[ \t]+//;
    print if (/\b(?:warning|error)\s+[A-Z]+\d+\s*:|(?:^|:\s+)(?:warning|error)\s*:/i
              || /(?:^|:\s+)(?:warning|error)\s+[A-Z]\w*(?:\.\w+)*\s*:/
              || /\.\w+:\d+:\d+ - (?:warning|error) [\w@\/.-]+:(?:\s|$)/
              || /^(?:warning|error) (?=[\w@\/.]*[-\/])[\w@\/.-]+:(?:\s|$)/
              || /(?:^|:\s+)(?:warning|error) effects-[\w-]+:(?:\s|$)/) && !$seen{$_}++' "$1"
}

# Keep long-running verification useful without streaming every successful compilation line: the
# test runner's progress. Warning and error lines wait for the end (diagnostic_lines), where each
# is printed once next to the verdict that counts it.
live_progress() {
  perl -ne 'BEGIN { $| = 1 }
    s/^\d{2}:\d{2}:\d{2} \[[A-Z]+\] //;
    s/^[ \t]+//;
    print if /^(?:TEST (?:RUN:|SUITE:|RESULT|FAILED |WAIT|SETUP FAILED:|REPORT FAILED:|MINIMUM FAILED:|RUN PASSED:)|Results:|Summary:)/'
}

# The rows of the last Fallout target table in a step's output. Targets that succeeded in under a
# second without a note, and targets a failure kept from running, are counted instead of listed.
fallout_rows() {
  perl -ne 'if (/^Target\s+Status\s+Duration\s*$/) { @rows = (); $in = 1; next }
    if ($in && /^Total\s/) { $in = 0; next }
    if ($in && /^\S+\s+(?:Succeeded|Failed|Skipped|NotRun|Aborted)\b/) { s/\s+$//; push @rows, $_ }
    END {
      my ($quick, $notrun) = (0, 0);
      for (@rows) {
        if (/^\S+\s+Succeeded\s+< 1sec$/) { $quick++ } elsif (/^\S+\s+NotRun$/) { $notrun++ } else { print "$_\n" }
      }
      print "$quick more target", ($quick == 1 ? "" : "s"), " succeeded in under a second\n" if $quick;
      print "$notrun target", ($notrun == 1 ? "" : "s"), " not run\n" if $notrun;
    }' "$1"
}

# The last lines of each failed Fallout target's block (at most three), or of the whole output.
failure_tail() {
  perl -e 'my ($file, $budget) = @ARGV; open my $in, "<", $file or die; my @l = <$in>; chomp @l;
    my (@rows, $table);
    for (@l) {
      if (/^Target\s+Status\s+Duration\s*$/) { @rows = (); $table = 1; next }
      if ($table && /^Total\s/) { $table = 0; next }
      push @rows, $1 if $table && /^(\S+)\s+(?:Failed|Aborted)\b/;
    }
    my @blocks;
    for my $target (@rows[0 .. ($#rows < 2 ? $#rows : 2)]) {
      my ($header) = grep { $l[$_] =~ /^\x{e2}\x{95}\x{91} \Q$target\E\s*$/ } reverse 0 .. $#l;
      next unless defined $header;
      my $first = $header + 2; my $last = $first;
      $last++ while $last <= $#l && $l[$last] !~ /^\x{e2}\x{95}\x{ac}/;
      $first++ while $first < $last && $l[$first] =~ /^\s*$/;
      $last-- while $last > $first && $l[$last - 1] =~ /^\s*$/;
      push @blocks, [$target, $first, $last - 1];
    }
    if (!@blocks) { my $from = @l > $budget ? @l - $budget : 0; print "$_\n" for @l[$from .. $#l]; exit }
    my $each = int($budget / @blocks); $each = 20 if $each < 20;
    for (@blocks) {
      my ($target, $first, $last) = @$_;
      my $from = $last - $first + 1 > $each ? $last - $each + 1 : $first;
      print "--- $target, last ", $last - $from + 1, " lines\n";
      print "$_\n" for @l[$from .. $last];
    }' "$1" 60
}

main() {
  local name=$1 root single=0 command
  shift
  root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
  if [[ ${1:-} == -- ]]; then
    single=1
    shift
  fi

  if [[ ${NAMI_VERBOSE:-0} == 1 ]]; then
    if ((single)); then
      exec "$@"
    fi
    for command in "$@"; do
      printf '$ %s\n' "$command" >&2
      bash -ec "$command" || return
    done
    return 0
  fi

  local diagnostic_root=${NAMI_DIAGNOSTICS_ROOT:-}
  if [[ -z $diagnostic_root ]]; then
    diagnostic_root=$(python3 "$root/eng/scripts/diagnostics.py" path "$root")
  fi
  log=$diagnostic_root/build/current/$name.log
  work=$(mktemp -d "${TMPDIR:-/tmp}/quiet.XXXXXX")
  # The log is written outside the repository and moved into place on exit, so a target that
  # cleans artifacts/ cannot delete it mid-run.
  trap 'mkdir -p "${log%/*}" && mv -f "$work/log" "$log"; rm -rf "$work"' EXIT
  : >"$work/log"
  printf 'RUNNING %s (pid %s); status: mise diagnostics\n' "$name" "$$"

  local started=$SECONDS status=0 failed=
  run_step() {
    local label=$1 start=$SECONDS indent='' word=PASS
    shift
    printf '\n===== %s\n' "$label" >>"$work/log"
    : >"$work/step"
    NAMI_VERBOSE=1 "$@" 2>&1 | plain | tee -a "$work/log" "$work/step" | live_progress
    status=${PIPESTATUS[0]}
    ((status == 0)) || word=FAIL
    if ((!single)); then
      printf '%s %6s  %s\n' "$word" "$(duration $((SECONDS - start)))" "$label"
      indent='     '
      ((status == 0)) || failed=": $label"
    fi
    fallout_rows "$work/step" | sed "s/^/$indent/"
    ((status == 0)) || failure_tail "$work/step"
  }

  if ((single)); then
    run_step "$*" "$@"
  else
    for command in "$@"; do
      run_step "$command" bash -ec "$command"
      ((status == 0)) || break
    done
  fi

  # What the verdict counts is what is printed here, from the same list: the warning and error
  # lines of this run's own output, a repeated line once. Records of other lanes (mise diagnostics shows
  # them, each with its age) are no part of it. eng/accepted-warnings.json names the lines that nami's
  # code cannot remove; every other line fails the run. When that file cannot be read, no line is accepted.
  local diagnostics accepted lines acceptedLines
  diagnostic_lines "$work/log" >"$work/listed"
  : >"$work/accepted"
  : >"$work/accepted-reasons"
  if ! python3 - "$root/eng/accepted-warnings.json" "$work/listed" "$work/diagnostics" "$work/accepted" "$work/accepted-reasons" <<'PY'
import json, sys
from pathlib import Path
entries = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))["accepted"]
counted, accepted, reasons = [], [], []
for line in Path(sys.argv[2]).read_text(errors="replace").splitlines():
    path = line.replace("\\", "/").lower()
    # An accepted line has the entry's code for its assembly and names the assembly's file in the folder NuGet
    # gives this version of the package (<id in lower case>/<version>/): another version is another line.
    entry = next((entry for entry in entries
                  if f"warning {entry['code']}: Assembly '{entry['assembly']}'" in line
                  and f"/{entry['package']}/{entry['version']}/".lower() in path), None)
    if entry is None:
        counted.append(line)
    else:
        accepted.append(line)
        reasons += [line, f"  accepted for {entry['package']} {entry['version']}: {entry['reason']}"]
for index, lines in ((3, counted), (4, accepted), (5, reasons)):
    Path(sys.argv[index]).write_text("".join(line + "\n" for line in lines))
PY
  then
    printf 'eng/accepted-warnings.json could not be read: no line is accepted\n'
    cp "$work/listed" "$work/diagnostics"
    : >"$work/accepted"
    : >"$work/accepted-reasons"
  fi
  diagnostics=$(wc -l <"$work/diagnostics" | tr -d ' ')
  accepted=$(wc -l <"$work/accepted" | tr -d ' ')
  lines="$diagnostics warning or error line"
  ((diagnostics == 1)) || lines+=s
  acceptedLines="$accepted accepted warning or error line"
  ((accepted == 1)) || acceptedLines+=s
  if ((accepted)); then
    printf '%s in the output of %s (eng/accepted-warnings.json):\n' "$acceptedLines" "$name"
    sed 's/^/  /' "$work/accepted-reasons"
  fi
  if ((diagnostics)); then
    printf '%s in the output of %s (a repeated line counts once):\n' "$lines" "$name"
    sed 's/^/  /' "$work/diagnostics"
    if ((status == 0)); then
      status=1
      failed=": $lines, listed above"
    fi
  fi
  if ((status != 0)); then
    printf 'FAIL %s in %s (exit %d%s); status: mise diagnostics\n' "$name" "$(duration $((SECONDS - started)))" "$status" "$failed"
  elif ((accepted)); then
    printf 'PASS %s in %s; %s, listed above\n' "$name" "$(duration $((SECONDS - started)))" "$acceptedLines"
  else
    printf 'PASS %s in %s\n' "$name" "$(duration $((SECONDS - started)))"
  fi
  mkdir -p "$diagnostic_root/build/current"
  python3 - "$diagnostic_root/build/current/summary.json" "$name" "$status" "$work/diagnostics" "$work/accepted" <<'PY'
import json, os, sys
from pathlib import Path
summary = {"status": "passed" if sys.argv[3] == "0" else "failed", "command": sys.argv[2], "exitCode": int(sys.argv[3]),
           "diagnostics": Path(sys.argv[4]).read_text(errors="replace").splitlines(),
           "accepted": Path(sys.argv[5]).read_text(errors="replace").splitlines()}
if os.environ.get("NAMI_DIAGNOSTIC_SOURCE"):
    summary["context"] = {"source": os.environ["NAMI_DIAGNOSTIC_SOURCE"]}
Path(sys.argv[1]).write_text(json.dumps(summary, indent=2) + "\n")
PY
  return "$status"
}

main "$@"; exit
