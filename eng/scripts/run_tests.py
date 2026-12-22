"""Repository orchestration only: all test execution belongs to MSTest on native MTP."""

import argparse
import glob
import json
import os
import queue
import re
import shlex
import shutil
import subprocess
import sys
import threading
import xml.etree.ElementTree as ET
from collections import Counter
from pathlib import Path
from diagnostics import begin, state_root
from toolchain import resolve
from fingerprint import sources
from artifact_lifetime import store_for


def inherited_lease():
    descriptor = os.environ.get("NAMI_ARTIFACT_LEASE_FD")
    return {"pass_fds": (int(descriptor),)} if descriptor else {}


class HarnessError(Exception):
    pass


def finish(summary, code):
    summary["exitCode"] = code
    summary["status"] = "passed" if code == 0 else "failed"
    return code


def test_status(directory):
    summary_path = directory / "summary.json"
    if summary_path.is_file():
        summary = json.loads(summary_path.read_text())
        if summary.get("status") != "RUNNING":
            completed = sum(suite.get("total", 0) for suite in summary.get("suites", []))
            return f"completed={completed} status={summary.get('status', 'unknown')}"
        if summary.get("directory"):
            directory = Path(summary["directory"])
    started, ended = Counter(), Counter()
    for path in directory.rglob("*.diag"):
        for line in path.read_text(errors="replace").splitlines():
            match = re.search(r"\b(Executing|Executed) test (.+)$", line)
            if match:
                (started if match[1] == "Executing" else ended)[match[2]] += 1
    pending = started - ended
    return f"completed={sum(ended.values())} pending={','.join(sorted(pending)) or 'none reported'}"


def execute(command, log, root, progress=None):
    print("$ " + shlex.join(map(str, command)), flush=True)
    with log.open("w", encoding="utf-8") as output:
        output.write("$ " + shlex.join(map(str, command)) + "\n")
        with subprocess.Popen(command, cwd=root, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                              text=True, encoding="utf-8", errors="replace", **inherited_lease()) as process:
            lines = queue.Queue()
            def read_output():
                try:
                    for line in process.stdout:
                        lines.put(line)
                finally:
                    lines.put(None)
            reader = threading.Thread(target=read_output, daemon=True)
            reader.start()
            while True:
                try:
                    line = lines.get(timeout=30)
                except queue.Empty:
                    if progress is not None:
                        print(progress(), flush=True)
                    continue
                if line is None:
                    break
                output.write(line)
                output.flush()
                print(line, end="", flush=True)
            reader.join()
            code = process.wait()
    return code if code >= 0 else 128 - code


def missing_package_file(package, files):
    # Finder writes .DS_Store into every folder a person opens. Restore records it as a package file
    # and keeps the entry after the file is gone, so its absence says nothing about the package.
    return next((file for file in files if Path(file).name != ".DS_Store" and not (package / file).is_file()), None)


def project_state(dotnet, project, configuration, directory, root):
    command = [dotnet, "msbuild", str(project), "-nologo", f"-p:Configuration={configuration}",
               "-getProperty:IsTestingPlatformApplication,TargetPath,ProjectAssetsFile,MSBuildProjectExtensionsPath",
               f"-bl:{directory}/evaluation-{{}}.binlog"]
    result = subprocess.run(command, cwd=root, text=True, capture_output=True, **inherited_lease())
    (directory / "evaluation.log").write_text(result.stdout + result.stderr)
    if result.returncode:
        raise HarnessError(f"Project evaluation failed ({result.returncode}); see {directory / 'evaluation.log'}")
    try:
        state = json.loads(result.stdout[result.stdout.index("{"):])["Properties"]
    except (ValueError, KeyError) as error:
        raise HarnessError(f"Invalid project evaluation for {project}: {error}") from error
    (directory / "project-state.json").write_text(json.dumps(state, indent=2))
    if state.get("IsTestingPlatformApplication", "").lower() != "true":
        raise HarnessError(f"{project}: IsTestingPlatformApplication is not true. Restore the project; its NuGet MSBuild imports are unavailable.")
    def resolved(value):
        path = Path(value)
        return path if path.is_absolute() else project.parent / path

    assets = resolved(state["ProjectAssetsFile"])
    extensions = resolved(state["MSBuildProjectExtensionsPath"])
    required = [assets, extensions / (project.name + ".nuget.g.props"), extensions / (project.name + ".nuget.g.targets"), resolved(state["TargetPath"])]
    missing = [str(path) for path in required if not path.is_file()]
    if missing:
        raise HarnessError("Missing restore/build state: " + ", ".join(missing) + ". Run without --no-build/--no-restore, or use --test-modules for already-built modules.")
    packages = json.loads(assets.read_text())
    folders = [Path(path) for path in packages.get("packageFolders", {})]
    for name, library in packages.get("libraries", {}).items():
        if library.get("type") != "package":
            continue
        package = next((folder / library["path"] for folder in folders if (folder / library["path"]).is_dir()), None)
        if package is None:
            raise HarnessError(f"Global package {name} is missing. Preserve the original global packages folder or restore in this stage.")
        missing_file = missing_package_file(package, library.get("files", []))
        if missing_file:
            raise HarnessError(f"Global package {name} is incomplete: {package / missing_file}. Restore in this stage.")
    return state


LANE_CATEGORY = re.compile(r"^[A-Za-z][A-Za-z0-9]*$")
# What --quick leaves out: the tests that build applications with the SDK, and the proof over 500,000 spans.
QUICK_LEAVES_OUT = ("Compiler", "Scale")


def lanes_of(manifest, suites):
    """The test lanes of eng/test-suites.json (plan rule 14), checked: each names one suite and one plain category."""
    lanes = manifest.get("lanes", {})
    for name, lane in lanes.items():
        if lane.get("suite") not in suites:
            raise HarnessError(f"Test lane {name} names suite {lane.get('suite')!r}; expected one of {', '.join(suites)}.")
        if not LANE_CATEGORY.fullmatch(str(lane.get("category", ""))):
            raise HarnessError(f"Test lane {name} needs a plain MSTest category of letters and digits.")
        if not isinstance(lane.get("minimumExpectedTests"), int) or lane["minimumExpectedTests"] < 1:
            raise HarnessError(f"Test lane {name} needs its own floor of at least one test.")
    return lanes


def selection(manifest, suite, lane=None, user_filter=None, quick=False):
    """The MTP filter, floor and timeout of one suite run.

    A lane run selects the lane's category against the lane's own floor and timeout. A normal run leaves out the
    category of every lane that lives in the suite, so the gate never runs lane tests and the suite floor counts gate
    tests only. A --filter still proves no floor (rule 8): the floor drops to one, and the lane exclusion stays. The
    same goes for --quick, which leaves out the slow categories.
    """
    lanes = manifest.get("lanes", {})
    if lane is not None:
        settings = lanes[lane]
        parts = [f"TestCategory={settings['category']}"]
    else:
        settings = manifest[suite]
        parts = [f"TestCategory!={entry['category']}" for _, entry in sorted(lanes.items()) if entry["suite"] == suite]
    floor, timeout = settings["minimumExpectedTests"], settings["timeout"]
    if user_filter:
        parts = [f"({user_filter})", *parts] if parts or quick else [user_filter]
        floor = 1
    if quick:
        parts += [f"TestCategory!={category}" for category in QUICK_LEAVES_OUT]
        floor = 1
    return ("&".join(parts) or None), floor, timeout


# How a test that needs Linux ends its skip reason (tests/Nami.EndToEndTests/LinuxProcess.cs reads /proc).
LINUX_ONLY = "Linux only"


def platform_minimum(minimum, on_linux):
    """The test platform's own floor: it counts executed tests only, so it holds on Linux and nowhere else.

    Off Linux the tests that need Linux are skipped, and the platform would refuse the run for them; there
    verdict() alone applies the floor, from the report.
    """
    return ["--minimum-expected-tests", str(minimum)] if on_linux else []


def apply_floor_on_exit(code, on_linux):
    """Whether verdict() should still run after MTP finishes with code.

    Off Linux, platform_minimum() omits --minimum-expected-tests, so an empty selection returns MTP's
    zero-tests exit code (8) instead of 9; verdict() then enforces the floor from the TRX report.
    """
    return code == 0 or (code == 8 and not on_linux)


def verdict(counts, minimum, on_linux):
    """The exit code of one suite whose test process ended with 0, and what to print with it.

    Every test must run: a skipped one fails the run (2), and fewer executed tests than the suite's floor do too
    (9). The one exception is a machine that is not Linux: there a test that skipped as Linux-only cannot run, so
    it is not counted as a skip and counts towards the floor. On Linux nothing is excused.
    """
    excused = 0 if on_linux else counts["linuxOnly"]
    if counts["passed"] + counts["failed"] + excused < minimum:
        return 9, f"executed fewer than {minimum} tests"
    if counts["failed"] or counts["skipped"] > excused:
        return 2, None
    return 0, None


# How much of a failed test's message the log shows. An assertion of MSTest needs about ten lines, a tool's answer
# in it one long one.
REASON_LINES, REASON_WIDTH = 12, 600


def failed_test(result, methods):
    """The name the log gives a failed test: its class and method, which the source and --filter know, and after
    them the display name where a test or a data row has one."""
    name = result.get("testName")
    method = methods.get(result.get("testId"))
    if method is None:
        return name
    location = f"{method.get('className')}.{method.get('name')}"
    return location if name == method.get("name") else f"{location}: {name}"


def failure_reason(result, namespace):
    """Why a test failed, as its report says it: the first lines of the message, then the first place in a source file
    of the stack trace. The run deletes its report, and the gate's quiet log shows nothing else of the test's output."""
    def text(element):
        return (result.findtext(f"t:Output/t:ErrorInfo/t:{element}", "", namespace) or "").splitlines()

    message = [line.strip() for line in text("Message") if line.strip()]
    shown = [line[:REASON_WIDTH] for line in message[:REASON_LINES]]
    if len(message) > REASON_LINES:
        shown.append(f"({len(message) - REASON_LINES} more lines)")
    place = next((line.strip() for line in text("StackTrace") if re.search(r"\.cs:(line )?\d+", line)), None)
    return [*shown, *([place[:REASON_WIDTH]] if place else [])]


def result_lines(suite, counts, failed, code):
    """What one suite's report prints: the counts, then each failed test with its reason, a "|" before each line of it.
    eng/scripts/quiet.sh passes lines that start like these on to the gate's log while the run is quiet."""
    return [f"TEST RESULT {suite}: Passed: {counts['passed']}, Failed: {counts['failed']}, "
            f"Skipped: {counts['skipped']}, Total: {counts['total']}, Exit: {code}",
            *(line for test, reason in failed
              for line in (f"TEST FAILED {suite}: {test}", *(f"TEST FAILED {suite} | {part}" for part in reason)))]


def read_results(directory):
    files = sorted(directory.glob("*.trx"))
    if not files:
        raise HarnessError(f"No fresh TRX report was produced in {directory}")
    counts = {"total": 0, "passed": 0, "failed": 0, "skipped": 0, "linuxOnly": 0}
    names = []
    failed = []
    executions = set()
    namespace = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    for file in files:
        document = ET.parse(file).getroot()
        summary = document.find("t:ResultSummary/t:Counters", namespace)
        if summary is None:
            raise HarnessError(f"TRX counters are missing: {file}")
        results = document.findall(".//t:UnitTestResult", namespace)
        if len(results) != int(summary.get("total", "0")):
            raise HarnessError(f"TRX results and counters disagree: {file}")
        methods = {test.get("id"): test.find("t:TestMethod", namespace)
                   for test in document.findall("t:TestDefinitions/t:UnitTest", namespace)}
        for result in results:
            identity = result.get("executionId")
            if identity in executions:
                raise HarnessError(f"Duplicate test execution in reports: {identity}")
            executions.add(identity)
            outcome = result.get("outcome")
            counts["total"] += 1
            counts["passed" if outcome == "Passed" else "skipped" if outcome == "NotExecuted" else "failed"] += 1
            if outcome == "NotExecuted":
                reason = result.find("t:Output/t:ErrorInfo/t:Message", namespace)
                if reason is not None and (reason.text or "").rstrip().endswith(LINUX_ONLY):
                    counts["linuxOnly"] += 1
            elif outcome != "Passed":
                failed.append((failed_test(result, methods), failure_reason(result, namespace)))
            names.append(result.get("testName"))
    return counts, names, failed


def main():
    parser = argparse.ArgumentParser(prog="eng/test.sh", description="Run Nami's MSTest suites on native Microsoft.Testing.Platform.")
    parser.add_argument("--root", type=Path, required=True, help=argparse.SUPPRESS)
    parser.add_argument("--dotnet", required=True, help=argparse.SUPPRESS)
    parser.add_argument("--suite", choices=("All", "Unit", "Integration", "EndToEnd"), default="All")
    parser.add_argument("--lane", help="Run one test lane of eng/test-suites.json alone, against its own floor.")
    parser.add_argument("--configuration", default="Release")
    parser.add_argument("--no-build", action="store_true")
    parser.add_argument("--no-restore", action="store_true")
    parser.add_argument("--filter")
    parser.add_argument("--quick", action="store_true",
                        help="Unit and Integration without the tests that build applications or store 500,000 spans: a look while you work.")
    parser.add_argument("--retain-failure-minutes", type=int, default=0, choices=range(0, 121),
                        metavar="0..120", help="Opt in to bounded failure evidence; default 0 (delete), maximum 120 minutes.")
    parser.add_argument("--test-modules", help="Use built MSTest modules without evaluating projects; select a matching --suite.")
    parser.add_argument("--status", type=Path, help="Show running/completed cases from a previous or active run's MTP diagnostic logs.")
    args = parser.parse_args()
    root = args.root.resolve()
    if args.status is not None:
        directory = state_root(root) / "tests/current" if str(args.status) == "current" else args.status if args.status.is_absolute() else root / args.status
        if not directory.is_dir():
            print(f"TEST STATUS FAILED: run directory does not exist: {directory}", file=sys.stderr)
            return 10
        print(f"TEST STATUS: {test_status(directory)}\nRun: {directory}")
        return 0
    if os.environ.get("TESTINGPLATFORM_EXITCODE_IGNORE", "").strip():
        print("TEST SETUP FAILED: TESTINGPLATFORM_EXITCODE_IGNORE would hide MTP failures; remove it for repository verification.", file=sys.stderr)
        return 10
    manifest = json.loads((root / "eng/test-suites.json").read_text())
    order = ("Unit", "Integration", "EndToEnd")
    if set(manifest) - {"lanes"} != set(order):
        raise SystemExit("The suite manifest must define Unit, Integration and EndToEnd exactly once.")
    try:
        lanes = lanes_of(manifest, order)
    except HarnessError as error:
        print(f"TEST SETUP FAILED: {error}", file=sys.stderr)
        return 10
    if args.quick and (args.lane is not None or args.suite != "All"):
        print("TEST SETUP FAILED: --quick selects its own suites; leave out --suite and --lane.", file=sys.stderr)
        return 10
    if args.lane is not None:
        if args.lane not in lanes:
            print(f"TEST SETUP FAILED: unknown test lane {args.lane!r}; eng/test-suites.json defines: "
                  f"{', '.join(sorted(lanes)) or 'none'}.", file=sys.stderr)
            return 10
        if args.suite != "All":
            print("TEST SETUP FAILED: --lane selects its own suite; leave out --suite.", file=sys.stderr)
            return 10
        selected = [lanes[args.lane]["suite"]]
    else:
        selected = ["Unit", "Integration"] if args.quick else list(order) if args.suite == "All" else [args.suite]
    if "EndToEnd" in selected:
        os.environ["PATH"] = os.pathsep.join([str(Path(resolve(root, "bun")).parent), os.environ.get("PATH", "")])
    base = state_root(root) / "tests"
    base.mkdir(parents=True, exist_ok=True)
    parent = Path(os.environ.get("NAMI_TEST_RUN_DIR", "/__no_test_run__"))
    nested = parent.is_dir() and parent.is_relative_to(state_root(root) / "fixture-runs")
    owner = store_for(root)
    owner.sweep()
    owned_run = owner.begin()
    run = owned_run.directory
    if not nested:
        begin(root, "tests")
    os.environ["NAMI_TEST_RUN_DIR"] = str(run)
    os.environ["NAMI_FIXTURE_WORK_ROOT"] = str(owned_run.workspaces)
    os.environ["NAMI_ARTIFACT_LEASE_FD"] = str(owned_run.lease.fileno())
    summary = {"status": "RUNNING", "directory": str(run), "configuration": args.configuration,
               "requested": selected, "lane": args.lane, "filtered": bool(args.filter) or args.quick, "suites": []}
    if (root / ".git").exists():
        summary["context"] = {"source": sources(root)}
    if not nested:
        (base / "current/summary.json").write_text(json.dumps(summary, indent=2))
    lane_text = f" lane={args.lane}" if args.lane else " quick" if args.quick else ""
    print(f"TEST RUN: suites={','.join(selected)}{lane_text} configuration={args.configuration}\nResults: current tests (mise diagnostics)", flush=True)
    try:
        if not args.no_build and not args.test_modules:
            target = root / ("nami.slnx" if len(selected) > 1 else manifest[selected[0]]["project"])
            command = [args.dotnet, "build", str(target), "-c", args.configuration, "-nodeReuse:false", "-p:UseSharedCompilation=false", f"-bl:{run}/build-{{}}.binlog"]
            if args.no_restore:
                command.append("--no-restore")
            code = execute(command, run / "build.log", root)
            if code:
                return finish(summary, code)
            if "EndToEnd" in selected:
                mcp = root / "src/nami.mcp"
                for command in (["bun", "install", "--frozen-lockfile"], ["bun", "run", "build"]):
                    code = execute(command, run / "mcp-build.log", mcp)
                    if code:
                        return finish(summary, code)
                command = [args.dotnet, "publish", str(root / "src/nami/nami.csproj"), "-c", args.configuration,
                           "-o", str(root / "artifacts/publish"), "-nodeReuse:false", "-p:UseSharedCompilation=false", f"-bl:{run}/publish-{{}}.binlog"]
                if args.no_restore:
                    command.append("--no-restore")
                code = execute(command, run / "publish.log", root)
                if code:
                    return finish(summary, code)
                shutil.copy2(mcp / "dist" / "nami-mcp", root / "artifacts/publish/nami-mcp")
        module_files = []
        if args.test_modules:
            expression = args.test_modules if Path(args.test_modules).is_absolute() else str(root / args.test_modules)
            module_files = [Path(path).resolve() for path in glob.glob(expression, recursive=True) if Path(path).is_file()]
            if not module_files:
                raise HarnessError(f"No built modules match {args.test_modules}")
            expected_names = {Path(manifest[name]["project"]).stem + ".dll" for name in selected}
            unexpected = [str(path) for path in module_files if path.name not in expected_names]
            if unexpected:
                raise HarnessError("The module expression includes unselected or non-test assemblies: " + ", ".join(unexpected))
        for name in selected:
            settings = manifest[name]
            directory = run / name
            directory.mkdir()
            project = root / settings["project"]
            test_filter, minimum, timeout = selection(manifest, name, args.lane, args.filter, args.quick)
            if args.test_modules:
                matches = [path for path in module_files if path.name == project.stem + ".dll"]
                if len(matches) != 1:
                    raise HarnessError(f"Expected exactly one built {project.stem}.dll; found {len(matches)}")
                command = [args.dotnet, "test", "--root-directory", str(matches[0].parent),
                           "--test-modules", matches[0].name]
                config = matches[0].parent / "testconfig.json"
            else:
                state = project_state(args.dotnet, project, args.configuration, directory, root)
                print(f"MTP PROJECT: {project} IsTestingPlatformApplication={state['IsTestingPlatformApplication']}", flush=True)
                command = [args.dotnet, "test", "--project", str(project), "-c", args.configuration, "--no-build", "--no-restore"]
                config = project.parent / "testconfig.json"
            if name == "EndToEnd" and not (root / "artifacts/publish/nami-mcp").is_file():
                raise HarnessError("The AOT-compiled MCP host is missing. Prepare PublishNative first.")
            if name == "EndToEnd" and not (root / "artifacts/publish/nami").is_file():
                raise HarnessError("The NativeAOT Nami host is missing. Run without --no-build, or prepare PublishNative first.")
            if not config.is_file():
                raise HarnessError(f"MSTest configuration is missing: {config}")
            display = json.loads(config.read_text())["commandLineOptions"]
            on_linux = sys.platform == "linux"
            command += [*platform_minimum(minimum, on_linux),
                        "--output", settings["verbosity"], "--show-test-results", display["show-test-results"],
                        "--no-ansi", "--no-progress",
                        "--timeout", timeout, "--report-trx", "--results-directory", str(directory),
                        "--config-file", str(config), "--diagnostic", "--diagnostic-verbosity", "Information",
                        "--diagnostic-output-directory", str(directory / "diagnostics")]
            if test_filter:
                command += ["--filter", test_filter]
            left_out = sorted(lane for lane, entry in lanes.items() if entry["suite"] == name and lane != args.lane)
            scope = f" lane={args.lane}" if args.lane else f" without test lanes {','.join(left_out)}" if left_out else ""
            print(f"TEST SUITE: {name}{scope} minimum={minimum}; status: ./eng/test.sh --status current", flush=True)
            code = execute(command, directory / "test.log", root,
                           progress=lambda: f"TEST WAIT {name}: {test_status(directory)}; status: ./eng/test.sh --status current")
            try:
                counts, names, failed = read_results(directory)
            except (HarnessError, ET.ParseError, ValueError) as error:
                print(f"TEST REPORT FAILED: {error}", file=sys.stderr)
                return finish(summary, code or 10)
            summary["suites"].append({"suite": name, "minimum": minimum, "filter": test_filter, "exitCode": code,
                                      **counts, "tests": names})
            print("\n".join(result_lines(name, counts, failed, code)), flush=True)
            if not apply_floor_on_exit(code, on_linux):
                return finish(summary, code)
            if not on_linux and counts["linuxOnly"]:
                print(f"TEST SKIPS {name}: {counts['linuxOnly']} of the skipped tests need Linux; this machine is not Linux, so they count as run.", flush=True)
            code, reason = verdict(counts, minimum, on_linux)
            if reason:
                print(f"TEST MINIMUM FAILED: {name} {reason}", file=sys.stderr)
            if code:
                return finish(summary, code)
        print("TEST RUN PASSED: every requested suite executed and its fresh reports were verified.", flush=True)
        return finish(summary, 0)
    except (HarnessError, OSError, ValueError, KeyError) as error:
        print(f"TEST SETUP FAILED: {error}", file=sys.stderr)
        return finish(summary, 10)
    finally:
        (run / "summary.json").write_text(json.dumps(summary, indent=2))
        try:
            retained = owned_run.finish(summary.get("exitCode") == 0,
                                        retain_minutes=args.retain_failure_minutes)
            summary["evidence"] = {key: retained[key] for key in ("id", "state", "expires")}
            if retained["state"] == "failed" and args.retain_failure_minutes:
                print(f"Failure evidence: {owned_run.root / 'evidence.zip'}; expires at Unix time {retained['expires']:.0f} or next boot", flush=True)
        except (OSError, ValueError) as error:
            print(f"TEST EVIDENCE FAILED: {error}", file=sys.stderr)
            # A successful test process cannot hide a failed lifecycle operation.
            raise
        finally:
            if not nested:
                (base / "current/summary.json").write_text(json.dumps(summary, indent=2))
            print("Summary: current tests; discover with mise diagnostics", flush=True)


if __name__ == "__main__":
    raise SystemExit(main())
