# /// script
# requires-python = ">=3.12"
# dependencies = ["opentelemetry-proto==1.46.2"]
# ///
"""Checks scrub.py and leakcheck.py on made-up captures, and the checks that need no table on the fixture in the
repository.

    uv run eng/capture/test_scrub.py

Run it after changing either script and before scrubbing a new capture. It needs no recording and no network
beyond uv's package cache. Every id, path, name and host below is made up; none of them came from a recording. One
test plants this machine's user, home and host name into a temporary folder; it writes them nowhere else.
"""
import getpass
import json
import os
import socket
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from opentelemetry.proto.collector.logs.v1.logs_service_pb2 import ExportLogsServiceRequest
from opentelemetry.proto.common.v1.common_pb2 import AnyValue, KeyValue

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import leakcheck  # noqa: E402
import scrub  # noqa: E402

FIXTURE = os.path.join(os.path.dirname(os.path.dirname(HERE)), "tests", "Nami.IntegrationTests", "Fixtures",
                       "ClaudeCodeOtlp")
ENVIRONMENT = {
    "repository": "/private/tmp/nami-capture.MADEUP/repo",
    "repositoryAsGiven": "/tmp/nami-capture.MADEUP/repo",
    "temporaryDirectory": "/private/tmp",
    "home": "/Users/jdoe",
    "signedInSessions": ["s1", "s2", "s3"],
    "user": "jdoe",
    "names": ["Jane Doe", "Jürgen Müller"],
    "hosts": ["Build-Host-7"],
}
TRACE_ID = "4bf92f3577b34da6a3ce929d0e0e4736"  # the examples of the W3C Trace Context
SPAN_ID = "00f067aa0ba902b7"
# Ids under the keys the table learns them by, as a signed-in session sends them.
SIGNED_IN = [
    ("user.email", "jane.doe@example.invalid"),
    ("user.account_id", "user_01MADEUPACCOUNT0001"),
    ("agent_id", "a0123456789abcdef"),
    ("request_id", "req_011MADEUPREQUEST00000001"),
    ("tool_use_id", "toolu_01MADEUPTOOLUSE0000001"),
    ("gen_ai.response.id", "msg_01MADEUPMESSAGE00000001"),
    ("vcs.ref.head.revision", "0123456789abcdef0123456789abcdef01234567"),
    ("tool_parameters", json.dumps({"full_command": "cat /private/tmp/nami-capture.MADEUP/repo/calc.py",
                                    "description": "user_prompt and file_path are no ids"})),
]
ANTHROPIC_ID = "server tool use, message, file or batch id that is no placeholder is left"
# (what, key, value, the leaked part of the value, the messages that name it). Each passed scrub.py before
# 11 Dec 2026 with exit 0. The ids have the 12 characters after their prefix that FORBIDDEN asks for at least.
LEAKS = [
    ("an account id under another key", "anthropic.account_id", "user_01MADEUPLK01", "user_01MADEUPLK01",
     ["an account id that is no placeholder is left", "leakcheck found a raw account id"]),
    ("an agent id in a text", "note", "started worker a9f3e2d1c0b4a5860", "a9f3e2d1c0b4a5860",
     ["an agent id that is no placeholder is left", "leakcheck found a raw agent id"]),
    ("a server tool use id", "note", "srvtoolu_01MADEUPLK01", "srvtoolu_01MADEUPLK01",
     [ANTHROPIC_ID, "leakcheck found a raw Anthropic id"]),
    ("a file id", "note", "file_01MADEUPLK01", "file_01MADEUPLK01", [ANTHROPIC_ID, "leakcheck found a raw Anthropic id"]),
    ("a batch id", "note", "batch_01MADEUPLK01", "batch_01MADEUPLK01",
     [ANTHROPIC_ID, "leakcheck found a raw Anthropic id"]),
    ("a host name in another letter case", "note", "seen on BUILD-HOST-7", "BUILD-HOST-7",
     ["a real host name is left", "leakcheck found a raw host name"]),
    # In tool_parameters the line break is the two characters \n, so FORBIDDEN sees an id after a letter and lets it
    # pass; leakcheck decodes the JSON inside the string first.
    ("an account id after a line break in a command", "tool_parameters",
     json.dumps({"full_command": "git commit -m fix\nuser_01MADEUPLK02"}), "user_01MADEUPLK02",
     ["leakcheck found a raw account id"]),
]


def body(session, attributes):
    request = ExportLogsServiceRequest()
    resource = request.resource_logs.add()
    resource.resource.attributes.append(KeyValue(key="service.name", value=AnyValue(string_value="claude-code")))
    scope = resource.scope_logs.add()
    scope.scope.name = "com.anthropic.claude_code.events"
    record = scope.log_records.add()
    record.time_unix_nano = 1795471439887000000
    record.body.string_value = "claude_code.tool_result"
    record.trace_id = bytes.fromhex(TRACE_ID)
    record.span_id = bytes.fromhex(SPAN_ID)
    for key, value in [("session.id", session), ("user.id", "9" * 64), *attributes]:
        record.attributes.append(KeyValue(key=key, value=AnyValue(string_value=value)))
    return request.SerializeToString(deterministic=True)


def cli_id(number):
    """The uuid of the CLI's result of the number-th session, which nothing but its *.stdout.json holds."""
    return f"22222222-3333-4444-8555-{number:012d}"


def capture(raw, leak=None):
    """A raw capture as capture.sh writes it: two sessions not signed in, s1 to s3 signed in; leak goes into A."""
    raw = Path(raw)
    raw.mkdir()
    (raw / "environment.json").write_text(json.dumps(ENVIRONMENT))
    sessions = {"not-signed-in": ["A", "B"], "signed-in": ENVIRONMENT["signedInSessions"]}
    for folder, labels in sessions.items():
        (raw / folder).mkdir()
        (raw / folder / "claude-version.txt").write_text("2.1.331 (Claude Code)\n")
        for number, label in enumerate(labels, start=1 if folder == "not-signed-in" else 11):
            session = f"11111111-2222-4333-8444-{number:012d}"
            attributes = SIGNED_IN if folder == "signed-in" else []
            if leak and label == "A":
                attributes = [leak]
            (raw / folder / f"{number:05d}-logs.bin").write_bytes(body(session, attributes))
            (raw / folder / f"{number:05d}-logs.meta.json").write_text(json.dumps({
                "path": "/v1/logs", "content_type": "application/x-protobuf", "content_encoding": None,
                "user_agent": "OTel-OTLP-Exporter-JavaScript/0.208.0", "received_at": "2026-11-23T22:03:43.603156+00:00",
                "received_at_unix_nano": 1795471423603156000}))
            (raw / folder / f"{label}.stdout.json").write_text(json.dumps({
                "session_id": session, "uuid": cli_id(number), "subtype": "success",
                "is_error": False, "terminal_reason": "completed", "num_turns": 1, "duration_ms": 1000,
                "duration_api_ms": 800, "total_cost_usd": 0.001, "subagent_stats": {"spawned": 0},
                "modelUsage": {"claude-haiku-5-5": {"inputTokens": 1, "outputTokens": 2, "cacheReadInputTokens": 3,
                                                    "cacheCreationInputTokens": 4, "costUSD": 0.001}}}))


def run(script, *arguments):
    return subprocess.run([sys.executable, os.path.join(HERE, script), *arguments], capture_output=True, text=True)


class ScrubTests(unittest.TestCase):
    def test_a_capture_without_leaks_is_written_and_passes_leakcheck(self):
        with tempfile.TemporaryDirectory() as temporary:
            raw, out = os.path.join(temporary, "raw"), os.path.join(temporary, "out")
            capture(raw)
            scrubbed = run("scrub.py", raw, out)
            self.assertEqual(0, scrubbed.returncode, scrubbed.stdout + scrubbed.stderr)
            self.assertEqual(13, sum(len(files) for _, _, files in os.walk(out)))
            checked = run("leakcheck.py", raw, out)
            self.assertEqual(0, checked.returncode, checked.stdout + checked.stderr)
            self.assertIn("in 13 files: 0 found", checked.stdout)

    def test_each_leak_fails_names_its_kind_prints_no_value_and_changes_nothing(self):
        for what, key, value, leaked, messages in LEAKS:
            with self.subTest(what), tempfile.TemporaryDirectory() as temporary:
                raw, out = os.path.join(temporary, "raw"), os.path.join(temporary, "out")
                capture(raw, (key, value))
                os.makedirs(out)
                Path(out, "kept.txt").write_text("kept")
                scrubbed = run("scrub.py", raw, out)
                self.assertEqual(1, scrubbed.returncode, scrubbed.stdout + scrubbed.stderr)
                for message in messages:
                    self.assertIn(message, scrubbed.stdout)
                self.assertNotIn(leaked.lower(), (scrubbed.stdout + scrubbed.stderr).lower())
                self.assertEqual(["kept.txt"], os.listdir(out))

    def test_leakcheck_finds_each_kind_of_value_in_any_letter_case(self):
        planted = {
            "e-mail address": "jane.doe@example.invalid",
            "local path": "/private/tmp/nami-capture.MADEUP/repo/calc.py",
            "UUID": cli_id(1),  # only in A.stdout.json, not signed in
            "name from environment.json": "Müller",
            "host name": "Build-Host-7",
            "user of this machine": getpass.getuser(),
            "home of this machine": os.path.expanduser("~"),
            "host name of this machine": socket.gethostname(),
        }
        with tempfile.TemporaryDirectory() as temporary:
            raw, scrubbed = os.path.join(temporary, "raw"), Path(temporary, "scrubbed")
            capture(raw)
            scrubbed.mkdir()
            for number, value in enumerate(planted.values()):
                (scrubbed / f"{number}.json").write_text(f'"{value.upper()}"', encoding="utf-8")
            (scrubbed / "ids.pb").write_bytes(b"\x0a\x10" + bytes.fromhex(TRACE_ID))
            failures, _ = leakcheck.check(raw, str(scrubbed))
        for number, (kind, value) in enumerate(planted.items()):
            if len(value) >= 4:
                with self.subTest(kind):
                    self.assertTrue(any(line.startswith(f"{number}.json: leakcheck found a raw {kind} (")
                                        for line in failures), failures)
        self.assertIn("ids.pb: leakcheck found the raw bytes of a trace or span id", failures)

    def test_the_fixture_in_the_repository_passes_the_checks_that_need_no_table(self):
        files = [os.path.join(FIXTURE, folder, name) for folder in ("not-signed-in", "signed-in")
                 for name in sorted(os.listdir(os.path.join(FIXTURE, folder)))]
        self.assertEqual(97, len(files))
        for path in files:
            with self.subTest(os.path.relpath(path, FIXTURE)):
                self.assertEqual([], scrub.file_failures(path))


if __name__ == "__main__":
    unittest.main()
