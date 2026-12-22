import { readFileSync, renameSync, rmSync, writeFileSync } from "node:fs";
import { ENGINE_LIMITS } from "./contracts/generated/manifest.js";

/** Where the engine listens and what it stores in, as the engine itself reports after binding. */
export interface EngineListeners {
  otlp_http: string; otlp_grpc: string; data_path: string;
  /** What a hosted copy holds a project to (EngineListenerReport); absent on every other copy. */
  hosted?: { records: number; megabytes: number; days: number; round_minutes: number; idle_days: number; unused_days: number; sending_days: number; request_bytes: number };
}

/** Manifest files written by this process; another live instance's manifest is never deleted before we own it. */
const ownedManifests = new Set<string>();

/**
 * The engine's one line on its fourth pipe (`--listeners-fd 3`), written once its listeners are bound: with a
 * port of 0 only the engine knows what the operating system chose. Fails when the engine ends without the line.
 */
export function readListeners(report: NodeJS.ReadableStream): Promise<EngineListeners> {
  const { promise, resolve: done, reject: refuse } = Promise.withResolvers<EngineListeners>();
  let text = "";
  report.setEncoding("utf8");
  report.on("data", (chunk: string) => { if (text.length <= ENGINE_LIMITS.max_frame_bytes) text += chunk; });
  report.on("error", refuse);
  report.on("end", () => {
    let value: unknown;
    try { value = JSON.parse(text); } catch { value = null; }
    if (isListeners(value)) done(value);
    else refuse(new Error("The engine did not report its listeners."));
  });
  // Only a host that writes a ready manifest reads the report; nobody else has to observe a failure.
  promise.catch(() => {});
  return promise;
}

function isListeners(value: unknown): value is EngineListeners {
  return typeof value === "object" && value !== null
    && "otlp_http" in value && typeof value.otlp_http === "string"
    && "otlp_grpc" in value && typeof value.otlp_grpc === "string"
    && "data_path" in value && typeof value.data_path === "string";
}

function isProcessAlive(pid: number): boolean {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (error) {
    return (error as NodeJS.ErrnoException | null)?.code === "EPERM";
  }
}

function ownedByAnotherLiveProcess(file: string): boolean {
  let raw: string;
  try { raw = readFileSync(file, "utf8"); } catch { return false; }
  let parsed: unknown;
  try { parsed = JSON.parse(raw); } catch { return false; }
  if (typeof parsed !== "object" || parsed === null || !("pid" in parsed)) return false;
  const pid = (parsed as { pid?: unknown }).pid;
  return typeof pid === "number" && pid !== process.pid && isProcessAlive(pid);
}

/**
 * The ready manifest: one JSON file that exists only while this nami is ready, with the URLs it really listens on.
 * It is written under another name and renamed, so a reader sees no file or the whole file, never a part of it.
 */
export function writeReadyManifest(file: string, mcp: string | null, listeners: EngineListeners): void {
  const manifest = {
    mcp,
    otlp_http: listeners.otlp_http,
    otlp_grpc: listeners.otlp_grpc,
    data_path: listeners.data_path,
    pid: process.pid,
  };
  const partial = `${file}.${process.pid}.tmp`;
  writeFileSync(partial, JSON.stringify(manifest) + "\n");
  renameSync(partial, file);
  ownedManifests.add(file);
}

/**
 * Removes the manifest when this process owns it, or before startup only if no live process owns it.
 * Prevents a second nami-mcp started with the same --ready-file from deleting a running instance's manifest
 * before the native engine acquires the store lock.
 */
export function removeReadyManifest(file: string): void {
  if (ownedManifests.delete(file)) {
    rmSync(file, { force: true });
    return;
  }
  if (ownedByAnotherLiveProcess(file)) return;
  rmSync(file, { force: true });
}
