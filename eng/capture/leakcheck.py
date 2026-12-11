# /// script
# requires-python = ">=3.12"
# dependencies = ["opentelemetry-proto==1.45.2"]
# ///
"""The second privacy check of a scrubbed capture, independent of scrub.py's replacement table.

    uv run eng/capture/leakcheck.py <raw-dir> <scrubbed-dir> [<value> ...]

scrub.py checks its output for the real values its table replaced, so a value the table never learned, such as
an account id under another key than user.account_id, passes that check. This script takes what to look for from
the raw capture instead: every id-like value in the decoded bodies and in the CLI's *.stdout.json, the raw bytes of
every trace and span id, the paths, user, names and hosts of environment.json, this machine's user, home and host
name, and the values named on the command line. None of them may be in any file under <scrubbed-dir>, in any
letter case. scrub.py runs check() on its temporary folder before the files replace the fixture.

What it finds is printed by kind and length, never as the value.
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
# is looked for in the scrubbed files.
TOKENS = [
    ("e-mail address", re.compile(r"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+")),
    ("UUID", re.compile(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")),
    ("40-digit hex value", re.compile(r"(?<![0-9a-fA-F])[0-9a-fA-F]{40}(?![0-9a-fA-F])")),
    ("64-digit hex value", re.compile(r"(?<![0-9a-fA-F])[0-9a-fA-F]{64}(?![0-9a-fA-F])")),
    ("Anthropic id", re.compile(r"(?<![0-9A-Za-z])(?:req|toolu|srvtoolu|msg|file|batch)_[0-9A-Za-z]{12,}")),
    ("account id", re.compile(r"(?<![0-9A-Za-z])user_[0-9A-Za-z]{12,}")),
    ("agent id", re.compile(r"(?<![0-9A-Za-z])a[0-9a-f]{16}(?![0-9A-Za-z])")),
    ("local path", re.compile(r"/(?:Users|private|var|tmp)/[^\s\"'\\]+")),
]
ID_JSON = re.compile(r'"(?:traceId|spanId|parentSpanId)": "([^"]+)"')


def raw_values(raw, extra=()):
    """What to look for: {value: kind} for text, and the raw bytes of every trace and span id."""
    values = {}
    identifiers = set()

    def add(value, kind, shortest=6):
        if isinstance(value, str) and len(value) >= shortest:
            values.setdefault(value, kind)

    def scan(text):
        for kind, pattern in TOKENS:
            for match in pattern.findall(text):
                add(match, kind)

    for name in ("not-signed-in", "signed-in"):
        for path in sorted(glob.glob(os.path.join(raw, name, "*.bin"))):
            message = REQUESTS[os.path.basename(path).removesuffix(".bin").split("-", 1)[1]]()
            message.ParseFromString(open(path, "rb").read())
            text = json_format.MessageToJson(message)
            scan(text)
            for encoded in ID_JSON.findall(text):
                identifiers.add(base64.b64decode(encoded))
        for path in sorted(glob.glob(os.path.join(raw, name, "*.stdout.json"))):
            text = open(path).read()
            scan(text)
            result = json.loads(text)
            for key in ("session_id", "uuid"):
                add(result.get(key), "CLI id")

    environment = json.load(open(os.path.join(raw, "environment.json")))
    for key in ("repository", "repositoryAsGiven", "temporaryDirectory", "home"):
        add(environment.get(key), "path from environment.json")
    for host in environment.get("hosts", []):
        if host != "localhost":
            add(host, "host name")
    for name in [environment.get("user", ""), *environment.get("names", [])]:
        for part in [name, *name.split()]:
            add(part, "name from environment.json", shortest=4)

    add(getpass.getuser(), "user of this machine", shortest=4)
    add(os.path.expanduser("~"), "home of this machine")
    host = socket.gethostname()
    for part in (host, host.split(".")[0]):
        if part != "localhost":
            add(part, "host name of this machine")
    for value in extra:
        add(value, "value named on the command line", shortest=4)
    return values, {identifier for identifier in identifiers if identifier}


def check(raw, scrubbed, extra=()):
    """One line per file and kind of value found under scrubbed, and the counts of what was looked for and where."""
    values, identifiers = raw_values(raw, extra)
    lowered = {value.encode().lower(): kind for value, kind in values.items()}
    files = sorted(path for path in glob.glob(os.path.join(scrubbed, "**", "*"), recursive=True)
                   if os.path.isfile(path))
    failures = []
    for path in files:
        content = open(path, "rb").read()
        lower = content.lower()
        where = os.path.relpath(path, scrubbed)
        for value, kind in lowered.items():
            if value in lower:
                failures.append(f"{where}: leakcheck found a raw {kind} ({len(value)} bytes)")
        for identifier in identifiers:
            if identifier in content:
                failures.append(f"{where}: leakcheck found the raw bytes of a trace or span id")
    return sorted(set(failures)), (len(values), len(identifiers), len(files))


def main():
    if len(sys.argv) < 3:
        raise SystemExit(__doc__)
    failures, (values, identifiers, files) = check(sys.argv[1], sys.argv[2], sys.argv[3:])
    print("\n".join(failures + [f"{values} values and {identifiers} raw ids looked for in {files} files: "
                                f"{len(failures)} found"]))
    raise SystemExit(1 if failures else 0)


if __name__ == "__main__":
    main()
