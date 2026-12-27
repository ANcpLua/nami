// `nami-mcp keys`: gives a program its key for this nami, a new one, or takes one away, and nobody sees a key, neither the
// person or agent who calls it nor a log. One folder holds all of it: project-keys.json, what NAMI_OTLP_PROJECT_KEYS is filled
// from; NAME-key, the key of one program; keys.log, one line for each change. nami reads its keys at its start, so a change
// needs --apply, the command that starts it again, and counts only once the running nami has answered to it.
import { spawn } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { chmodSync, closeSync, constants, existsSync, fchmodSync, fstatSync, linkSync, lstatSync, openSync, readdirSync, readFileSync, renameSync,
  rmSync, writeFileSync, writeSync } from "node:fs";
import { request as httpRequest } from "node:http";
import { request as httpsRequest } from "node:https";
import { userInfo } from "node:os";
import { join, resolve } from "node:path";
import { CONFIG, CONFIG_DEFAULTS } from "./contracts/generated/manifest.js";

const USAGE = `nami-mcp keys list                 who has a key, by its fingerprint
nami-mcp keys add NAME             a key for a program that has none
nami-mcp keys rotate NAME          a new key for it; the one before stays valid until it is revoked
nami-mcp keys revoke FINGERPRINT   end a key that no program has any more
  --dir FOLDER     where project-keys.json, the NAME-key files and keys.log are
  --apply COMMAND  starts nami again, so that it reads project-keys.json; it must
                   return and can ask for nothing, as it has no terminal (all but list need it)
  --url URL        nami's OTLP address, http://127.0.0.1:${CONFIG_DEFAULTS.OtlpPort} if not given
  --wait SECONDS   how long that command and nami may take together, 30 if not given
  --role ROLE      ingest (as it is without) or read, for add
  --project ID     the project of the key, default if not given, for add
  --by WHO         who changes it, for keys.log
A key is made here, stands in files that only you can read, and is never printed or taken as an argument.`;

type Entry = { key: string; roles: string[] };
type Document = Record<string, Entry[]>;
/** The nami that runs: what starts it again, where it listens, and how long it may take. */
type Running = { apply: string; url: URL; wait: number; now: () => number };

/** What went wrong and what to do about it; never a key. */
class Refused extends Error {}

export const fingerprint = (key: string): string => createHash("sha256").update(key).digest("hex").slice(0, 8);

function readDocument(path: string): Document {
  let text: string, value: unknown;
  try {
    if (!lstatSync(path).isFile()) throw new Refused(`${path} is a link or no file: this command replaces the file itself, so name its own folder.`);
    text = readFileSync(path, "utf8");
  } catch (error) {
    if (error instanceof Refused) throw error;
    throw new Refused((error as NodeJS.ErrnoException).code === "ENOENT" ? `There is no ${path}.` : `${path} is not readable.`);
  }
  // The parser's own message can quote what it stumbled over, which here is a key.
  try { value = JSON.parse(text); } catch { throw new Refused(`${path} is not readable as JSON.`); }
  const valid = typeof value === "object" && value !== null && !Array.isArray(value) && Object.values(value).every(entries =>
    Array.isArray(entries) && entries.every(entry => typeof entry === "object" && entry !== null && typeof entry.key === "string"
      && Array.isArray(entry.roles) && entry.roles.length > 0 && entry.roles.every((role: unknown) => role === "ingest" || role === "read")));
  if (!valid) throw new Refused(`${path} must be a JSON object that maps each project to its keys, as ${CONFIG.ProjectKeys} takes it.`);
  // A project that stands there twice is one to JSON.parse, and the keys of the other would be gone with the next change.
  const written = (text.match(/"(?:[^"\\]|\\.)*"|[{}[\]:,]/g) ?? []).map(part => part.startsWith('"') ? JSON.stringify(JSON.parse(part)) : part).join("");
  // By their length, because a name made of digits moves to the front in JavaScript.
  if (written.length !== JSON.stringify(value).length) throw new Refused(`${path} names something twice. nami refuses such a file, so mend it first.`);
  return value as Document;
}

/** Whatever the umask is, only its owner reads it. */
function write(path: string, text: string): void {
  const next = `${path}.${process.pid}.new`;
  try {
    writeFileSync(next, text, { mode: 0o600, flag: "wx" });
    chmodSync(next, 0o600);
    renameSync(next, path);
  } finally { rmSync(next, { force: true }); }
}

/** Which program has which key. A link to the key of another program here is a second name for it and no program of its own. */
function holders(dir: string): Map<string, string> {
  const found = new Map<string, string>(), names = readdirSync(dir).filter(file => file.endsWith("-key")).sort();
  const links = names.filter(file => lstatSync(join(dir, file)).isSymbolicLink());
  for (const file of [...names.filter(file => !links.includes(file)), ...links]) {
    let key: string;
    try { key = readFileSync(join(dir, file), "utf8").trim(); } catch (error) {
      if ((error as NodeJS.ErrnoException).code === "EISDIR") continue;
      throw new Refused(`${join(dir, file)} cannot be read, so nobody can say which key is in use there. Mend or remove it first.`);
    }
    if (!found.has(key)) found.set(key, file.slice(0, -"-key".length));
  }
  return found;
}

/** Whose key it last was, as the log tells it. */
function formerly(log: string, print: string): string {
  try { return readFileSync(log, "utf8").split("\n").map(line => line.split(" | ")).findLast(part => part[4]?.startsWith(print))?.[3] ?? "unknown"; }
  catch { return "unknown"; }
}

function formatTimestamp(timestampMs: number): string {
  const at = new Date(timestampMs), two = (value: number): string => String(value).padStart(2, "0"), east = -at.getTimezoneOffset();
  return `${at.getFullYear()}-${two(at.getMonth() + 1)}-${two(at.getDate())} ${two(at.getHours())}:${two(at.getMinutes())}:${two(at.getSeconds())} `
    + `${east < 0 ? "-" : "+"}${two(Math.floor(Math.abs(east) / 60))}:${two(Math.abs(east) % 60)}`;
}

/**
 * 401 is a key nami does not know. One that may only read is known and gets 403 here. Not `fetch`: Bun's goes through a proxy of
 * the environment, also to this machine, and prints the headers when BUN_CONFIG_VERBOSE_FETCH is set.
 */
function known(url: URL, key: string): Promise<boolean | undefined> {
  const { promise, resolve: done } = Promise.withResolvers<boolean | undefined>();
  // Something that cannot stand in a header is no key anybody could use.
  if (!/^[\x21-\x7e]([\x20-\x7e]*[\x21-\x7e])?$/.test(key)) return Promise.resolve(undefined);
  const asked = (url.protocol === "https:" ? httpsRequest : httpRequest)(new URL("/v1/logs", url), { method: "POST", agent: false,
    timeout: 2000, headers: { "content-type": "application/json", "x-otlp-api-key": key } }, answer => {
    answer.resume();
    const status = answer.statusCode ?? 0;
    done(status === 401 ? false : status === 200 || status === 403 ? true : undefined);
  });
  asked.on("timeout", () => asked.destroy(new Error("nami did not answer")));
  asked.on("error", () => done(undefined));
  asked.end('{"resourceLogs":[]}');
  return promise;
}

/**
 * Writes the document, has nami read it, waits until nami answers to every key as it should, and does what then follows. If any of
 * it fails, or somebody stops the command, all is as before.
 */
async function change(path: string, next: Document, running: Running, expected: [key: string, known: boolean][], follows: () => void): Promise<void> {
  const { apply, url, wait, now } = running, before = readFileSync(path, "utf8");
  let stopped = false, restoring = false, end = (): void => {};
  /** Whether the command came to a good end in time. It is a group of its own, so whatever it started ends with it. */
  const start = async (until: number): Promise<boolean> => {
    const child = spawn(apply, { shell: true, detached: true, stdio: ["ignore", 2, 2] });
    const { promise, resolve: done } = Promise.withResolvers<boolean>();
    end = () => { try { process.kill(-child.pid!, "SIGKILL"); } catch { /* it has ended */ } done(false); };
    child.on("error", () => done(false));
    child.on("exit", code => done(code === 0));
    const late = setTimeout(end, Math.max(0, until - now()));
    try { return await promise; } finally { clearTimeout(late); end = () => {}; }
  };
  const stop = (): void => { stopped = true; if (!restoring) end(); };
  const signals = ["SIGINT", "SIGTERM", "SIGHUP"] as const;
  for (const signal of signals) process.on(signal, stop);
  try {
    write(path, `${JSON.stringify(next)}\n`);
    const until = now() + wait * 1000;
    let reason: string, taken = false;
    if (await start(until)) {
      for (; !taken && !stopped && now() < until; await new Promise(done => setTimeout(done, 250)))
        taken = (await Promise.all(expected.map(async ([key, wanted]) => await known(url, key) === wanted))).every(Boolean);
      reason = `nami at ${url.origin} did not take the change within ${wait} seconds`;
    } else reason = `"${apply}" failed or took longer than ${wait} seconds`;
    if (stopped) reason = "The command was stopped";
    else if (taken) {
      try { follows(); return; } catch (error) { reason = `${(error as NodeJS.ErrnoException).code ?? "An error"} came up when nami had taken the change`; }
    }
    restoring = true;
    write(path, before);
    throw new Refused(`${reason}. ${path} is as it was${await start(now() + wait * 1000) ? "" : `, but "${apply}" failed again: look whether nami runs`}.`);
  } finally { for (const signal of signals) process.off(signal, stop); }
}

/** One change at a time: two at once would each write a document without the other's key. */
async function locked<T>(dir: string, action: () => Promise<T>): Promise<T> {
  const lock = join(dir, ".keys.lock"), mine = `${lock}.${process.pid}`;
  // A link appears together with what it says, so nobody ever reads a lock that names no process yet.
  const claim = (path: string): boolean => {
    try { linkSync(mine, path); return true; } catch (error) {
      if ((error as NodeJS.ErrnoException).code === "EEXIST") return false;
      throw error;
    }
  };
  const holder = (): number => {
    try { return Number(readFileSync(lock, "utf8")) || 0; } catch { throw new Refused('Another "keys" command has just been at work. Try again.'); }
  };
  const alive = (pid: number): boolean => {
    try { return pid > 0 && process.kill(pid, 0); } catch (error) { return (error as NodeJS.ErrnoException).code === "EPERM"; }
  };
  rmSync(mine, { force: true });
  writeFileSync(mine, String(process.pid), { mode: 0o600, flag: "wx" });
  chmodSync(mine, 0o600);
  try {
    if (!claim(lock)) {
      const pid = holder(), over = `${lock}.over`;
      if (alive(pid)) throw new Refused(`Another "keys" command (process ${pid}) is changing the keys. Try again when it is done.`);
      // Who takes over a lock left behind does so alone, and only while it still is the one left behind.
      if (!claim(over)) throw new Refused(`Another "keys" command is taking over ${lock}. Try again; if that goes on, remove ${over}.`);
      try {
        if (holder() !== pid) throw new Refused('Another "keys" command was faster. Try again when it is done.');
        rmSync(lock, { force: true });
        if (!claim(lock)) throw new Refused('Another "keys" command was faster. Try again when it is done.');
      } finally { rmSync(over, { force: true }); }
    }
    try {
      // What a command that was killed had not put in its place yet.
      for (const file of readdirSync(dir)) if (/^(project-keys\.json|[a-z0-9-]+-key)\.\d+\.new$/.test(file)) rmSync(join(dir, file), { force: true });
      return await action();
    } finally { rmSync(lock, { force: true }); }
  } finally { rmSync(mine, { force: true }); }
}

/** The log is open before anything changes, so a change that cannot be written down does not happen. */
function openLog(path: string): number {
  try {
    const log = openSync(path, constants.O_WRONLY | constants.O_APPEND | constants.O_CREAT | constants.O_NOFOLLOW, 0o600);
    if ((fstatSync(log).mode & 0o777) !== 0o600) fchmodSync(log, 0o600);
    return log;
  } catch { throw new Refused(`${path} cannot be written, so nothing is changed. It has to be a file of its own and no link.`); }
}

export async function runKeys(args: string[], clock: () => number = Date.now): Promise<number> {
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
  // No field of a line can hold what separates fields or lines, or what a terminal would obey.
  const plain = (text: string): string => text.replace(/[\s|\p{C}]+/gu, " ").trim().slice(0, 1000);
  const by = plain(options.get("--by") ?? userInfo().username) || "unknown";
  try {
    if (action === "list") {
      const has = holders(dir);
      for (const [project, entries] of Object.entries(readDocument(path)))
        for (const { key, roles } of entries) console.log([fingerprint(key), has.get(key) ?? "no program", roles.join("+"), plain(project)].join("  "));
      return 0;
    }
    const apply = options.get("--apply");
    if (!apply) throw new Refused("Pass --apply with the command that starts nami again: it reads its keys only at its start.");
    const wait = Number(options.get("--wait") ?? 30);
    if (!(wait > 0 && wait <= 3600)) throw new Refused("--wait takes the seconds, up to 3600.");
    const address = options.get("--url") ?? `http://127.0.0.1:${CONFIG_DEFAULTS.OtlpPort}`;
    if (!URL.canParse(address) || !/^https?:$/.test(new URL(address).protocol)) throw new Refused("--url takes an http address.");
    const running: Running = { apply, url: new URL(address), wait, now: clock };
    return await locked(dir, async () => {
      const lines = openLog(log);
      const note = (what: string, who: string, print: string, ...files: string[]): void =>
        void writeSync(lines, `${[formatTimestamp(clock()), by, what, who, print, files.map(plain).join(", ")].join(" | ")}\n`);
      try {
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
          await change(path, { ...document, [project]: document[project]!.filter(other => other !== entry) }, running, [[entry.key, false], ...inUse],
            () => note("revoked", formerly(log, subject!), subject!, path));
          console.log(`The key ${subject} is revoked: nami refuses it.`);
          return 0;
        }
        const name = subject!, file = join(dir, `${name}-key`);
        if (!/^[a-z][a-z0-9-]{0,30}$/.test(name)) throw new Refused("A name has up to 31 small letters, digits and hyphens and begins with a letter.");
        const old = entries.find(({ entry }) => has.get(entry.key) === name);
        if (lstatSync(file, { throwIfNoEntry: false })?.isFile() === false) throw new Refused(`${file} is a link or no file, so ${name} keeps what it has.`);
        if (action === "add" && old) throw new Refused(`${name} has a key. "keys rotate ${name}" gives it a new one.`);
        if (action === "rotate" && !old) throw new Refused(`${name} has no key that nami takes. "keys add ${name}" gives it one.`);
        const role = options.get("--role") ?? "ingest";
        if (role !== "ingest" && role !== "read") throw new Refused("--role is ingest or read.");
        const replaced = old && fingerprint(old.entry.key);
        const project = old?.project ?? options.get("--project") ?? "default", key = randomBytes(24).toString("hex");
        await change(path, { ...document, [project]: [...document[project] ?? [], { key, roles: old?.entry.roles ?? [role] }] }, running, [[key, true], ...inUse], () => {
          const had = existsSync(file) ? readFileSync(file, "utf8") : undefined;
          write(file, `${key}\n`);
          try { note(old ? "rotated" : "added", name, replaced ? `${fingerprint(key)} after ${replaced}` : fingerprint(key), file, path); } catch (error) {
            if (had === undefined) rmSync(file); else write(file, had);
            throw error;
          }
        });
        console.log(`${name} has the key ${fingerprint(key)}, in ${file}. nami takes it.`
          + (replaced ? ` The one before is valid until "keys revoke ${replaced}": what still runs with it goes on.` : ""));
        return 0;
      } finally { closeSync(lines); }
    });
  } catch (error) {
    if (!(error instanceof Refused)) throw error;
    console.error(error.message);
    return 1;
  }
}
