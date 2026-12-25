#!/usr/bin/env bun
// Single-binary entrypoint for the AOT-compiled MCP host. `--healthcheck` runs the container's health
// probe and `keys` changes who may use nami (keys.ts), both without starting the engine or MCP listener; every other
// invocation runs main.ts unchanged so
// Lean proof anchors in main.ts and direct `bun src/main.ts` integration tests stay untouched.
import { runHealthcheck } from "./healthcheck.js";
import { runKeys } from "./keys.js";

if (process.argv[2] === "keys") {
  process.exit(await runKeys(process.argv.slice(3)));
} else if (process.argv.slice(2).includes("--healthcheck")) {
  await runHealthcheck();
} else {
  await import("./main.js");
}
