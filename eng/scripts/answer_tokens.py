#!/usr/bin/env python3
"""What a tool's answer costs the model that reads it, in tokens.

Claude reads the structured content of an answer, so the tokens of that JSON are the price of a call. Until
22 Dec 2026 every span of traces_get carried its whole resource and scope, and a default page ended after about
20 spans; this script is how that was measured before and after, kept so that the next change to a result's shape
is measured too.

It starts nami on ports the operating system chooses, with an empty store in a temporary directory, and sends over
OTLP/HTTP the signed-in Claude Code capture of the integration tests (as recorded, 16 Dec 2026) and one trace of
five services on Kubernetes that this file builds, always the same, with logs and metrics beside it. Then it calls
every tool with its defaults and a window that holds this data, reads every page, and prints for each call the pages, the rows, the bytes and the
tokens. For a trace it also says where the bytes of an answer go, member by member.

Tokens come from Anthropic's token counting endpoint, which counts and generates nothing; the text sent there is the
capture in this repository and the trace built here. Without a key the script prints bytes alone.

usage: ANTHROPIC_API_KEY=... answer_tokens.py --publish artifacts/publish [--model claude-opus-5-6] [--save DIR]
       answer_tokens.py --host 'bun src/nami.mcp/src/main.ts' --engine artifacts/bin/nami/release/nami
"""
import argparse
import collections
import glob
import json
import os
import shlex
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request
from concurrent.futures import ThreadPoolExecutor

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
CAPTURE = os.path.join(ROOT, "tests", "Nami.IntegrationTests", "Fixtures", "ClaudeCodeOtlp", "signed-in")
SHOP_TRACE = "5a0f" * 8
LONG_SESSION = "5a0f0000-0000-4000-8000-000000000001"
WINDOW = "-3650d"
LISTS = {"sources_status": "services", "errors_recent": "groups", "traces_slowest": "traces", "logs_search": "records",
         "changes_recent": "changes", "conventions_check": "names", "sessions_search": "sessions", "interfaces_status": "interfaces"}


def post(url, body, headers):
    request = urllib.request.Request(url, data=body, headers=headers, method="POST")
    with urllib.request.urlopen(request, timeout=120) as response:
        return response.read().decode("utf-8")


def attributes(values):
    def value(item):
        if isinstance(item, bool):
            return {"boolValue": item}
        if isinstance(item, int):
            return {"intValue": str(item)}
        return {"stringValue": item}
    return [{"key": key, "value": value(item)} for key, item in values.items()]


def resource(service, number, version):
    """What the OpenTelemetry .NET SDK sends with its service, process, container and Kubernetes detectors."""
    return {"attributes": attributes({
        "service.name": service, "service.namespace": "shop", "service.version": version,
        "service.instance.id": f"6f1c2d3e-0000-4000-8000-00000000000{number}",
        "deployment.environment.name": "production", "vcs.ref.head.revision": f"{number}" * 40,
        "telemetry.sdk.name": "opentelemetry", "telemetry.sdk.language": "dotnet", "telemetry.sdk.version": "1.22.0",
        "process.pid": 1, "process.runtime.name": ".NET", "process.runtime.version": "11.0.1",
        "container.id": f"{number}c" * 32, "k8s.cluster.name": "shop-eu", "k8s.namespace.name": "shop",
        "k8s.pod.name": f"{service}-7c9f6b5d4-x{number}k2p", "k8s.node.name": f"node-{number}.shop.internal.example"})}


SERVICES = [("shop-web", "4.12.0"), ("orders", "2.7.1"), ("payments", "3.0.4"), ("inventory", "1.9.0"), ("shipping", "1.2.3")]
SERVER, CLIENT, DATABASE, CODE = "Microsoft.AspNetCore", "System.Net.Http", "Npgsql", "Shop.Domain"


def shop(now):
    """One checkout: shop-web calls four services eight times over, and each asks its database."""
    grouped = collections.defaultdict(list)
    count = 0

    def span(service, scope, parent, name, kind, at, took, values, failed=False):
        nonlocal count
        count += 1
        item = {"traceId": SHOP_TRACE, "spanId": f"{count:016x}", "name": name, "kind": kind,
                "startTimeUnixNano": str(now + at * 1_000_000), "endTimeUnixNano": str(now + (at + took) * 1_000_000),
                "attributes": attributes(values), "status": {"code": 2} if failed else {}, "flags": 257}
        if parent:
            item["parentSpanId"] = parent
        if failed:
            item["events"] = [{"name": "exception", "timeUnixNano": str(now + (at + took) * 1_000_000), "attributes": attributes({
                "exception.type": "Shop.Payments.CardDeclinedException", "exception.message": "the card was declined",
                "exception.stacktrace": "Shop.Payments.CardDeclinedException: the card was declined\n   at Shop.Payments.Gateway.Charge(Order order) in Gateway.cs:line 88"})}]
        grouped[(service, scope)].append(item)
        return item["spanId"]

    root = span("shop-web", SERVER, None, "POST /checkout", 2, 0, 900, {
        "http.request.method": "POST", "http.route": "/checkout", "http.response.status_code": 200, "url.path": "/checkout",
        "url.scheme": "https", "server.address": "shop.example", "network.protocol.version": "2", "user_agent.original": "Mozilla/5.0"})
    for step in range(32):
        service = SERVICES[1 + step % 4][0]
        at, failed = 10 + step * 25, step == 22
        call = span("shop-web", CLIENT, root, "POST", 3, at, 22, {
            "http.request.method": "POST", "server.address": service, "server.port": 8080, "url.full": f"http://{service}:8080/v1/items/{step}",
            "http.response.status_code": 502 if failed else 200, "network.protocol.version": "2"}, failed)
        served = span(service, SERVER, call, "POST /v1/items/{id}", 2, at + 1, 20, {
            "http.request.method": "POST", "http.route": "/v1/items/{id}", "http.response.status_code": 502 if failed else 200,
            "url.path": f"/v1/items/{step}", "url.scheme": "http", "server.address": service, "network.protocol.version": "2"})
        work = span(service, CODE, served, "reserve", 1, at + 2, 17, {"shop.item.id": step, "shop.item.count": 1 + step % 3}, failed)
        span(service, DATABASE, work, f"SELECT {service}", 3, at + 3, 9, {
            "db.system.name": "postgresql", "db.namespace": service, "db.query.text": "SELECT id, state FROM items WHERE id = $1",
            "server.address": "postgres.shop.internal.example", "server.port": 5432})
    resources = {service: resource(service, number, version) for number, (service, version) in enumerate(SERVICES, 1)}
    scopes = {SERVER: {"name": SERVER, "version": "11.0.1"}, CLIENT: {"name": CLIENT}, DATABASE: {"name": DATABASE, "version": "11.0.0"},
              CODE: {"name": CODE, "version": "4.12.0"}}
    traces = [{"resource": resources[service], "scopeSpans": [
        {"scope": scopes[scope], "spans": items} for (owner, scope), items in grouped.items() if owner == service]} for service in resources]
    logs = [{"resource": resources[service], "scopeLogs": [{"scope": {"name": "Shop.Domain.Reservations"}, "logRecords": [
        {"timeUnixNano": str(now + index * 1_000_000), "severityNumber": 9, "severityText": "Information",
         "body": {"stringValue": f"reserved item {index} for order {4700 + index}"}, "traceId": SHOP_TRACE, "spanId": f"{4 + index * 4:016x}",
         "attributes": attributes({"ItemId": index, "OrderId": 4700 + index})} for index in range(25)]}]} for service in resources]
    metrics = [{"resource": resources[service], "scopeMetrics": [{"scope": {"name": scope}, "metrics": [
        {"name": name, "unit": "s", "gauge": {"dataPoints": [{"timeUnixNano": str(now), "asDouble": 0.02}]}} for name in names]}
        for scope, names in ((SERVER, ["http.server.request.duration", "http.server.active_requests"]),
                             (CLIENT, ["http.client.request.duration", "http.client.open_connections"]),
                             (DATABASE, ["db.client.operation.duration"]))]} for service in resources]
    return {"traces": {"resourceSpans": traces}, "logs": {"resourceLogs": logs}, "metrics": {"resourceMetrics": metrics}}


def long_session(now):
    """A Claude Code session of 120 Bash commands, one commit in ten, with OTEL_LOG_TOOL_DETAILS=1."""
    records = []
    for index in range(120):
        commit = index % 10 == 9
        command = f'git commit -am "Order {index}"' if commit else f"cd ~/work/shop && dotnet test --filter Category=Orders{index} 2>&1 | tail -n 40"
        values = {"event.name": "tool_result", "session.id": LONG_SESSION, "tool_name": "Bash", "success": "true", "duration_ms": "1240",
                  "tool_use_id": f"toolu_01LONG{index:018d}", "tool_parameters": json.dumps({"bash_command": command.split()[0], "full_command": command})}
        if commit:
            values["vcs.ref.head.revision"] = f"{index:040x}"
        records.append({"timeUnixNano": str(now + index * 5_000_000_000), "body": {"stringValue": "claude_code.tool_result"},
                        "traceId": f"{index // 20 + 1:032x}", "spanId": f"{index + 1:016x}", "attributes": attributes(values)})
    return {"resourceLogs": [{"resource": {"attributes": attributes({"service.name": "claude-code", "service.version": "2.1.348"})},
                              "scopeLogs": [{"scope": {"name": "com.anthropic.claude_code.events", "version": "2.1.348"}, "logRecords": records}]}]}


class Counter:
    """Tokens of a text as the model counts them, without the few that any message costs."""

    def __init__(self, model):
        self.model, self.key = model, os.environ.get("ANTHROPIC_API_KEY", "").strip()
        self.empty = self.ask("x") - 1 if self.key else 0

    def ask(self, text):
        body = json.dumps({"model": self.model, "messages": [{"role": "user", "content": text}]}).encode("utf-8")
        reply = post("https://api.anthropic.com/v1/messages/count_tokens", body, {
            "content-type": "application/json", "x-api-key": self.key, "anthropic-version": "2023-06-01"})
        return json.loads(reply)["input_tokens"]

    def __call__(self, text):
        return self.ask(text) - self.empty if self.key else None


def call(mcp, name, arguments):
    text = post(mcp, json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                                 "params": {"name": name, "arguments": arguments}}).encode("utf-8"),
                {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"})
    data = [line[5:] for line in text.splitlines() if line.startswith("data:")]
    result = json.loads(data[-1] if data else text)["result"]
    if result.get("isError"):
        raise SystemExit(f"{name} refused: {json.dumps(result['content'])[:600]}")
    return result["structuredContent"], result["_meta"]["contract_revision"]


def compact(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def pages(mcp, name, arguments):
    answers, arguments = [], dict(arguments)
    while True:
        answer, revision = call(mcp, name, arguments)
        answers.append(answer)
        if "next_cursor" not in answer:
            return answers, revision
        arguments["cursor"] = answer["next_cursor"]


def rows(name, answer):
    if name == "traces_get":
        return len(answer["trace"].get("spans", []))
    if name == "sessions_get":
        return sum(len(answer["session"].get(item, [])) for item in ("commits", "test_claims", "commands", "tool_calls"))  # commands: until 22 Dec 2026
    if name == "instrumentation_status":
        return len(answer["coverage"]["scopes"])
    return len(answer[LISTS[name]])


def measure(command, tokens, save):
    work = tempfile.mkdtemp(prefix="nami-answer-tokens-")
    ready_file = os.path.join(work, "ready.json")
    environment = dict(os.environ, NAMI_OTLP_AUTH_MODE="Unsecured", NAMI_PORT="0", NAMI_OTLP_PORT="0", NAMI_GRPC_PORT="0",
                       NAMI_DATA_PATH=os.path.join(work, "nami.duckdb"), NAMI_RETENTION_DAYS="0", NAMI_READY_FILE=ready_file)
    for name in ("ANTHROPIC_API_KEY", "NAMI_OTLP_PROJECT_KEYS", "NAMI_PUBLIC_URL", "NAMI_BIND_ADDRESS", "NAMI_SIGN_IN", "PORT"):
        environment.pop(name, None)
    process = subprocess.Popen(command, cwd=ROOT, env=environment, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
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
        for path in sorted(glob.glob(os.path.join(CAPTURE, "*.pb"))):
            with open(path, "rb") as handle:
                post(f"{otlp}/v1/{path.rsplit('-', 1)[1][:-3]}", handle.read(), {"Content-Type": "application/x-protobuf"})
        # The day of the capture, so that the ids and times in the answers cost the same on every run.
        built = [*shop(1_797_400_000_000_000_000).items(), ("logs", long_session(1_797_400_100_000_000_000))]
        for signal, body in built:
            post(f"{otlp}/v1/{signal}", json.dumps(body).encode("utf-8"), {"Content-Type": "application/json"})

        sessions, _ = pages(mcp, "sessions_search", {"since": WINDOW})
        session = max((row for page in sessions for row in page["sessions"] if row["session_id"] != LONG_SESSION),
                      key=lambda row: (row["tool_call_count"], row["session_id"]))
        tool_calls, _ = pages(mcp, "sessions_get", {"session_id": session["session_id"]})
        trace_ids = collections.Counter(row["trace_id"] for page in tool_calls for row in page["session"].get("tool_calls", []) if "trace_id" in row)
        calls = [("Claude Code trace", "traces_get", {"trace_id": trace_ids.most_common(1)[0][0]}),
                 ("shop trace, 5 services", "traces_get", {"trace_id": SHOP_TRACE}),
                 ("", "sources_status", {"since": WINDOW}), ("", "errors_recent", {"since": WINDOW}),
                 ("", "traces_slowest", {"since": WINDOW}), ("25 records a service", "logs_search", {"since": WINDOW, "query": "reserved"}),
                 ("", "changes_recent", {"since": WINDOW}), ("what was sent", "conventions_check", {"since": WINDOW}),
                 ("shop-web", "instrumentation_status", {"since": WINDOW, "service": "shop-web"}),
                 ("claude-code", "instrumentation_status", {"since": WINDOW, "service": "claude-code"}), ("", "interfaces_status", {"since": WINDOW}),
                 ("", "sessions_search", {"since": WINDOW}), ("captured session", "sessions_get", {"session_id": session["session_id"]}),
                 ("120 Bash commands", "sessions_get", {"session_id": LONG_SESSION})]
        print(f"{'tool':24}{'about':26}{'pages':>6}{'rows':>6}{'page 1':>8}{'bytes':>9}{'tokens':>8}{'a row':>8}")
        shown = None
        for about, name, arguments in calls:
            answers, shown = pages(mcp, name, arguments)
            texts, count = [compact(answer) for answer in answers], sum(rows(name, answer) for answer in answers)
            with ThreadPoolExecutor(8) as pool:
                cost = list(pool.map(tokens, texts))
            total = None if None in cost else sum(cost)
            size = sum(len(text.encode("utf-8")) for text in texts)
            each = (total if total is not None else size) / count if count else 0
            print(f"{name:24}{about:26}{len(answers):>6}{count:>6}{rows(name, answers[0]):>8}{size:>9,}{total if total is not None else '-':>8}{each:>8.0f}")
            if name == "traces_get":
                members = collections.Counter()
                for answer in answers:
                    for member, value in answer["trace"].items():
                        if member != "spans":
                            members[f"trace.{member}"] += len(compact(value)) + len(member) + 4
                    for span in answer["trace"]["spans"]:
                        for member, value in span.items():
                            members[f"span.{member}"] += len(compact(value)) + len(member) + 4
                print("    " + ", ".join(f"{member} {size:,}" for member, size in members.most_common(12)))
            if save:
                os.makedirs(save, exist_ok=True)
                for number, text in enumerate(texts, 1):
                    with open(os.path.join(save, f"{name}-{about.split(',')[0].replace(' ', '-') or 'all'}-{number}.json"), "w", encoding="utf-8") as handle:
                        handle.write(text)
        print(f"contract {shown}, tokens of {tokens.model}" if tokens.key else f"contract {shown}, no key: a row is bytes")
    finally:
        process.terminate()
        try:
            process.wait(timeout=30)
        except subprocess.TimeoutExpired:
            process.kill()
        shutil.rmtree(work, ignore_errors=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--publish", help="the folder of a published nami: nami-mcp and the engine nami")
    parser.add_argument("--host", default="bun src/nami.mcp/src/main.ts", help="the MCP server's command, when it is not published")
    parser.add_argument("--engine", help="the engine beside --host")
    parser.add_argument("--model", default="claude-opus-5-6")
    parser.add_argument("--save", help="write each page of each answer into this folder")
    args = parser.parse_args()
    if not args.publish and not args.engine:
        parser.error("--publish or --engine is required")
    publish = os.path.abspath(args.publish) if args.publish else ""
    command = [os.path.join(publish, "nami-mcp"), "--engine", os.path.join(publish, "nami")] if publish \
        else shlex.split(args.host) + ["--engine", os.path.abspath(args.engine)]
    measure(command, Counter(args.model), args.save)


if __name__ == "__main__":
    sys.exit(main())
