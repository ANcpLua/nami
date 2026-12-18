# Deploy nami on Railway

Run your own isolated `nami` instance (NativeAOT OpenTelemetry collector + DuckDB storage + Bun Streamable HTTP MCP server) in one container on Railway, with a persistent volume, zero-egress private OTLP ingestion from sibling services, and read-key-protected HTTPS `/mcp`.

[![Deploy on Railway](https://railway.com/button.svg)](https://railway.com/new/template/nami?utm_medium=integration&utm_source=button&utm_campaign=nami)

If you deploy with this button, Railway pays us a share of what you pay them. It costs you nothing extra and helps fund nami. Deploying the same container yourself, there or anywhere else, works exactly the same.

As of **2026-12-18**, the public multi-architecture image `ghcr.io/ancplua/nami:latest` (`linux/amd64` and `linux/arm64`, published by [`.github/workflows/container.yml`](../.github/workflows/container.yml)) and the published Railway template ([`railway.com/deploy/nami`](https://railway.com/deploy/nami)) are live and verified end-to-end with Railway CLI `5.91.0` (persistent `/data` volume, `${{secret(32)}}` + `${{NAMI_*_KEY}}` JSON interpolation, IPv6 private-network OTLP ingestion, and role-isolated public HTTPS `/mcp`).

## Self-hosting and privacy

`nami` is MIT open source with a public multi-architecture container image (`ghcr.io/ancplua/nami:latest`, `linux/amd64` and `linux/arm64`, published by [`.github/workflows/container.yml`](../.github/workflows/container.yml) on `main` pushes and `v*` tags). Deploying into your own Railway project keeps your telemetry inside your project's persistent DuckDB volume—nothing is sent to ANcpLua. Deploying the same image manually on Railway or any other container host behaves identically. For the separate hosted Claude.ai OAuth connector plan, see [distribution.md](distribution.md).

## Requirements and Railway plan behavior

- **Image:** `ghcr.io/ancplua/nami:latest` (multi-arch `linux/amd64` + `linux/arm64`, built natively by [`.github/workflows/container.yml`](../.github/workflows/container.yml) from [`src/nami/Dockerfile`](../src/nami/Dockerfile)).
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
| Source image | `ghcr.io/ancplua/nami:latest` | Prebuilt NativeAOT + Bun image (`linux/amd64` and `linux/arm64`); skips source builds |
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
| `NAMI_OTLP_AUTH_MODE` | `ApiKey` | Requires `x-otlp-api-key` on every OTLP ingest and `/mcp` call |
| `NAMI_INGEST_KEY` | `${{secret(32)}}` | Flat ingest-only key so sibling services can reference `${{nami.NAMI_INGEST_KEY}}` directly |
| `NAMI_READ_KEY` | `${{secret(32)}}` | Flat read-only key for connecting AI agents to `/mcp` |
| `NAMI_OTLP_PROJECT_KEYS` | `{"default":[{"key":"${{NAMI_INGEST_KEY}}","roles":["ingest"]},{"key":"${{NAMI_READ_KEY}}","roles":["read"]}]}` | Maps the two generated secrets to separate `ingest` and `read` roles inside one project |

`NAMI_PUBLIC_URL` does not need to be set manually on Railway: `nami` reads Railway's built-in `RAILWAY_PUBLIC_DOMAIN` and derives `https://${{RAILWAY_PUBLIC_DOMAIN}}` for its Host/Origin checks (`src/nami.mcp/src/main.ts`).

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

# Missing key on /mcp -> 401
curl -s -o /dev/null -w '%{http_code}\n' -X POST https://<your-nami-domain>/mcp \
  -H 'content-type: application/json' -H 'accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"check","version":"1"}}}'

# Ingest key on /mcp -> 403 (role-isolated)
curl -s -o /dev/null -w '%{http_code}\n' -X POST https://<your-nami-domain>/mcp \
  -H 'content-type: application/json' -H 'accept: application/json, text/event-stream' \
  -H "x-otlp-api-key: $NAMI_INGEST_KEY" \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"check","version":"1"}}}'

# Read key on /mcp -> 200
curl -s -o /dev/null -w '%{http_code}\n' -X POST https://<your-nami-domain>/mcp \
  -H 'content-type: application/json' -H 'accept: application/json, text/event-stream' \
  -H "x-otlp-api-key: $NAMI_READ_KEY" \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"check","version":"1"}}}'
```

### Claude Code

```bash
claude mcp add --transport http nami https://<your-nami-domain>/mcp \
  --header "x-otlp-api-key: <NAMI_READ_KEY>"
```

### Antigravity (`agy`) or generic Streamable HTTP MCP client

Add a Streamable HTTP server entry pointing at `https://<your-nami-domain>/mcp` with header `x-otlp-api-key: <NAMI_READ_KEY>`:

```json
{
  "mcpServers": {
    "nami": {
      "type": "http",
      "url": "https://<your-nami-domain>/mcp",
      "headers": {
        "x-otlp-api-key": "<NAMI_READ_KEY>"
      }
    }
  }
}
```

> **Note for Claude.ai web/desktop connectors:** Claude.ai custom connectors require OAuth 2.0 rather than a static header key; see [distribution.md](distribution.md) for the separate Claude Directory remote connector track.

## CLI / IaC deployment reference

The repository includes an IaC partial at [`.railway/railway.ts`](../.railway/railway.ts) configured to build [`src/nami/Dockerfile`](../src/nami/Dockerfile) from GitHub (`ANcpLua/nami`) with `/data`, `PORT=5100`, `NAMI_BIND_ADDRESS="::"`, `RAILWAY_RUN_UID="0"`, `overlapSeconds: 0`, and `drainingSeconds: 60` (or switch its source to `image("ghcr.io/ancplua/nami:latest")` to pull the public multi-arch GHCR image directly). To deploy the prebuilt image from the Railway CLI (`5.91.0+`):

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

## Verified configuration (2026-12-18)

Verified end-to-end on Railway (CLI `5.91.0`) both via a multi-service application stack and via a zero-override one-click deploy of [`railway.com/deploy/nami`](https://railway.com/deploy/nami):

- **Volume persistence across restarts:** `/data/nami.duckdb` and its WAL persisted across `railway restart --service nami --yes` with `RAILWAY_RUN_UID=0` and non-overlapping volume redeploys; `/health` returned `200 healthy` (`duckdb` < 4 ms) and previously stored traces and logs queried intact after restart.
- **`${{secret(32)}}` generation and role isolation:** Deploying the template with default settings generated two distinct 32-character secrets, interpolated them into `NAMI_OTLP_PROJECT_KEYS`, and returned `401` (no key), `403` (ingest key on `/mcp`), and `200` (read key on `/mcp`), while sibling services ingested OTLP over `http://${{nami.RAILWAY_PRIVATE_DOMAIN}}:4318`.
- **Distributed traces, metrics, and logs:** Cross-service traces, runtime metrics, structured logs, and unhandled-exception crash logs arrived over Railway's IPv6 private network and were queried cleanly over public HTTPS `/mcp`.
