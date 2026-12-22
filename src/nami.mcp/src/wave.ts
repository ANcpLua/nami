import { validateToolCall } from "./contracts/generated/tool-contracts.js";
import type { Credential, Engine } from "./engine.js";

/** The hook events nami answers, and how far back the first one of a session looks, in milliseconds. */
const EVENTS: Readonly<Record<string, number>> = {
  // In the middle of the work: what happened since the command began.
  PostToolUse: 0, PostToolUseFailure: 0,
  // With the person's message. A new session hears once what happened while no Claude was there.
  UserPromptSubmit: 12 * 3_600_000,
};
/** A hook makes Claude wait. An engine that needs longer has no answer in time, and the wave stays away. */
const PATIENCE_MS = 800;
const SESSIONS = 1_000;

interface Heard { readonly since: number; readonly told: Map<string, number> }
interface Group { readonly error_type: string; readonly operation: string; readonly count: number; readonly last_seen: string }

const isRecord = (value: unknown): value is Record<string, unknown> => typeof value === "object" && value !== null && !Array.isArray(value);
const isGroup = (value: unknown): value is Group => isRecord(value) && typeof value.error_type === "string"
  && typeof value.operation === "string" && typeof value.count === "number" && typeof value.last_seen === "string";

function ago(milliseconds: number): string {
  const seconds = Math.max(0, Math.round(milliseconds / 1000));
  for (const [size, name] of [[3600, "hour"], [60, "minute"]] as const)
    if (seconds >= size) { const n = Math.floor(seconds / size); return `${n} ${name}${n === 1 ? "" : "s"} ago`; }
  return `${seconds} second${seconds === 1 ? "" : "s"} ago`;
}

/**
 * nami waves at Claude (docs/specs/wave.md): Claude Code calls this address itself, from a hook of type "http", and
 * nami answers with one line when something happened that this session has not been told. Most answers are empty.
 *
 * Claude Code sends the whole event: the command with its output, or the person's message. nami reads the session's
 * ID, the event's name and the duration, and neither keeps nor logs nor answers with any of the rest. That is also why the
 * address exists only on a nami that this machine alone can reach (main.ts).
 */
export class Wave {
  private readonly heard = new Map<string, Heard>();
  constructor(private readonly engine: Pick<Engine, "call">) {}

  async answer(request: Request, url: URL, credential: Credential): Promise<Response> {
    if (request.method !== "POST") return new Response(null, { status: 405, headers: { Allow: "POST" } });
    // The name comes from the project's own settings and stands in the line, so it is a name and nothing else.
    const service = url.searchParams.get("service") ?? "";
    if (!/^[\p{L}\p{N}._:/@ -]{1,256}$/u.test(service))
      return new Response("Name the service: /wave?service=<its service.name>\n", { status: 400 });
    let event: unknown;
    try { event = await request.json(); } catch { return new Response(null, { status: 400 }); }
    if (!isRecord(event) || typeof event.session_id !== "string" || typeof event.hook_event_name !== "string") return new Response(null, { status: 400 });
    const name = event.hook_event_name, back = Object.hasOwn(EVENTS, name) ? EVENTS[name] : undefined;
    if (back === undefined) return new Response(null);
    const line = await this.news(service, event.session_id, credential, back + (typeof event.duration_ms === "number" ? event.duration_ms : 0) + 500, request.signal);
    return line === undefined ? new Response(null) : Response.json({ hookSpecificOutput: { hookEventName: name, additionalContext: line } });
  }

  private async news(service: string, session: string, credential: Credential, back: number, signal: AbortSignal): Promise<string | undefined> {
    const key = JSON.stringify([credential, service, session]), now = Date.now();
    let heard = this.heard.get(key);
    if (!heard) {
      if (this.heard.size >= SESSIONS) this.heard.delete(this.heard.keys().next().value!);
      this.heard.set(key, heard = { since: now - back, told: new Map() });
    }
    // No answer is not "all is well": then nothing counts as told, and the next event asks again.
    const groups = await this.errors(service, new Date(heard.since).toISOString(), credential, signal);
    if (!groups) return undefined;
    const counts: number[] = [];
    let latest = 0;
    for (const { error_type, operation, count, last_seen } of groups) {
      const kind = JSON.stringify([error_type, operation]), fresh = count - (heard.told.get(kind) ?? 0);
      if (fresh <= 0) continue;
      heard.told.set(kind, count); counts.push(fresh); latest = Math.max(latest, Date.parse(last_seen));
    }
    if (counts.length === 0) return undefined;
    const total = counts.reduce((sum, count) => sum + count, 0);
    // Numbers nami counted, a time it computed and the owner's name for the service. Every other word in telemetry may be a stranger's.
    return `nami: ${total} error${total === 1 ? "" : "s"}${counts.length > 1 ? ` of ${counts.length} kinds (${counts.join(", ")})` : ""} recorded from ${service}, `
      + `the latest ${ago(now - latest)}. Look: errors_recent, service "${service}".`;
  }

  private async errors(service: string, since: string, credential: Credential, signal: AbortSignal): Promise<Group[] | undefined> {
    const call = validateToolCall("errors_recent", { service, since }, () => true);
    if (!call) return undefined;
    try {
      const reply = await this.engine.call(call, credential, AbortSignal.any([signal, AbortSignal.timeout(PATIENCE_MS)]), null, null);
      return !reply.isError && isRecord(reply.result) && Array.isArray(reply.result.groups) ? reply.result.groups.filter(isGroup) : undefined;
    } catch { return undefined; }
  }
}
