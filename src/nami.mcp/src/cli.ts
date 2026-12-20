#!/usr/bin/env bun
// Single-binary entrypoint for the AOT-compiled MCP host. `--healthcheck` runs the container's health
// probe without starting the engine or MCP listener; every other invocation runs main.ts unchanged so
// Lean proof anchors in main.ts and direct `bun src/main.ts` integration tests stay untouched.
import { runHealthcheck } from "./healthcheck.js";

if (process.argv.slice(2).includes("--healthcheck")) {
  await runHealthcheck();
} else {
  await import("./main.js");
}
