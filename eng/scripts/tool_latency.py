#!/usr/bin/env python3
"""What an export and a tool call cost a published nami in wall time, as the stored spans grow.

A tool call takes a snapshot, and a snapshot must answer the same for as long as it lives. Until 14 Dec 2026 the
first export after a tool call paid for that with a compressed copy of every row of the project: 435 ms and
10.7 MB at 120,000 spans, growing with the rows stored and with the calls. Since e00d5bd rows carry the number of
the write that stored them and a snapshot reads up to its own number (VersionedTable.cs). This script is how the
first was found and the second was checked, kept so that the next change to the write path or to a tool's
statement is measured.

It starts the published host and engine on ports the operating system chooses, with an empty store in a temporary
directory, and sends over OTLP/HTTP JSON: spans in batches of 2,000 (one in a hundred with an error status and an
exception event) and, with every batch, 200 log records. At each size it measures, per pass:

  writes  exports only. No tool is called, so no snapshot is ever live: a 2,000-span export, a one-span export
          and a one-record log export.
  tools   each of the seven tools that read any sender's telemetry, without snapshot_id (it takes a snapshot,
          which is a write of its own) and with the snapshot_id of an earlier call (it reads what that snapshot
          read, after later writes); a one-span export directly after a tool call; and one-span exports while
          those snapshots live. sessions_search and sessions_get need Claude Code's telemetry and are not timed;
          conventions_check is timed twice, as the work list and with three names (conventions_check_names).

It is a measurement, not a gate: wall time depends on the machine and on what else runs on it. Run it on a quiet
machine against a Release publish (./eng/build.sh PublishNative --Configuration Release). To compare two builds,
run them in turn into one file, several rounds, and read --compare: it prints the median of each round and the
smallest value either build reached, which is the number least touched by other work on the machine.

usage: tool_latency.py --publish artifacts/publish [--label text] [--passes writes,tools] [--sizes 20000,60000,120000]
                       [--rounds 1] [--jsonl out.jsonl]
       tool_latency.py --compare out.jsonl
"""
import argparse
import collections
import json
import os
import secrets
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request

QUERY = ("SELECT o.id, o.total, i.sku FROM orders o JOIN order_items i ON i.order_id = o.id "
         "WHERE o.id = ? AND o.tenant = ? ORDER BY i.position") * 2
JSON = {"Content-Type": "application/json"}


def post(url, body, headers):
    request = urllib.request.Request(url, data=body, headers=headers, method="POST")
    started = time.perf_counter()
    with urllib.request.urlopen(request, timeout=300) as response:
        text = response.read().decode("utf-8")
        return response.status, text, (time.perf_counter() - started) * 1000


def spans(count):
    """An export of spans that each are a trace of their own, spread over the last 50 minutes."""
    now = time.time_ns()
    items = []
    for index in range(count):
        start = now - (index % 3000) * 1_000_000_000 - 5_000_000_000
        failed = index % 100 == 99
        span = {
            "traceId": secrets.token_hex(16), "spanId": secrets.token_hex(8),
            "name": "GET /orders/{id}", "kind": 2,
            "startTimeUnixNano": str(start), "endTimeUnixNano": str(start + 42_000_000 + index % 977 * 1_000_000),
            "attributes": [
                {"key": "http.request.method", "value": {"stringValue": "GET"}},
                {"key": "http.route", "value": {"stringValue": "/orders/{id}"}},
                {"key": "http.response.status_code", "value": {"intValue": "500" if failed else "200"}},
                {"key": "server.address", "value": {"stringValue": "shop.internal.example"}},
                {"key": "db.query.text", "value": {"stringValue": QUERY}},
            ],
            "status": {"code": 2} if failed else {},
        }
        if failed:
            span["events"] = [{"name": "exception", "timeUnixNano": str(start + 1_000_000), "attributes": [
                {"key": "exception.type", "value": {"stringValue": "OrderLookupFailed%d" % (index % 7)}},
                {"key": "exception.message", "value": {"stringValue": "the order service did not answer in time"}}]}]
        items.append(span)
    body = {"resourceSpans": [{
        "resource": {"attributes": [{"key": "service.name", "value": {"stringValue": "shop"}}]},
        "scopeSpans": [{"scope": {"name": "tool_latency"}, "spans": items}]}]}
    return json.dumps(body).encode("utf-8"), items[0]["traceId"]


def logs(count):
    now = time.time_ns()
    records = []
    for index in range(count):
        at = now - (index % 3000) * 1_000_000_000 - 5_000_000_000
        text = "payment declined for order %d" % index if index % 10 == 9 else "order %d accepted for tenant 7" % index
        records.append({"timeUnixNano": str(at), "observedTimeUnixNano": str(at), "severityNumber": 9,
                        "severityText": "INFO", "body": {"stringValue": text},
                        "attributes": [{"key": "tenant", "value": {"stringValue": "seven"}}]})
    body = {"resourceLogs": [{
        "resource": {"attributes": [{"key": "service.name", "value": {"stringValue": "shop"}}]},
        "scopeLogs": [{"scope": {"name": "tool_latency"}, "logRecords": records}]}]}
    return json.dumps(body).encode("utf-8")


def export(otlp, signal, body):
    status, text, took = post(otlp + "/v1/" + signal, body, JSON)
    if status != 200:
        raise SystemExit(f"{signal} export refused: {status} {text[:300]}")
    return took


def tool(mcp, name, arguments):
    body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                       "params": {"name": name, "arguments": arguments}}).encode("utf-8")
    _status, text, took = post(mcp, body, dict(JSON, Accept="application/json, text/event-stream"))
    payload = None
    for line in text.splitlines():
        if line.startswith("data:"):
            payload = json.loads(line[5:])
    if payload is None:
        payload = json.loads(text)
    if "error" in payload:
        raise SystemExit(f"{name} failed: {json.dumps(payload)[:400]}")
    result = payload["result"]
    if result.get("isError"):
        raise SystemExit(f"{name} refused: {json.dumps([text.get('text') for text in result.get('content', [])])[:400]}")
    return result["structuredContent"], took


def stats(values):
    ordered = sorted(values)
    return {"med": round(ordered[len(ordered) // 2], 1), "min": round(ordered[0], 1), "n": len(ordered)}


def measure(publish, label, which, sizes, emit):
    work = tempfile.mkdtemp(prefix="nami-tool-latency-")
    data, ready_file = os.path.join(work, "nami.duckdb"), os.path.join(work, "ready.json")

    def size():
        return sum(os.path.getsize(data + suffix) for suffix in ("", ".wal") if os.path.exists(data + suffix))

    environment = dict(os.environ, NAMI_OTLP_AUTH_MODE="Unsecured", NAMI_PORT="0", NAMI_OTLP_PORT="0",
                       NAMI_GRPC_PORT="0", NAMI_DATA_PATH=data, NAMI_RETENTION_DAYS="0", NAMI_READY_FILE=ready_file)
    for name in ("NAMI_OTLP_PROJECT_KEYS", "NAMI_PUBLIC_URL", "NAMI_BIND_ADDRESS", "PORT"):
        environment.pop(name, None)
    process = subprocess.Popen([os.path.join(publish, "nami-mcp"), "--engine", os.path.join(publish, "nami")],
                               env=environment, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    try:
        deadline = time.time() + 60
        while not os.path.exists(ready_file):
            if process.poll() is not None:
                raise SystemExit("nami ended: " + process.stderr.read().decode("utf-8")[:1200])
            if time.time() > deadline:
                raise SystemExit("nami did not become ready within 60 s")
            time.sleep(0.1)
        with open(ready_file, encoding="utf-8") as handle:
            ready = json.load(handle)
        mcp, otlp = ready["mcp"], ready["otlp_http"]

        def one_span():
            return export(otlp, "traces", spans(1)[0])

        stored, trace = 0, None
        for target in sizes:
            bulk = []
            while stored < target:
                body, trace = spans(2000)
                bulk.append(export(otlp, "traces", body))
                export(otlp, "logs", logs(200))
                stored += 2000
            row = {"label": label, "pass": which, "spans": target, "export_2000_spans": stats(bulk),
                   "export_1_span": stats([one_span() for _ in range(25)]),
                   "export_1_log": stats([export(otlp, "logs", logs(1)) for _ in range(25)])}
            if which == "tools":
                # label: (tool, arguments). conventions_check runs twice: the work list, and three names asked for.
                # Cutting the asked names out before unnest made the second slower, not faster (2026-12-16, DuckDB
                # 2.0.1: 107 -> 129 ms at 120,000 spans): reading the JSON keys is the cost, not the grouping.
                calls = {"sources_status": ("sources_status", {}), "errors_recent": ("errors_recent", {}),
                         "traces_slowest": ("traces_slowest", {"limit": 5}), "changes_recent": ("changes_recent", {}),
                         "interfaces_status": ("interfaces_status", {}),
                         "conventions_check": ("conventions_check", {}),
                         "conventions_check_names": ("conventions_check", {"names": ["http.method", "gen_ai.system", "service.name"]}),
                         "traces_get": ("traces_get", {"trace_id": trace}), "logs_search": ("logs_search", {"query": "payment"})}
                kept = None
                for label, (name, arguments) in calls.items():
                    took = []
                    for _ in range(9):
                        answer, milliseconds = tool(mcp, name, arguments)
                        took.append(milliseconds)
                        kept = kept or answer["snapshot_id"]
                    row[label] = stats(took)
                before, after_call = size(), []
                for _ in range(9):
                    tool(mcp, "sources_status", {})
                    after_call.append(one_span())
                row["export_1_span_after_tool_call"] = stats(after_call)
                row["store_growth_9_calls_9_exports_bytes"] = size() - before
                for label, (name, arguments) in calls.items():
                    row[label + "_kept_snapshot"] = stats(
                        [tool(mcp, name, dict(arguments, snapshot_id=kept))[1] for _ in range(9)])
                row["export_1_span_snapshots_live"] = stats([one_span() for _ in range(25)])
            row["store_bytes"] = size()
            emit(row)
    finally:
        process.terminate()
        try:
            process.wait(timeout=30)
        except subprocess.TimeoutExpired:
            process.kill()
        shutil.rmtree(work, ignore_errors=True)


def compare(path):
    seen = collections.defaultdict(lambda: collections.defaultdict(list))
    labels = []
    with open(path, encoding="utf-8") as handle:
        for line in handle:
            if not line.strip():
                continue
            row = json.loads(line)
            if row["label"] not in labels:
                labels.append(row["label"])
            for key, value in row.items():
                if isinstance(value, dict) and "med" in value:
                    seen[(row["pass"], key)][(row["spans"], row["label"])].append((value["med"], value["min"]))
                elif key.endswith("bytes"):
                    seen[(row["pass"], key)][(row["spans"], row["label"])].append((value, value))
    print("medians of each round, then the smallest value of any round; ms unless the name says bytes")
    print(f"{'pass':6} {'measurement':38} {'spans':>7} | " + " | ".join(f"{label:>28}" for label in labels))
    for (which, key), cells in sorted(seen.items()):
        for spans_stored in sorted({stored for stored, _ in cells}):
            columns = []
            for label in labels:
                rounds = cells.get((spans_stored, label), [])
                if not rounds:
                    columns.append("-")
                elif key.endswith("bytes"):
                    columns.append("/".join(f"{value:,}" for value, _ in rounds))
                else:
                    columns.append("/".join(f"{median:g}" for median, _ in rounds) +
                                   f"  min {min(low for _, low in rounds):g}")
            print(f"{which:6} {key:38} {spans_stored:>7} | " + " | ".join(f"{column:>28}" for column in columns))


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--publish", help="the folder of a published nami: nami-mcp and the engine nami")
    parser.add_argument("--label", default="build")
    parser.add_argument("--passes", default="writes,tools")
    parser.add_argument("--sizes", default="20000,60000,120000")
    parser.add_argument("--rounds", type=int, default=1)
    parser.add_argument("--jsonl", help="append one line a size to this file")
    parser.add_argument("--compare", metavar="JSONL", help="print the table of a file earlier runs wrote")
    args = parser.parse_args()
    if args.compare:
        compare(args.compare)
        return
    if not args.publish:
        parser.error("--publish or --compare is required")
    publish = os.path.abspath(args.publish)
    for needed in ("nami-mcp", "nami"):
        if not os.path.exists(os.path.join(publish, needed)):
            parser.error(f"{publish} holds no {needed}: publish first (./eng/build.sh PublishNative --Configuration Release)")
    passes = [name for name in args.passes.split(",") if name]
    if any(name not in ("writes", "tools") for name in passes):
        parser.error("--passes takes writes, tools or both")

    def emit(row):
        line = json.dumps(row)
        print(line, flush=True)
        if args.jsonl:
            with open(args.jsonl, "a", encoding="utf-8") as handle:
                handle.write(line + "\n")

    for _ in range(args.rounds):
        for which in passes:
            measure(publish, args.label, which, [int(value) for value in args.sizes.split(",")], emit)


if __name__ == "__main__":
    sys.exit(main())
