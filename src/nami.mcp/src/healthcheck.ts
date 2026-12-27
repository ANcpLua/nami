#!/usr/bin/env bun
// The container's health probe. Exit 0 when GET /health on the MCP listener answers 200, exit 1 otherwise,
// with the reason on standard error (Docker keeps it in the container's health log).
import { readFileSync } from "node:fs";
import { CONFIG, CONFIG_DEFAULTS } from "./contracts/generated/manifest.js";
import { configuredPort } from "./port.js";

export function healthUrl(env: NodeJS.ProcessEnv = process.env): string {
  const port = configuredPort(env);
  if (port !== 0) {
    const bind = env[CONFIG.BindAddress] ?? CONFIG_DEFAULTS.BindAddress;
    // A wildcard listener is reached over loopback; a listener on one address only at that address.
    const host = bind === "0.0.0.0" ? "127.0.0.1"
      : bind === "::" || bind === "[::]" ? "[::1]"
      : bind.includes(":") && !bind.startsWith("[") ? `[${bind}]` : bind;
    return `http://${host}:${port}/health`;
  }
  // The operating system chose the port (0, however it is written): only the ready manifest knows the URL. The
  // host does not start with such a port and no manifest, so the file is named whenever a host can be running.
  const ready = env[CONFIG.ReadyFile];
  if (!ready) throw new Error(`${CONFIG.Port}=0 leaves the port to the operating system; set ${CONFIG.ReadyFile} so that the ready manifest names it.`);
  const manifest: unknown = JSON.parse(readFileSync(ready, "utf8"));
  if (typeof manifest !== "object" || manifest === null || !("mcp" in manifest) || typeof manifest.mcp !== "string")
    throw new Error(`The ready manifest ${ready} names no MCP URL.`);
  return new URL("/health", manifest.mcp).href;
}

export async function runHealthcheck(): Promise<never> {
  try {
    const url = healthUrl();
    const response = await fetch(url, { signal: AbortSignal.timeout(4000) });
    if (!response.ok) throw new Error(`GET ${url} answered ${response.status}.`);
    process.exit(0);
  } catch (error) {
    console.error(error instanceof Error ? error.message : "The health probe failed.");
    process.exit(1);
  }
}

if (import.meta.main) {
  await runHealthcheck();
}
