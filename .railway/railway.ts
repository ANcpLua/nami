import { defineRailway, github, preserve, service, volume } from "railway/iac";

export const partial = "nami";
export default defineRailway(() => {
  const data = volume("nami-data", { region: "europe-west4-drams3a", sizeMB: 10000 });
  service("nami", {
    source: github("ANcpLua/nami"),
    build: { builder: "DOCKERFILE", dockerfilePath: "src/nami/Dockerfile" },
    deploy: { healthcheckPath: "/health", healthcheckTimeout: 300, overlapSeconds: 0, drainingSeconds: 60 },
    volumeMounts: { "/data": data },
    env: {
      // Dual-stack IPv6 + IPv4: Railway private networking (*.railway.internal) runs over IPv6, while public HTTPS
      // reaches the MCP/health listener on PORT=5100 (verified live on Railway, 2026-12-18).
      PORT: "5100",
      NAMI_BIND_ADDRESS: "::",
      NAMI_DATA_PATH: "/data/nami.duckdb",
      // Railway mounts volumes owned by root; the chiseled image runs as user app (UID 1654) everywhere else.
      RAILWAY_RUN_UID: "0",
      NAMI_OTLP_AUTH_MODE: "ApiKey",
      // Keep separate flat secrets so sibling Railway services can reference ${{nami.NAMI_INGEST_KEY}} directly,
      // while NAMI_OTLP_PROJECT_KEYS interpolates ${{NAMI_INGEST_KEY}} and ${{NAMI_READ_KEY}} inside its JSON value.
      NAMI_INGEST_KEY: preserve(),
      NAMI_READ_KEY: preserve(),
      NAMI_OTLP_PROJECT_KEYS: preserve(),
    },
  });
});
