// `nami-mcp keys`: gives a program its key for this nami, a new one, or takes one away, and nobody sees a key, neither the
// person or agent who calls it nor a log. One folder holds all of it: project-keys.json, what NAMI_OTLP_PROJECT_KEYS is filled
// from; NAME-key, the key of one program; keys.log, one line for each change. nami reads its keys at its start, so a change
// needs --apply, the command that starts it again, and counts only once the running nami has answered to it.
import { spawnSync } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { appendFileSync, lstatSync, readdirSync, readFileSync, renameSync, rmSync, writeFileSync } from "node:fs";
import { userInfo } from "node:os";
import { join, resolve } from "node:path";
import { CONFIG, CONFIG_DEFAULTS } from "./contracts/generated/manifest.js";

const USAGE = `nami-mcp keys list                 who has a key, by its fingerprint
nami-mcp keys add NAME             a key for a program that has none
nami-mcp keys rotate NAME          a new key for it; the one before stays valid until it is revoked
nami-mcp keys revoke FINGERPRINT   end a key that no program has any more
  --dir FOLDER     where project-keys.json, the NAME-key files and keys.log are
  --apply COMMAND  starts nami again, so that it reads project-keys.json (all but list need it)
  --url URL        nami's OTLP address, http://127.0.0.1:${CONFIG_DEFAULTS.OtlpPort} if not given
  --wait SECONDS   how long nami may take to start, 30 if not given
  --role ROLE      ingest (as it is without) or read, for add
  --project ID     the project of the key, default if not given, for add
  --by WHO         who changes it, for keys.log
A key is made here, stands in files that only you can read, and is never printed or taken as an argument.`;

type Entry = { key: string; roles: string[] };
type Document = Record<string, Entry[]>;
/** The nami that runs: what starts it again, where it listens, and how long it may take. */
type Running = { apply: string; url: string; wait: number };

/** What went wrong and what to do about it; never a key. */
class Refused extends Error {}

export const fingerprint = (key: string): string => createHash("sha256").update(key).digest("hex").slice(0, 8);

function readDocument(path: string): Document {
  let value: unknown;
  // The parser's own message can quote what it stumbled over, which here is a key.
  try { value = JSON.parse(readFileSync(path, "utf8")); } catch (error) {
    throw new Refused((error as NodeJS.ErrnoException).code === "ENOENT" ? `There is no ${path}.` : `${path} is not readable as JSON.`);
  }
  const valid = typeof value === "object" && value !== null && !Array.isArray(value) && Object.values(value).every(entries =>
    Array.isArray(entries) && entries.every(entry => typeof entry === "object" && entry !== null && typeof entry.key === "string"
      && Array.isArray(entry.roles) && entry.roles.every((role: unknown) => typeof role === "string")));
  if (!valid) throw new Refused(`${path} must be a JSON object that maps each project to its keys, as ${CONFIG.ProjectKeys} takes it.`);
  return value as Document;
}

function write(path: string, text: string): void {
  const next = `${path}.${process.pid}.new`;
  try {
    writeFileSync(next, text, { mode: 0o600, flag: "wx" });
    renameSync(next, path);
  } finally { rmSync(next, { force: true }); }
}

/** Which program has which key. A link gives a key a second name and is no program of its own. */
function holders(dir: string): Map<string, string> {
  const found = new Map<string, string>();
  for (const file of readdirSync(dir).sort()) {
    const path = join(dir, file);
    if (file.endsWith("-key") && lstatSync(path).isFile()) found.set(readFileSync(path, "utf8").trim(), file.slice(0, -"-key".length));
  }
  return found;
}

/** Whose key it last was, as the log tells it. */
function formerly(log: string, print: string): string {
  try { return readFileSync(log, "utf8").split("\n").map(line => line.split(" | ")).findLast(part => part[4]?.startsWith(print))?.[3] ?? "unknown"; }
  catch { return "unknown"; }
}

function now(): string {
  const at = new Date(), two = (value: number): string => String(value).padStart(2, "0"), east = -at.getTimezoneOffset();
  return `${at.getFullYear()}-${two(at.getMonth() + 1)}-${two(at.getDate())} ${two(at.getHours())}:${two(at.getMinutes())}:${two(at.getSeconds())} `
    + `${east < 0 ? "-" : "+"}${two(Math.floor(Math.abs(east) / 60))}:${two(Math.abs(east) % 60)}`;
}

/** 401 is a key nami does not know. One that may only read is known and gets 403 here. */
async function known(url: string, key: string): Promise<boolean | undefined> {
  try {
    const answer = await fetch(new URL("/v1/logs", url), { method: "POST", body: '{"resourceLogs":[]}', redirect: "error",
      headers: { "content-type": "application/json", "x-otlp-api-key": key }, signal: AbortSignal.timeout(2000) });
    return answer.status === 401 ? false : answer.ok || answer.status === 403 ? true : undefined;
  } catch { return undefined; }
}

/** Writes the document, has nami read it, and waits until nami answers to every key as it should; else all is as before. */
async function change(path: string, next: Document, running: Running, expected: [key: string, known: boolean][]): Promise<void> {
  const { apply, url, wait } = running;
  const before = readFileSync(path, "utf8");
  const start = (): boolean => spawnSync(apply, { shell: true, stdio: ["ignore", 2, 2] }).status === 0;
  write(path, `${JSON.stringify(next)}\n`);
  let reason = `"${apply}" failed`;
  if (start()) {
    for (const until = Date.now() + wait * 1000; Date.now() < until; await new Promise(done => setTimeout(done, 250))) {
      const answers = await Promise.all(expected.map(async ([key, wanted]) => await known(url, key) === wanted));
      if (answers.every(Boolean)) return;
    }
    reason = `nami at ${url} did not take the change within ${wait} seconds`;
  }
  write(path, before);
  throw new Refused(`${reason}. ${path} is as it was${start() ? "" : `, but "${apply}" failed again: look whether nami runs`}.`);
}

/** One change at a time: two at once would each write a document without the other's key. */
function locked<T>(dir: string, action: () => Promise<T>): Promise<T> {
  const lock = join(dir, ".keys.lock");
  const take = (): void => writeFileSync(lock, String(process.pid), { mode: 0o600, flag: "wx" });
  try { take(); } catch {
    const pid = Number(readFileSync(lock, "utf8"));
    let alive = true;
    try { process.kill(pid, 0); } catch (error) { alive = (error as NodeJS.ErrnoException).code === "EPERM"; }
    if (alive) throw new Refused(`Another "keys" command (process ${pid}) is changing the keys. Try again when it is done.`);
    rmSync(lock, { force: true });
    take();
  }
  return action().finally(() => rmSync(lock, { force: true }));
}

export async function runKeys(args: string[]): Promise<number> {
  const options = new Map<string, string>(), words: string[] = [];
  for (let at = 0; at < args.length; at++) {
    const word = args[at]!;
    if (!word.startsWith("--")) { words.push(word); continue; }
    const value = args[++at];
    if (!["--dir", "--apply", "--url", "--role", "--project", "--by", "--wait"].includes(word) || value === undefined) { console.error(USAGE); return 2; }
    options.set(word, value);
  }
  const [action, subject] = words;
  if (!action || !["list", "add", "rotate", "revoke"].includes(action) || words.length !== (action === "list" ? 1 : 2) || !options.has("--dir")) {
    console.error(USAGE);
    return 2;
  }
  const dir = resolve(options.get("--dir")!), path = join(dir, "project-keys.json"), log = join(dir, "keys.log");
  const url = options.get("--url") ?? `http://127.0.0.1:${CONFIG_DEFAULTS.OtlpPort}`;
  const by = (options.get("--by") ?? userInfo().username).replace(/[\s|]+/g, " ").trim().slice(0, 200) || "unknown";
  const note = (what: string, who: string, print: string, ...files: string[]): void =>
    appendFileSync(log, `${[now(), by, what, who, print, files.join(", ")].join(" | ")}\n`, { mode: 0o600 });
  try {
    if (action === "list") {
      const has = holders(dir);
      for (const [project, entries] of Object.entries(readDocument(path)))
        for (const { key, roles } of entries) console.log([fingerprint(key), has.get(key) ?? "no program", roles.join("+"), project].join("  "));
      return 0;
    }
    const apply = options.get("--apply");
    if (!apply) throw new Refused("Pass --apply with the command that starts nami again: it reads its keys only at its start.");
    const wait = Number(options.get("--wait") ?? 30);
    if (!(wait > 0 && wait <= 3600)) throw new Refused("--wait takes the seconds, up to 3600.");
    const running: Running = { apply, url, wait };
    return await locked(dir, async () => {
      const document = readDocument(path), has = holders(dir);
      const entries = Object.entries(document).flatMap(([project, keys]) => keys.map(entry => ({ project, entry })));
      const inUse = entries.filter(({ entry }) => has.has(entry.key)).map(({ entry }): [string, boolean] => [entry.key, true]);
      if (action === "revoke") {
        const found = entries.filter(({ entry }) => fingerprint(entry.key) === subject);
        if (found.length !== 1) throw new Refused(`${found.length === 0 ? "No key has" : "Several keys have"} the fingerprint ${subject}. "keys list" shows them.`);
        const [{ project, entry }] = found as [(typeof found)[number]];
        const owner = has.get(entry.key);
        if (owner) throw new Refused(`${owner} uses this key. "keys rotate ${owner}" gives it a new one first.`);
        if (document[project]!.length === 1) throw new Refused(`It is the only key of the project ${project}.`);
        await change(path, { ...document, [project]: document[project]!.filter(other => other !== entry) }, running, [[entry.key, false], ...inUse]);
        note("revoked", formerly(log, subject!), subject!, path);
        console.log(`The key ${subject} is revoked: nami refuses it.`);
        return 0;
      }
      const name = subject!, file = join(dir, `${name}-key`);
      if (!/^[a-z][a-z0-9-]{0,30}$/.test(name)) throw new Refused("A name has up to 31 small letters, digits and hyphens and begins with a letter.");
      const old = entries.find(({ entry }) => has.get(entry.key) === name);
      if (action === "add" && old) throw new Refused(`${name} has a key. "keys rotate ${name}" gives it a new one.`);
      if (action === "rotate" && !old) throw new Refused(`${name} has no key that nami takes. "keys add ${name}" gives it one.`);
      const role = options.get("--role") ?? "ingest";
      if (role !== "ingest" && role !== "read") throw new Refused("--role is ingest or read.");
      const project = old?.project ?? options.get("--project") ?? "default", key = randomBytes(24).toString("hex");
      await change(path, { ...document, [project]: [...document[project] ?? [], { key, roles: old?.entry.roles ?? [role] }] }, running, [[key, true], ...inUse]);
      write(file, `${key}\n`);
      const replaced = old && fingerprint(old.entry.key);
      note(old ? "rotated" : "added", name, replaced ? `${fingerprint(key)} after ${replaced}` : fingerprint(key), file, path);
      console.log(`${name} has the key ${fingerprint(key)}, in ${file}. nami takes it.`
        + (replaced ? ` The one before is valid until "keys revoke ${replaced}": what still runs with it goes on.` : ""));
      return 0;
    });
  } catch (error) {
    if (!(error instanceof Refused)) throw error;
    console.error(error.message);
    return 1;
  }
}
