import type { EngineProject } from "../contracts/generated/api.js";
import { EngineError } from "../engine.js";
import { keyHash, type Projects } from "./projects.js";

/** The paths of OTLP/HTTP, which a hosted copy serves beside /mcp: a host maps one domain to one port. */
const PATHS: ReadonlySet<string> = new Set(["/v1/traces", "/v1/logs", "/v1/metrics"]);
/** Bytes of export bodies held here at once, for everybody and for one project, and how long one may take to arrive. */
const HELD_BYTES = 32 * 1024 * 1024, HELD_BYTES_OF_ONE = 8 * 1024 * 1024, EXPORTS_OF_ONE = 8, BODY_WAIT_MS = 15_000, ANSWER_WAIT_MS = 60_000;
/** After this long a body that is still arriving gives its room to others when they need it. */
const PATIENCE_MS = 2_000;

/** A body on its way: what has arrived of it, since when, and how to give it up. */
interface Arriving { bytes: number; readonly since: number; readonly giveUp: () => void }

/**
 * Takes telemetry over the public port and hands it to the engine's OTLP/HTTP listener on this machine. A body is read
 * here in full before the engine sees any of it, because the engine reads one export at a time and a sender that trickles
 * would hold that place; and none is read before its key was found, so a stranger without a key makes nami hold nothing.
 * What counts is what has arrived, not what a sender declares, and when the room is full the bodies that dawdle go
 * first: senders that stall cannot keep out one that does not. The engine judges the key and every limit again.
 */
export class Intake {
  private held = 0;
  private readonly arriving = new Set<Arriving>();
  private readonly senders = new Map<string, { exports: number; bytes: number }>();

  constructor(
    private readonly projects: Projects,
    private readonly listener: string,
    private readonly operatorKeys: (key: string) => boolean,
    private readonly now: () => number = () => performance.now(),
  ) {}

  /** The answer to a request for one of the OTLP paths; undefined for any other path. */
  async answer(request: Request, url: URL): Promise<Response | undefined> {
    if (!PATHS.has(url.pathname)) return undefined;
    if (request.method !== "POST") return new Response(null, { status: 405, headers: { Allow: "POST" } });
    const type = request.headers.get("content-type") ?? "";
    const key = request.headers.get("x-otlp-api-key") ?? "";
    const busy = () => refusal(type, 503, "nami takes as many exports as it can at once; send the export again.", 1);
    let sender: string;
    if (this.operatorKeys(key)) {
      sender = `operator:${keyHash(key)}`;
    } else {
      let found: EngineProject | undefined;
      // Exporters send again after a 503 and drop the export after a 500 (OTLP/HTTP, "Retryable Response Codes").
      try { found = await this.projects.find(key); } catch (error) { if (error instanceof EngineError) return busy(); throw error; }
      if (!found) return refusal(type, 401, "Missing or unknown project key. Send the project's sending key in x-otlp-api-key.");
      if (found.role !== "ingest") return refusal(type, 403, "This key reads the project. Send with the project's other key.");
      if (found.refusal !== null) return refusal(type, found.retryAfter === null ? 403 : 429, found.refusal, found.retryAfter);
      sender = found.projectId;
    }
    const most = this.projects.limits.requestBytes;
    const long = () => refusal(type, 413, `An export has at most ${most} bytes here. Send fewer records at once.`);
    if (Number(request.headers.get("content-length") ?? 0) > most) return long();
    const own = this.senders.get(sender) ?? { exports: 0, bytes: 0 };
    if (own.exports >= EXPORTS_OF_ONE) return busy();
    own.exports++;
    this.senders.set(sender, own);
    let taken = 0;
    const release = () => {
      if (taken === 0) return;
      this.held -= taken; own.bytes -= taken; taken = 0;
    };
    try {
      const body = await this.read(request.body, most, (bytes, self) => {
        if (own.bytes + bytes > HELD_BYTES_OF_ONE || !this.room(bytes, self)) return false;
        own.bytes += bytes; this.held += bytes; taken += bytes;
        return true;
      }, release);
      if (body === "late") return refusal(type, 408, "The export did not arrive in time.");
      if (body === "long") return long();
      if (body === "full") return busy();
      const headers = new Headers({ "x-otlp-api-key": key });
      for (const name of ["content-type", "content-encoding", "x-nami-project"]) { const value = request.headers.get(name); if (value !== null) headers.set(name, value); }
      const reply = await fetch(this.listener + url.pathname, { method: "POST", headers, body, redirect: "manual", signal: AbortSignal.timeout(ANSWER_WAIT_MS) });
      const answer = new Headers();
      for (const name of ["content-type", "retry-after"]) { const value = reply.headers.get(name); if (value !== null) answer.set(name, value); }
      return new Response(await reply.arrayBuffer(), { status: reply.status, headers: answer });
    } catch {
      return refusal(type, 503, "nami could not store the export; send it again.", 5);
    } finally {
      release(); own.exports--;
      if (own.exports === 0) this.senders.delete(sender);
    }
  }

  /** Whether so many more bytes fit, after bodies that have been arriving for too long were given up, the oldest first. */
  private room(bytes: number, self: Arriving): boolean {
    for (const body of this.arriving) {
      if (HELD_BYTES - this.held >= bytes || this.now() - body.since < PATIENCE_MS) break;
      if (body === self) continue;
      this.arriving.delete(body);
      body.giveUp();
    }
    return HELD_BYTES - this.held >= bytes;
  }

  /** The whole body, or why there is none: it came too slowly, it is longer than `limit`, or there is no room for it. */
  private async read(body: ReadableStream<Uint8Array> | null, limit: number,
    take: (bytes: number, self: Arriving) => boolean, release: () => void): Promise<Uint8Array<ArrayBuffer> | "late" | "long" | "full"> {
    if (!body) return new Uint8Array(0);
    const reader = body.getReader(), chunks: Uint8Array[] = [];
    const cancel = () => { void reader.cancel().catch(() => { /* the sender is gone */ }); };
    let late = false;
    const giveUp = () => { late = true; chunks.length = 0; release(); cancel(); };
    const own: Arriving = { bytes: 0, since: this.now(), giveUp };
    this.arriving.add(own);
    const timer = setTimeout(giveUp, BODY_WAIT_MS);
    try {
      for (;;) {
        const { done, value } = await reader.read();
        if (late) return "late";
        if (done) break;
        if (own.bytes + value.byteLength > limit) { cancel(); return "long"; }
        if (!take(value.byteLength, own)) { cancel(); return "full"; }
        own.bytes += value.byteLength;
        chunks.push(value);
      }
    } finally { clearTimeout(timer); this.arriving.delete(own); }
    const whole = new Uint8Array(own.bytes);
    let at = 0;
    for (const chunk of chunks) { whole.set(chunk, at); at += chunk.byteLength; }
    return whole;
  }
}

/** Encodes a non-negative 32-bit integer as unsigned protobuf base-128 varint. */
function varint(value: number): number[] {
  const bytes: number[] = [];
  let remaining = value >>> 0;
  while (remaining >= 0x80) {
    bytes.push((remaining & 0x7f) | 0x80);
    remaining >>>= 7;
  }
  bytes.push(remaining);
  return bytes;
}

/** An OTLP failure as the engine writes it (OtlpHttpResult.cs): a google.rpc.Status with a message, in the encoding of the request. */
export function refusal(contentType: string, status: number, message: string, retryAfter: number | null = null): Response {
  const headers: Record<string, string> = retryAfter === null ? {} : { "Retry-After": String(retryAfter) };
  if (contentType.split(";")[0]!.trim().toLowerCase() !== "application/x-protobuf")
    return Response.json({ message }, { status, headers });
  // Status { string message = 2; }: field 2 wire type 2 (tag 18), varint length, UTF-8 bytes.
  const text = Buffer.from(message);
  return new Response(Buffer.concat([Buffer.from([18, ...varint(text.byteLength)]), text]), { status, headers: { ...headers, "Content-Type": "application/x-protobuf" } });
}
