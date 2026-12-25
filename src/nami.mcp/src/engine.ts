import { fromJsonSchema, type JsonSchemaType } from "@modelcontextprotocol/server";
import schemas from "./contracts/generated/contract-schemas.json" with {type: "json"};
import { TOOLS } from "./contracts/generated/manifest.js";
import type { ToolName, ToolReply, ValidatedToolCall } from "./contracts/generated/tool-contracts.js";
const replySchemas = Object.fromEntries(TOOLS.map(tool => [tool.name, fromJsonSchema(schemas[tool.output] as JsonSchemaType)]));
const errorSchema = fromJsonSchema(schemas["Common.ToolError"] as JsonSchemaType);
import { createHash } from "node:crypto";
import { spawn, type ChildProcessWithoutNullStreams } from "node:child_process";
import { once } from "node:events";
import type { EngineCommand, EngineProject, EngineResponse } from "./contracts/generated/api.js";
import type { EngineResponse as EngineResponseJson } from "./contracts/generated/json.js";
import { EngineCommandJson, EngineResponseJson as responseCodec } from "./contracts/generated/serialization.js";
import { CONTRACT_REVISION, ENGINE_LIMITS } from "./contracts/generated/manifest.js";
import { readListeners, type EngineListeners } from "./ready.js";

/**
 * Who asks: a key as the caller sent it, the hash of the read key a sign-in on a hosted copy stands for, or nobody.
 * Only this process can say the second; what a caller sends is always the first. A sign-in to the sample project comes with
 * the note that says so (server.ts).
 */
export type Credential = string | null | { readonly signedIn: string; readonly sample?: string };
/** A command without what the pipe adds to it. */
type Ask = EngineCommand extends infer C ? C extends EngineCommand ? Omit<C, "id" | "revision"> : never : never;
/**
 * The most calls of one project that wait here at once on a hosted copy. The engine answers eight and refuses the rest in
 * words, so an honest burst reaches it; but a refusal takes a moment, and until then one project would hold every place.
 */
const CALLS_OF_ONE = 12;
type ProjectAsk = Extract<Ask, { method: "create_project" | "find_project" | "delete_project" }>;

/** One supervised native engine, with bounded complete JSONL frames and request correlation. */
export class EngineError extends Error {
  constructor(readonly code: "collector_unavailable" | "collector_contract_mismatch" | "invalid_argument", message: string) { super(message); }
}
export class Engine {
  private readonly child;
  private readonly exited: Promise<void>;
  private readonly writesClosed = new AbortController();
  private readonly pending = new Map<string, { resolve: (reply: EngineResponse) => void; reject: (error: Error) => void; cleanup: () => void }>();
  /** On a hosted copy: how many places the calls of each caller's project hold. */
  private readonly asking = new Map<string, number>();
  private sequence = 0;
  private stopped = false;
  private hasExited = false;
  private shutdown: Promise<void> | undefined;
  private reportFailed!: (error: Error) => void;
  /** The one health request the engine holds at a time, and what withdraws it in favour of a tool call. */
  private sharedHealth: { reply: Promise<EngineResponse>; withdraw: AbortController } | undefined;
  readonly ready: Promise<EngineResponse>;
  /** The addresses the engine bound and its store, from the engine's own report (ready.ts). */
  readonly listeners: Promise<EngineListeners>;
  /** Resolves with the reason once the engine has failed by itself and its process is gone; never after close(). */
  readonly failed = new Promise<Error>(resolve => { this.reportFailed = resolve; });

  /**
   * @param stopBudgetMs How long a stop may take before the engine is killed (NAMI_STOP_BUDGET_SECONDS).
   * @param keptForProjects Places that tool calls leave free on a hosted copy: each export asks whose key it carries.
   * Calls are counted against calls alone, so that many such questions at once do not refuse a call for which there is room.
   */
  constructor(path: string, private readonly stopBudgetMs = 8000, private readonly keptForProjects = 0) {
    this.child = spawn(path.endsWith(".dll") ? "dotnet" : path,
      [...(path.endsWith(".dll") ? [path] : []), "--engine", "--listeners-fd", "3"],
      { stdio: ["pipe", "pipe", "inherit", "pipe"], env: engineEnvironment(process.env) }) as ChildProcessWithoutNullStreams;
    this.listeners = readListeners(this.child.stdio[3] as NodeJS.ReadableStream);
    const stopChild = () => { this.child.kill("SIGKILL"); };
    process.once("exit", stopChild);
    this.exited = new Promise(resolve => this.child.once("close", () => {
      this.hasExited = true;
      process.removeListener("exit", stopChild);
      resolve();
    }));
    this.ready = new Promise((resolve, reject) => this.pending.set("ready", { resolve, reject, cleanup() {} }));
    const startup = setTimeout(() => this.fail(new Error("Native engine startup timed out.")), 30000);
    startup.unref();
    void this.ready.then(() => clearTimeout(startup), () => clearTimeout(startup));
    this.child.stdin.on("error", (error) => this.fail(error));
    let buffer: Buffer[] = [];
    let buffered = 0;
    this.child.stdout.on("data", (data: Buffer) => {
      try {
        let start = 0;
        let newline: number;
        while ((newline = data.indexOf(10, start)) >= 0) {
          const part = data.subarray(start, newline);
          const length = buffered + part.length;
          if (length > ENGINE_LIMITS.max_frame_bytes) throw new EngineError("collector_unavailable", "Engine response exceeds its bound.");
          const line = buffer.length === 0 ? part : Buffer.concat([...buffer, part], length);
          buffer = [];
          buffered = 0;
          start = newline + 1;
          const frame: unknown = JSON.parse(line.toString("utf8"));
          if (!isReply(frame) || frame.revision !== CONTRACT_REVISION) throw new EngineError("collector_contract_mismatch", "Engine contract mismatch.");
          const request = this.pending.get(frame.id);
          if (request) { this.pending.delete(frame.id); request.cleanup(); request.resolve(responseCodec.fromJson(frame)); }
        }
        const rest = start === 0 ? data : data.subarray(start);
        if (rest.length > 0) {
          if (buffered + rest.length > ENGINE_LIMITS.max_frame_bytes) throw new EngineError("collector_unavailable", "Engine response exceeds its bound.");
          buffer.push(rest);
          buffered += rest.length;
        }
      } catch (error) { this.fail(error instanceof Error ? error : new Error("Invalid engine response.")); }
    });
    this.child.on("error", (error) => this.fail(error));
    this.child.on("exit", (code, signal) => this.fail(new Error(`Engine exited (${signal ?? code}).`)));
  }

  async request(method: "call" | "health", name: string | null, input: unknown,
    credential: Credential = null, signal?: AbortSignal, traceparent: string | null = null,
    tracestate: string | null = null): Promise<EngineResponse> {
    return this.send(method === "health" ? { method } : { method, name: name ?? "", input, traceparent, tracestate,
      ...(typeof credential === "object" && credential !== null ? { credential: null, signedIn: credential.signedIn } : { credential }) }, signal);
  }

  /** A question about the projects of a hosted copy; its refusal is an answer, not a failure. */
  async project(ask: ProjectAsk): Promise<{ isError: false; project: EngineProject } | { isError: true; code: string; message: string }> {
    const reply = await this.send(ask);
    const result = reply.result as Record<string, unknown>;
    if (reply.isError) return { isError: true, code: String(result.code), message: String(result.message) };
    if (typeof result.project_id !== "string" || (result.role !== "read" && result.role !== "ingest"))
      throw new EngineError("collector_contract_mismatch", "Engine result violates its declared contract.");
    return { isError: false, project: { projectId: result.project_id, role: result.role,
      refusal: typeof result.refusal === "string" ? result.refusal : null, retryAfter: typeof result.retry_after === "number" ? result.retry_after : null } };
  }

  private async send(ask: Ask, signal?: AbortSignal): Promise<EngineResponse> {
    await this.ready;
    if (this.stopped) throw new EngineError("collector_unavailable", "Engine has stopped.");
    signal?.throwIfAborted();
    // A tool call that would find the table full takes the place of the shared health request, if that holds one:
    // the abort frees the place and writes the cancel frame before this call's frame, as for a caller that left.
    if (ask.method !== "health" && this.pending.size >= ENGINE_LIMITS.max_pending) this.sharedHealth?.withdraw.abort();
    const who = ask.method === "call" && this.keptForProjects > 0 ? ask.signedIn ?? createHash("sha256").update(ask.credential ?? "").digest("hex") : undefined;
    let calls = 0;
    if (who !== undefined) for (const held of this.asking.values()) calls += held;
    if (this.pending.size >= ENGINE_LIMITS.max_pending || calls >= ENGINE_LIMITS.max_pending - this.keptForProjects) throw new EngineError("collector_unavailable", "Engine request queue is full.");
    const others = who === undefined ? 0 : this.asking.get(who) ?? 0;
    if (others >= CALLS_OF_ONE) throw new EngineError("collector_unavailable", "This project asks more at once than nami answers. Wait for the earlier answers.");
    const id = String(++this.sequence);
    const request = { ...ask, id, revision: CONTRACT_REVISION } as EngineCommand;
    // Refuse this request before it owns pending state or can affect the shared child.
    const frame = encode(request);
    if (who !== undefined) this.asking.set(who, others + 1);
    const result = new Promise<EngineResponse>((resolve, reject) => {
      const leave = () => {
        signal?.removeEventListener("abort", abort);
        if (who === undefined) return;
        const left = this.asking.get(who)! - 1;
        if (left > 0) this.asking.set(who, left); else this.asking.delete(who);
      };
      const abort = () => {
        this.pending.delete(id);
        leave();
        reject(new Error("Engine request cancelled."));
        void this.write(encode({ id, revision: CONTRACT_REVISION, method: "cancel" })).catch((error: unknown) => this.fail(asError(error)));
      };
      this.pending.set(id, { resolve, reject, cleanup: leave });
      signal?.addEventListener("abort", abort, { once: true });
    });
    // The response promise must be observed even while the pipe is waiting for drain.
    void this.write(frame).catch((error: unknown) => this.fail(asError(error)));
    return result;
  }

  /**
   * The engine's health for GET /health, which needs no key: however many callers wait, they share one engine
   * request and its answer, so they hold one of the places tool calls wait in at most, and even that one only
   * while no call needs it (see request). Callers then get the same refusal as for a full table. Nothing is kept
   * once the answer is there: the next caller asks the engine again.
   */
  health(): Promise<EngineResponse> {
    if (this.sharedHealth) return this.sharedHealth.reply;
    const withdraw = new AbortController();
    const reply = this.request("health", null, null, null, withdraw.signal).catch((error: unknown) => {
      if (withdraw.signal.aborted) throw new EngineError("collector_unavailable", "Engine request queue is full.");
      throw error;
    }).finally(() => { if (this.sharedHealth?.withdraw === withdraw) this.sharedHealth = undefined; });
    this.sharedHealth = { reply, withdraw };
    return reply;
  }

  async call<N extends ToolName>(call: Extract<ValidatedToolCall, {name: N}>,
    credential: Credential, signal?: AbortSignal, traceparent: string | null = null,
    tracestate: string | null = null): Promise<ToolReply<N>> {
    const reply = await this.request("call", call.name, call.input, credential, signal, traceparent, tracestate);
    const validator = reply.isError ? errorSchema : replySchemas[call.name]!;
    const checked = await validator["~standard"].validate(reply.result);
    if (checked.issues) throw new EngineError("collector_contract_mismatch", "Engine result violates its declared tool contract.");
    return {isError: reply.isError, result: checked.value} as ToolReply<N>;
  }

  close(): Promise<void> {
    if (this.shutdown) return this.shutdown;
    this.stopped = true;
    this.writesClosed.abort();
    this.rejectPending(new EngineError("collector_unavailable", "Engine is closing."));
    this.shutdown = this.stopChild();
    return this.shutdown;
  }

  private async stopChild(): Promise<void> {
    if (this.hasExited) return;
    this.child.stdin.end();
    // One stop budget. Closing its input tells the engine to stop: it answers what it is answering during the
    // first five eighths of the budget (5 s of the default 8 s) and then ends by itself
    // (CollectorCoreExtensions.cs). At that moment SIGTERM follows, for an engine that did not see its input
    // close, and SIGKILL at the end. Whoever stops nami from outside has to wait longer than the budget: Docker
    // with a grace period above it.
    const graceful = setTimeout(() => this.child.kill("SIGTERM"), this.stopBudgetMs * 5 / 8);
    const forced = setTimeout(() => this.child.kill("SIGKILL"), this.stopBudgetMs);
    graceful.unref(); forced.unref();
    try { await this.exited; } finally { clearTimeout(graceful); clearTimeout(forced); }
  }

  private async write(frame: string): Promise<void> {
    if (!this.child.stdin.write(frame)) await once(this.child.stdin, "drain", { signal: this.writesClosed.signal });
  }

  private fail(error: Error): void {
    if (this.stopped) return;
    this.stopped = true;
    this.writesClosed.abort();
    this.rejectPending(error);
    this.child.kill("SIGTERM");
    void this.close().then(() => this.reportFailed(error));
  }

  private rejectPending(error: Error): void {
    for (const request of this.pending.values()) { request.cleanup(); request.reject(error); }
    this.pending.clear();
  }
}

/**
 * The engine's environment: the host's, plus a gen0 budget of 16 MiB for the .NET garbage collector unless the
 * host's environment already names one, in either spelling the runtime reads (DOTNET_ wins over COMPlus_ there,
 * so adding the first would override an operator's second). Without the budget the collector leaves the garbage
 * of one request lying until the next ones, which under load was most of the engine's memory growth (three
 * clients at both bounds: about +147 MiB without, about +100 MiB with). The runtime reads this setting from the
 * environment only.
 */
export function engineEnvironment(host: NodeJS.ProcessEnv): NodeJS.ProcessEnv {
  const environment = host.DOTNET_GCgen0size !== undefined || host.COMPlus_GCgen0size !== undefined
    ? host : { ...host, DOTNET_GCgen0size: "0x1000000" };
  return host.NAMI_HOSTED?.trim().toLowerCase() === "on" ? { ...HOSTED_MEMORY, ...environment } : environment;
}

/**
 * On a hosted copy strangers ask the questions. One heap instead of one for each core, and 320 MiB of it: the largest
 * question a full project can ask took 1.1 GB without a limit, and with one it is refused by itself while the engine
 * goes on (measured 2026-12-22, docs/specs/hosted.md).
 */
const HOSTED_MEMORY: NodeJS.ProcessEnv = { DOTNET_gcServer: "0", DOTNET_gcConcurrent: "0", DOTNET_GCHeapHardLimit: "0x14000000" };

function encode(request: EngineCommand): string {
  const frame = JSON.stringify(EngineCommandJson.toJson(request)) + "\n";
  if (Buffer.byteLength(frame) > ENGINE_LIMITS.max_frame_bytes)
    throw new EngineError("invalid_argument", "The encoded request exceeds the engine frame limit.");
  return frame;
}

function isReply(value: unknown): value is EngineResponseJson {
  return typeof value === "object" && value !== null && "id" in value && typeof value.id === "string"
    && "revision" in value && typeof value.revision === "string" && "is_error" in value
    && typeof value.is_error === "boolean" && "result" in value;
}
function asError(error: unknown): Error { return error instanceof Error ? error : new Error("Engine stream failure."); }
