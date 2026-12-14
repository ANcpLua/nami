#!/usr/bin/env bash
# Vendored from the ancplua-lean-proof plugin (skills/lean-proof/scripts), MIT License, Copyright (c) 2026 ANcpLua.
# Final Lean audit. Run from the Lake project root:  lean_audit.sh <RootModule> [--spec <Namespace>] [--min-specs <N>]
# 1) lake build   2) axiom/spec audit (what the environment says)   3) leanchecker kernel replay per module (whether the kernel accepts it)
# A green `lake build` alone proves nothing: sorry is only a warning; native_decide and project axioms are silent.
# --min-specs N: fail when the spec namespace holds fewer than N statements (a renamed or emptied namespace audits nothing).
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="${1:?usage: lean_audit.sh <RootModule> [--spec <Namespace>] [--min-specs <N>]}"; shift
min_specs=""; args=()
while [ $# -gt 0 ]; do
  case "$1" in
    --min-specs) [[ ${2:-} =~ ^[0-9]+$ ]] || { echo "AUDIT: --min-specs needs a number"; exit 2; }; min_specs=$2; shift 2 ;;
    *) args+=("$1"); shift ;;
  esac
done
status=0
lake build || { echo "AUDIT: lake build failed"; exit 3; }
audit_out=$(lake env lean --run "$here/axiom_audit.lean" "$root" "${args[@]}") || status=1
echo "$audit_out"
if [ -n "$min_specs" ]; then
  specs=$(echo "$audit_out" | sed -nE 's/.* specs=([0-9]+) .*/\1/p' | head -1)
  if [ -z "$specs" ] || [ "$specs" -lt "$min_specs" ]; then
    echo "AUDIT: the spec namespace holds ${specs:-no} statements, expected at least $min_specs"; status=1
  fi
fi
# Never run leanchecker without a module argument: it replays every .olean on the search path.
mods=$(find .lake/build/lib/lean -name '*.olean' 2>/dev/null | sed -E 's#^\.lake/build/lib/lean/##; s#\.olean$##; s#/#.#g' | grep -E "^${root}(\.|$)" | sort)
[ -n "$mods" ] || { echo "AUDIT: no compiled modules under $root (not evidence)"; exit 3; }
n=0; bad=0
# `leanchecker M` replays every module whose name starts with M, all of them at once in one process (one task each,
# src/LeanChecker.lean in Lean v4.36.0 and v4.37.0-rc2). Such a replay of several modules segfaults on Linux x86_64,
# exit 139 with no output: 4 times on 4 branches of ANcpLua/nami on 2026-12-13 and 14, each time for a module with
# submodules, never for one replayed alone, and leanprover/lean4 issue 17082 (closed: Lean master drops the .olean
# modes). A module whose name prefixes another one is therefore replayed alone with --fresh, which matches one module
# exactly and replays its whole import closure into an empty environment: 26 s and 550 MB on an M-series Mac for a
# closure of Init and 14 modules, measured 2026-12-14; a closure with Mathlib takes far longer.
# A failure names its exit code (over 128: a signal, 137 a kill, 139 a segfault) and the kernel's first complaint, or
# else the output's last lines: on 2026-12-13 a failure on CI with neither said nothing (nami run 49043949603).
for m in $mods; do
  n=$((n+1)); mode_args=()
  for other in $mods; do [[ $other == "$m".* ]] && { mode_args=("--fresh"); break; }; done
  out=$(lake env leanchecker "${mode_args[@]}" "$m" 2>&1); code=$?
  if [ "$code" -ne 0 ]; then
    bad=$((bad+1))
    why=$(echo "$out" | grep -m1 -i 'declaration\|error\|exception\|panic')
    echo "leanchecker FAILED $m${mode_args[*]:+ (${mode_args[*]})} (exit $code): ${why:-$(echo "$out" | tail -n 5)}"
  fi
done
echo "leanchecker modules=$n failures=$bad"
[ "$bad" -eq 0 ] || status=1
echo "AUDIT: $([ $status -eq 0 ] && echo PASS || echo FAIL)"
exit $status
