# /// script
# requires-python = ">=3.12"
# dependencies = ["opentelemetry-proto==1.45.2"]
# ///
"""The second privacy check of a scrubbed capture, independent of scrub.py's replacement table.

    uv run eng/capture/leakcheck.py <raw-dir> <scrubbed-dir> [<value> ...]

scrub.py checks its output for the real values its table replaced, so a value the table never learned, such as
an account id under another key than user.account_id, passes that check. This script takes what to look for from
the raw capture instead: every id-like value in the strings of the decoded bodies and of the CLI's *.stdout.json
(also inside a string that holds JSON), the raw bytes of every trace and span id, the paths, user, names and hosts
of environment.json, this machine's user, home and host name, and the values named on the command line. None of
them may be in any file under <scrubbed-dir>, in any letter case. scrub.py runs check() on its temporary folder
before the files replace the fixture.

What it finds is printed by kind and length, never as the value. A value named on the command line stays in the
shell's history.
"""
import base64
import getpass
import glob
import json
import os
import re
import socket
import sys

from google.protobuf import json_format
from opentelemetry.proto.collector.logs.v1.logs_service_pb2 import ExportLogsServiceRequest
from opentelemetry.proto.collector.metrics.v1.metrics_service_pb2 import ExportMetricsServiceRequest
from opentelemetry.proto.collector.trace.v1.trace_service_pb2 import ExportTraceServiceRequest

REQUESTS = {"logs": ExportLogsServiceRequest, "metrics": ExportMetricsServiceRequest,
            "traces": ExportTraceServiceRequest}
# Written without looking at scrub.py's patterns, and broader where that is cheap: every match in the raw capture
# is looked for in the scrubbed files. An id directly after a letter or a digit is not taken, so that a word that
# ends in "user" does not make an id.
TOKENS = [
    ("e-mail address", re.compile(r"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+")),
    ("UUID", re.compile(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")),
    ("40-digit hex value", re.compile(r"(?<![0-9a-fA-F])[0-9a-fA-F]{40}(?![0-9a-fA-F])")),
    ("64-digit hex value", re.compile(r"(?<![0-9a-fA-F])[0-9a-fA-F]{64}(?![0-9a-fA-F])")),
    ("Anthropic id", re.compile(r"(?<![0-9A-Za-z])(?:req|toolu|srvtoolu|msg|file|batch)_[0-9A-Za-z]{12,}")),
    ("account id", re.compile(r"(?<![0-9A-Za-z])user_[0-9A-Za-z]{12,}")),
    ("agent id", re.compile(r"(?<![0-9A-Za-z])a[0-9a-f]{16}(?![0-9A-Za-z])")),
    # The private places of a Mac or a Linux machine: home folders and temporary files, not /var/log or /usr.
    ("local path", re.compile(r"(?:/Users/|/home/|/private/|/var/folders/|/tmp/)[^\s\"'\\]+")),
]
ID_KEYS = ("traceId", "spanId", "parentSpanId")


def strings(node):
    """Every string inside node, decoded, and every string inside a string that holds JSON."""
    if isinstance(node, dict):
        for value in node.values():
            yield from strings(value)
    elif isinstance(node, list):
        for item in node:
            yield from strings(item)
    elif isinstance(node, str):
        yield node
        if node.lstrip().startswith(("{", "[")):
            try:
                inner = json.loads(node)
            except ValueError:
                return
            yield from strings(inner)


def identifiers(node):
    """The raw bytes of every trace, span and parent span id inside a message as MessageToDict gives it."""
    if isinstance(node, dict):
        for key, value in node.items():
            if key in ID_KEYS and isinstance(value, str):
                yield base64.b64decode(value)
            else:
                yield from identifiers(value)
    elif isinstance(node, list):
        for item in node:
            yield from identifiers(item)


def raw_values(raw, extra=()):
    """What to look for: {value: kind} for text, and the raw bytes of every trace and span id."""
    values = {}
    ids = set()

    def add(value, kind, shortest=6):
        if isinstance(value, str) and len(value) >= shortest:
            values.setdefault(value, kind)

    def scan(node):
        for text in strings(node):
            for kind, pattern in TOKENS:
                for match in pattern.findall(text):
                    add(match, kind)

    for name in ("not-signed-in", "signed-in"):
        for path in sorted(glob.glob(os.path.join(raw, name, "*.bin"))):
            message = REQUESTS[os.path.basename(path).removesuffix(".bin").split("-", 1)[1]]()
            with open(path, "rb") as file:
                message.ParseFromString(file.read())
            tree = json_format.MessageToDict(message)
            scan(tree)
            ids.update(identifiers(tree))
        for path in sorted(glob.glob(os.path.join(raw, name, "*.stdout.json"))):
            with open(path) as file:
                result = json.load(file)
            scan(result)
            for key in ("session_id", "uuid"):
                add(result.get(key), "CLI id")

    with open(os.path.join(raw, "environment.json")) as file:
        environment = json.load(file)
    for key in ("repository", "repositoryAsGiven", "temporaryDirectory", "home"):
        add(environment.get(key), "path from environment.json")
    for host in environment.get("hosts", []):
        if host != "localhost":
            add(host, "host name", shortest=4)
    for name in [environment.get("user", ""), *environment.get("names", [])]:
        for part in [name, *name.split()]:
            add(part, "name from environment.json", shortest=4)

    add(getpass.getuser(), "user of this machine", shortest=4)
    add(os.path.expanduser("~"), "home of this machine")
    host = socket.gethostname()
    for part in (host, host.split(".")[0]):
        if part != "localhost":
            add(part, "host name of this machine", shortest=4)
    for value in extra:
        add(value, "value named on the command line", shortest=4)
    return values, {identifier for identifier in ids if identifier}


def check(raw, scrubbed, extra=()):
    """One line per file and kind of value found under scrubbed, and the counts of what was looked for and where."""
    values, ids = raw_values(raw, extra)
    # casefold, not bytes.lower(): a name such as Müller is also found as MÜLLER. A .json file escapes letters
    # outside ASCII; its .pb holds them as UTF-8, so a scrubbed folder shows such a value there.
    folded = {value.casefold(): kind for value, kind in values.items()}
    files = sorted(path for path in glob.glob(os.path.join(scrubbed, "**", "*"), recursive=True)
                   if os.path.isfile(path))
    failures = []
    for path in files:
        with open(path, "rb") as file:
            content = file.read()
        text = content.decode("utf-8", "replace").casefold()
        where = os.path.relpath(path, scrubbed)
        for value, kind in folded.items():
            if value in text:
                failures.append(f"{where}: leakcheck found a raw {kind} ({len(value)} characters)")
        for identifier in ids:
            if identifier in content:
                failures.append(f"{where}: leakcheck found the raw bytes of a trace or span id")
    return sorted(set(failures)), (len(values), len(ids), len(files))


def main():
    if len(sys.argv) < 3:
        raise SystemExit(__doc__)
    failures, (values, ids, files) = check(sys.argv[1], sys.argv[2], sys.argv[3:])
    print("\n".join(failures + [f"{values} values and {ids} raw ids looked for in {files} files: "
                                f"{len(failures)} found"]))
    raise SystemExit(1 if failures else 0)


if __name__ == "__main__":
    main()
