#!/usr/bin/env python3
"""What projects at their monthly cap cost a hosted nami in memory, disk and processor time, and what an attack does to it.

Linux with Docker and cgroup v2: it runs the image in a container with a memory limit and reads what the kernel counts
for the container, which is what a host such as Railway bills: anonymous memory, the page cache beside it, and
processor time. The limits of docs/specs/hosted.md were chosen from its numbers.

  cost     projects at their cap: created on the page, filled with log records like Claude Code's, asked by every tool, then
           left alone for a minute, then restarted
  attack   one project filled with the shape that is worst for a tool, asked the worst question, for each of several
           shapes; and the export that once took a machine's memory, against a copy with default settings

It needs room and minutes, so run it on a machine of its own, not beside other work; in 2026-12 it ran on GitHub.

A smaller host is tried with its own size: --memory and --swap in megabytes, --cpus as Docker takes it, and --set for the
settings it would run with.

usage: hosted_cost.py --image NAME --what cost [--projects 10] [--records 40000] [HOST]
       hosted_cost.py --image NAME --what attack [HOST]
HOST:  [--memory 1024] [--swap 0] [--cpus 1] [--set DOTNET_GCHeapHardLimit=0xC000000 ...]
"""
import argparse
import json
import os
import re
import secrets
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request

ORIGIN = "https://nami.example"
ALL = {"since": "-30d", "max_bytes": 49152}


class Host:
    """The size of the container and the settings nami runs with in it."""

    memory, swap, cpus, settings = 1024, 0, None, {}


class Copy:
    """One container and the requests strangers send it."""

    def __init__(self, image, hosted=True, **settings):
        self.name = "nami-cost-" + secrets.token_hex(4)
        environment = {"NAMI_PUBLIC_URL": ORIGIN, "NAMI_BIND_ADDRESS": "0.0.0.0"}
        if hosted:
            environment |= {"NAMI_HOSTED": "on", "NAMI_SIGN_IN": "on", "NAMI_HOSTED_OPERATOR": "nobody", "NAMI_HOSTED_CONTACT": "nobody@nami.example",
                            "NAMI_HOSTED_PROJECTS_PER_DAY": "10000", "NAMI_HOSTED_CPU_PERCENT": "6400"}
        environment |= Host.settings | settings
        run("docker", "volume", "create", self.name)
        run("docker", "run", "-d", "--name", self.name, "--memory", f"{Host.memory}m", "--memory-swap", f"{Host.memory + Host.swap}m",
            *(("--cpus", Host.cpus) if Host.cpus else ()), "-p", "127.0.0.1::5100",
            "-p", "127.0.0.1::4318", "-v", self.name + ":/data", *[part for item in environment.items() for part in ("-e", "=".join(item))], image)
        self.started()

    def started(self):
        inspected = json.loads(run("docker", "inspect", self.name))[0]
        ports = inspected["NetworkSettings"]["Ports"]
        self.http, self.otlp = (f"http://127.0.0.1:{ports[port][0]['HostPort']}" for port in ("5100/tcp", "4318/tcp"))
        self.group = f"/sys/fs/cgroup/system.slice/docker-{inspected['Id']}.scope/"
        for _ in range(200):
            try:
                if self.send("/health")[0] == 200:
                    return
            except OSError:
                pass
            time.sleep(0.1)
        raise SystemExit("nami did not start: " + run("docker", "logs", self.name))

    def restart(self):
        run("docker", "restart", "-t", "20", self.name)
        self.started()

    def send(self, path, body=None, headers=None, base=None):
        request = urllib.request.Request((base or self.http) + path, data=body, headers={"Host": "nami.example"} | (headers or {}))
        try:
            with urllib.request.urlopen(request, timeout=120) as response:
                return response.status, response.read().decode("utf-8", "replace")
        except urllib.error.HTTPError as error:
            return error.code, error.read().decode("utf-8", "replace")

    def project(self, number):
        status, page = self.send("/project", urllib.parse.urlencode({"answer": "create"}).encode(), {
            "Origin": ORIGIN, "Content-Type": "application/x-www-form-urlencoded", "X-Forwarded-For": f"198.51.{number // 250}.{number % 250}"})
        if status != 200:
            raise SystemExit(f"no project: {status} {re.sub('<[^>]+>', ' ', page)[-400:]}")
        return re.search(r"nami_read_[\w-]{43}", page)[0], re.search(r"nami_send_[\w-]{43}", page)[0]

    def export(self, key, signal, document):
        return self.send("/v1/" + signal, json.dumps(document).encode(), {"Content-Type": "application/json", "x-otlp-api-key": key})

    def ask(self, key, tool, arguments):
        started = time.monotonic()
        status, text = self.send("/mcp", json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": tool, "arguments": arguments}}).encode(),
                                 {"Content-Type": "application/json", "Accept": "application/json, text/event-stream", "x-otlp-api-key": key})
        took = round((time.monotonic() - started) * 1000)
        for line in text.splitlines():
            if line.startswith("data:"):
                text = line[5:]
        if status != 200:
            return f"{took} ms, HTTP {status}"
        result = json.loads(text)["result"]
        return f"{took} ms" + (", " + result["content"][0]["text"][:70] if result.get("isError") else "")

    def now(self):
        def number(name):
            with open(self.group + name, encoding="ascii") as handle:
                return handle.read()
        stat = dict(line.split() for line in number("memory.stat").splitlines())
        cpu = dict(line.split() for line in number("cpu.stat").splitlines())
        return {"anon_mb": int(stat["anon"]) >> 20, "file_mb": int(stat["file"]) >> 20, "current_mb": int(number("memory.current")) >> 20,
                "peak_mb": int(number("memory.peak")) >> 20, "swap_mb": int(number("memory.swap.current")) >> 20, "cpu_s": round(int(cpu["usage_usec"]) / 1e6, 1), "oom_kills": dict(line.split() for line in number("memory.events").splitlines())["oom_kill"]}

    def disk_mb(self):
        path = run("docker", "volume", "inspect", "-f", "{{.Mountpoint}}", self.name).strip()
        return int(run("sudo", "du", "-sm", path).split()[0])

    def alive(self):
        return run("docker", "inspect", "-f", "{{.State.Running}} restarts={{.RestartCount}}", self.name).strip()

    def remove(self):
        run("docker", "rm", "-f", self.name)
        run("docker", "volume", "rm", self.name)


def run(*command):
    done = subprocess.run(command, capture_output=True, text=True, check=False)
    if done.returncode != 0:
        raise SystemExit(f"{' '.join(command)[:200]}: {done.stderr[:800]}")
    return done.stdout


def text(key, value):
    return {"key": key, "value": {"stringValue": value}}


def claude_code(project, first, count, total):
    """Log records of the kinds and about the size Claude Code sends, spread over the last ten days."""
    now, records = time.time_ns(), []
    for index in range(first, first + count):
        kind = ("api_request", "tool_result", "tool_decision", "user_prompt")[index % 4]
        records.append({"timeUnixNano": str(now - (total - index) * 864_000_000_000_000 // total), "severityNumber": 9, "body": {"stringValue": "claude_code." + kind},
                        "attributes": [text("user.id", secrets.token_hex(32)), text("session.id", f"{project:08x}-0000-4000-8000-{index // 400:012x}"),
                                       text("organization.id", "0a1b2c3d-0000-4000-8000-000000000000"), text("terminal.type", "iTerm.app"), text("event.name", kind),
                                       text("event.timestamp", "2026-12-22T01:00:00.000Z"), text("prompt.id", secrets.token_hex(16)), text("model", "claude-opus-5-6"),
                                       {"key": "input_tokens", "value": {"intValue": str(index % 9000)}}, {"key": "output_tokens", "value": {"intValue": str(index % 700)}},
                                       {"key": "duration_ms", "value": {"intValue": str(index % 30000)}}, text("tool_name", "Bash"), text("success", "true"),
                                       text("tool_parameters", json.dumps({"bash_command": "git", "full_command": f"git log --oneline -{index} -- src/{secrets.token_hex(8)}"}))]})
    return {"resourceLogs": [{"resource": {"attributes": [text("service.name", "claude-code"), text("service.version", "2.1.354"), text("os.type", "darwin")]},
                              "scopeLogs": [{"scope": {"name": "com.anthropic.claude_code.events"}, "logRecords": records}]}]}


def cost(image, projects, records):
    copy = Copy(image)
    try:
        print("started     ", copy.now(), flush=True)
        keys = []
        for number in range(projects):
            keys.append(copy.project(number))
            for first in range(0, records, 1000):
                status, answer = copy.export(keys[-1][1], "logs", claude_code(number, first, min(1000, records - first), records))
                if status != 200:
                    raise SystemExit(f"refused: {status} {answer[:300]}")
            if number + 1 in (1, 5, 10, 25, 50, projects):
                print(f"{number + 1:3} projects at their cap", copy.now(), "disk", copy.disk_mb(), "MB", flush=True)
        for key in (keys[0], keys[-1]):
            session = f"{keys.index(key):08x}-0000-4000-8000-{3:012x}"
            print("questions   ", {name: copy.ask(key[0], name, arguments) for name, arguments in (
                ("sources_status", {}), ("sessions_search", ALL), ("sessions_get", ALL | {"session_id": session}), ("logs_search", ALL | {"query": "api"}),
                ("errors_recent", ALL), ("conventions_check", ALL), ("instrumentation_status", ALL | {"service": "claude-code"}), ("changes_recent", ALL))}, flush=True)
        print("after them  ", copy.now(), flush=True)
        time.sleep(70)
        print("at rest     ", copy.now(), "disk", copy.disk_mb(), "MB", flush=True)
        copy.restart()
        time.sleep(5)
        print("restarted   ", copy.now(), flush=True)
        before = copy.now()["cpu_s"]
        time.sleep(30)
        print("30 s of rest cost", round(copy.now()["cpu_s"] - before, 2), "s of processor time")
        started = time.monotonic()
        status, _ = copy.send("/project", urllib.parse.urlencode({"answer": "delete", "key": keys[0][0]}).encode(), {"Origin": ORIGIN, "Content-Type": "application/x-www-form-urlencoded"})
        print("deleting one project", status, round(time.monotonic() - started, 2), "s", copy.now(), flush=True)
    finally:
        copy.remove()


def shapes():
    """Shape -> (signal, records of an export, its document, the questions that hurt)."""
    now, token = time.time_ns(), secrets.token_hex
    at = lambda index: str(now - (40000 - index) * 20_000_000)
    logs = lambda records: {"resourceLogs": [{"resource": {"attributes": [text("service.name", "claude-code")]}, "scopeLogs": [{"logRecords": records}]}]}
    result = lambda index, session, size: {"timeUnixNano": at(index), "body": {"stringValue": "claude_code.tool_result"}, "attributes": [
        text("session.id", session), text("event.name", "tool_result"), text("tool_name", "Bash"), text("tool_parameters", json.dumps({"full_command": "dotnet test " + token(size)}))]}
    span = lambda index: {"traceId": "ab" * 16, "spanId": f"{index + 1:016x}", "parentSpanId": f"{index:016x}" if index else "", "name": token(100), "startTimeUnixNano": at(index),
                          "endTimeUnixNano": str(now), "attributes": [text("session.id", "one"), text("gen_ai.operation.name", "execute_tool"), text("x", token(700))], "status": {"code": 2}}
    return {
        "one session of everything": ("logs", 1000, lambda r: logs([result(i, "one", 900) for i in r]), (("sessions_get", ALL | {"session_id": "one"}), ("sessions_search", ALL))),
        "a session for each record": ("logs", 1000, lambda r: logs([result(i, f"s{i}", 900) for i in r]), (("sessions_search", ALL),)),
        "one trace, one long chain": ("traces", 1000, lambda r: {"resourceSpans": [{"resource": {"attributes": [text("service.name", "claude-code")]}, "scopeSpans": [{"spans": [span(i) for i in r]}]}]},
                                      (("traces_get", ALL | {"trace_id": "ab" * 16}), ("traces_slowest", ALL), ("sessions_get", ALL | {"session_id": "one"}))),
        "new names on every record": ("logs", 250, lambda r: logs([{"timeUnixNano": at(i), "body": {"stringValue": "x"}, "attributes": [text(token(4), "v") for _ in range(64)]} for i in r]),
                                      (("conventions_check", ALL), ("sources_status", ALL | {"attributes": [{"key": token(4), "value": "v"} for _ in range(32)]}))),
        "text that matches": ("logs", 1000, lambda r: logs([{"timeUnixNano": at(i), "body": {"stringValue": "needle " + token(1100)}} for i in r]), (("logs_search", ALL | {"query": "needle"}),)),
    }


def attack(image):
    for name, (signal, size, document, questions) in shapes().items():
        copy = Copy(image)
        try:
            read, send = copy.project(0)
            sent, status = 0, 200
            while sent < 40000 and status == 200:
                status, answer = copy.export(send, signal, document(range(sent, min(40000, sent + size))))
                sent += size if status == 200 else 0
            print(f"{name}: {sent} records, then {status} {answer[:110] if status != 200 else ''}", copy.now(), flush=True)
            for tool, arguments in questions:
                print("   ", tool, copy.ask(read, tool, arguments), copy.now(), copy.alive(), flush=True)
        finally:
            copy.remove()
    key = secrets.token_hex(16)
    copy = Copy(image, hosted=False, NAMI_OTLP_PROJECT_KEYS=json.dumps({"own": [{"key": key, "roles": ["ingest", "read"]}]}))
    try:
        large = [text(f"k{index}", secrets.token_hex(64) * 1000) for index in range(7)]
        body = json.dumps({"resourceLogs": [{"resource": {"attributes": large}, "scopeLogs": [{"logRecords": [{"timeUnixNano": str(time.time_ns()), "body": {"stringValue": str(index)}} for index in range(3000)]}]}]}).encode()
        started = time.monotonic()
        status, answer = copy.send("/v1/logs", body, {"Content-Type": "application/json", "x-otlp-api-key": key}, copy.otlp)
        print(f"a self-run copy, {len(body) >> 10} KB with one large resource: {status} in {time.monotonic() - started:.2f} s {answer[:120]}", copy.now(), copy.alive(), flush=True)
    finally:
        copy.remove()


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--image", required=True)
    parser.add_argument("--what", choices=("cost", "attack"), required=True)
    parser.add_argument("--projects", type=int, default=10)
    parser.add_argument("--records", type=int, default=40000)
    parser.add_argument("--memory", type=int, default=Host.memory)
    parser.add_argument("--swap", type=int, default=Host.swap)
    parser.add_argument("--cpus")
    parser.add_argument("--set", action="append", default=[], metavar="NAME=VALUE")
    arguments = parser.parse_args()
    Host.memory, Host.swap, Host.cpus = arguments.memory, arguments.swap, arguments.cpus
    Host.settings = dict(setting.split("=", 1) for setting in arguments.set)
    if not os.path.exists("/sys/fs/cgroup/cgroup.controllers"):
        parser.error("this needs Linux with cgroup v2; run it on such a machine")
    if arguments.what == "cost":
        cost(arguments.image, arguments.projects, arguments.records)
    else:
        attack(arguments.image)


if __name__ == "__main__":
    main()
