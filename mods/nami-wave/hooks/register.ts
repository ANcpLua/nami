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
interface FoundNami { readonly server: string | undefined; readonly candidates: readonly string[]; readonly failed: boolean }
interface ServiceSetting { readonly name: string; readonly source: "NAMI_SERVICE" | "plugin setting" | "none"; readonly valid: boolean }
interface LastAsk { readonly at: number; readonly order: number; readonly service: string; readonly outcome: string }
interface Tracker { lastAsk: LastAsk | undefined; lastTold: string | undefined }

const CONNECT_LINE = "claude mcp add --transport http nami http://127.0.0.1:5100/mcp";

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

/** The session's own connection to nami, known by two of its tools: people name their servers as they like. */
async function findNami($: EngineInterface): Promise<FoundNami> {
  const listed = await $.tool.list().catch(() => undefined);
  if (!listed) return { server: undefined, candidates: [], failed: true };
  const names = new Set(listed.map(tool => tool.name));
  const candidates = [...names]
    .flatMap(name => /^mcp__(.+)__errors_recent$/.exec(name)?.[1] ?? [])
    .filter(server => names.has(`mcp__${server}__sources_status`))
    .sort();
  const server = candidates.length === 1 ? candidates[0] : candidates.find(name => name === "nami");
  return { server, candidates, failed: false };
}

async function configuredService($: EngineInterface, options: PluginOptions): Promise<ServiceSetting> {
  const fromEnv = await $.env.get("NAMI_SERVICE") ?? "";
  if (fromEnv !== "") return { name: fromEnv, source: "NAMI_SERVICE", valid: SERVICE_NAME.test(fromEnv) };
  const fromOption = String(options.service ?? "");
  if (fromOption !== "") return { name: fromOption, source: "plugin setting", valid: SERVICE_NAME.test(fromOption) };
  return { name: "", source: "none", valid: false };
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

async function ask($: EngineInterface, told: Told, signal: AbortSignal): Promise<Answer | "unknown service" | "bad" | "no server" | "list failed" | undefined> {
  const found = await findNami($);
  if (signal.aborted) return undefined;
  if (found.failed) return "list failed";
  if (found.server === undefined) return "no server";
  const server = found.server;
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
async function news($: EngineInterface, options: PluginOptions, reader: string, since: number, interrupted: AbortSignal, tracker: Tracker): Promise<News | undefined> {
  const configured = await configuredService($, options);
  if (configured.source === "none") return undefined;
  // The name stands in the line, so it is a name and nothing else.
  if (!configured.valid) throw new Error("the service's name holds a character that no name has");
  const service = configured.name;
  const own = (all: Heard | null): Told => all?.[reader]?.service === service ? all[reader] : { service, since, asked: 0, errors: 0, logs: 0, last: 0, isUnknown: false };
  const put = (all: Heard | null, told: Told): Heard => {
    const readers = Object.entries(all ?? {}).filter(([name]) => name !== reader).concat([[reader, told]]);
    return Object.fromEntries([...readers.filter(([name]) => name === MAIN), ...readers.filter(([name]) => name !== MAIN).slice(-SUBAGENTS)]);
  };
  let session = await read($, heard);
  if (session === null) {
    tracker.lastAsk = undefined;
    tracker.lastTold = undefined;
  }
  if (session?.[reader]?.service !== service) {
    session = await update($, heard, all => {
      if (all === null) {
        tracker.lastAsk = undefined;
        tracker.lastTold = undefined;
      }
      return put(all, own(all));
    }, { lasts: "transcript" });
  }

  const recordAsk = (nextAsk: LastAsk) => {
    if (tracker.lastAsk === undefined || nextAsk.order >= tracker.lastAsk.order) tracker.lastAsk = nextAsk;
  };
  const before = own(session), answer = await inTime($, interrupted, signal => ask($, before, signal));
  if (interrupted.aborted) return undefined;
  const noAnswer = answer === "late" || answer === "bad" || answer === "no server" || answer === "list failed" || answer === undefined;
  const checkedAt = answer === "late" || answer === "bad" || answer === "unknown service" || answer === undefined ? await $.clock.now() : 0;
  pausedUntil = answer === "late" || answer === "bad" ? checkedAt + PAUSE_MS : 0;
  if (answer === "late") recordAsk({ at: checkedAt, order: checkedAt + (++questions % 1000) / 1000, service, outcome: "no answer: timed out" });
  else if (answer === "bad") recordAsk({ at: checkedAt, order: checkedAt + (++questions % 1000) / 1000, service, outcome: "no answer: malformed" });
  else if (answer === undefined) recordAsk({ at: checkedAt, order: checkedAt + (++questions % 1000) / 1000, service, outcome: "no answer" });
  else if (answer === "unknown service") recordAsk({ at: checkedAt, order: checkedAt + (++questions % 1000) / 1000, service, outcome: `no telemetry from ${service}` });
  else if (answer !== "no server" && answer !== "list failed") recordAsk({ at: Math.floor(answer.asked), order: answer.asked, service, outcome: `${some(answer.all.errors, "error")}, ${some(answer.all.logs, "error log")}` });
  // Claude is told nothing of it, because it could do nothing about it. The person sees it under the prompt until nami answers.
  $.ui.status(noAnswer ? "no answer from nami: errors can go unseen"
    : answer === "unknown service" ? `nami has no telemetry from ${service}` : undefined);
  if (noAnswer) return undefined;
  if (answer === "unknown service") {
    // A mistyped name would else be as quiet as a healthy program. Said once: a program may well send its first word later.
    if (before.isUnknown) return undefined;
    let isNew = false;
    await update($, heard, all => {
      if (all?.[reader]?.service !== service) return all;
      isNew = !all[reader].isUnknown;
      return put(all, { ...all[reader], asked: checkedAt, isUnknown: true });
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

function describeTold(told: Told): string {
  if (told.isUnknown) return `no telemetry from ${told.service}`;
  const counts = [
    ...told.errors > 0 ? [some(told.errors, "error")] : [],
    ...told.logs > 0 ? [some(told.logs, "error log")] : [],
  ].join(" and ");
  const flags = [
    ...told.isTruncated ? ["truncated"] : [],
    ...(told.missedCount ?? 0) > 0 ? ["missed telemetry"] : [],
    ...told.isIncomplete ? ["incomplete"] : [],
  ];
  if (counts !== "" && flags.length > 0) return `${counts} for ${told.service} (${flags.join(", ")})`;
  if (counts !== "") return `${counts} for ${told.service}`;
  if (flags.length > 0) return `${flags.join(", ")} for ${told.service}`;
  return "nothing";
}

/** Plain status for `/wave`: connection, service setting, last ask, and what was last told. */
async function status($: EngineInterface, options: PluginOptions, tracker: Tracker, interrupted: AbortSignal): Promise<string> {
  const [found, configured, session] = await Promise.all([
    inTime($, interrupted, () => findNami($)),
    configuredService($, options),
    read($, heard),
  ]);
  const now = await $.clock.now();
  const lines: string[] = [];

  if (found === "late") {
    lines.push("nami: unknown (timed out listing MCP tools)");
  } else if (found.server !== undefined) {
    lines.push(`nami: connected (${found.server})`);
  } else if (found.candidates.length > 1) {
    lines.push(`nami: not chosen (${found.candidates.join(", ")} all offer nami's tools; name one "nami")`);
  } else if (found.failed) {
    lines.push("nami: unknown (could not list MCP tools)");
  } else {
    lines.push("nami: not connected", `  ${CONNECT_LINE}`);
  }

  if (configured.source === "none") {
    lines.push(
      "service: none (add to .claude/settings.json):",
      "  { \"env\": { \"NAMI_SERVICE\": \"<service.name>\" } }",
    );
  } else if (!configured.valid) {
    lines.push(`service: invalid value in ${configured.source} (1-256 letters, digits, or ._:/@- without spaces)`);
  } else {
    lines.push(`service: ${configured.name} (from ${configured.source})`);
  }

  const live = session !== null;
  if (!live) {
    tracker.lastAsk = undefined;
    tracker.lastTold = undefined;
  }
  const mainTold = session?.[MAIN];
  const pauseText = now < pausedUntil ? `paused for ${some(Math.max(1, Math.ceil((pausedUntil - now) / 1000)), "second")}` : "";

  if (live && tracker.lastAsk !== undefined) {
    const forOther = !configured.valid || tracker.lastAsk.service !== configured.name ? ` for ${tracker.lastAsk.service}` : "";
    const detail = pauseText !== "" ? `${tracker.lastAsk.outcome}; ${pauseText}` : tracker.lastAsk.outcome;
    lines.push(`last asked: ${ago(now - tracker.lastAsk.at)}${forOther} (${detail})`);
  } else if (mainTold !== undefined && mainTold.asked > 0) {
    const forOther = !configured.valid || mainTold.service !== configured.name ? ` for ${mainTold.service}` : "";
    const detail = pauseText !== "" ? ` (${pauseText})` : "";
    lines.push(`last asked: ${ago(now - Math.floor(mainTold.asked))}${forOther}${detail}`);
  } else {
    const detail = pauseText !== "" ? ` (${pauseText})` : "";
    lines.push(`last asked: never${detail}`);
  }

  if (live && tracker.lastTold !== undefined) {
    lines.push(`last told: ${tracker.lastTold}`);
  } else if (mainTold !== undefined) {
    lines.push(`last told: ${describeTold(mainTold)}`);
  } else {
    lines.push("last told: nothing");
  }

  return lines.join("\n");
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
  const tracker: Tracker = { lastAsk: undefined, lastTold: undefined };

  on("session.start", async ($, e, next) => {
    const result = await next(e);
    await $.command.register({
      name: "wave",
      description: "Show whether nami is connected, which service the wave watches, and what it last heard.",
      immediate: true,
    }).catch(() => undefined);
    return result;
  }).catch((_$, e, next) => next(e));

  on("command.run", { command: "wave" }, async ($, _e, next) => ({
    text: await status($, options, tracker, next.signal),
    isTextDisplayOnly: true,
  })).catch(() => ({ text: "Could not read nami-wave status.", isTextDisplayOnly: true }));

  // On Windows it is PowerShell. The types are those of the machine that wrote them, and there is none on a Mac.
  on("tool.call", { tool: ["Bash", "PowerShell" as "Bash", "Agent"] }, async ($, e, next) => {
    // Beside a subagent's report the line stands as well, for a report can say PASS and leave out what the subagent had read.
    // A command that another mod runs has no Claude that would read it.
    if (next.origin.plugin !== "engine") return next(e);
    const began = await $.clock.now();
    const ran = await next(e);
    if (ran.deny !== undefined) return ran;
    const ended = await $.clock.now(), reader = e.agentId ?? MAIN;
    const said = ended < pausedUntil ? undefined : await news($, options, reader, began - 500, next.signal, tracker);
    if (said && reader === MAIN) tracker.lastTold = said.line;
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
    const said = await news($, options, MAIN, after - FURTHEST_MS, next.signal, tracker);
    if (said) tracker.lastTold = said.line;
    return said ? { ...ended, additionalContext: [...(ended.additionalContext ?? []), said.line] } : ended;
  });

  on("prompt.submit", async ($, e, next) => {
    const now = await $.clock.now(), said = now < pausedUntil ? undefined : await news($, options, MAIN, now - FURTHEST_MS, next.signal, tracker);
    if (!said) return next(e);
    const entered = await next({ ...e, context: [...(e.context ?? []), said.line] });
    // Stopped by somebody else: Claude did not read the line, so it does not count as told.
    if (entered.drop !== undefined)
      await update($, heard, all => all?.[MAIN] ? { ...all, [MAIN]: said.forget(all[MAIN]) } : all, { lasts: "transcript" });
    else
      tracker.lastTold = said.line;
    return entered;
  });
};
