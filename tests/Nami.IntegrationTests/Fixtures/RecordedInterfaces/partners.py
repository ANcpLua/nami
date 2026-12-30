"""Stand-ins for what an ordinary business application talks to and nobody instruments: a PostgreSQL that answers every
statement (one table is locked), an ERP that answers 500, and a payment provider."""
import http.server, socketserver, struct, sys, threading, time

class Database(socketserver.BaseRequestHandler):
    def take(self, count):
        data = b""
        while len(data) < count:
            part = self.request.recv(count - len(data))
            if not part: raise ConnectionError
            data += part
        return data
    def say(self, kind, body=b""):
        self.request.sendall(kind + struct.pack("!i", len(body) + 4) + body)
    def handle(self):
        try:
            while True:
                size = struct.unpack("!i", self.take(4))[0]
                body = self.take(size - 4)
                if struct.unpack("!i", body[:4])[0] in (80877103, 80877104): self.request.sendall(b"N"); continue
                break
            self.say(b"R", struct.pack("!i", 0))
            for key, value in {"server_version": "17.0", "server_encoding": "UTF8", "client_encoding": "UTF8", "DateStyle": "ISO, MDY",
                               "integer_datetimes": "on", "standard_conforming_strings": "on", "TimeZone": "UTC"}.items():
                self.say(b"S", key.encode() + b"\0" + value.encode() + b"\0")
            self.say(b"K", struct.pack("!ii", 1, 1)); self.say(b"Z", b"I")
            sql, failed = "", False
            while True:
                kind = self.take(1); body = self.take(struct.unpack("!i", self.take(4))[0] - 4)
                if kind == b"X": return
                if kind == b"S": failed = False; self.say(b"Z", b"I"); continue
                if kind == b"Q": self.say(b"C", b"OK\0"); self.say(b"Z", b"I"); continue
                if failed: continue
                if kind == b"P":
                    sql = body.split(b"\0")[1].decode()
                    if sql.startswith("UPDATE stock"):
                        failed = True
                        self.say(b"E", b"SERROR\0VERROR\0C55P03\0Mcould not obtain lock on relation \"stock\"\0\0"); continue
                    self.say(b"1")
                elif kind == b"B": self.say(b"2")
                elif kind == b"D":
                    if sql.startswith("SELECT"): self.say(b"T", struct.pack("!h", 1) + b"id\0" + struct.pack("!ihihih", 0, 0, 23, 4, -1, 1))
                    else: self.say(b"n")
                elif kind == b"E":
                    if sql.startswith("SELECT"): self.say(b"D", struct.pack("!hii", 1, 4, 42)); self.say(b"C", b"SELECT 1\0")
                    else: self.say(b"C", b"INSERT 0 1\0")
        except (ConnectionError, OSError):
            pass

class Erp(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    def log_message(self, *_): pass
    def do_POST(self):
        self.rfile.read(int(self.headers.get("Content-Length") or 0)) if self.headers.get("Content-Length") else self.chunks()
        body = b'{"error":"posting period is closed"}'
        self.send_response(500); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
    def chunks(self):
        while (size := int(self.rfile.readline().strip() or b"0", 16)): self.rfile.read(size + 2)
        self.rfile.readline()

class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address, daemon_threads = True, True

for port, handler in ((int(sys.argv[1]), Database), (int(sys.argv[2]), Erp)):
    threading.Thread(target=Server(("127.0.0.1", port), handler).serve_forever, daemon=True).start()
print("ready", flush=True)
threading.Event().wait()
