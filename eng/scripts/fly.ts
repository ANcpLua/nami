#!/usr/bin/env bun
// nami at nami.otel.cc on Fly.io, live and gone again with one command each. docs/deploy-fly.md has the reasons; fly.toml
// has every number, and this file reads them from there.
import { existsSync, mkdirSync, readFileSync } from "node:fs";
import { resolve4 } from "node:dns/promises";
import { join } from "node:path";

const USAGE = `bun eng/scripts/fly.ts            what "up" does and what it costs; changes nothing and asks Fly.io nothing
bun eng/scripts/fly.ts local      the same configuration on this machine, until Ctrl-C
bun eng/scripts/fly.ts up --yes   goes live; after a failure run it again, and it goes on where it stopped
bun eng/scripts/fly.ts check      only the checks "up" ends with; add --visitors to type wrong keys as two visitors as well
bun eng/scripts/fly.ts down --yes deletes the copy with everything in it, so that it costs nothing any more

--image sha-<12 characters>       with up: this image; without it the newest of main, or the one that runs already
--store-checked                   with up --image: nami's tables are the same in both images, or the store may go

NAMI_HOSTED_OPERATOR and NAMI_HOSTED_CONTACT say who runs the copy. They are read from the environment, or from the file
that NAMI_HOSTED_FILE names (NAME=value, one a line), and go to Fly.io over standard input: never into an argument or a line here.`;

const ROOT = join(import.meta.dir, "../..");
interface Settings {
  app: string; primary_region: string; swap_size_mb: number; env: Record<string, string>;
  mounts: { source: string; initial_size: string }[]; vm: { size: string; memory: string }[];
}
const settings = Bun.TOML.parse(readFileSync(join(ROOT, "fly.toml"), "utf8")) as Settings;
const { app, primary_region: region, env } = settings, origin = env.NAMI_PUBLIC_URL!, host = new URL(origin).hostname;
const zone = host.split(".").slice(-2).join("."), RECORD = `CNAME ${host.slice(0, -zone.length - 1)} -> ${app}.fly.dev`;
const volume = { name: settings.mounts[0]!.source, gigabytes: Number.parseInt(settings.mounts[0]!.initial_size, 10) };
const machine = { size: settings.vm[0]!.size, megabytes: Number.parseInt(settings.vm[0]!.memory, 10) };
const PEOPLE = ["NAMI_HOSTED_OPERATOR", "NAMI_HOSTED_CONTACT"] as const;
const IMAGE = "ancplua/nami";
/** A change in one of these can mean other tables, and nami does not start on a store with other tables. */
const TABLES = ["src/nami.collector.storage/Generated", "internal/nami.collector.storage.generators", "src/nami.mcp/src/sign-in/store.ts"];

/** Everything outside this file, so that a test can play it (tests/Nami.IntegrationTests/Fixtures/fly-copy.ts). */
export interface World {
  readonly environment: Readonly<Record<string, string | undefined>>;
  /** Runs fly. With `show` a person watches it; without, its output is kept and printed nowhere. */
  fly(words: readonly string[], options?: { input?: string; show?: boolean }): Promise<{ ok: boolean; out: string; error: string }>;
  git(words: readonly string[]): Promise<{ ok: boolean; out: string }>;
  fetch(address: string, init?: RequestInit): Promise<Response>;
  /** The status of a wrong key typed over IPv4 or IPv6, or undefined where this network lacks one of them. */
  wrongKey(family: 4 | 6): Promise<number | undefined>;
  resolves(name: string): Promise<boolean>;
  wait(seconds: number): Promise<void>;
  say(line: string): void;
}
/** Ends the command with a sentence for the person who started it. */
class Stop extends Error {}

/** USD, read on 2026-12-23 (docs/deploy-fly.md, "What it costs"). The machine is shared-cpu-1x with 256 MB; a month has 30 days. */
const PRICE = { machineHour: 0.0030474, memoryGbMonth: 6.003072, inFrankfurt: 1.153846154, volumeGbMonth: 0.15, sentGb: 0.02 };
function cost(days: number): { machine: number; volume: number; answers: number; sum: number } {
  if (machine.size !== "shared-cpu-1x" || region !== "fra") throw new Stop("The prices in this file are those of shared-cpu-1x in fra. Look up the others and change them together with fly.toml.");
  const month = (PRICE.machineHour * 24 * 30 + (machine.megabytes - 256) / 1024 * PRICE.memoryGbMonth) * PRICE.inFrankfurt;
  const parts = { machine: month / 30 * days, volume: volume.gigabytes * PRICE.volumeGbMonth / 30 * days, answers: Number(env.NAMI_HOSTED_ANSWER_MB_PER_DAY) / 1000 * PRICE.sentGb * days };
  return { ...parts, sum: parts.machine + parts.volume + parts.answers };
}
const usd = (value: number) => `${value.toFixed(2)} USD`;

function people(world: World): Partial<Record<(typeof PEOPLE)[number], string>> {
  const file = world.environment.NAMI_HOSTED_FILE, lines = file ? readFileSync(file, "utf8").split("\n") : [];
  const found = Object.fromEntries(PEOPLE.flatMap(name => {
    const value = (world.environment[name] ?? lines.find(line => line.startsWith(`${name}=`))?.slice(name.length + 1))?.trim().replace(/^"(.*)"$/, "$1");
    return value ? [[name, value]] : [];
  })) as Partial<Record<(typeof PEOPLE)[number], string>>;
  // nami refuses to start on these, and fly would read a quote or a line break its own way.
  for (const [name, value] of Object.entries(found)) if (/["\r\n]/.test(value)) throw new Stop(`${name} holds a quotation mark or a line break.`);
  if (found.NAMI_HOSTED_CONTACT && !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(found.NAMI_HOSTED_CONTACT)) throw new Stop("NAMI_HOSTED_CONTACT is no email address.");
  return found;
}

function plan(world: World): void {
  const known = people(world), month = cost(30);
  for (const line of [`"up" puts nami online as ${origin}, on Fly.io in ${region}:`,
    `  1. the app ${app}`,
    `  2. the volume ${volume.name}: ${volume.gigabytes} GB, without snapshots`,
    `  3. who runs it: ${PEOPLE.map(name => `${name} (${known[name] ? "known" : "MISSING"})`).join(", ")}`,
    `  4. one ${machine.size} with ${machine.megabytes} MB and ${settings.swap_size_mb} MB of swap, from the newest image of main or the one --image names`,
    `  5. the certificate for ${host}. It needs one DNS record, in Cloudflare, zone ${zone}, "DNS only": ${RECORD}`,
    "  6. the checks that say it works",
    `It costs at most ${usd(month.sum)} in 30 days (machine ${usd(month.machine)}, volume ${usd(month.volume)}, answers ${usd(month.answers)}), ${usd(cost(31).sum)} in a month of 31, ${usd(cost(10).sum)} in ten days.`,
    `No limit holds the traffic of requests that nami refuses: ${usd(PRICE.sentGb)} a GB.`]) world.say(line);
}

async function must(world: World, words: readonly string[], options?: { input?: string; show?: boolean }): Promise<string> {
  const { ok, out, error } = await world.fly(words, options);
  // What fly says about its standard input could repeat a line of it.
  const why = options?.input === undefined ? error.trim().slice(-600) : "";
  if (!ok) throw new Stop(`fly ${words.slice(0, 2).filter(word => !word.startsWith("-")).join(" ")} failed${why ? `: ${why}` : "."}`);
  return out;
}
const list = async <T>(world: World, words: readonly string[]): Promise<T[]> => JSON.parse(await must(world, [...words, "--json"]) || "null") as T[] | null ?? [];
const signedIn = async (world: World) => { if (!(await world.fly(["auth", "whoami"])).ok) throw new Stop("Nobody is signed in to Fly.io on this machine: fly auth login"); };
const exists = async (world: World) => (await list<{ Name: string }>(world, ["apps", "list"])).some(({ Name }) => Name === app);
const gone = (state: string) => state.includes("destroy");
interface Volume { id: string; state: string; region: string; size_gb: number; auto_backup_enabled: boolean }
const volumes = async (world: World) => (await list<Volume>(world, ["volumes", "list", "-a", app])).filter(({ state }) => !gone(state));
interface Machine { id: string; state: string; image_ref: { tag?: string }; checks?: { status: string }[] }
const machines = async (world: World) => (await list<Machine>(world, ["machine", "list", "-a", app])).filter(({ state }) => !gone(state));

/** The tag to deploy: the one that was named, or that of the newest commit of main that has an image, because a change of docs builds none. */
async function image(world: World, named: string | undefined): Promise<string> {
  if (named !== undefined && !/^sha-[0-9a-f]{12}$/.test(named)) throw new Stop("--image takes a tag such as sha-4aec7c534ff3.");
  await world.git(["fetch", "-q", "origin", "main"]);
  const commits = named ? [named.slice(4)] : (await world.git(["log", "-30", "--format=%H", "origin/main"])).out.trim().split("\n");
  const tokenResponse = await world.fetch(`https://ghcr.io/token?scope=repository:${IMAGE}:pull`, { signal: AbortSignal.timeout(10_000) });
  if (!tokenResponse.ok) throw new Stop(`Could not get a GHCR pull token (${tokenResponse.status}).`);
  const { token } = await tokenResponse.json() as { token: string };
  for (const commit of commits) {
    const tag = `sha-${commit.slice(0, 12)}`;
    const manifest = await world.fetch(`https://ghcr.io/v2/${IMAGE}/manifests/${tag}`, { method: "HEAD", headers: { Authorization: `Bearer ${token}`, Accept: "application/vnd.oci.image.index.v1+json" } });
    if (!manifest.ok) continue;
    if (!(await world.git(["cat-file", "-e", `${commit}:src/nami.mcp/src/platform.ts`])).ok)
      throw new Stop(`The image ${tag} does not know Fly.io: it would take all visitors for one. Wait for the image of a commit that has src/nami.mcp/src/platform.ts.`);
    return tag;
  }
  throw new Stop(named ? `There is no image ${named}.` : "None of the last 30 commits of main has an image.");
}

async function up(world: World, named: string | undefined, storeChecked: boolean): Promise<boolean> {
  const { say } = world, known = people(world);
  // Whatever could stop it is asked first, so that a stop leaves nothing half done.
  await signedIn(world);
  const there = await exists(world), kept = new Set(there ? (await list<{ name: string }>(world, ["secrets", "list", "-a", app])).map(({ name }) => name) : []);
  const wanted = PEOPLE.filter(name => !kept.has(name)), missing = wanted.filter(name => !known[name]);
  if (missing.length > 0) throw new Stop(`${missing.join(" and ")} ${missing.length > 1 ? "are" : "is"} missing: set it in the environment or in the file that NAMI_HOSTED_FILE names.`);
  const [runs, spare] = there ? await machines(world) : [], [disk, second] = there ? await volumes(world) : [];
  if (spare) throw new Stop(`${app} has more than one machine, and only one can have the volume: fly scale count 1 -a ${app}`);
  if (second) throw new Stop(`${app} has more than one volume. One of them holds the store: fly volumes list -a ${app}`);
  const before = runs?.image_ref.tag, stays = runs?.state === "started" && wanted.length === 0 && (named === undefined || named === before);
  const next = stays ? undefined : await image(world, named);
  if (next && before && before !== next && !storeChecked && !(await world.git(["diff", "--quiet", before.slice(4), next.slice(4), "--", ...TABLES])).ok)
    throw new Stop(`Between ${before} and ${next} something changed that can mean other tables, and nami does not start on a store with other tables. `
      + `Read docs/deploy-fly.md, "Updating and going back", then add --store-checked.`);

  if (there) say(`The app ${app}: there already.`);
  else { await must(world, ["apps", "create", app, "--org", "personal"]); say(`The app ${app}: created.`); }

  if (!disk) {
    await must(world, ["volumes", "create", volume.name, "-a", app, "--region", region, "--size", String(volume.gigabytes), "--scheduled-snapshots=false", "--yes", "--json"]);
    say(`The volume ${volume.name}: created, ${volume.gigabytes} GB, without snapshots.`);
  } else if (disk.auto_backup_enabled) {
    await must(world, ["volumes", "update", disk.id, "-a", app, "--scheduled-snapshots=false", "--json"]);
    say(`The volume ${volume.name}: there already; its daily snapshots are switched off now.`);
  } else say(`The volume ${volume.name}: there already, without snapshots.`);

  if (wanted.length > 0) await must(world, ["secrets", "import", "--stage", "-a", app], { input: wanted.map(name => `${name}="${known[name]}"\n`).join("") });
  say(`Who runs it: ${wanted.length > 0 ? `${wanted.join(", ")} set.` : "there already."}`);

  if (!next) say(`nami: ${before ?? "an image without a tag"} runs already.`);
  else {
    say(`nami: ${next} goes to Fly.io now.`);
    await must(world, ["deploy", "--config", join(ROOT, "fly.toml"), "-a", app, "--ha=false", "--yes", "--image", `ghcr.io/${IMAGE}:${next}`], { show: true });
  }

  if ((await list<{ hostname: string }>(world, ["certs", "list", "-a", app])).some(({ hostname }) => hostname === host)) say(`The certificate for ${host}: asked for already.`);
  else { await must(world, ["certs", "add", host, "-a", app, "--json"]); say(`The certificate for ${host}: asked for.`); }
  // Fly.io issues it when the name leads there. A first answer over HTTPS proves the record, the certificate and nami at once.
  let waited = false;
  for (let turn = 0; !await answers(world, origin); turn++) {
    waited = true;
    if (turn === 0) say(await world.resolves(host) ? `${host} leads somewhere; waiting until Fly.io has the certificate.`
      : `NEEDED NOW: the DNS record in Cloudflare, zone ${zone}, "DNS only": ${RECORD}. Waiting for it.`);
    if (turn === 60) throw new Stop(`nami runs, but ${origin} did not answer for 15 minutes. Is the record there (${RECORD}, "DNS only")? Then run the same command again: it goes on from here.`);
    await world.fly(["certs", "check", host, "-a", app, "--json"]);
    await world.wait(15);
  }
  return check(world, next !== undefined || waited);
}

const answers = async (world: World, address: string) => { try { return (await world.fetch(`${address}/health`, { signal: AbortSignal.timeout(10_000) })).ok; } catch { return false; } };

/** What anybody can see of a copy. `wrongKey` types a wrong key as one of two visitors; without it nobody asks whether nami tells them apart. */
async function seen(world: World, address: string, wrongKey?: (visitor: 0 | 1) => Promise<number | undefined>): Promise<boolean> {
  let well = true;
  const say = (good: boolean, what: string) => { well &&= good; world.say(`${good ? "ok    " : "NOT OK"} ${what}`); };
  const text = async (path: string) => { try { return await (await world.fetch(address + path)).text(); } catch { return ""; } };
  const status = async (path: string, init: RequestInit) => { try { return (await world.fetch(address + path, init)).status; } catch { return 0; } };
  say(await answers(world, address), `${address}/health answers`);
  say((await text("/privacy")).includes("Frankfurt in Germany"), "the privacy page names Fly.io's place");
  say((await text("/.well-known/oauth-protected-resource/mcp")).includes(`"${address}/mcp"`), "Claude is told to sign in at this address");
  say(await status("/mcp", { method: "POST" }) === 401, "nobody reads without a sign-in");
  if (!wrongKey) { world.say("not asked: whether nami tells two visitors apart (check --visitors)"); return well; }
  // Ten wrong keys close the page to one visitor for a quarter of an hour. Six from each of two leave it open to both, and after an
  // earlier round it closes to the first while the second is still let in. If all visitors were one, neither could happen.
  const typed: (number | undefined)[] = [];
  for (const visitor of [0, 1] as const) for (let time = 0; time < 6; time++) typed.push(await wrongKey(visitor));
  if (typed.includes(undefined)) world.say("not checked: whether nami tells two visitors apart. This network lacks IPv4 or IPv6, by which one machine is two visitors");
  else {
    const apart = typed.filter(status => status === 403).length > 10 || (typed.slice(0, 6).includes(429) && typed[6] === 403);
    say(apart, `nami tells two visitors apart${apart ? "" : ". If this was asked before in the last quarter of an hour, ask again later"}`);
  }
  return well;
}

async function check(world: World, visitors: boolean): Promise<boolean> {
  let well = await seen(world, origin, visitors ? visitor => world.wrongKey(visitor === 0 ? 4 : 6) : undefined);
  const say = (good: boolean, what: string) => { well &&= good; world.say(`${good ? "ok    " : "NOT OK"} ${what}`); };
  // Cloudflare in front would be the one visitor Fly.io sees.
  const behind = await world.fetch(`${origin}/health`, { signal: AbortSignal.timeout(10_000) }).then(answer => answer.headers.get("server") ?? "", () => "");
  say(!/cloudflare/i.test(behind), `the DNS record leads straight to Fly.io ("DNS only")`);
  const [ones, disks, addresses] = [await machines(world), await volumes(world), await list<{ Type: string }>(world, ["ips", "list", "-a", app])];
  say(ones.length === 1 && ones[0]!.state === "started" && (ones[0]!.checks ?? []).every(({ status }) => status === "passing"), "one machine, started, its health check passing");
  say(disks.length === 1 && !disks[0]!.auto_backup_enabled && disks[0]!.region === region && disks[0]!.size_gb === volume.gigabytes, `one volume of ${volume.gigabytes} GB in ${region}, without snapshots`);
  say(!addresses.some(({ Type }) => Type === "v4"), "no address that costs money");
  if (!well) world.say(`Look at: fly logs -a ${app} --no-tail`);
  return well;
}

async function down(world: World, yes: boolean): Promise<void> {
  world.say(`"down" deletes ${app} at Fly.io: the machine, the volume with every project and every connection of Claude, the addresses, the certificate and the secrets. `
    + "Nobody can bring them back, there is no backup. From then on it costs nothing.");
  if (!yes) return world.say('Nothing was done. "down --yes" does it.');
  await signedIn(world);
  if (await exists(world)) await must(world, ["apps", "destroy", app, "--yes"]);
  if (await exists(world)) throw new Stop(`${app} is still there: fly apps list`);
  world.say(`${app} is gone. Remove the DNS record too, in Cloudflare, zone ${zone}: ${RECORD}`);
}

/** The published pair of this checkout with what fly.toml says, as if on Fly.io. Only the memory of the machine cannot be held to its size here. */
async function local(world: World): Promise<boolean> {
  const address = "http://127.0.0.1:5290", folder = join(ROOT, "artifacts/fly-local"), pair = join(ROOT, "artifacts/publish");
  if (!existsSync(join(pair, "nami-mcp")) || !existsSync(join(pair, "nami"))) throw new Stop("Build nami first: ./eng/build.sh PublishNative --Configuration Release");
  if (await answers(world, address)) throw new Stop(`Something answers at ${address} already.`);
  mkdirSync(folder, { recursive: true });
  const known = people(world), { PATH, HOME, TMPDIR } = process.env;
  const nami = Bun.spawn([join(pair, "nami-mcp"), "--engine", join(pair, "nami")], { stdout: "inherit", stderr: "inherit", env: { PATH, HOME, TMPDIR, ...env,
    NAMI_HOSTED_OPERATOR: known.NAMI_HOSTED_OPERATOR ?? "Nobody yet", NAMI_HOSTED_CONTACT: known.NAMI_HOSTED_CONTACT ?? "nobody@nami.example", FLY_APP_NAME: app, FLY_REGION: region,
    NAMI_PUBLIC_URL: address, NAMI_BIND_ADDRESS: "127.0.0.1", NAMI_PORT: new URL(address).port, NAMI_OTLP_PORT: "0", NAMI_GRPC_PORT: "0", NAMI_DATA_PATH: join(folder, "nami.duckdb") } });
  // Ctrl-C reaches both; a second signal would end nami at once.
  process.on("SIGINT", () => {});
  process.on("SIGTERM", () => nami.kill("SIGTERM"));
  while (!await answers(world, address)) { if (nami.exitCode !== null) return false; await world.wait(0.2); }
  // As behind Fly.io's proxy: it names the visitor in its own header, and the last address it forwards is its own.
  const well = await seen(world, address, async visitor => (await world.fetch(`${address}/project`, { method: "POST", body: new URLSearchParams({ answer: "delete", key: "wrong" }),
    headers: { Origin: address, "Fly-Client-IP": `203.0.113.${visitor}`, "X-Forwarded-For": `203.0.113.${visitor}, 2001:db8:f::1` } })).status);
  world.say(`${address} runs until Ctrl-C, with its store in artifacts/fly-local. In Claude Code: claude mcp add --transport http nami-local ${address}/mcp`);
  return await nami.exited === 0 && well;
}

/** This machine, and Fly.io over its command line. */
const here: World = {
  environment: process.env,
  async fly(words, { input, show = false } = {}) {
    const run = Bun.spawn(["fly", ...words], { cwd: ROOT, stdin: input === undefined ? "ignore" : new Blob([input]), stdout: show ? "inherit" : "pipe", stderr: show ? "inherit" : "pipe" });
    const [out, error] = await Promise.all([run.stdout, run.stderr].map(stream => stream instanceof ReadableStream ? new Response(stream).text() : ""));
    return { ok: await run.exited === 0, out: out!, error: error! };
  },
  async git(words) {
    const run = Bun.spawn(["git", ...words], { cwd: ROOT, stdout: "pipe", stderr: "ignore" });
    const out = await new Response(run.stdout).text();
    return { ok: await run.exited === 0, out };
  },
  fetch: (address, init) => fetch(address, init),
  async wrongKey(family) {
    const run = Bun.spawn(["curl", `-${family}`, "-s", "-m", "20", "-o", "/dev/null", "-w", "%{http_code}", "-H", `Origin: ${origin}`, "--data", "answer=delete&key=wrong", `${origin}/project`], { stdout: "pipe", stderr: "ignore" });
    const status = Number(await new Response(run.stdout).text());
    return await run.exited === 0 ? status : undefined;
  },
  resolves: name => resolve4(name).then(() => true, () => false),
  wait: seconds => Bun.sleep(seconds * 1000),
  say: line => console.log(line),
};

/** The exit code: 0 when what was asked for is done and well. */
export async function main(words: readonly string[], world: World): Promise<number> {
  const [word = "plan", ...rest] = words, yes = rest.includes("--yes"), at = rest.indexOf("--image"), named = at < 0 ? undefined : rest[at + 1] ?? "";
  const unknown = rest.filter((flag, index) => !["--yes", "--image", "--store-checked", "--visitors"].includes(flag) && (at < 0 || index !== at + 1));
  try {
    if (unknown.length > 0 || !["plan", "local", "up", "check", "down"].includes(word)) { world.say(USAGE); return 2; }
    if (word === "local") return await local(world) ? 0 : 1;
    if (word === "check") { await signedIn(world); return await check(world, rest.includes("--visitors")) ? 0 : 1; }
    if (word === "down") { await down(world, yes); return 0; }
    plan(world);
    if (word === "up" && yes) return await up(world, named, rest.includes("--store-checked")) ? 0 : 1;
    world.say('Nothing was done. "up --yes" does it.');
    return 0;
  } catch (error) {
    if (!(error instanceof Stop)) throw error;
    world.say(error.message);
    return 1;
  }
}

if (import.meta.main) process.exitCode = await main(process.argv.slice(2), here);
