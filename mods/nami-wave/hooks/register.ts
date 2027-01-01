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
/** Maximum pages of `errors_recent` read within PATIENCE_MS before surfacing truncation to Claude. */
const MAX_PAGES = 5;
/** Service names are identifiers without spaces or control characters, so untrusted project settings cannot inject prose. */
const SERVICE_NAME = /^[\p{L}\p{N}._:/@-]{1,256}$/u;
/** Kept with the conversation, so a resumed session has still heard what it heard, and `/clear` starts anew. */
const heard = atom({ plugin: "nami-wave", key: "heard" } as const, null, { shape: "heard-1" });

/** What nami counts since a moment. `logs` are ERROR records without an exception, which stand in none of its groups. */
interface Count {
  readonly errors: number;
  readonly logs: number;
  readonly first: number;
  readonly last: number;
  readonly truncated: boolean;
  readonly missedGap: number;
  readonly missedCount: number;
  readonly incomplete: boolean;
}
/** `all` is counted since `from`, where the reader's story began, and `kept` since `since`, where it goes on. */
interface Answer { readonly asked: number; readonly from: number; readonly all: Count; readonly since: number; readonly kept: Count }
/** A line for Claude, and what its reader has been told if Claude never got to read it. */
interface News { readonly line: string; readonly forget: (told: Told) => Told }
interface Group { readonly count: number; readonly first_seen: string; readonly last_seen: string }

const isRecord = (value: unknown): value is Record<string, unknown> => typeof value === "object" && value !== null && !Array.isArray(value);
const isCount = (value: unknown): value is number => typeof value === "number" && Number.isFinite(value) && value >= 0;
const isGroup = (value: unknown): value is Group => isRecord(value) && isCount(value.count)
  && typeof value.first_seen === "string" && typeof value.last_seen === "string";
const some = (count: number, what: string): string => `${count} ${what}${count === 1 ? "" : "s"}`;
const safeLast = (value: unknown): number => typeof value === "number" && Number.isFinite(value) && value >= 0 ? value : 0;

function ago(milliseconds: number): string {
  const seconds = Math.max(0, Math.round(milliseconds / 1000));
  return seconds >= 3600 ? `${some(Math.floor(seconds / 3600), "hour")} ago` : seconds >= 60 ? `${some(Math.floor(seconds / 60), "minute")} ago` : `${some(seconds, "second")} ago`;
}

/** The session's own connections to a nami, known by two of its tools: people name their servers as they like. */
async function namis($: EngineInterface): Promise<readonly string[] | undefined> {
  const listed = await $.tool.list().catch(() => undefined);
  if (!listed) return undefined;
  const names = new Set(listed.map(tool => tool.name));
  return [...names].flatMap(name => /^mcp__(.+)__errors_recent$/.exec(name)?.[1] ?? []).filter(server => names.has(`mcp__${server}__sources_status`));
}

/** The one to ask: the only one, or of several the one called nami. */
const chosen = (servers: readonly string[] | undefined): string | undefined =>
  servers?.length === 1 ? servers[0] : servers?.find(server => server === "nami");

/** The service whose errors are counted, and where its name was found. */
async function named($: EngineInterface, options: PluginOptions): Promise<{ readonly service: string; readonly from: string }> {
  const service = await $.env.get("NAMI_SERVICE");
  return service ? { service, from: "NAMI_SERVICE" } : { service: String(options.service ?? ""), from: "the plugin's setting" };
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
async function count($: EngineInterface, server: string, service: string, since: number, signal: AbortSignal): Promise<Count | "unknown service" | "bad" | undefined> {
  const sinceIso = new Date(since).toISOString();
  const fields = ["count", "first_seen", "last_seen"];
  let errors = 0, logs = 0, first = Number.POSITIVE_INFINITY, last = 0;
  let truncated = false, missedGap = 0, missedCount = 0, incomplete = false;
  let cursor: string | undefined;

  for (let page = 0; page < MAX_PAGES; page++) {
    if (signal.aborted) return undefined;
    // Of the groups it asks for numbers and times alone, so no word that a program sent comes even this far.
    const args: Record<string, unknown> = cursor === undefined ? { service, since: sinceIso, fields } : { service, since: sinceIso, fields, cursor };
    const answer = await $.mcp.call(server, "errors_recent", args).catch(() => undefined);
    if (!answer) return undefined;
    const text = answer.content.findLast(block => block.type === "text")?.text ?? "null";
    if (answer.isError) return isUnknownService(text) ? "unknown service" : undefined;
    // Where another plugin or a hook listens to results, only the text is left of them.
    let result: unknown = answer.structuredContent;
    if (result === undefined) {
      try { result = JSON.parse(text); } catch { return "bad"; }
    }
    if (!isRecord(result) || !Array.isArray(result.groups)) return "bad";

    const groups = result.groups.filter(isGroup);
    errors += groups.reduce((sum, group) => sum + group.count, 0);
    for (const group of groups) {
      const seenFirst = Date.parse(group.first_seen), seenLast = Date.parse(group.last_seen);
      if (Number.isFinite(seenFirst) && seenFirst < first) first = seenFirst;
      if (Number.isFinite(seenLast) && seenLast > last) last = seenLast;
    }

    const freshness = isRecord(result.freshness) ? result.freshness : undefined;
    if (page === 0) {
      logs = isCount(result.error_logs_without_exception) ? result.error_logs_without_exception : 0;
      if (freshness) {
        const gaps = Array.isArray(freshness.not_recorded) ? freshness.not_recorded.filter(isRecord) : [];
        if (gaps.length > 0) {
          missedCount = gaps.length;
          const gapTimes = gaps.map(gap => typeof gap.since === "string" ? Date.parse(gap.since) : Number.NaN).filter(Number.isFinite);
          missedGap = gapTimes.length > 0 ? Math.max(...gapTimes) : 1;
        }
        const lagging = Array.isArray(freshness.lagging_signals) && freshness.lagging_signals.length > 0;
        const unobserved = Array.isArray(freshness.unobserved_signals) ? freshness.unobserved_signals.filter(s => typeof s === "string") : [];
        // A service that only exports traces or only exports logs has one unobserved signal on every call; do not cry wolf for that.
        const onlySingleUnobserved = !lagging && gaps.length === 0 && unobserved.length === 1;
        if (freshness.complete === false && gaps.length === 0 && !onlySingleUnobserved) incomplete = true;
      }
    }

    const pageTruncated = freshness?.truncated === true;
    const nextCursor = typeof result.next_cursor === "string" && result.next_cursor.length > 0 ? result.next_cursor : undefined;
    if (!pageTruncated) {
      truncated = false;
      break;
    }
    if (nextCursor === undefined || page + 1 >= MAX_PAGES) {
      truncated = true;
      break;
    }
    cursor = nextCursor;
  }

  return { errors, logs, first, last, truncated, missedGap, missedCount, incomplete };
}

/** Two questions of one millisecond stand in their order. */
let questions = 0;

async function ask($: EngineInterface, told: Told, signal: AbortSignal): Promise<Answer | "unknown service" | "bad" | undefined> {
  const server = chosen(await namis($));
  if (server === undefined || signal.aborted) return undefined;
  const now = await $.clock.now(), asked = now + (++questions % 1000) / 1000, from = Math.max(told.since, now - FURTHEST_MS);
  // A window that only grows gets slow: over two days nami needed half a second (2026-12-23). So a story older than two hours
  // goes on from an hour ago. That count is taken first: what arrives between the two is told now, and once more later, but never lost.
  const since = from < now - 2 * HOUR_MS ? now - HOUR_MS : from;
  const kept = since === from ? undefined : await count($, server, told.service, since, signal);
  if (kept === "unknown service" || kept === "bad") return kept;
  if (kept === undefined && since !== from) return undefined;
  const all = await count($, server, told.service, from, signal);
  if (all === undefined || all === "unknown service" || all === "bad") return all;
  return { asked, from, all, since, kept: kept ?? all };
}

/** No answer in time is "late", which is not "no errors". Whoever interrupts Claude does not wait for nami either. */
async function inTime<T>($: EngineInterface, interrupted: AbortSignal, start: (signal: AbortSignal) => Promise<T>): Promise<T | "late"> {
  const enough = new AbortController(), stop = () => enough.abort();
  interrupted.addEventListener("abort", stop);
  if (interrupted.aborted) stop();
  const work = start(enough.signal);
  // If the timeout or abort wins the race, a late rejection from `work` must not become an unhandled rejection.
  void work.catch(() => undefined);
  try {
    return await Promise.race([work, $.clock.sleep(PATIENCE_MS, { signal: enough.signal }).then(() => "late" as const, () => "late" as const)]);
  } finally {
    interrupted.removeEventListener("abort", stop);
    stop();
  }
}

/** Until when nobody asks, because nami did not answer the last question. */
let pausedUntil = 0;
/** What `/wave` tells a person: the last question with what came of it, and the last line Claude was given. */
let lastAsked: { readonly at: number; readonly answer: string } | undefined, lastTold: { readonly at: number; readonly line: string } | undefined;
/** Pending end-of-turn look (an object token so each mutating command owns its own identity even in the same ms). */
let owed: { readonly at: number } | undefined;

const sameTold = (a: Told, b: Told): boolean =>
  a.service === b.service && a.since === b.since && a.asked === b.asked
  && a.errors === b.errors && a.logs === b.logs && safeLast(a.last) === safeLast(b.last)
  && a.isUnknown === b.isUnknown && (a.epoch ?? 0) === (b.epoch ?? 0)
  && (a.isTruncated ?? false) === (b.isTruncated ?? false)
  && (a.missedGap ?? 0) === (b.missedGap ?? 0) && (a.missedCount ?? 0) === (b.missedCount ?? 0)
  && (a.isIncomplete ?? false) === (b.isIncomplete ?? false);

/** What nami recorded that this reader has not been told, and from here on has. */
async function news($: EngineInterface, options: PluginOptions, reader: string, since: number, interrupted: AbortSignal): Promise<News | undefined> {
  const { service } = await named($, options);
  if (service === "") return undefined;
  // The name stands in the line, so it is a name and nothing else.
  if (!SERVICE_NAME.test(service)) throw new Error("the service's name holds a character that no name has");
  const own = (all: Heard | null): Told => all?.[reader]?.service === service ? all[reader] : { service, since, asked: 0, errors: 0, logs: 0, last: 0, isUnknown: false };
  const put = (all: Heard | null, told: Told): Heard => {
    const readers = Object.entries(all ?? {}).filter(([name]) => name !== reader).concat([[reader, told]]);
    return Object.fromEntries([...readers.filter(([name]) => name === MAIN), ...readers.filter(([name]) => name !== MAIN).slice(-SUBAGENTS)]);
  };
  let session = await read($, heard);
  if (session?.[reader]?.service !== service) session = await update($, heard, all => put(all, own(all)), { lasts: "transcript" });

  const before = own(session), answer = await inTime($, interrupted, signal => ask($, before, signal));
  if (interrupted.aborted) return undefined;
  const at = await $.clock.now();
  pausedUntil = answer === "late" || answer === "bad" ? at + PAUSE_MS : 0;
  lastAsked = {
    at, answer: answer === "unknown service" ? `it has no telemetry from ${service}`
      : typeof answer === "object" ? `${some(answer.all.errors, "error")} and ${some(answer.all.logs, "error log")} from ${service}` : "no answer",
  };
  // Claude is told nothing of it, because it could do nothing about it. The person sees it under the prompt until nami answers.
  $.ui.status(answer === "late" || answer === "bad" || answer === undefined ? "no answer from nami: errors can go unseen"
    : answer === "unknown service" ? `nami has no telemetry from ${service}` : undefined);
  if (answer === "late" || answer === "bad" || answer === undefined) return undefined;
  if (answer === "unknown service") {
    // A mistyped name would else be as quiet as a healthy program. Said once: a program may well send its first word later.
    if (before.isUnknown) return undefined;
    let isNew = false;
    await update($, heard, all => {
      if (all?.[reader]?.service !== service) return all;
      isNew = !all[reader].isUnknown;
      return put(all, { ...all[reader], isUnknown: true });
    }, { lasts: "transcript" });
    return isNew
      ? {
        line: `nami: no telemetry from a service named ${service}, so its errors cannot be seen. Look: sources_status.`,
        forget: told => told.service === service ? { ...told, isUnknown: false } : told,
      }
      : undefined;
  }

  const { asked, from, all: counted, since: goesOn, kept } = answer;
  // What was told before the furthest look back is not in the count.
  const inReach = (told: Told): Told => told.since < from
    ? { ...told, since: from, errors: 0, logs: 0, isTruncated: false, missedGap: 0, missedCount: 0, isIncomplete: false } : told;
  // nami started anew when all previously told errors vanished (count dropped to 0, or every counted error came after the last told)
  // or when `error_logs_without_exception` fell below what was told in the same window.
  const isErrorRestart = (told: Told): boolean =>
    told.errors > 0 && (counted.errors === 0 || (Number.isFinite(counted.first) && counted.first > safeLast(told.last) + (counted.errors < told.errors ? 0 : MINUTE_MS)));
  const isAnew = (told: Told): boolean => isErrorRestart(told) || counted.logs < told.logs;
  /** Totals and not kinds of error, because an error changes its kind as well when its second signal arrives. */
  const untold = (told: Told) => {
    const anew = isAnew(told);
    return {
      errors: anew ? counted.errors : Math.max(0, counted.errors - told.errors),
      logs: anew ? counted.logs : Math.max(0, counted.logs - told.logs),
      truncated: counted.truncated && !(told.isTruncated ?? false),
      missed: counted.missedCount > 0 && (counted.missedGap > (told.missedGap ?? 0) || counted.missedCount > (told.missedCount ?? 0)),
      incomplete: counted.incomplete && !(told.isIncomplete ?? false),
    };
  };
  const isNothing = (fresh: ReturnType<typeof untold>): boolean =>
    fresh.errors === 0 && fresh.logs === 0 && !fresh.truncated && !fresh.missed && !fresh.incomplete;
  if (isNothing(untold(inReach(before))) && goesOn === before.since
    && counted.errors === before.errors && counted.logs === before.logs
    && counted.truncated === (before.isTruncated ?? false)
    && counted.missedGap === (before.missedGap ?? 0) && counted.missedCount === (before.missedCount ?? 0)
    && counted.incomplete === (before.isIncomplete ?? false)) return undefined;
  // Two commands may end together. The one that writes first tells it; the other is called again and finds nothing new.
  let fresh = { errors: 0, logs: 0, truncated: false, missed: false, incomplete: false }, written = before, didMove = false;
  await update($, heard, all => {
    fresh = { errors: 0, logs: 0, truncated: false, missed: false, incomplete: false };
    // A service switch happened in the meantime; do not overwrite the new service's state.
    if (all?.[reader]?.service !== service) return all;
    const current = all[reader];
    // The other one asked later, or has moved the story on and this count is from its old beginning. The next event asks again.
    if (current.since !== before.since || current.asked > asked) return all;
    const told = inReach(current), isMoved = goesOn !== told.since, anew = isAnew(told);
    didMove = isMoved;
    fresh = untold(told);
    const nextCount = isMoved ? kept : counted;
    written = {
      // The count is kept also where it fell: two errors become one when a second signal shows that they were the same. With the
      // higher one the next error would go unsaid.
      ...told,
      since: goesOn,
      asked,
      errors: nextCount.errors,
      logs: nextCount.logs,
      last: anew ? nextCount.last : Math.max(safeLast(told.last), counted.last),
      epoch: (told.epoch ?? 0) + (anew ? 1 : 0),
      isTruncated: nextCount.truncated,
      missedGap: nextCount.missedGap,
      missedCount: nextCount.missedCount,
      isIncomplete: nextCount.incomplete,
    };
    return put(all, written);
  }, { lasts: "transcript" });
  if (isNothing(fresh)) return undefined;

  // Numbers nami counted, a time computed here and the owner's name for the service. Every other word in telemetry may be a stranger's.
  const errorPhrase = fresh.errors > 0 ? `${counted.truncated ? "at least " : ""}${some(fresh.errors, "new error")}` : "";
  const logPhrase = fresh.logs > 0 ? some(fresh.logs, "new error log") : "";
  const what = [errorPhrase, logPhrase].filter(Boolean).join(" and ");
  const caveats = [
    ...counted.truncated && fresh.errors === 0 ? ["errors_recent was truncated, so more errors may exist"] : [],
    ...counted.missedCount > 0 ? ["nami missed telemetry in this window"] : [],
    ...counted.incomplete ? ["telemetry in this window is incomplete"] : [],
  ];
  const suffix = caveats.length > 0 ? `; ${caveats.join("; ")}` : "";
  let line: string;
  if (fresh.errors > 0) {
    const latest = counted.last > 0 ? `, the latest ${ago(await $.clock.now() - counted.last)}` : "";
    line = `nami: ${what} recorded from ${service}${latest}${suffix}. Look: errors_recent, service "${service}".`;
  } else if (fresh.logs > 0) {
    const look = counted.truncated || counted.missedCount > 0 || counted.incomplete
      ? `errors_recent, service "${service}"` : `logs_search, service "${service}", min_severity ERROR`;
    line = `nami: ${what} recorded from ${service}${suffix}. Look: ${look}.`;
  } else {
    // All of them in one line, because each counts as told from here on.
    const found = [
      ...fresh.missed ? [`nami missed telemetry in this window for ${service}`] : [],
      ...fresh.truncated ? [`errors_recent for ${service} was truncated`] : [],
      ...fresh.incomplete ? [`telemetry in this window for ${service} is incomplete`] : [],
    ];
    const so = fresh.missed || fresh.incomplete ? "errors may be missing" : "more errors may be recorded";
    line = `nami: ${found.join(" and ")}, so ${so}. Look: errors_recent, service "${service}".`;
  }
  return {
    line,
    forget: told => {
      if (told.service !== service) return told;
      if (sameTold(told, written)) return before;
      // Do not subtract counts across a window shift or a nami restart.
      if (told.since !== written.since || (told.epoch ?? 0) !== (written.epoch ?? 0)) return told;
      const rewindErrors = didMove ? Math.min(fresh.errors, written.errors) : fresh.errors;
      const rewindLogs = didMove ? Math.min(fresh.logs, written.logs) : fresh.logs;
      return {
        ...told,
        errors: Math.max(0, told.errors - rewindErrors),
        logs: Math.max(0, told.logs - rewindLogs),
        ...(fresh.truncated ? { isTruncated: false } : {}),
        ...(fresh.missed ? { missedGap: before.missedGap ?? 0, missedCount: before.missedCount ?? 0 } : {}),
        ...(fresh.incomplete ? { isIncomplete: false } : {}),
      };
    },
  };
}

/** Whether the wave can work here at all, for a person who has just switched it on: in the middle of work it only keeps quiet. */
async function state($: EngineInterface, options: PluginOptions, interrupted: AbortSignal): Promise<string> {
  const servers = await inTime($, interrupted, () => namis($)), server = servers === "late" ? undefined : chosen(servers);
  const { service, from } = await named($, options), now = await $.clock.now();
  return [
    server !== undefined ? `nami: connected as ${server}`
      : servers === "late" || servers === undefined ? "nami: unknown, Claude Code did not list its tools"
        : servers.length > 1 ? `nami: ${servers.join(" and ")} are connected; call the one to ask nami`
          : "nami: not connected. To connect one on this machine:\n  claude mcp add --transport http nami http://127.0.0.1:5100/mcp",
    service === "" ? "service: none is named. In the project's .claude/settings.json:\n  { \"env\": { \"NAMI_SERVICE\": \"<service.name of your program>\" } }"
      : SERVICE_NAME.test(service) ? `service: ${service}, from ${from}` : `service: ${from} holds a character that no name has`,
    lastAsked ? `last asked: ${ago(now - lastAsked.at)}, ${lastAsked.answer}${now < pausedUntil ? `; not again for ${some(Math.ceil((pausedUntil - now) / 1000), "second")}` : ""}`
      : "last asked: not yet in this session",
    lastTold ? `last told: ${ago(now - lastTold.at)}, ${lastTold.line}` : "last told: nothing yet in this session",
  ].join("\n");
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
  on("session.start", async ($, e, next) => {
    const started = await next(e);
    await $.command.register({ name: "wave", description: "Is nami connected, which service does it watch, and what did it say last?", immediate: true }).catch(() => undefined);
    return started;
  });
  on("command.run", { command: "wave" }, async ($, _, next) => ({ text: await state($, options, next.signal), isTextDisplayOnly: true }));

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
    if (said) lastTold = { at: ended, line: said.line };
    // Claude Code says of every result whether the command only read, as `ls` and `git status` do. That sets nothing off.
    // After a line the end of the turn looks at once. Claude mends by editing, and an edit is no event here, so what the mended
    // program throws would go unsaid while Claude says it is mended.
    if (ran.isReadOnly !== true) owed = { at: said ? ended : ended + SETTLE_MS };
    return said ? { ...ran, context: [...(ran.context ?? []), said.line] } : ran;
  });

  // One more look before Claude is done, for what a server sends seconds after the command that set it off. With a line from here
  // Claude goes on, and the next end of that turn does not look again, so this cannot go round.
  on("classic.Stop", async ($, e, next) => {
    const ended = await next(e);
    const target = owed;
    if (target === undefined || e.stop_hook_active) return ended;
    if (next.signal.aborted) {
      if (owed === target) owed = undefined;
      return ended;
    }
    const now = await $.clock.now();
    if (now < pausedUntil) return ended;
    if (target.at > now) await $.clock.sleep(target.at - now, { signal: next.signal }).catch(() => undefined);
    if (next.signal.aborted) {
      if (owed === target) owed = undefined;
      return ended;
    }
    if (owed !== target) return ended;
    owed = undefined;
    const after = await $.clock.now();
    if (after < pausedUntil) return ended;
    const said = await news($, options, MAIN, after - FURTHEST_MS, next.signal);
    if (said) lastTold = { at: after, line: said.line };
    return said ? { ...ended, additionalContext: [...(ended.additionalContext ?? []), said.line] } : ended;
  });

  on("prompt.submit", async ($, e, next) => {
    const now = await $.clock.now(), said = now < pausedUntil ? undefined : await news($, options, MAIN, now - FURTHEST_MS, next.signal);
    if (!said) return next(e);
    const entered = await next({ ...e, context: [...(e.context ?? []), said.line] });
    // Stopped by somebody else: Claude did not read the line, so it does not count as told.
    if (entered.drop !== undefined)
      await update($, heard, all => all?.[MAIN] ? { ...all, [MAIN]: said.forget(all[MAIN]) } : all, { lasts: "transcript" });
    else lastTold = { at: now, line: said.line };
    return entered;
  });
};
