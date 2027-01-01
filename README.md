# nami

New here, agent or human? [docs/next.md](docs/next.md) says what nami is for, what works and what comes next.

nami is an agent-operated application debugging stack: compile-time instrumentation,
configured observation lifetimes, its own OpenTelemetry collector, DuckDB-backed analysis
and read-only MCP tools. The product is a remote Claude connector
([decision 0001](docs/decisions/0001-remote-connector-and-who-pays.md)). nami serves MCP
clients, such as Claude Code, that start it over stdio or connect over Streamable HTTP, with a project
key unless the local `Unsecured` mode is on. The sign-in that Claude on the web and in the desktop app
needs ([decision 0002](docs/decisions/0002-sign-in-is-built-into-nami.md)) is built since 2026-12-22 and
off by default; from those two apps it has not been tried yet. There is no dashboard or human-facing
analysis UI. Tomo is an example developer whose application an agent investigates, not the only
supported application.

The runtime is **TypeScript/Bun MCP + C#/.NET 11 NativeAOT engine**, connected locally by
private streams/pipes. TypeSpec generates the shared C#/TypeScript wire contracts and JSON Schemas;
Weaver supplies the semantic vocabulary, its stability and successors. A common release need not be one native file.
See the [PRD](docs/prd/nami.md), [architecture](docs/architecture.yaml) and
[migration checklist](docs/checklist.md). The permanent decisions are in
[docs/decisions](docs/decisions/README.md).

The transport migration is implemented; the EndToEnd suite runs through the TypeScript host
and published native engine. Compile-time instrumentation of supported applications and
observation lifetimes are required product scope. Of the application path one vertical slice exists
since 2026-12-16: a native application without a line of instrumentation whose model call and MCP tool
call reach nami as one trace ([design and evidence](docs/specs/instrumentation.md)); no package is
published, and observation lifetimes are not wired in yet.
Nami's existing self-instrumentation covers its own operations and does not replace that scope.
Nami has no product SDK or public CLI; launcher arguments and engineering scripts operate the
service and its tests. The binding I1–I18 and D1–D6 requirements and their limits are in the
[request/response review](docs/prd/nami-request-response-review.md); implementation and actual
test evidence, limits and remaining work are mapped per requirement in the
[I1–I18 / D1–D6 evidence matrix](docs/integration/requirement-evidence.md). The checklist
summarizes progress, including the outstanding evidence for the Claude connector.

## Two surfaces

| Surface | Used by | What it is |
| --- | --- | --- |
| OTLP | Instrumented OpenTelemetry producers | Standard OTLP/HTTP (protobuf or JSON) and OTLP/gRPC; ingestion requires no Nami-specific producer SDK. |
| MCP | Agents | Read-only tools over stdio or Streamable HTTP; MCP `2026-07-28`, stateless, no protocol session. |

The TypeScript supervisor starts the native engine and owns its private, bounded JSONL streams.
MCP uses stdio or Streamable HTTP; the engine exposes OTLP. No internal REST analysis endpoint is needed.

Stdio carries no credential: it works only with `NAMI_OTLP_AUTH_MODE=Unsecured` and reads the `default` project.
With `NAMI_OTLP_AUTH_MODE=ApiKey`, the default, the host refuses `--stdio` at start; use
Streamable HTTP with a project-bound read credential.

## Connect an agent

Publish the native engine (`nami`) and the AOT-compiled MCP host (`nami-mcp`, built with Bun
`--compile --aot --trim`) together. Neither executable requires an installed .NET runtime or Bun
at runtime; the engine loads the DuckDB library beside it. Publishing needs the .NET SDK, Bun, and
the platform's native toolchain (on Linux, `clang` and `zlib1g-dev`).

nami runs natively on macOS and Linux. On Windows it runs in WSL2 (the Linux build) or as the Linux
container under Docker Desktop; there is no native Windows build.

```bash
./eng/build.sh PublishNative --Configuration Release
```

**stdio.** Claude Code starts nami and speaks MCP over its stdin and stdout:

```bash
claude mcp add --env NAMI_OTLP_AUTH_MODE=Unsecured --transport stdio nami -- "$PWD/artifacts/publish/nami-mcp" --engine "$PWD/artifacts/publish/nami" --stdio
```

**Streamable HTTP.** Run nami yourself; MCP is at `http://127.0.0.1:5100/mcp`:

```bash
NAMI_OTLP_AUTH_MODE=Unsecured "$PWD/artifacts/publish/nami-mcp" --engine "$PWD/artifacts/publish/nami"
claude mcp add --transport http nami http://127.0.0.1:5100/mcp
```

**The wave.** In Claude Code (2.1.287 or later) `/plugin install nami-wave --marketplace ANcpLua/nami` adds a mod that asks the connected
nami after each command that ran, with each message and before Claude ends such a turn, and tells Claude in one line how many new errors
and error logs the program recorded, whether or not the command's output shows them. Name the program's service in the project's
`.claude/settings.json`: `{ "env": { "NAMI_SERVICE": "shop-orders" } }`. What is sent and what silence means:
[docs/specs/wave.md](docs/specs/wave.md).

nami listens on loopback unless `NAMI_BIND_ADDRESS` says otherwise. `NAMI_OTLP_AUTH_MODE=Unsecured`
lets local producers send and local agents read without a key. It is on only when that variable
says so, whatever the environment name, and only on loopback: with `NAMI_BIND_ADDRESS` set to
anything but `127.0.0.1` or `::1`, nami refuses to start in it and names what to set instead.
The default is `ApiKey`, which needs project keys (below). The store is the DuckDB file `NAMI_DATA_PATH`, by
default `nami.duckdb` in the working directory, guarded by exclusive OS lockfiles (`<data-path>.lock`,
`<data-dir>/.nami.lock`, and `<temp-dir>/.nami-temp.lock` when `NAMI_DB_TEMP_DIR` is set) acquired before
DuckDB opens the database. `NAMI_DB_MEMORY_LIMIT` (for example `2GB`, `512MB`, `1GiB`, or `50%`) caps the
memory DuckDB uses for that store; invalid syntax fails startup. Safe headroom is defined as a ceiling of
75 % of effective available memory (`min(cgroup limit, host available memory)` when a Linux cgroup limit
is read from `/sys/fs/cgroup/memory.max` or `/sys/fs/cgroup/memory/memory.limit_in_bytes`, otherwise host
available memory), floored at 64 MiB when available memory exceeds 64 MiB and 100 % when at or below
64 MiB. Any explicit `NAMI_DB_MEMORY_LIMIT` above that ceiling is capped to it (formatted as whole MiB, at
least `1MiB`) with a warning. When `NAMI_DB_MEMORY_LIMIT` is unset inside a cgroup memory-capped container,
nami sets DuckDB's `memory_limit` to that same ceiling to leave headroom for the NativeAOT engine and
`nami-mcp`; outside a cgroup limit, DuckDB's own default applies (80 % of machine memory). Each nami process binds the OTLP ports and holds
its store open, so for several MCP clients at once, run one supervisor and connect them over
Streamable HTTP. `/health` on the MCP port reports native-engine readiness. A non-loopback MCP
listener requires `NAMI_PUBLIC_URL`; on Railway its public domain is used automatically. The
container runs the same two-process stack ([architecture](docs/architecture.yaml)).

nami starts its engine with `DOTNET_GCgen0size=0x1000000`, a 16 MiB budget for the .NET garbage
collector's youngest generation, which keeps the engine's memory under load lower; to choose
another value, set `DOTNET_GCgen0size` yourself (hexadecimal bytes) and nami passes yours on; the
older spelling `COMPlus_GCgen0size` counts the same. An empty `DOTNET_GCgen0size=` turns nami's
default off: the engine then runs with the runtime's own gen0 budget.

**Ports chosen by the operating system.** `NAMI_PORT` (MCP), `NAMI_OTLP_PORT` (OTLP/HTTP) and
`NAMI_GRPC_PORT` (OTLP/gRPC) each accept `0`: the operating system then picks a free port, so
several nami processes start side by side without anyone probing for ports. To learn the ports,
name a ready manifest with `--ready-file <path>` or `NAMI_READY_FILE`; with `NAMI_PORT=0` nami does
not start without one, because nothing else names the MCP port:

```json
{"mcp":"http://127.0.0.1:40123/mcp","otlp_http":"http://127.0.0.1:40124","otlp_grpc":"http://127.0.0.1:40125","data_path":"/work/nami.duckdb","pid":12345}
```

The file exists only while that nami is ready. A stale file left by an earlier, exited run is removed
before the engine starts, while a manifest whose `pid` belongs to another live process is left intact so
a contending `nami-mcp` does not unlink a running instance's manifest before hitting the store lock; the
new one is written under another name and renamed into place once the engine has reported the addresses it
bound and the MCP listener is bound, so a reader sees no file or the whole file; nami removes its own
manifest when it stops. The URLs are the bound ones; a wildcard address is written as
loopback, and with `--stdio` `mcp` is `null`. The store stays where `NAMI_DATA_PATH` says;
`data_path` reports it as an absolute path. With `NAMI_OTLP_PORT=0` nami does not export its own
telemetry, because that exporter needs the port before the listener is bound. Inside a
container the manifest names the container's own ports; the ports on the host are what
`docker port <container>` prints. The image's health check asks `NAMI_PORT`; with `NAMI_PORT=0` it
reads the MCP URL from the manifest named by `NAMI_READY_FILE`, so set the variable there, not the
option.

## Run in a container

The image (`src/nami/Dockerfile`) holds the same two processes. They run as the user `app` (1654);
the program files in `/app` belong to root, so the process can write to `/data` but cannot change
its own engine (`nami`) or MCP host (`nami-mcp`). The image holds no debug symbols; `docker build -f src/nami/Dockerfile
--target symbols --output type=local,dest=symbols .` writes those of the same build into a folder.
Inside the container nami listens
on every interface, so two things that a loopback process on your machine does without are required:
project keys, because `Unsecured` is refused on any address but loopback and the container does not
pass `--stdio`, and `NAMI_PUBLIC_URL`, the origin at which you reach MCP. Publish the ports on the
host's loopback only:

```bash
docker build -f src/nami/Dockerfile -t nami .
docker volume create nami-data
docker run -d --name nami \
  -p 127.0.0.1:5100:5100 -p 127.0.0.1:4318:4318 -p 127.0.0.1:4317:4317 \
  -v nami-data:/data \
  -e NAMI_PUBLIC_URL=http://127.0.0.1:5100 \
  -e NAMI_OTLP_PROJECT_KEYS='{"default":[{"key":"<ingest key>","roles":["ingest"]},{"key":"<read key>","roles":["read"]}]}' \
  nami
claude mcp add --transport http nami http://127.0.0.1:5100/mcp --header "x-otlp-api-key: <read key>"
```

- **Keys.** nami issues no keys; you choose them. `NAMI_OTLP_PROJECT_KEYS` is a JSON object from
  project name to its keys, each with the roles `ingest`, `read` or both. Make two long random
  strings, for example with `openssl rand -hex 32`: producers send the ingest key and the agent
  sends the read key, both in the `x-otlp-api-key` header
  (`OTEL_EXPORTER_OTLP_HEADERS=x-otlp-api-key=<ingest key>` for an OpenTelemetry SDK). A request
  without a key is answered 401, one with a key that lacks the role 403.
- **Sign-in.** Claude on the web and in the desktop app connects only through a sign-in (OAuth), not
  with a key in a header. `NAMI_SIGN_IN=on` makes nami its own authorization server: add the address of
  `/mcp` in Claude without any header, and Claude opens a page of nami that asks for the project's read
  key. Each read key then needs at least 32 characters, and a proxy of your own in front of nami has to
  set `X-Forwarded-For`, by which wrong keys are counted. It is off by default, the header keeps working
  beside it, and [docs/specs/sign-in.md](docs/specs/sign-in.md) says how it works and what was tried.
- **`NAMI_PUBLIC_URL`.** An HTTPS origin, or a plain HTTP origin on `localhost`, `127.0.0.1` or
  `[::1]` for a port published on this machine. nami answers MCP and `/health` only when the
  request's `Host`, and its `Origin` if a browser sent one, name this machine or that origin; a page
  of another site, or a name rebound to your machine, gets 403 before any key is looked at. The
  wildcard address nami binds inside the container (`0.0.0.0`) is not such a name: it is refused as
  `Host`, as `Origin` and as `NAMI_PUBLIC_URL`. One request is answered under a foreign `Host`:
  `GET /health` under `healthcheck.railway.app`, which is how Railway's deploy check asks; `/mcp`
  under that name gets 403 like any other.
- **`Host` and `Origin`.** `Host` is compared by name, without its port. An `Origin` on
  `localhost`, `127.0.0.1` or `[::1]` passes on any port, over HTTP or HTTPS: it is a page of this
  machine. Any other `Origin` has to be `NAMI_PUBLIC_URL` itself, in scheme, host and port: with
  `https://nami.example`, a page at `http://nami.example` or at `https://nami.example:8443` gets 403.
- **OTLP/HTTP.** The export paths (`/v1/traces`, `/v1/logs`, `/v1/metrics`) follow the same rules.
  An `Origin` is judged like on `/mcp`, with the origins of `NAMI_OTLP_CORS_ALLOWED_ORIGINS` added;
  an exporter sends none. `Host` is judged where no key is asked (`NAMI_OTLP_AUTH_MODE=Unsecured`):
  there an export under any other name than this machine's, the bound address or the host of
  `NAMI_PUBLIC_URL` gets 403, so a page whose name was rebound to your machine cannot write into the
  store. With keys the key admits an export under whatever name a producer reaches nami by.
  OTLP/gRPC has no such check: no browser speaks HTTP/2 without TLS.
- **A host port chosen by Docker** (`-p 127.0.0.1::5100`, read it with `docker port nami 5100/tcp`)
  works with the same setting: `NAMI_PUBLIC_URL=http://127.0.0.1:5100` names this machine, so it
  stays right whatever port the host side gets.
- Every connection reaches the container from Docker's bridge, never from 127.0.0.1, so nami cannot
  tell local clients from others there: the key, not the address, is what admits a request.

**With Compose, and on Windows.** `compose.yaml` in the repository root is the same setup: the
three ports on `127.0.0.1`, the named volume, a stop budget of 25 seconds inside a grace period of
30. Put `NAMI_OTLP_PROJECT_KEYS=...` into a file `.env` beside it, then:

```bash
docker compose up -d --build
```

The same command works in PowerShell and in a WSL2 shell. Claude Code connects to
`http://127.0.0.1:5100/mcp` with the read key, as above; the container never speaks stdio, so
`--transport stdio` does not apply to it. Applications export to
`http://127.0.0.1:4318` (OTLP/HTTP) or `127.0.0.1:4317` (OTLP/gRPC) with the ingest key.

**One writer per store.** The store is one DuckDB file, and the engine guards its database file, data
directory, and configured `NAMI_DB_TEMP_DIR` with exclusive OS lockfiles before opening DuckDB. A second
nami sharing the same database file, data directory, or `NAMI_DB_TEMP_DIR`—for example a second container
on the same volume—does not start: its engine ends with "Could not set lock on file" and the first keeps
running. Keep the store
in a named volume, as above, and do not bind-mount a host folder for it: on Docker Desktop a shared
Windows or macOS folder passes through a file-sharing layer that does not keep that lock reliably.
For several agents, connect them all to the one running nami. If an OpenTelemetry Collector sits in
front, cap its batch as described under [Send telemetry](#send-telemetry)
(`send_batch_max_size: 512`).

**Updating.** If you may want to go back, copy the store first, while nami is stopped (the file `NAMI_DATA_PATH`
names, and the `.wal` beside it if there is one). Since pull request 226 (2027-01-01) nami drops the tables
`metric_points` and `metric_exemplars`, which earlier versions rebuild before they are ready, and with many
measurements that takes longer than the 30 seconds an engine has to start (two million took seven minutes at
background priority): an earlier version then ends with "Native engine startup timed out." each time, a later one
starts again, and nothing is lost.

**Stopping.** `NAMI_STOP_BUDGET_SECONDS` (default 8, from 1 to 3600, in decimal digits only) is how
long a stop may take.
On SIGTERM or SIGINT nami closes MCP and tells the engine to stop. During the first five eighths of
the budget the engine still answers the exports it is working on; then it aborts what is left, lets
the store finish the write it is in, and ends. At the end of the budget an engine that still runs
is killed. An export is acknowledged only after its write, so a stop loses nothing that was
acknowledged; an export that got 503 or lost its connection was not, and its sender retries it.
A retry of an export that nami had already stored adds nothing: a span is one row a trace and span
id, a data point one row a series, time and content, a log record one row a content and place in
its request. Two equal log records of one request are two rows; a sender that batches its log
records anew before it retries sends them at other places, and they are stored a second time.
Whoever stops nami must wait longer than the budget. Docker waits 10 seconds unless told
otherwise, which fits the default; for a longer budget raise both together, for example
`-e NAMI_STOP_BUDGET_SECONDS=25` with `docker stop -t 30` (Compose: `stop_grace_period: 30s`).

**Deploy on Railway.** A prebuilt multi-architecture image (`ghcr.io/ancplua/nami:latest`, `linux/amd64` and `linux/arm64`) and a one-click Railway template ([template page](https://railway.com/deploy/nami), [deployment guide](docs/deploy-railway.md)) are available:

[![Deploy on Railway](https://railway.com/button.svg)](https://railway.com/deploy/nami?referralCode=tvvO17&utm_medium=integration&utm_source=template&utm_campaign=generic)

If you deploy with this button, Railway pays us a share of what you pay them: up to 25% of what this template's usage costs, and, if you open your Railway account through the link, 15% of your invoices in the first 12 months. It costs you nothing extra and helps fund nami; a new account gets 20 USD in Railway credits. Deploying the same container yourself, there or anywhere else, works exactly the same.

## Send telemetry

Any OpenTelemetry SDK exports to nami with its standard settings:

| Transport | Endpoint | SDK settings |
| --- | --- | --- |
| OTLP/HTTP, protobuf or JSON | `http://127.0.0.1:4318` (`/v1/traces`, `/v1/logs`, `/v1/metrics`) | `OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4318`, `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf` |
| OTLP/gRPC | `127.0.0.1:4317` | `OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4317`, `OTEL_EXPORTER_OTLP_PROTOCOL=grpc` |

All three land in the same rows. What the tools can answer comes from the resource and the records:

- `service.name` is what every tool's `service` argument filters on. A resource without it is
  counted as a problem of its project, not dropped; the tools call its service `unknown`.
- In authenticated mode the credential selects the project; a conflicting `nami.project.id`
  resource value is refused. Tool arguments and unverified metadata never select another project.
- `vcs.ref.head.revision`, `service.version`, `deployment.environment.name` and `cicd.*` on the
  resource are what `changes_recent` reports when they change.
- Three things count as an error in `errors_recent`: a log record that carries an exception (`exception.type` or
  `exception.message`, as .NET's `LogError(exception, …)` and Python's `logging.exception(…)` send it, or the event name
  `exception`), unless it is at DEBUG or TRACE (`log_event`); a span event named `exception` (`span_event`); and a span with
  status `error` that no exception explains (`span_status`), beside whatever else was logged in it. An exception on a span
  and in the logs written inside it is one error ([how that is decided](docs/specs/agent-tools.md#what-counts-as-an-error)). So
  pass the exception to the logger: a line at ERROR or FATAL without one is only counted, in `error_logs_without_exception`. A
  log record without a severity number has the severity its text names, where nami knows the name.
- Telemetry is stored as it was sent: keys, types, containers, event fields and content. What a
  sender captures is decided at the source, not by nami. Ingest changes a record in two ways only:
  the credential stage, and size bounds.
- The size bounds are nami's own receiver policy. One attribute value keeps 256 KiB as nami stores
  it: a longer string is cut between characters and ends in `…[truncated]`, and a larger bytes value
  is dropped. Arrays, maps and their nesting are bounded as the value table under "What one export
  request may hold" shows. A span, event, link, log record and scope keep 128 attributes; one record
  keeps 1 MiB of attributes. What a bound removes is added to the record's dropped attributes count. A
  record over a limit keeps its session, usage and cost attributes first and then its smallest
  attributes, whatever order they were sent in. A span status message keeps 1024 bytes.
  `docs/prd/nami.md`, row R6, has the policy in full, the settings and the five points where it
  differs from the attribute limits OpenTelemetry defines for SDKs.
- No token or password is stored. Every string nami keeps (attribute keys and values on every
  carrier, log bodies, names, status messages) first passes one credential stage, whatever key or
  field carries it. The stage replaces what it recognises with `[REDACTED]` and leaves the rest of
  the string: user information, query and fragment of a URL, each with `[REDACTED]` in its place;
  the value assigned to a credential name (`password=`, `token:`, `api_key=`, `secret=`,
  `Authorization:`); the value of a command-line flag with such a name (`--password x`,
  `--api-key=x`) and the password of `curl -u`, `mysql -p…` and `sshpass -p`; `Bearer` and `Basic`
  values; JSON Web Tokens; tokens with a known prefix (`sk-`, `ghp_`, `github_pat_`, `glpat-`,
  `xoxb-`, `xoxp-`, `AKIA`); and the whole value of an attribute or JSON member whose own name is a
  credential name (`http.request.header.authorization`, `"password": ...`), a number included. A user
  name or user id is no credential and stays. A string that is a JSON
  document is redacted leaf by leaf and stays JSON. The stage recognises shapes: a credential of no
  such shape is not found, so it lowers the risk and is no guarantee. It runs at ingest, so
  `logs_search` cannot find text it removed.

### What one export request may hold

nami stores telemetry as it was sent. What it bounds is what one request may cost it (nami receiver policy; compare
the SDK limits in the OpenTelemetry Common Specification). A request over a bound of the first table is refused
whole and nothing of it is stored: OTLP/HTTP answers `413` with an OTLP `Status` that names the bound, OTLP/gRPC
answers `RESOURCE_EXHAUSTED` without `RetryInfo`. By OTLP an exporter does not send such a request again. Protobuf that no OTLP exporter writes (a group,
a tag or length of more than five bytes or more than 32 bits) is refused with `400` or `INVALID_ARGUMENT`, and fields OTLP does not
define are read past and not kept.

| Bound of one request | Default | Setting |
| --- | --- | --- |
| Bytes on the wire, compressed or not | 16 MiB | `NAMI_INGEST_MAX_REQUEST_BYTES` |
| Bytes after decompression | 16 MiB | `NAMI_INGEST_MAX_DECOMPRESSED_BYTES` |
| Protobuf messages of every type: containers, records, attributes and their values | 50,000 | `NAMI_INGEST_MAX_REQUEST_MESSAGES` |
| Records, the messages stored as rows of their own: spans, log records, metric data points, exemplars | 3,000 | `NAMI_INGEST_MAX_REQUEST_RECORDS` |
| Scalar elements: over protobuf the elements of repeated scalar fields such as histogram bucket counts and every string or bytes field, over JSON every member name, string, number, boolean and null | 1,000,000 | `NAMI_INGEST_MAX_REQUEST_ELEMENTS` |
| Bytes the request comes to in the store. Counted twice, and refused by either: as sent, with a copy of the resource, the scope and the metric for each span, log record and data point and the attributes the resource's entities name with their `id_keys`; and as its rows hold it, where JSON writes some characters longer | 32 MiB | `NAMI_INGEST_MAX_STORED_BYTES` |

nami ingests one request at a time (`NAMI_INGEST_MAX_CONCURRENT_REQUESTS`, default 1) under an aggregate
in-flight wire-byte budget (`NAMI_INGEST_MAX_IN_FLIGHT_BYTES`, default 64 MiB, range 1 byte to 1 GiB). A
request waits for its slot and byte budget before its body is read, five seconds at most
(`NAMI_INGEST_MAX_WAIT_SECONDS`); then it is turned away with an answer an exporter retries: `503` with
`Retry-After: 1`, or gRPC `UNAVAILABLE`. In-range requests with a declared `Content-Length` reserve
`min(Content-Length, NAMI_INGEST_MAX_IN_FLIGHT_BYTES)` (`Content-Length: 0` reserves 0 bytes); a request
declaring a `Content-Length` larger than `NAMI_INGEST_MAX_REQUEST_BYTES` reserves 0 bytes (while still
acquiring a concurrency slot) so it proceeds to permanent HTTP `413` refusal (or gRPC `RESOURCE_EXHAUSTED`
for oversized gRPC messages); unknown-length requests (chunked HTTP or gRPC) reserve
`min(NAMI_INGEST_MAX_REQUEST_BYTES, NAMI_INGEST_MAX_IN_FLIGHT_BYTES)` against the byte budget and wait
accordingly. Records timestamped more than `NAMI_INGEST_MAX_FUTURE_CLOCK_SKEW_SECONDS` (default 300,
range 0–86,400) ahead of collector receipt time—including spans carrying a future-dated span event and
metric data points carrying a future-dated exemplar—are rejected via OTLP `partialSuccess` and counted in
`nami.collector.records.rejected` (`nami.record.rejection.reason=future_timestamp`). The same skew bound
is wired into DuckDB retention to prune future-dated spans (`end_time_unix_nano`) and metric observations
(`time_unix_nano`) and to stop future-dated child spans from holding expired ancestors (logs expire once
`received_time_unix_nano` falls before the retention cutoff, and `resource_observations` checks
`observed_unix_nano < cutoff`). One request of small records at the record bound costs nami about 100 MiB of memory
while it is stored, and three in a row just under the bound of 32 MiB, one large resource with 3,000 small log
records, took up to about 750 MiB (macOS arm64, 2026-12-22); the slots times that is what ingest may take. In a small container lower
`NAMI_INGEST_MAX_STORED_BYTES`: 512 records with a resource of 4 KiB come to 2 MiB for the copies of the resource;
the records, their scope, for data points their metric, and what the resource's entities name are added to that.

An OpenTelemetry SDK's default batch of 512 records is inside the bounds: Claude Code's exports of 16 Dec 2026
(2.1.348) hold about 66 messages per span, 55 per log record and 35 per metric data point, so 512 records are
about 34,000 messages. An OpenTelemetry Collector in front of nami batches 8,192 records by default, which is over both
bounds, and nami does not split a request. Cap the Collector's batch: `send_batch_max_size: 512` in its batch
processor (or `sending_queue.batch.max_size` of the exporter) keeps every request inside the defaults; with a
larger batch, raise `NAMI_INGEST_MAX_REQUEST_RECORDS` and `NAMI_INGEST_MAX_REQUEST_MESSAGES` for the memory you
give nami.

Inside an accepted request, an attribute value or log body is bounded on its own, and what a bound removes is
counted, not hidden:

| Bound of one value | Default | Setting | Over the bound |
| --- | --- | --- | --- |
| Encoded size of an array or key-value list, and five bytes for each value it holds at any level | 256 KiB | `NAMI_INGEST_MAX_VALUE_BYTES` | the attribute is dropped whole and counted in the record's `dropped_attributes_count` |
| Nesting of arrays and key-value lists | 16 | `NAMI_INGEST_MAX_VALUE_NESTING` | the value below the bound becomes an empty value; the attribute stays |

With `NAMI_OTLP_AUTH_MODE=ApiKey`, every
OTLP request carries a project key in the `x-otlp-api-key` header; `NAMI_OTLP_PROJECT_KEYS` maps
projects to keys, and a resource whose `nami.project.id` names another project is refused.

`nami-mcp keys` gives programs their keys where that setting is filled from a file, `project-keys.json` in a folder of its
own. It makes a key itself, writes it into `NAME-key` beside it with mode 600, and shows only the first eight digits of its
SHA-256; no key is printed or taken as an argument. nami reads its keys at its start, so `--apply` names the command that
starts it again, and a program gets its new key only after the running nami has taken it. If nami does not, or somebody stops
the command, all is as before.

```bash
nami-mcp keys list --dir ~/.config/nami
nami-mcp keys rotate claude --dir ~/.config/nami --apply "systemctl --user restart nami"
nami-mcp keys revoke 5e6f7a8b --dir ~/.config/nami --apply "systemctl --user restart nami"
```

The key before a rotation stays valid until it is revoked, so what still runs with it goes on; a key that a program has now
cannot be revoked. `keys.log` in the same folder gets one line for each change: when, who (`--by`), what, for which
program, the fingerprint, and the files.

## Tools

Read-only tools for agents investigating supported applications and Claude Code sessions, and one that
keeps their OpenTelemetry names up to date:

| Tool | Answers | Extra arguments |
| --- | --- | --- |
| `sources_status` | Is it sending at all? `last_seen` per signal (traces, metrics, logs); a signal with nothing received is `silent`, with `silent_for`. An active traces or logs signal says in `error_records` how many of its records in the window tell of an error, and nothing when none of them touches the window by its own time. Without filters the list is empty only while nothing has arrived. `personal_numbers` names the places where a program wrote social security numbers (Austria), IBANs or card numbers; nami [replaced them on arrival](docs/specs/agent-tools.md#numbers-of-people). | |
| `interfaces_status` | Which interface is broken, since when, and on which side was that recorded? One row for each call between programs (HTTP, gRPC, database, queue) and each job, the most urgent first: `failing` with `failing_since`, `last_success` and the `error`, `silent` where it used to come regularly, `slow` against its own past, `some_failed`, `no_failure_seen`, `nothing_in_window`. `recent` and `earlier` count operations, failures and durations; `other_side` is what the program at the other end recorded of the same operations, and `varies_by` warns where one span name hides several jobs. `never_seen` lists the `names` nothing holds ([how it is decided](docs/specs/agent-tools.md#which-interface-is-broken)). With `changed_at`, `since_change` says whether it still fails. | `names`, `split_by`, `changed_at` |
| `errors_recent` | Errors grouped by `service`, type and operation, with `first_seen`, `last_seen`, `count`, `severity` (the highest of their log records, at least `ERROR` for what made a span fail), `source` (first of `log_event`, `span_event`, `span_status`) and optional `example_trace_id`; no stack traces. `error_logs_without_exception` counts the lines at ERROR or FATAL that are in no group. With `changed_at`, the moment a fix took effect, `since_change` says of each group whether the error still comes: `HOLDS`, `GONE` or `UNCLEAR` ([how it is decided](docs/specs/agent-tools.md#whether-a-fix-helped)). | `changed_at` |
| `traces_get` | One trace, projected to `fields`: its spans, and once a page what they share: `resources`, `scopes`, the attributes on every span of a resource, and the attribute keys that are not stable in the conventions. | `trace_id` (required) |
| `traces_slowest` | The slow tail, not the average: the slowest traces, optionally of one operation. `repeated_call` names the database, HTTP or queue call a trace made ten times or more, how often, and how much of its time that took ([what is the same call](docs/specs/agent-tools.md#the-same-call-over-and-over)). | `operation`, `limit` (default 10, at most 100) |
| `logs_search` | Log records, newest first, that contain `query` exactly as typed (no regex, no case folding) in the body or in the exception they carry, with `exception_type` (from it a group of errors has its name) and `exception_message`; `exception_stacktrace` when `fields` names it. Without `query` every record, with `min_severity` those of this severity and above. | `query`, `min_severity` |
| `changes_recent` | Revisions, versions, environments and pipeline runs that changed in the window. | |
| `sessions_search` | Sessions read from `claude_code_logs` (`session.id`, subagents included), `genai_spans` (`gen_ai.conversation.id` with `chat`/`execute_tool`/`invoke_agent` spans when that session has no Claude Code log events), or `bare_logs` (other log records carrying `session.id`), reporting `telemetry_source`, `unobserved_fields`, duration, and—where observed—models, tokens, tool call/failure counts, plus Claude Code `effort`/`efforts` and `cost_usd_micros`. | `agent_name` |
| `sessions_get` | One session (`claude_code_logs`, `genai_spans`, or `bare_logs`) with `telemetry_source`, `unobserved_fields`, ordered `tool_calls` (when observed), and—for `claude_code_logs` with `OTEL_LOG_TOOL_DETAILS=1`—the `command` of each Bash call, git `commits`, and `test_claims`: `passed` or `failed`, with the runs as `evidence`, for each commit nami recognized a test run for ([which ones](docs/specs/agent-tools.md#test-claims)); `test_claims_note` counts the others. For `genai_spans`, `effort`/`efforts`, `cost_usd_micros`, `command`, `commits`, and `test_claims` are unobserved; for `bare_logs`, all 15 model, effort, token, cost, and tool fields are unobserved. | `session_id` (required) |
| `conventions_check` | Are these OpenTelemetry names still valid, and how old is that answer? Without `names`: which deprecated or removed names the services still send, where and how often. | `names` |
| `instrumentation_status` | Which scopes and signals a service is emitting as observed over OTLP, plus silent signals and coverage limits (including what the build reported of `NAMI001`, `NAMI002` and `NAMI005` for a .NET application and the projects it references, and which projects it did not check). | `service` (required), `signal`, `scope_prefix` |

Every tool also takes `service` (required for `instrumentation_status`, optional filter elsewhere),
`session_id` (required for `sessions_get` to select the session, optional filter elsewhere),
`attributes` (array of `{key, value}` objects matched as an exact, case-sensitive AND; at most 32
items), `since` (`-15m`, `PT15M` or RFC 3339, default `-60m`; ignored by `traces_get` and `sessions_get`,
which read the trace or session whole up to the snapshot), `fields`, `max_bytes` (1024 to 49152,
default 32768), `snapshot_id` and `cursor`. The window is `[since, now)`. An unknown field is
refused with the list of allowed ones. Every tool has a `title` and is annotated `readOnlyHint: true`,
`idempotentHint: true`, `destructiveHint: false` and `openWorldHint: false`: the same call on the
same snapshot gives the same bytes, and `tools/list` is sorted and cacheable (`ttlMs`,
`cacheScope`). Input and output schemas are the JSON Schema emitted from the TypeSpec in
`contracts/`.

A result is one object in three places: `content[0]` is a headline naming the top rows, their ids
and the tool to call next; `content[1]` is the result as JSON; `structuredContent` is the same
object, and `max_bytes` bounds it. At the maximum of 49152 bytes both copies together fit what
Claude takes in chat, and one fits Claude Code
([why](docs/directory-submission.md#result-size)). What does not fit follows on the next page:
rows, spans, and the `commits`, `test_claims` and `tool_calls` of a session, one list
after the other. A single row larger than a page is shortened so that the rows after it stay readable;
each cut value names its size, and `omitted` counts the entries left out: on a span of its `attributes`, `events`
and `links`, on a resource of its `attributes` and `attributes_on_every_span`, on a scope of its `attributes`.
Exceptions are the last events to go. A larger `max_bytes` returns more of them, up to its maximum.

In `traces_get` a span names its entry in `resources` by `resource_id` and its entry in `scopes` by `scope_id`. A page
carries the entries its spans point to, whatever `fields` says, and an ID means the same on every page of a trace.
Attributes are a map from key to value. When a resource has two or more spans in the trace, the attributes that all of
them carry with the same value stand in `attributes_on_every_span` of that resource instead of on each span: Claude Code, for example, puts the user, the
account and the session on every span ([what that saves](docs/directory-submission.md#what-an-answer-costs)).

A refusal is an `isError` result whose `content[0]` is the message and whose `content[1]` is a
`ToolError` as JSON: `code`, `message`, `retryable`, and where they apply `field`, `allowed`,
`hint`, `resource_type`, `resource_id`, and `sample` on [the sample of a hosted copy](docs/specs/hosted.md#the-sample-project). It has no `structuredContent`, because that would have
to match the tool's `outputSchema`. Profiles and baggage answer `data_unavailable`. A `traceparent` in `_meta`
makes the tool's span a child of the caller's span.

Each call reads one immutable snapshot of the project and names it as `snapshot_id`. Passing it back
reads the same rows with the same clock, also after a restart, for 30 minutes. A `next_cursor` is
bound to its snapshot, tool and query, and a snapshot is looked up only under the caller's project,
so neither carries over to another project.

A snapshot costs one row, and nothing is copied to keep it: every write numbers the rows it stores, and
a snapshot reads the rows up to the number of the last write before it. A row that a later export
replaces, or that retention removes, is kept in a history table for as long as a live snapshot can
read it. `VersionedTable` in `src/nami.collector.storage` declares the tables this holds for.

`conventions_check` never passes an old state off as today's. Its `specifications` name the version of the
core and GenAI conventions nami was built with, its day and its age; `superseded` means a newer release
exists, `check_upstream` that the state is older than these conventions usually stay unchanged, and
`changes_url` shows every change since. A name that is gone keeps its history: `replaced_by` is the valid
successor where the conventions declare one, and `note` quotes them where they declare none or several.
`traces_get` gives the short form of that verdict once a page: its `convention_status` lists the attribute keys that are
`deprecated` or `removed`, with `replaced_by` where there is one successor, the `unknown` ones, and the current ones
that may still change (`development`, `alpha`, `beta`, `release_candidate`). A key it does not list is stable. It is absent when
every key is stable, and when `fields` is given without it; its own `omitted` counts keys a page had no room for; age
and notes are in `conventions_check` alone.
Why it works this way:
[decision 0005](docs/decisions/0005-every-answer-says-how-old-its-conventions-are.md).

Every result carries the freshness block:

```yaml
freshness:
  watermark: 2026-10-26T21:43:12Z   # ingest is complete up to here for observed signals read, or null if none arrived
  complete: false                  # true only when every signal read has been observed and the window ends at or before watermark
  unobserved_signals: [logs]       # optional; signals read that have never sent telemetry in scope (omitted when all observed)
  lagging_signals: [traces]        # optional; observed signals whose watermark is behind the window end (omitted when none lag)
  examined: 184220                 # records read; null when unknown
  matched: 12                      # records that matched; null when the read was cut short
  returned: 10                     # items in this result; null when unknown
  truncated: true                  # something was left out; next_cursor continues
```

Empty and `complete: true` is a finding. Empty and `complete: false` never means "no errors":
`unobserved_signals` means nothing has arrived yet for those signals, while `lagging_signals` (a
window ending past the watermark) means ask again after the ingest lag.

## Repository

| Path | What it is |
| --- | --- |
| `src/nami` | Native OTLP/analysis engine, private stream transport, self-telemetry and container definition. |
| `src/nami.mcp` | TypeScript/Bun MCP server, generated tool manifest, authentication and native-engine supervisor; `nami.mcp.esproj` is an enabled build project in `nami.slnx`. |
| `src/nami.collector.ingestion` | OTLP decoding over HTTP and gRPC, the credential stage and the size bounds (the two things ingest does to a record), watermarks. |
| `src/nami.collector.storage` | DuckDB storage per project and the read-only snapshots the tools run on. |
| `registry/` | The canonical Weaver registry and policies; editable definitions and pinned imports live in `registry/source/`. |
| `templates/registry/` | Jinja templates that generate C# (`internal/nami.semconv`) and Markdown (`docs/semconv/`) from the registry. |
| `contracts/` | TypeSpec definitions and emitters for Nami ingestion models, stored JSON, DuckDB rows, configuration, tools and the private engine protocol. Outputs include C# contracts and consumer-specific types/mappings, wire JSON Schemas, and TypeScript types, codecs and tool metadata. |
| `internal/` | Generated contracts and conventions, and the DuckDB source generator. |
| `eng/` | The Fallout build. |
| `tests/` | Shared test support plus MSTest Unit, Integration and EndToEnd suites; EndToEnd drives the NativeAOT host. |
| `docs/` | The PRD, the architecture, the implementation checklist and the integration notes. |
| `.railway/railway.ts` | The Railway service `nami`. |
| `fly.toml` | The hosted copy on Fly.io ([docs/deploy-fly.md](docs/deploy-fly.md)). |

Generated C# lives in `internal/nami.contracts` and the relevant consumer projects, including
`src/nami.collector.ingestion/Generated` and `src/nami.collector.storage/Generated`.
TypeScript contracts live in `src/nami.mcp/src/contracts/generated`; wire schemas live in
`contracts/json-schema/`. For persistence, TypeSpec emits C# rows with DuckDB metadata, then
the Roslyn generator in `internal/nami.collector.storage.generators` produces DDL, binders
and readers. Identity algorithms, query execution and other runtime behavior have their own
implementations.

## Build

`mise install` installs the pinned toolchain: the .NET SDK `11.0.101` (.NET 11,
pinned in `global.json` too), Weaver and Bun. The build is Fallout, and
`./eng/build.sh --help` lists every target.

`nami.slnx` builds thirteen .NET projects and `src/nami.mcp/nami.mcp.esproj`. The JavaScript SDK
is pinned in `global.json`; the MCP project restores with `bun install --frozen-lockfile`
when its inputs change and invokes the existing `bun run build`. `Compile` builds MCP once, through
the solution.

| Command | Does |
| --- | --- |
| `./eng/build.sh Check --Configuration Release` | The full local gate: Registry, contract parity, compilation, the warnings of the build and of Rider, the purity of the OTLP converter, MSTest suites and the published NativeAOT conformance proof. GitHub runs the same steps for code changes in parallel jobs under `.github/workflows/check.yml` before a pull request merges itself ([docs/testing.md](docs/testing.md#landing-a-change)). |
| `./eng/build.sh Warnings --Configuration Release` | Runs `Compile` (which treats Release build warnings as errors except `NU1900`; `src/nami/nami.csproj` also exempts `IL2104`/`IL3053` emitted by ILC during `PublishNative`, see [docs/testing.md](docs/testing.md)), then `dotnet tool restore`, `dotnet tool run ref -- effects` to fail when the OTLP converter is not pure ([docs/testing.md](docs/testing.md#the-converter-is-pure)) and `dotnet tool run ref -- warnings nami.slnx --gate -c Release --rider-only` to fail on every warning or error Rider's inspections report under the shared rule set. |
| `./eng/build.sh Registry` | Runs `bash registry/generate.sh --check`, which resolves the authoring tree (`weaver registry resolve --v2`), runs `weaver --future registry check --v2` against both the materialized temporary directory and `registry/`, verifies `registry/{manifest.yaml,resolved.json,source-pins.json}` and regenerated C#/Markdown outputs (including `registry-inventory.json` and `conventions.json`) in a temporary directory, and fails if they differ from the working tree without modifying tracked files. |
| `./eng/build.sh Contracts` | Regenerates C#/TypeScript contracts, shared metadata and `contracts/json-schema/` from TypeSpec; commit them with the TypeSpec change. |
| `./eng/build.sh Compile` | Builds `nami.slnx`, including the .NET projects and TypeScript/Bun MCP `.esproj`. |
| `./eng/test.sh --suite Unit` | Runs the fast MSTest contract suite. `Integration`, `EndToEnd` and `All` select the other scopes. |
| `./eng/build.sh Publish` | Runs the full gate and produces the native engine (`nami`) and AOT-compiled MCP host (`nami-mcp`) in `artifacts/publish`. |

Start with `mise diagnostics` for the current build, test and contract status. Executables
resolve from `mise.toml`; validation does not auto-install missing tools.
The wrappers keep one current result per lane outside the checkout and remove old workspace
reports. Do not read historical SARIF, TRX, logs or binlogs into an agent context.

See [build and tests](docs/testing.md) for the command contract and current-state rules.

Generated files are committed and never edited by hand: change the registry, a template or the
TypeSpec, and regenerate.

## Documentation

- [Product spec](docs/prd/nami.md) (German): purpose, architecture, the invariants, decisions and risks
- [Architecture](docs/architecture.yaml): TypeScript MCP, native engine, one shared contract
- [Semantic conventions](docs/semconv/): generated from the registry, one page per namespace
- [Implementation checklist](docs/checklist.md) and [integration notes](docs/integration/README.md)
- [I1–I18 / D1–D6 evidence matrix](docs/integration/requirement-evidence.md): implementation, concrete test evidence, limits and remaining work per requirement

## License

nami is free, under the [MIT license](LICENSE). `contracts/THIRD-PARTY-NOTICES.txt` carries the MIT
notice of ajv-formats, whose `duration` pattern `contracts/common/types.tsp` adapts for `IsoDuration`.
