"""Records what an ordinary business application sends, for InterfacesStatusTests: starts office.cs three times, partners.py and
the phone (sync.main.kts), drives them for a few seconds and writes office.json. The README says what is in it.

usage, with this folder copied out of the repository: dotnet build office.cs -o out && uv run --with opentelemetry-proto record.py
"""
import base64, gzip, http.server, json, os, re, socket, socketserver, subprocess, threading, time, urllib.error, urllib.request

from google.protobuf import json_format
from opentelemetry.proto.collector.logs.v1.logs_service_pb2 import ExportLogsServiceRequest
from opentelemetry.proto.collector.trace.v1.trace_service_pb2 import ExportTraceServiceRequest

HERE = os.path.dirname(os.path.abspath(__file__))
TURNS = 2
received = {"/v1/traces": [], "/v1/logs": [], "/v1/metrics": []}


class Sink(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_):
        pass

    def do_POST(self):
        body = self.rfile.read(int(self.headers["Content-Length"]))
        received[self.path].append(gzip.decompress(body) if self.headers.get("Content-Encoding") == "gzip" else body)
        self.send_response(200)
        self.send_header("Content-Length", "0")
        self.end_headers()


class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address, daemon_threads = True, True


def free():
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]


def ask(method, url, body=None):
    request = urllib.request.Request(url, data=None if body is None else json.dumps(body).encode(), method=method, headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(request, timeout=20) as answer:
            return answer.status
    except urllib.error.HTTPError as error:
        return error.code
    except OSError:
        return None


def run():
    sink, database, erp, api, web, job = (free() for _ in range(6))
    threading.Thread(target=Server(("127.0.0.1", sink), Sink).serve_forever, daemon=True).start()
    settings = dict(os.environ, OTEL_EXPORTER_OTLP_ENDPOINT=f"http://127.0.0.1:{sink}", OTEL_EXPORTER_OTLP_PROTOCOL="http/protobuf",
                    DB_PORT=str(database), ERP_PORT=str(erp), PAYMENTS_PORT="1", API_PORT=str(api), DOTNET_ENVIRONMENT="Production")
    programs = [subprocess.Popen(["python3", f"{HERE}/partners.py", str(database), str(erp)], stdout=subprocess.PIPE)]
    programs[0].stdout.readline()
    for role, name, port in (("api", "orders-api", api), ("web", "backoffice-web", web), ("import", "import-worker", job)):
        programs.append(subprocess.Popen(["dotnet", f"{HERE}/out/office.dll", role, "--urls", f"http://127.0.0.1:{port}"],
                                         env=dict(settings, OTEL_SERVICE_NAME=name), stdout=subprocess.DEVNULL))
    try:
        for port in (api, web):
            while ask("GET", f"http://127.0.0.1:{port}/nothing-here") is None:
                time.sleep(0.1)
        phone = subprocess.Popen(["kotlin", f"{HERE}/sync.main.kts", f"http://127.0.0.1:{api}", f"http://127.0.0.1:{sink}"], stderr=subprocess.DEVNULL)
        for turn in range(TURNS):
            print([ask("GET", f"http://127.0.0.1:{web}/articles"), ask("GET", f"http://127.0.0.1:{web}/new-order"), ask("GET", f"http://127.0.0.1:{api}/api/orders/{turn}"),
                   ask("POST", f"http://127.0.0.1:{api}/api/payments", {"article": 11, "quantity": 2}), ask("POST", f"http://127.0.0.1:{api}/api/stock", {})])
        phone.wait(timeout=60)
        time.sleep(7)
    finally:
        for program in reversed(programs):
            program.terminate()
        for program in programs:
            program.wait(timeout=20)
    return {str(database): "5432", str(api): "8080", str(web): "8081", str(job): "8082"}


def merged(kind, bodies, outer, ports):
    result = []
    for body in bodies:
        message = kind()
        message.ParseFromString(body)
        result += json_format.MessageToDict(message).get(outer, [])
    text = json.dumps(result, ensure_ascii=False)
    # The ports were free ones of that moment; the same everywhere for the same program, so the fixture has the usual ones.
    for found, usual in ports.items():
        text = re.sub(rf'(?<=[:="]){found}(?=[/;"\\ ])', usual, text)
    result = json.loads(text)

    def ids(node):
        if isinstance(node, list):
            for item in node:
                ids(item)
        elif isinstance(node, dict):
            for key, value in node.items():
                if key in ("traceId", "spanId", "parentSpanId"):
                    node[key] = base64.b64decode(value).hex()
                else:
                    ids(value)
    ids(result)
    return {outer: result}


def main():
    ports = run()
    traces = merged(ExportTraceServiceRequest, received["/v1/traces"], "resourceSpans", ports)
    logs = merged(ExportLogsServiceRequest, received["/v1/logs"], "resourceLogs", ports)
    # Of the logs only warnings and worse: the lines of an ordinary request tell nothing of an interface.
    for resource in logs["resourceLogs"]:
        for scope in resource["scopeLogs"]:
            order = ("TRACE", "DEBUG", "INFO")
            scope["logRecords"] = [record for record in scope["logRecords"] if not record.get("severityNumber", "").startswith(tuple(f"SEVERITY_NUMBER_{name}" for name in order))]
        resource["scopeLogs"] = [scope for scope in resource["scopeLogs"] if scope["logRecords"]]
    logs["resourceLogs"] = [resource for resource in logs["resourceLogs"] if resource["scopeLogs"]]
    # A stack trace says where in a library an exception was made; its first lines are enough here.
    text = json.dumps({"traces": traces, "logs": logs}, ensure_ascii=False)
    document = json.loads(text, object_hook=short)
    with open(f"{HERE}/office.json", "w", encoding="utf-8") as file:
        # One record a line, so that a new recording can be compared with the old one.
        file.write(re.sub(r'(\{"(?:traceId|timeUnixNano)": )', r"\n\1", json.dumps(document, ensure_ascii=False)) + "\n")
    print(sum(len(scope["spans"]) for resource in traces["resourceSpans"] for scope in resource["scopeSpans"]), "spans")


def short(node):
    if node.get("key") == "exception.stacktrace":
        node["value"]["stringValue"] = "\n".join(node["value"]["stringValue"].splitlines()[:3])
    return node


if __name__ == "__main__":
    main()
