import { atom, read, update } from "claude-code";
import type { EngineInterface, PluginOptions, Register } from "claude-code";

import type { Heard, Told } from "../types";

const MINUTE_MS = 60_000;
const HOUR_MS = 60 * MINUTE_MS;
/** The first message of a session looks this far back: it hears once what happened while no Claude was there. No question looks further. */
const FURTHEST_MS = 12 * HOUR_MS;
/** Claude waits for the wave. A nami that needs longer has no answer in time, and for a while no command asks again. */
const PATIENCE_MS = 2_000;
const PAUSE_MS = 30_000;
/** OpenTelemetry's SDKs send every five seconds unless told otherwise: so long what a command set off can be on its way. */
const SETTLE_MS = 6_000;
/** The conversation itself. A subagent goes by its id, and only the latest are remembered. */
const MAIN = "main";
const SUBAGENTS = 32;
/** Kept with the conversation, so a resumed session has still heard what it heard, and `/clear` starts anew. */
const heard = atom({ plugin: "nami-wave", key: "heard" } as const, null, { shape: "heard-1" });

/** What nami counts since a moment. `logs` are ERROR records without an exception, which stand in none of its groups. */
interface Count { readonly errors: number; readonly logs: number; readonly first: number; readonly last: number }
/** `all` is counted since `from`, where the reader's story began, and `kept` since `since`, where it goes on. */
interface Answer { readonly asked: number; readonly from: number; readonly all: Count; readonly since: number; readonly kept: Count }
/** A line for Claude, and what its reader has been told if Claude never got to read it. */
interface News { readonly line: string; readonly forget: (told: Told) => Told }
interface Group { readonly count: number; readonly first_seen: string; readonly last_seen: string }

const isRecord = (value: unknown): value is Record<string, unknown> => typeof value === "object" && value !== null && !Array.isArray(value);
const isGroup = (value: unknown): value is Group => isRecord(value) && typeof value.count === "number"
  && typeof value.first_seen === "string" && typeof value.last_seen === "string";
const some = (count: number, what: string): string => `${count} ${what}${count === 1 ? "" : "s"}`;

function ago(milliseconds: number): string {
  const seconds = Math.max(0, Math.round(milliseconds / 1000));
  return seconds >= 3600 ? `${some(Math.floor(seconds / 3600), "hour")} ago` : seconds >= 60 ? `${some(Math.floor(seconds / 60), "minute")} ago` : `${some(seconds, "second")} ago`;
}

/** The session's own connection to nami, known by two of its tools: people name their servers as they like. */
async function connected($: EngineInterface): Promise<string | undefined> {
  const names = new Set((await $.tool.list()).map(tool => tool.name));
  const servers = [...names].flatMap(name => /^mcp__(.+)__errors_recent$/.exec(name)?.[1] ?? []).filter(server => names.has(`mcp__${server}__sources_status`));
  return servers.length === 1 ? servers[0] : servers.find(server => server === "nami");
}

/**
 * nami's own words for a service that never sent it anything: `not_found`, about the field `service`. Claude Code hands a
 * refusal over as one text, nami's sentence and below it nami's JSON (2.1.357, 2026-12-23).
 */
function isUnknownService(text: string): boolean {
  try {
    const refusal: unknown = JSON.parse(text.slice(text.indexOf("{")));
    return isRecord(refusal) && refusal.code === "not_found" && refusal.field === "service";
  } catch { return false; }
}

/** Asks nami for one service's errors since a moment. That is all it is sent: no command, no output, no message. */
async function count($: EngineInterface, server: string, service: string, since: number): Promise<Count | "unknown service" | undefined> {
  // Of the groups it asks for numbers and times alone, so no word that a program sent comes even this far.
  const answer = await $.mcp.call(server, "errors_recent", { service, since: new Date(since).toISOString(), fields: ["count", "first_seen", "last_seen"] }).catch(() => undefined);
  if (!answer) return undefined;
  const text = answer.content.findLast(block => block.type === "text")?.text ?? "null";
  if (answer.isError) return isUnknownService(text) ? "unknown service" : undefined;
  // Where another plugin or a hook listens to results, only the text is left of them.
  const result: unknown = answer.structuredContent ?? JSON.parse(text);
  if (!isRecord(result) || !Array.isArray(result.groups)) return undefined;
  const groups = result.groups.filter(isGroup), logs = result.error_logs_without_exception;
  return {
    errors: groups.reduce((sum, group) => sum + group.count, 0),
    logs: typeof logs === "number" ? logs : 0,
    first: Math.min(...groups.map(group => Date.parse(group.first_seen))),
    last: Math.max(0, ...groups.map(group => Date.parse(group.last_seen))),
  };
}

/** Two questions of one millisecond stand in their order. */
let questions = 0;

async function ask($: EngineInterface, told: Told): Promise<Answer | "unknown service" | undefined> {
  const server = await connected($);
  if (server === undefined) return undefined;
  const now = await $.clock.now(), asked = now + (++questions % 1000) / 1000, from = Math.max(told.since, now - FURTHEST_MS);
  // A window that only grows gets slow: over two days nami needed half a second (2026-12-23). So a story older than two hours
  // goes on from an hour ago. That count is taken first: what arrives between the two is told now, and once more later, but never lost.
  const since = from < now - 2 * HOUR_MS ? now - HOUR_MS : from;
  const kept = since === from ? undefined : await count($, server, told.service, since);
  const all = await count($, server, told.service, from);
  if (all === undefined || all === "unknown service") return all;
  if (kept === "unknown service" || (kept === undefined && since !== from)) return undefined;
  return { asked, from, all, since, kept: kept ?? all };
}

/** No answer in time is "late", which is not "no errors". Whoever interrupts Claude does not wait for nami either. */
async function inTime<T>($: EngineInterface, interrupted: AbortSignal, work: Promise<T>): Promise<T | "late"> {
  const enough = new AbortController(), stop = () => enough.abort();
  interrupted.addEventListener("abort", stop);
  if (interrupted.aborted) stop();
  try {
    return await Promise.race([work, $.clock.sleep(PATIENCE_MS, { signal: enough.signal }).then(() => "late" as const, () => "late" as const)]);
  } finally {
    interrupted.removeEventListener("abort", stop);
    stop();
  }
}

/** Until when nobody asks, because nami did not answer the last question. */
let pausedUntil = 0;
/** From when on the end of a turn looks once more, because a command ran that may have changed something. */
let owedFrom: number | undefined;

/** What nami recorded that this reader has not been told, and from here on has. */
async function news($: EngineInterface, options: PluginOptions, reader: string, since: number, interrupted: AbortSignal): Promise<News | undefined> {
  const service = await $.env.get("NAMI_SERVICE") || String(options.service ?? "");
  if (service === "") return undefined;
  // The name stands in the line, so it is a name and nothing else.
  if (!/^[\p{L}\p{N}._:/@ -]{1,256}$/u.test(service)) throw new Error("the service's name holds a character that no name has");
  const own = (all: Heard | null): Told => all?.[reader]?.service === service ? all[reader] : { service, since, asked: 0, errors: 0, logs: 0, last: 0, isUnknown: false };
  const put = (all: Heard | null, told: Told): Heard => {
    const readers = Object.entries(all ?? {}).filter(([name]) => name !== reader).concat([[reader, told]]);
    return Object.fromEntries([...readers.filter(([name]) => name === MAIN), ...readers.filter(([name]) => name !== MAIN).slice(-SUBAGENTS)]);
  };
  let session = await read($, heard);
  if (session?.[reader]?.service !== service) session = await update($, heard, all => put(all, own(all)), { lasts: "transcript" });

  const before = own(session), answer = await inTime($, interrupted, ask($, before));
  if (interrupted.aborted) return undefined;
  pausedUntil = answer === "late" ? await $.clock.now() + PAUSE_MS : 0;
  // Claude is told nothing of it, because it could do nothing about it. The person sees it under the prompt until nami answers.
  $.ui.status(answer === "late" || answer === undefined ? "no answer from nami: errors can go unseen"
    : answer === "unknown service" ? `nami has no telemetry from ${service}` : undefined);
  if (answer === "late" || answer === undefined) return undefined;
  if (answer === "unknown service") {
    // A mistyped name would else be as quiet as a healthy program. Said once: a program may well send its first word later.
    if (before.isUnknown) return undefined;
    let isNew = false;
    await update($, heard, all => {
      isNew = !own(all).isUnknown;
      return put(all, { ...own(all), isUnknown: true });
    }, { lasts: "transcript" });
    return isNew ? { line: `nami: no telemetry from a service named ${service}, so its errors cannot be seen. Look: sources_status.`, forget: told => ({ ...told, isUnknown: false }) } : undefined;
  }

  const { asked, from, all: counted, since: goesOn, kept } = answer;
  // What was told before the furthest look back is not in the count.
  const inReach = (told: Told): Told => told.since < from ? { ...told, since: from, errors: 0, logs: 0 } : told;
  // nami started anew when every error it counts came after the last one told. The second signal of an error can move its time as
  // well, by as long as its request took, but it leaves no fewer errors.
  const isAnew = (told: Told): boolean => counted.first > told.last + (counted.errors < told.errors ? 0 : MINUTE_MS);
  /** Totals and not kinds of error, because an error changes its kind as well when its second signal arrives. */
  const untold = (told: Told) => ({
    errors: isAnew(told) ? counted.errors : Math.max(0, counted.errors - told.errors),
    logs: Math.max(0, counted.logs - told.logs),
  });
  const isNothing = (fresh: { errors: number; logs: number }): boolean => fresh.errors === 0 && fresh.logs === 0;
  if (isNothing(untold(inReach(before))) && goesOn === before.since && counted.errors === before.errors && counted.logs === before.logs) return undefined;
  // Two commands may end together. The one that writes first tells it; the other is called again and finds nothing new.
  let fresh = { errors: 0, logs: 0 }, written = before;
  await update($, heard, all => {
    fresh = { errors: 0, logs: 0 };
    // The other one asked later, or has moved the story on and this count is from its old beginning. The next event asks again.
    if (own(all).since !== before.since || own(all).asked > asked) return put(all, own(all));
    const told = inReach(own(all)), isMoved = goesOn !== told.since;
    fresh = untold(told);
    written = {
      // The count is kept also where it fell: two errors become one when a second signal shows that they were the same. With the
      // higher one the next error would go unsaid.
      ...told, since: goesOn, asked, errors: isMoved ? kept.errors : counted.errors, logs: isMoved ? kept.logs : counted.logs,
      last: Math.max(told.last, counted.last),
    };
    return put(all, written);
  }, { lasts: "transcript" });
  if (isNothing(fresh)) return undefined;

  // Numbers nami counted, a time computed here and the owner's name for the service. Every other word in telemetry may be a stranger's.
  const what = [...fresh.errors > 0 ? [some(fresh.errors, "new error")] : [], ...fresh.logs > 0 ? [some(fresh.logs, "new error log")] : []].join(" and ");
  const line = fresh.errors > 0
    ? `nami: ${what} recorded from ${service}, the latest ${ago(await $.clock.now() - counted.last)}. Look: errors_recent, service "${service}".`
    : `nami: ${what} recorded from ${service}. Look: logs_search, service "${service}", min_severity ERROR.`;
  return {
    line,
    forget: told => JSON.stringify(told) === JSON.stringify(written) ? before
      : { ...told, errors: Math.max(0, told.errors - fresh.errors), logs: Math.max(0, told.logs - fresh.logs) },
  };
}

/**
 * nami waves at Claude (docs/specs/wave.md). The mod adds a line and does nothing else: what it gets from `next` it gives
 * back whole. A hook that throws is skipped by Claude Code, which names the reason in its debug log, and the command or
 * the message goes on without it. So a wrong setting is an error here, and a nami that is away is silence.
 *
 * Not `classic.PostToolUse`: where an organization manages Claude Code, those events pass over the plugins of its people. There
 * the look at the end of a turn, for which nothing else exists, stays away as well.
 */
export const register: Register = (on, options) => {
  // On Windows it is PowerShell. The types are those of the machine that wrote them, and there is none on a Mac.
  on("tool.call", { tool: ["Bash", "PowerShell" as "Bash", "Agent"] }, async ($, e, next) => {
    // Beside a subagent's report the line stands as well, for a report can say PASS and leave out what the subagent had read.
    // A command that another mod runs has no Claude that would read it.
    if (next.origin.plugin !== "engine") return next(e);
    const began = await $.clock.now();
    const ran = await next(e);
    if (ran.deny !== undefined) return ran;
    const ended = await $.clock.now(), reader = e.agentId ?? MAIN;
    const said = ended < pausedUntil ? undefined : await news($, options, reader, began - 500, next.signal);
    // Claude Code says of every result whether the command only read, as `ls` and `git status` do. That sets nothing off.
    if (ran.isReadOnly !== true) owedFrom = said ? ended : ended + SETTLE_MS;
    return said ? { ...ran, context: [...(ran.context ?? []), said.line] } : ran;
  });

  // One more look before Claude is done, for what a server sends seconds after the command that set it off. With a line from here
  // Claude goes on, and the next end of that turn does not look again, so this cannot go round.
  on("classic.Stop", async ($, e, next) => {
    const ended = await next(e);
    const now = await $.clock.now();
    if (owedFrom === undefined || e.stop_hook_active || now < pausedUntil) return ended;
    if (owedFrom > now) await $.clock.sleep(owedFrom - now, { signal: next.signal }).catch(() => undefined);
    if (next.signal.aborted) return ended;
    owedFrom = undefined;
    const said = await news($, options, MAIN, await $.clock.now() - FURTHEST_MS, next.signal);
    return said ? { ...ended, additionalContext: [...(ended.additionalContext ?? []), said.line] } : ended;
  });

  on("prompt.submit", async ($, e, next) => {
    const now = await $.clock.now(), said = now < pausedUntil ? undefined : await news($, options, MAIN, now - FURTHEST_MS, next.signal);
    if (!said) return next(e);
    const entered = await next({ ...e, context: [...(e.context ?? []), said.line] });
    // Stopped by somebody else: Claude did not read the line, so it does not count as told.
    if (entered.drop !== undefined)
      await update($, heard, all => all?.[MAIN] ? { ...all, [MAIN]: said.forget(all[MAIN]) } : all, { lasts: "transcript" });
    return entered;
  });
};
