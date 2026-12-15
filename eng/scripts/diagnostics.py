"""One current diagnostic record per lane, outside the source/instruction tree."""

import argparse
import hashlib
import json
import os
import re
import shutil
import sys
import time
from pathlib import Path

LEGACY_ROOTS = ("artifacts/inspection", "artifacts/test-results", "artifacts/binlogs", "artifacts/logs",
                "artifacts/verification.lock", "inspectcode.sarif", ".fallout/build.schema.json")


def owned_paths(root):
    candidates = [root / name for name in LEGACY_ROOTS]
    temporary = root / ".fallout/temp"
    candidates += [p for p in (temporary.rglob("*") if temporary.resolve().is_relative_to(root) else [])
                   if p.is_file() and (p.suffix in {".log", ".binlog"} or p.name == "build-graph.json")]
    for name in (".agents", ".config", ".fallout", "artifacts"):
        base = root / name
        if base.resolve().is_relative_to(root):
            candidates += list(base.rglob(".DS_Store"))
    if (root / ".agents").resolve().is_relative_to(root):
        candidates += list((root / ".agents").rglob("__pycache__"))
    binary_root = root / "artifacts/bin"
    for project in (binary_root.glob("*Tests") if binary_root.resolve().is_relative_to(root) else []):
        candidates += [p for p in project.rglob("*") if p.is_dir() and re.search(r"_[0-9a-f]{32}$", p.name)]
    result = []
    for path in sorted(set(candidates), key=lambda p: (len(p.parts), str(p))):
        if (path.exists() or path.is_symlink()) and path.parent.resolve() == path.parent and not any(path.is_relative_to(parent) for parent in result):
            result.append(path)
    return result


def state_root(root):
    root = Path(root).resolve()
    home = Path(os.environ.get("NAMI_DIAGNOSTICS_HOME") or
                str(Path(os.environ.get("XDG_STATE_HOME", Path.home() / ".local/state")) / "nami/diagnostics")).expanduser().resolve()
    if home == root or home.is_relative_to(root):
        raise ValueError("NAMI_DIAGNOSTICS_HOME must be outside the repository")
    return home / hashlib.sha256(str(root).encode()).hexdigest()[:16]


def remove(path):
    if path.is_symlink() or path.is_file():
        path.unlink()
    elif path.is_dir():
        shutil.rmtree(path)


def begin(root, lane):
    path = state_root(root) / lane / "current"
    remove(path)
    path.mkdir(parents=True)
    (path / "summary.json").write_text(json.dumps({"status": "RUNNING", "lane": lane}) + "\n")
    return path


def current(root, lane, requested="current"):
    path = state_root(root) / lane / "current"
    if str(requested) != "current" and Path(requested).resolve() != path:
        raise ValueError("Historical run paths are not supported. Use --results current.")
    if not (path / "summary.json").is_file():
        raise ValueError(f"No current {lane} result. Run the matching entry point first.")
    return path


def clean_workspace(root):
    root = Path(root).resolve()
    # These are generated diagnostics only. Preserve bin/obj/publish, source and config.
    for path in owned_paths(root):
        remove(path)
    temporary = root / ".fallout/temp"
    if temporary.exists() and temporary.resolve() == temporary:
        for path in sorted(temporary.rglob("*"), reverse=True):
            if path.is_dir() and not path.is_symlink() and not any(path.iterdir()):
                path.rmdir()
        if not any(temporary.iterdir()):
            temporary.rmdir()
    for path in state_root(root).glob("test-scratch-*"):
        remove(path)


def age(seconds):
    minutes = int(max(0, seconds) // 60)
    if minutes < 60:
        return f"{minutes}m" if minutes else "<1m"
    return f"{minutes // 60}h{minutes % 60:02d}m" if minutes < 48 * 60 else f"{minutes // (24 * 60)}d"


def show(root):
    base = state_root(root)
    # Each record is the last run of its lane, whichever command that was and however long ago: a lane that no
    # recent command ran still shows its old result, so every line says how old its record is.
    print("CURRENT DIAGNOSTICS (one record per lane, each from that lane's last run; no historical runs)")
    found = False
    for lane in ("build", "tests", "contracts"):
        path = base / lane / "current/summary.json"
        if not path.is_file():
            continue
        found = True
        try:
            value = json.loads(path.read_text())
            status = value.get("status", "passed" if value.get("passed") else "failed" if "passed" in value else "unknown")
            context = value.get("context", {})
            exit_code = value.get("exitCode", "?")
            if context.get("source"):
                from fingerprint import sources
                if sources(Path(root).resolve()) != context["source"]:
                    status = "STALE"
                    exit_code = 2
            else:
                status = "recorded " + status
            written = age(time.time() - path.stat().st_mtime)
            print(f"{lane}: {status}; exit={exit_code}; " + (f"started {written} ago" if value.get("status") == "RUNNING" else
                  f"{value['command']} ran {written} ago" if value.get("command") else f"ran {written} ago"))
            # The build lane's own warning and error lines, as its command printed them above its verdict.
            lines = value.get("diagnostics", []) if lane == "build" else []
            if lines:
                print(f"  {len(lines)} warning or error line{'' if len(lines) == 1 else 's'} in its output:")
            for line in lines:
                print("    " + line[:300])
            accepted = value.get("accepted", []) if lane == "build" else []
            if accepted:
                print(f"  {len(accepted)} accepted warning or error line{'' if len(accepted) == 1 else 's'} "
                      "(eng/accepted-warnings.json):")
            for line in accepted:
                print("    " + line[:300])
            if lane == "contracts":
                print(f"  generated files changed={len(value.get('fileChanges', []))}; wire={value.get('wire', {}).get('status', 'UNAVAILABLE')}; compatibility/quality=NOT_ASSESSED")
            for problem in value.get("problems", [])[:3]:
                print("  " + " ".join(str(problem).split())[:300])
            for suite in value.get("suites", []):
                print(f"  {suite['suite']}: passed={suite.get('passed', 0)} failed={suite.get('failed', 0)} skipped={suite.get('skipped', 0)}")
        except (OSError, ValueError) as error:
            print(f"{lane}: INCOMPLETE ({error})")
    if not found:
        print("No current result. Run ./eng/build.sh Check or ./eng/test.sh.")
    print("Details: ./eng/test.sh --status current; ./eng/contracts.sh status")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("path", "clean", "show"))
    parser.add_argument("root", type=Path)
    args = parser.parse_args()
    try:
        if args.action == "path":
            print(state_root(args.root))
        elif args.action == "clean":
            clean_workspace(args.root)
        else:
            show(args.root)
    except (OSError, ValueError) as error:
        print(f"DIAGNOSTICS ERROR: {error}", file=sys.stderr)
        raise SystemExit(2)
