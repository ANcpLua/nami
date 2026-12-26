"""Checks that keep the gate able to fail. GateTests.cs runs this file inside the gate."""
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ElementTree
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SUITES = ("Unit", "Integration", "EndToEnd")
# Counted as P01 recorded them: a Node test is a line that starts with test(, the node:test function, so
# calls such as pattern.test( inside a test do not count; a Python test is a def test_ function.
NODE_TEST = re.compile(r"^test\(", re.M)
PYTHON_TEST = re.compile(r"^[ \t]*(?:async[ \t]+)?def test_", re.M)
PRODUCT_PROTOS = "src/nami.collector.ingestion/Protos"


def counted(folder, pattern, expression):
    return {path.relative_to(ROOT).as_posix(): len(expression.findall(path.read_text(encoding="utf-8")))
            for path in sorted((ROOT / folder).glob(pattern))}


def git(*arguments):
    """Run git without the user's identity or signing settings and return its output."""
    command = ["git", "-c", "user.name=nami", "-c", "user.email=nami@example.invalid", "-c", "commit.gpgsign=false",
               *arguments]
    return subprocess.run(command, check=True, capture_output=True, text=True).stdout.strip()


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def quiet_lines(*lines):
    """Run eng/scripts/quiet.sh on a command that prints the lines; return its exit code and what it printed."""
    with tempfile.TemporaryDirectory() as temporary:
        result = subprocess.run(
            ["bash", str(ROOT / "eng/scripts/quiet.sh"), "gate-lines", "--", "bash", "-c",
             r'printf "%s\n" "$@"', "lines", *lines],
            cwd=temporary, capture_output=True, text=True,
            env={**os.environ, "NAMI_VERBOSE": "0", "NAMI_DIAGNOSTICS_ROOT": temporary})
    return result.returncode, result.stdout.splitlines()


def proto_differences(root):
    """Compare the vendored OTLP protos under root with their lock file; one line per difference."""
    differences = []
    product = root / PRODUCT_PROTOS
    lock = json.loads((product / "upstream.lock.json").read_text(encoding="utf-8"))
    listed = set()
    for source in lock["sources"]:
        for entry in source["files"]:
            path = entry["path"]
            listed.add(path)
            data = (product / path).read_bytes()
            if sha256(data) != entry["vendoredSha256"]:
                differences.append(f"{PRODUCT_PROTOS}/{path}: SHA-256 is not its vendoredSha256")
            # A named canonicalization appends line feeds to the upstream bytes; without them the copy is upstream.
            canonicalization = entry.get("canonicalization", {})
            if set(canonicalization) - {"justification", "appendTrailingLineFeeds"}:
                differences.append(f"{PRODUCT_PROTOS}/{path}: unknown canonicalization {sorted(canonicalization)}")
            feeds = canonicalization.get("appendTrailingLineFeeds", 0)
            if not data.endswith(b"\n" * feeds) or sha256(data[:len(data) - feeds]) != entry["upstreamSha256"]:
                differences.append(f"{PRODUCT_PROTOS}/{path}: without its canonicalization it is not upstreamSha256")
    unlisted = {p.relative_to(product).as_posix() for p in product.rglob("*.proto")} - listed
    differences += [f"{PRODUCT_PROTOS}/{path}: not in upstream.lock.json" for path in sorted(unlisted)]
    return differences


class GateTests(unittest.TestCase):
    def test_suite_floors_match_recorded_baseline(self):
        floors = json.loads((ROOT / "eng/test-suites.json").read_text(encoding="utf-8"))
        baseline = json.loads((ROOT / "eng/test-baseline.json").read_text(encoding="utf-8"))
        self.assertEqual({name: baseline["suites"][name] for name in SUITES},
                         {name: floors[name]["minimumExpectedTests"] for name in SUITES},
                         "The floors in eng/test-suites.json must equal the suite counts in eng/test-baseline.json.")
        # Rule 14: a test lane has its own floor, recorded beside the suites; the suite floors count gate tests only.
        lanes = floors.get("lanes", {})
        self.assertEqual(baseline.get("lanes", {}), {name: lane["minimumExpectedTests"] for name, lane in lanes.items()},
                         "Each test lane's floor in eng/test-suites.json must equal its count in eng/test-baseline.json.")
        self.assertEqual([], [name for name, lane in lanes.items() if lane["suite"] not in SUITES],
                         "A test lane lives in one of the three suites.")
        self.assertEqual(baseline["nodeTests"], counted("contracts/scripts/lib", "*.test.mjs", NODE_TEST),
                         "Node tests differ from eng/test-baseline.json; a commit that adds or removes tests updates it.")
        self.assertEqual(baseline["pythonTests"], counted("eng/scripts/tests", "test_*.py", PYTHON_TEST),
                         "Python tests differ from eng/test-baseline.json; a commit that adds or removes tests updates it.")

    def test_every_python_test_file_has_a_wrapper(self):
        # Rule 7: a Python test file is outside the gate until an MSTest method runs it. A wrapper names
        # the file in a C# string, as "eng/scripts/tests/test_x.py" or as the "test_x.py" discovery pattern.
        integration = ROOT / "tests/Nami.IntegrationTests"
        sources = "\n".join(path.read_text(encoding="utf-8") for path in sorted(integration.rglob("*.cs"))
                            if not {"bin", "obj"} & set(path.relative_to(integration).parts))
        unwrapped = [path.name for path in sorted((ROOT / "eng/scripts/tests").glob("test_*.py"))
                     if not re.search(r'["/]' + re.escape(path.name) + '"', sources)]
        self.assertEqual([], unwrapped, "Each Python test file needs an MSTest method in tests/Nami.IntegrationTests "
                                        "that runs it.")

    def test_vendored_protos_match_their_lock_file(self):
        # Offline: the lock file records the upstream hashes. A difference is reported, never fixed by editing a
        # proto or the lock file.
        self.assertEqual([], proto_differences(ROOT))

    def test_accepted_warnings_name_the_pinned_package_versions(self):
        # eng/scripts/quiet.sh accepts a warning line for one version of a package. The entry has to name the version
        # that is pinned: after a raise the line counts again, and this test fails until the entry is decided again.
        versions = ElementTree.parse(ROOT / "Version.props").getroot()
        pinned = {}
        for package in ElementTree.parse(ROOT / "Directory.Packages.props").getroot().iter("PackageVersion"):
            # A version several packages share or a script reads stays a property in Version.props; one that only
            # this package uses is a literal here (since 2026-12-14).
            reference = re.fullmatch(r"\$\((\w+)\)", package.attrib["Version"])
            pinned[package.attrib["Include"]] = (versions.findtext(f".//{reference.group(1)}") if reference
                                                 else package.attrib["Version"])
        accepted = json.loads((ROOT / "eng/accepted-warnings.json").read_text(encoding="utf-8"))["accepted"]
        self.assertEqual([], [entry for entry in accepted
                              if set(entry) != {"code", "assembly", "package", "version", "reason"}
                              or not all(isinstance(value, str) and value.strip() for value in entry.values())],
                         "An entry has a code, an assembly, a package, a version and a reason, each a text.")
        self.assertEqual({entry["package"]: entry["version"] for entry in accepted},
                         {entry["package"]: pinned.get(entry["package"]) for entry in accepted},
                         "An accepted warning names the package version that Directory.Packages.props or Version.props pins.")

    def test_verdict_lists_a_rider_inspection_and_no_sentence(self):
        # `ref warnings --gate` prints a Rider inspection with its id, which has no digits and in some a dot.
        # eng/scripts/quiet.sh lists and counts such a line like one with a compiler's code, once, also with the
        # time and level Fallout puts before it. The first two lines are RefTrace 0.17.1's for a finding planted
        # in the gate's Warnings step on 2026-12-10; until then the step failed and the list above the verdict
        # had neither. The third is written for this test: an error, an id with two dots and no file. A sentence
        # with one of the two words is no finding, also not RefTrace's own summary.
        source = "  [Rider only; ReSharper inspection (Rider's own engine; dotnet build never runs it)]"
        findings = [
            "tests/Nami.Tests/PlantedFinding.cs:8: warning CollectionNeverQueried.Local: Content of collection "
            "'seen' is only updated but never used" + source,
            "tests/Nami.Tests/PlantedFinding.cs:9: warning UsingStatementResourceInitialization: Initialize object "
            "properties inside the 'using' statement to ensure that the object is disposed if an exception is "
            "thrown during initialization" + source,
            "(no file): error EntityFramework.NPlusOne.IncompleteDataQuery: Query can return incomplete data"
            + source,
        ]
        sentences = ["Error messages:", "error messages: none", "Warning Summary: 0 of 3",
                     "  Rider inspections  0 errors, 2 warnings  (JetBrains Inspect Code 2026.3.1)",
                     "FAIL  0 errors, 2 warnings"]

        code, shown = quiet_lines(*sentences, *("05:02:45 [DBG] " + line for line in findings), *sentences,
                                  *("   " + line for line in findings))
        self.assertEqual(1, code, shown)
        self.assertEqual(["3 warning or error lines in the output of gate-lines (a repeated line counts once):",
                          *("  " + line for line in findings)], shown[-5:-1])
        self.assertRegex(shown[-1], r"^FAIL gate-lines in \d+s \(exit 1: 3 warning or error lines, listed above\); "
                                    r"status: mise diagnostics$")
        code, shown = quiet_lines(*sentences)
        self.assertEqual(0, code, shown)
        self.assertRegex(shown[-1], r"^PASS gate-lines in \d+s$")
        self.assertEqual([], [line for line in shown if "warning or error line" in line])

    def test_verdict_lists_a_typespec_diagnostic_and_no_sentence(self):
        # The TypeSpec compiler prints a finding as `<file>:<line>:<column> - error <code>: <message>`, and one
        # that has no place as `error <code>: <message>`. A code is in lower case, with hyphens, for a linter's
        # rule also with slashes, and `deprecated` is one word. eng/scripts/quiet.sh lists and counts such a line
        # once, also with the time and level Fallout puts before it. The lines are the pinned compiler's, 1.19.0,
        # seen on 2026-12-10: the first three for findings planted in contracts/main.tsp (the second is a warning
        # that `tsp compile --warn-as-error` prints as an error, as the gate's VerifyContracts step showed it;
        # the third is a linter's warning without that switch), the fourth for `--emit` with an unknown emitter.
        # Until then the step failed and the list above the verdict had none of them. What the compiler and the
        # step print around a finding is no finding, and neither is a sentence with one of the two words: one
        # lower-case word at the line's start is no code, and a time is no file.
        findings = [
            "main.tsp:40:10 - error invalid-ref: Unknown identifier MissingType",
            "main.tsp:42:10 - error deprecated: Deprecated: planted",
            "main.tsp:39:1 - warning @typespec/compiler/unused-using: 'using TypeSpec.Http' is declared but never "
            "used.",
            'error emitter-not-found: Emitter "nosuch-emitter-planted" not found. Make sure to install it with '
            "`npm install nosuch-emitter-planted`.",
        ]
        sentences = ["Diagnostics were reported during compilation:", "> 40 |   value: MissingType;",
                     "     |          ^^^^^^^^^^^", "Found 1 error.", "Found 1 warning.",
                     "CONTRACT GENERATION_FAILED exit=2; files +0 -0 ~0; wire=UNAVAILABLE",
                     "Generator failed: run compile (exit 1).",
                     "$ bun run build:emitters && bun scripts/check-suppressions.mjs && tsp compile main.tsp "
                     "--warn-as-error && bun scripts/emit-schemas.mjs",
                     "check-suppressions: the contract does not compile, so later stages did not run and no "
                     "suppression can be judged.",
                     "error messages: none", "error deprecated: one word", "12:30:45 - error handling: done"]

        code, shown = quiet_lines(*sentences, *("05:31:46 [DBG]   " + line for line in findings), *sentences,
                                  *("     " + line for line in findings))
        self.assertEqual(1, code, shown)
        self.assertEqual(["4 warning or error lines in the output of gate-lines (a repeated line counts once):",
                          *("  " + line for line in findings)], shown[-6:-1])
        self.assertRegex(shown[-1], r"^FAIL gate-lines in \d+s \(exit 1: 4 warning or error lines, listed above\); "
                                    r"status: mise diagnostics$")
        code, shown = quiet_lines(*sentences)
        self.assertEqual(0, code, shown)
        self.assertRegex(shown[-1], r"^PASS gate-lines in \d+s$")
        self.assertEqual([], [line for line in shown if "warning or error line" in line])

    def test_verdict_lists_an_effect_and_no_sentence(self):
        # `ref effects` prints a forbidden effect as MSBuild prints an error, with a code that starts with effects- and
        # has no digits. eng/scripts/quiet.sh lists and counts such a line once, also with the time and level Fallout
        # puts before it. The first line is RefTrace 0.25.0's in the gate's Warnings step on 2026-12-26, on the converter
        # that still read the clock, its path cut to the repository; until then the step failed and the list above the
        # verdict had none. The second is written for this test: a DLL without a PDB has no place. RefTrace's summary is
        # no finding, and neither is a sentence about effects.
        findings = [
            "src/nami.collector.ingestion/OtlpConverter.cs(153,13): error effects-non-determinism: "
            "Nami.Collector.Ingestion.OtlpConverter+Session.ConvertLogs(OpenTelemetry.Proto.Collector.Logs.V1."
            "ExportLogsServiceRequest,System.TimeProvider) has the effect non-determinism: Reads the clock, randomness "
            "or a timer via System.TimeProvider.GetUtcNow.",
            "artifacts/bin/nami/release/nami.collector.ingestion.dll: error effects-filesystem: App.Core.Load() has the "
            "effect filesystem: Reads a file.",
        ]
        sentences = ["nami.collector.ingestion: 114 methods, 66 pure (57.9 %)",
                     "FAIL: 11 forbidden effects in 114 selected methods; forbidden: environment, non-determinism.",
                     "no error effects: none", "an error effects-based view: done"]

        code, shown = quiet_lines(*sentences, *("02:24:17 [DBG] " + line for line in findings), *sentences,
                                  *("   " + line for line in findings))
        self.assertEqual(1, code, shown)
        self.assertEqual(["2 warning or error lines in the output of gate-lines (a repeated line counts once):",
                          *("  " + line for line in findings)], shown[-4:-1])
        self.assertRegex(shown[-1], r"^FAIL gate-lines in \d+s \(exit 1: 2 warning or error lines, listed above\); "
                                    r"status: mise diagnostics$")
        code, shown = quiet_lines(*sentences)
        self.assertEqual(0, code, shown)
        self.assertRegex(shown[-1], r"^PASS gate-lines in \d+s$")
        self.assertEqual([], [line for line in shown if "warning or error line" in line])

    def test_registry_check_uses_cached_pin_without_network(self):
        sys.dont_write_bytecode = True
        sys.path.insert(0, str(ROOT / "registry"))
        import generate
        with tempfile.TemporaryDirectory() as temporary:
            temporary = Path(temporary)
            upstream = temporary / "upstream"
            (upstream / "model").mkdir(parents=True)
            (upstream / "model/registry.yaml").write_text("groups: []\n")
            git("init", "-q", str(upstream))
            git("-C", str(upstream), "add", "model")
            git("-C", str(upstream), "commit", "-q", "-m", "pinned")
            pinned = git("-C", str(upstream), "rev-parse", "HEAD")
            # pinned_model first looks for a checkout next to the repository; none has this name, so it uses the cache.
            sibling = "nami-gate-" + temporary.name
            self.assertFalse((generate.ROOT.parent / sibling).exists())
            cache = temporary / "cache"
            git("clone", "-q", "--no-checkout", str(upstream), str(cache / sibling))
            unreachable = (temporary / "unreachable.git").as_uri()
            git("-C", str(cache / sibling), "remote", "set-url", "origin", unreachable)

            self.assertEqual((pinned, cache / sibling),
                             generate.pinned_model(unreachable, pinned, sibling, cache, temporary / "pinned"))
            self.assertRegex(generate.commit_date(cache / sibling, pinned), r"^\d{4}-\d{2}-\d{2}$")
            self.assertEqual("groups: []\n", (temporary / "pinned/model/registry.yaml").read_text())

            # A pin the cache lacks is still fetched, so against the unreachable remote it fails.
            (upstream / "model/registry.yaml").write_text("groups: [moved]\n")
            git("-C", str(upstream), "commit", "-q", "-a", "-m", "moved")
            moved = git("-C", str(upstream), "rev-parse", "HEAD")
            with self.assertRaisesRegex(RuntimeError, "fetch --depth 1 origin " + moved):
                generate.pinned_model(unreachable, moved, sibling, cache, temporary / "moved")

    def test_a_definition_that_became_a_pointer_has_moved_and_not_vanished(self):
        # Core v1.46.0 moves session.id to another repository this way; "removed, no successor" would be wrong.
        sys.dont_write_bytecode = True
        sys.path.insert(0, str(ROOT / "registry"))
        import conventions
        core = "https://opentelemetry.io/schemas/1.45.0"
        def registry(*keys):
            catalog = [{"key": key, "type": "string", "annotations": {"nami.source_schema": core}} for key in keys]
            return {"attribute_catalog": catalog, "registry": {"attributes": list(range(len(keys))), "metrics": [], "spans": [], "events": []}}
        moved = {"key": "session.id", "deprecated": {"reason": "uncategorized", "note": "Moved."},
                 "annotations": {"dependency_resolution": {"exclude": True}}}
        raw = {"dependencies": {core: {"registry": {"attributes": [moved]}}}}
        states = {"core": {"commit": "b" * 40, "as_of": "2026-12-14"}}

        gone = list(conventions.vanished(registry("session.id", "quiet.one", "kept"), registry("kept"), raw,
                                         {"core": "a" * 40}, states, [], lambda source, name: []))

        self.assertEqual([("quiet.one", "core", "2026-12-14")], [(g["name"], g["specification"], g["on"]) for g in gone])

    @staticmethod
    def _conventions():
        sys.dont_write_bytecode = True
        sys.path.insert(0, str(ROOT / "registry"))
        import conventions
        return conventions

    @staticmethod
    def _registry(*definitions, schema_url=None):
        catalog = [{"key": key, "type": "string", "annotations": {"nami.source_schema": schema}, **extra}
                   for key, schema, extra in definitions]
        return {**({"schema_url": schema_url} if schema_url else {}), "attribute_catalog": catalog,
                "registry": {"attributes": list(range(len(catalog))), "metrics": [], "spans": [], "events": []}}

    def test_a_vanished_name_keeps_what_the_registry_said_and_nami_own_names_never_vanish(self):
        conventions = self._conventions()
        core, nami = "https://opentelemetry.io/schemas/1.45.0", "https://ancplua.github.io/nami/schemas/0.5.0"
        renamed = ("old.key", core, {"deprecated": {"reason": "renamed", "renamed_to": "new.key", "note": "Use `new.key`."}})
        before = self._registry(renamed, ("nami.own", nami, {}), ("kept", core, {}), schema_url=nami)
        states = {"core": {"commit": "b" * 40, "as_of": "2026-12-14"}}

        gone = list(conventions.vanished(before, self._registry(("kept", core, {})), {"dependencies": {}},
                                         {"core": "a" * 40}, states, [], lambda source, name: []))

        self.assertEqual(["old.key"], [g["name"] for g in gone])
        self.assertEqual("new.key", gone[0]["replaced_by"])
        self.assertIn("renamed to `new.key`", gone[0]["note"])
        self.assertIn("Its last note: Use `new.key`.", gone[0]["note"])

    def test_a_removed_successor_that_is_gone_too_is_followed_or_dropped_not_fatal(self):
        conventions = self._conventions()
        core = "https://opentelemetry.io/schemas/1.45.0"
        normalized = self._registry(("a.new", core, {}))
        schema = {"versions": {"1.45.0": {"all": {"changes": [{"rename_attributes": {"attribute_map": {"a.mid": "a.new"}}}]}}}}
        removed = [{"kind": "attribute", "name": "a.old", "specification": "core", "on": "2026-12-14", "note": "Removed.",
                    "replaced_by": "a.mid"},
                   {"kind": "attribute", "name": "b.old", "specification": "core", "on": "2026-12-14", "note": "Removed.",
                    "replaced_by": "b.gone"}]
        sources = {"core": {"version": "1.45.0", "commit": "c" * 40, "as_of": "2026-11-01"},
                   "genai": {"version": "0.2.0", "commit": "d" * 40, "as_of": "2026-12-15"}}

        names = {e["name"]: e for e in conventions.build({"dependencies": {}}, normalized, schema, removed, [], sources,
                                                          {core: "core"})}

        self.assertEqual("a.new", names["a.old"]["replaced_by"])
        self.assertIn("its successor is `a.new`", names["a.old"]["note"])
        self.assertNotIn("replaced_by", names["b.old"])
        self.assertIn("`b.gone` is not valid any more either.", names["b.old"]["note"])


if __name__ == "__main__":
    unittest.main()
