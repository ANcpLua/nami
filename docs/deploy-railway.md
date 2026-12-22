# Deploy nami on Railway

Run your own isolated `nami` instance (NativeAOT OpenTelemetry collector + DuckDB storage + Bun Streamable HTTP MCP server) in one container on Railway, with a persistent volume, zero-egress private OTLP ingestion from sibling services, and read-key-protected HTTPS `/mcp`.

[![Deploy on Railway](https://railway.com/button.svg)](https://railway.com/deploy/nami?referralCode=tvvO17&utm_medium=integration&utm_source=template&utm_campaign=generic)

If you deploy with this button, Railway pays us a share of what you pay them: up to 25% of what this template's usage costs, and, if you open your Railway account through the link, 15% of your invoices in the first 12 months. It costs you nothing extra and helps fund nami; a new account gets 20 USD in Railway credits. Deploying the same container yourself, there or anywhere else, works exactly the same.

## Self-hosting and privacy

`nami` is MIT open source and deploys into your own Railway project with a persistent DuckDB volume—nothing is sent to ANcpLua. Deploying the same image manually on Railway or any other container host behaves identically. For the separate plan of a hosted service, see [distribution.md](distribution.md).

## Requirements and Railway plan behavior

- **Image:** `ghcr.io/ancplua/nami:latest` (multi-arch `linux/amd64` + `linux/arm64`, published on `main` pushes and `v*` tags by [`.github/workflows/container.yml`](../.github/workflows/container.yml) from [`src/nami/Dockerfile`](../src/nami/Dockerfile)).
- **Ports:**
  - `5100` — Streamable HTTP `/mcp` and unauthenticated `/health` (expose publicly over HTTPS).
  - `4318` — OTLP/HTTP protobuf & JSON ingestion (keep on Railway's private network).
  - `4317` — OTLP/gRPC ingestion (keep on Railway's private network).
- **Plan sleep behavior** (`docs.railway.com/pricing/free-plan` and `docs.railway.com/pricing/plans`, read 2026-12-18):
  - **Free (`$0/mo`, `$5/mo` usage grant, `0.5 GB` volume):** services run serverless and sleep after 5–10 minutes without outbound traffic, waking on the next request. Fine for trying `nami`, but because `nami` does not emit outbound traffic while idle, short-timeout OTLP exports can fail while a sleeping instance wakes.
  - **Hobby (`$5/mo` with `$5` usage included, `5 GB` volume):** runs `nami` always-on without serverless sleep for continuous telemetry ingestion.
  - **Pro (`$20/mo`, up to `1 TB` volumes):** adds team controls and larger resource limits for multi-service stacks.

## Configuration

### 1. Service source, volume, and deploy settings

Configure a single `nami` service with:

| Setting | Value | Why |
| --- | --- | --- |
| Source image | `ghcr.io/ancplua/nami:latest` | Prebuilt NativeAOT + Bun image; skips source builds |
| Public networking | HTTP domain on port `5100` | Exposes `/mcp` and `/health` over HTTPS and sets `RAILWAY_PUBLIC_DOMAIN` automatically |
| Persistent Volume | Mount path `/data` | Persists `/data/nami.duckdb` and its WAL across restarts and redeploys |
| Healthcheck path | `/health` (timeout `300s`) | Returns HTTP `200` once both the NativeAOT engine and DuckDB are ready |
| Overlap seconds | `0` | DuckDB holds a single-writer file lock on `/data/nami.duckdb`; overlapping replicas on redeploy would collide on the lock |
| Draining seconds | `60` | Gives the NativeAOT engine time to flush its DuckDB WAL cleanly on `SIGTERM` |

### 2. Environment variables (`${{secret()}}` template wiring)

Set these variables on the `nami` service (for Railway templates, `${{secret(32)}}` generates random 32-character alphanumeric keys on deploy):

| Variable | Value | Purpose |
| --- | --- | --- |
| `PORT` | `5100` | Binds the MCP and `/health` listener to the port Railway routes public HTTPS to |
| `NAMI_BIND_ADDRESS` | `::` | Dual-stack IPv6 + IPv4 bind so Railway's IPv6 private network (`nami.railway.internal:4318`) and public edge proxy both connect |
| `NAMI_DATA_PATH` | `/data/nami.duckdb` | Stores DuckDB on the mounted `/data` volume |
| `RAILWAY_RUN_UID` | `0` | Railway mounts volumes owned by `root:root`; the chiseled image runs as non-root `app` (UID `1654`) by default, so `RAILWAY_RUN_UID=0` grants write access to `/data` without manual `chown` |
| `NAMI_OTLP_AUTH_MODE` | `ApiKey` | Requires `x-otlp-api-key` on every OTLP ingest and `/mcp` call; with `NAMI_SIGN_IN=on` a sign-in opens `/mcp` as well |
| `NAMI_INGEST_KEY` | `${{secret(32)}}` | Flat ingest-only key so sibling services can reference `${{nami.NAMI_INGEST_KEY}}` directly |
| `NAMI_READ_KEY` | `${{secret(32)}}` | Flat read-only key for connecting AI agents to `/mcp` |
| `NAMI_OTLP_PROJECT_KEYS` | `{"default":[{"key":"${{NAMI_INGEST_KEY}}","roles":["ingest"]},{"key":"${{NAMI_READ_KEY}}","roles":["read"]}]}` | Maps the two generated secrets to separate `ingest` and `read` roles inside one project |
| `NAMI_SIGN_IN` | `on` (optional; off when unset) | Lets Claude on the web and in the desktop app connect: nami signs people in itself, and its page asks for `NAMI_READ_KEY`. Read keys then need at least 32 characters, which `${{secret(32)}}` gives |

`NAMI_PUBLIC_URL` does not need to be set manually on Railway: `nami` reads Railway's built-in `RAILWAY_PUBLIC_DOMAIN` and derives `https://${{RAILWAY_PUBLIC_DOMAIN}}` for its Host/Origin checks (`src/nami.mcp/src/main.ts`) and as the address people sign in at. With a custom domain, set `NAMI_PUBLIC_URL` to the address you give Claude: the sign-in works at that one address, and sign-ins made under another do not work at it.

### 3. Wire sibling Railway services over the private network

Point any other service in the same Railway project and environment at `nami`'s private hostname (zero public egress fees, no public OTLP exposure):

```env
OTEL_EXPORTER_OTLP_ENDPOINT=http://${{nami.RAILWAY_PRIVATE_DOMAIN}}:4318
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_HEADERS=x-otlp-api-key=${{nami.NAMI_INGEST_KEY}}
OTEL_SERVICE_NAME=my-service
```

- **Any language / OpenTelemetry SDK:** Use standard OTLP/HTTP protobuf export with the four variables above (or OTLP/gRPC on port `4317` with header `x-otlp-api-key`).
- **.NET 11 apps using `Nami.Instrumentation` (in-repo, not yet published on NuGet.org):** Reference the `Nami.Instrumentation` project/package from this repository and set the four variables above to export traces, metrics, `ILogger` records, and `UnhandledException` crash logs without manual OpenTelemetry setup code.

## Connect an AI agent over HTTPS `/mcp`

### Verify health and role isolation first

```bash
# Unauthenticated /health -> 200 {"status":"healthy", ...}
curl -fsS https://<your-nami-domain>/health

MCP_REQ='{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"check","version":"1"}}}}'

# Missing key on /mcp -> 401
curl -s -o /dev/null -w '%{http_code}\n' -X POST https://<your-nami-domain>/mcp \
  -H 'content-type: application/json' -H 'accept: application/json, text/event-stream' \
  -H 'mcp-protocol-version: 2026-07-28' -H 'mcp-method: tools/list' \
  -d "$MCP_REQ"

# Ingest key on /mcp -> 403 (role-isolated)
curl -s -o /dev/null -w '%{http_code}\n' -X POST https://<your-nami-domain>/mcp \
  -H 'content-type: application/json' -H 'accept: application/json, text/event-stream' \
  -H 'mcp-protocol-version: 2026-07-28' -H 'mcp-method: tools/list' \
  -H "x-otlp-api-key: $NAMI_INGEST_KEY" \
  -d "$MCP_REQ"

# Read key on /mcp -> 200 (stateless MCP 2026-07-28 JSON response)
curl -s -o /dev/null -w '%{http_code}\n' -X POST https://<your-nami-domain>/mcp \
  -H 'content-type: application/json' -H 'accept: application/json, text/event-stream' \
  -H 'mcp-protocol-version: 2026-07-28' -H 'mcp-method: tools/list' \
  -H "x-otlp-api-key: $NAMI_READ_KEY" \
  -d "$MCP_REQ"
```

### Claude Code

```bash
claude mcp add --transport http nami https://<your-nami-domain>/mcp \
  --header "x-otlp-api-key: <NAMI_READ_KEY>"
```

### Other Streamable HTTP MCP clients (e.g. Antigravity)

Add a remote Streamable HTTP server entry pointing at `https://<your-nami-domain>/mcp` with header `x-otlp-api-key: <NAMI_READ_KEY>` (some clients also expect `"type": "http"` alongside `url`):

```json
{
  "mcpServers": {
    "nami": {
      "url": "https://<your-nami-domain>/mcp",
      "headers": {
        "x-otlp-api-key": "<NAMI_READ_KEY>"
      }
    }
  }
}
```

### Claude on the web and in the desktop app

These connect through a sign-in instead of a header. Set `NAMI_SIGN_IN=on`, redeploy, then add `https://<your-nami-domain>/mcp` as a custom connector in Claude. Claude opens a page of your nami; type the value of `NAMI_READ_KEY` there. Claude can then read that one project until 30 days pass without use or you replace the key; whether removing the connector in Claude ends the sign-in too is not known. The sign-ins are kept on the volume, in `/data/nami.duckdb.sign-in`, so they survive a redeploy.

Not tried yet (2026-12-22): this path on Railway, and from Claude on the web or in the desktop app. What was tried is Claude Code against a local copy, and the whole path in the end-to-end tests ([specs/sign-in.md](specs/sign-in.md)). Claude Code can sign in this way too: leave out `--header` and run `claude mcp login nami`; `claude mcp logout nami` ends that sign-in.

## A copy for strangers

`NAMI_HOSTED=on` lets people without a key create a project of their own on your copy: [specs/hosted.md](specs/hosted.md)
has the settings, the limits and what is kept. It also needs `NAMI_OTLP_AUTH_MODE=ApiKey`,
`NAMI_SIGN_IN=on`, `NAMI_HOSTED_OPERATOR` (your name) and `NAMI_HOSTED_CONTACT` (your email address), which its privacy page shows, and a volume; OTLP/HTTP then arrives at `/v1/traces`, `/v1/logs` and `/v1/metrics` of
`https://<your-nami-domain>`, on the one port the domain leads to. Before you open such a copy:

- Read `/privacy` of the copy as the person who answers for it. nami fills in the settings and the region; that the volume has no
  backups, that you open the store only to keep nami running, and the section about the law are your word, not the code's.
- Give it a replica limit of 1 GB of memory and 1 vCPU (service settings, Deploy, Replica Limits). nami keeps below them by
  itself; they are the second line.
- Leave Serverless off for a copy that the directory lists: the sample project is filled while nami runs, and a copy that slept dates
  the sample's releases by the moment it woke. A copy that sleeps also deletes unused projects later, because it counts only the time in which it runs. Elsewhere switch it on if a first request after a quiet time may wait: Railway stops a service 5 to 10 minutes after it last
  sent anything, and the docs say the first request afterwards may be answered `502`
  ([Serverless](https://docs.railway.com/deployments/serverless), read 2026-12-22). They do not say what a sleeping
  service with a volume costs.
- The hard usage limit stops every service of the workspace, not this one alone. A workspace of its own keeps the others out
  of it.

## CLI / IaC deployment reference

The repository includes an IaC partial at [`.railway/railway.ts`](../.railway/railway.ts) configured to build [`src/nami/Dockerfile`](../src/nami/Dockerfile) from GitHub (`ANcpLua/nami`) with `/data`, `PORT=5100`, `NAMI_BIND_ADDRESS="::"`, `RAILWAY_RUN_UID="0"`, `overlapSeconds: 0`, and `drainingSeconds: 60` (note that `.railway/railway.ts` currently pins `region: "europe-west4-drams3a"` and `sizeMB: 10000` (10 GB), so adjust `region` and lower `sizeMB` on Free (`0.5 GB`) or Hobby (`5 GB`) plans, or switch `source` to `image("ghcr.io/ancplua/nami:latest")` to skip building from source). To deploy the prebuilt image from the Railway CLI (`5.91.0+`):

```bash
railway init --name nami-obs
railway add --service nami --json
railway environment edit --service-config nami source.image ghcr.io/ancplua/nami:latest --json
railway volume --service nami add --mount-path /data --json
railway domain --service nami --port 5100 --json
```

Apply the environment variables and deploy settings from the tables above (or run `railway up` from a checkout to build `src/nami/Dockerfile` directly), then confirm `/health` returns `200`.

## Troubleshooting

- **Permission denied opening `/data/nami.duckdb`:** Confirm `RAILWAY_RUN_UID=0` is set on the `nami` service and the volume is mounted at `/data` matching `NAMI_DATA_PATH=/data/nami.duckdb`.
- **Sibling services get connection refused on `nami.railway.internal:4318`:** Confirm `NAMI_BIND_ADDRESS=::` (not `0.0.0.0`, which binds IPv4 only and misses Railway's IPv6 private network).
- **Redeploy fails with `Could not set lock on file`:** Confirm `overlapSeconds` is `0` so Railway stops the old replica before starting the replacement against the same `/data` volume.
- **`401` on OTLP ingest or `403` on `/mcp`:** Check that producers send `x-otlp-api-key` with `NAMI_INGEST_KEY` (`ingest` role) and MCP clients send `x-otlp-api-key` with `NAMI_READ_KEY` (`read` role), and verify `NAMI_OTLP_PROJECT_KEYS` JSON parses cleanly.
- **Claude says it cannot sign in, or nami's page refuses:** Open `https://<your-nami-domain>/.well-known/oauth-authorization-server`. `404` means `NAMI_SIGN_IN` is not `on`; otherwise its `issuer` must be the address you gave Claude, without `/mcp`. If the service stops at start, its log says in one line what is missing or wrong: a value other than `on` or `off`, no key with the role `read` or one that is too short, or a `/data/nami.duckdb.sign-in` that cannot be opened.

## Verified configuration (2026-12-18)

Verified end-to-end on Railway (CLI `5.91.0`) both via a multi-service application stack and via a zero-override one-click deploy of [`railway.com/deploy/nami`](https://railway.com/deploy/nami):

- **Volume persistence across restarts:** `/data/nami.duckdb` and its WAL persisted across `railway restart --service nami --yes` with `RAILWAY_RUN_UID=0` and non-overlapping volume redeploys; `/health` returned `200 healthy` (`duckdb` < 4 ms) and previously stored traces and logs queried intact after restart.
- **`${{secret(32)}}` generation and role isolation:** Deploying the template with default settings generated two distinct 32-character secrets, interpolated them into `NAMI_OTLP_PROJECT_KEYS`, and returned `401` (no key), `403` (ingest key on `/mcp`), and `200` (read key on `/mcp`), while sibling services ingested OTLP over `http://${{nami.RAILWAY_PRIVATE_DOMAIN}}:4318`.
- **Distributed traces, metrics, and logs:** Cross-service traces, runtime metrics, structured logs, and unhandled-exception crash logs arrived over Railway's IPv6 private network and were queried cleanly over public HTTPS `/mcp`.
