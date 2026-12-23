// The hosted copy on Fly.io, put online and deleted against a Fly.io this file plays: what a second run does again, what is
// printed, and what happens when a step fails. Runs eng/scripts/fly.ts and touches nothing outside this process. Prints one
// JSON object; FlyCopyTests judges it.
import { main, type World } from "../../../eng/scripts/fly.js";

const OPERATOR = "Test Operator", CONTACT = "somebody@nami.example";
const [DOCS_ONLY, NEWEST, OTHER] = ["d".repeat(40), "a".repeat(40), "b".repeat(40)] as const, tag = (commit: string) => `sha-${commit.slice(0, 12)}`;
interface Fly { volumes: { id: string; state: string; region: string; size_gb: number; auto_backup_enabled: boolean }[]; secrets: string[]; image: string | undefined; certificate: boolean }
let fly: Fly | undefined, deployFails = false, waits = 0, named = false, knowsFly = true, sameTables = true, allAreOne = false;
let calls: string[] = [], inputs: string[] = [], printed: string[] = [];
const wrong = [0, 0];

const world = (environment: Record<string, string> = { NAMI_HOSTED_OPERATOR: OPERATOR, NAMI_HOSTED_CONTACT: CONTACT }): World => ({
  environment,
  async fly(words, { input } = {}) {
    const [noun, verb] = words, after = (flag: string) => words[words.indexOf(flag) + 1];
    calls.push(words.join(" "));
    if (input !== undefined) inputs.push(input);
    const answer = (value?: unknown) => ({ ok: true, out: value === undefined ? "" : JSON.stringify(value), error: "" });
    if (noun === "auth") return { ok: true, out: `${CONTACT}\n`, error: "" };
    if (noun === "apps" && verb === "list") return answer([{ Name: "another" }, ...(fly ? [{ Name: "nami-otel" }] : [])]);
    if (noun === "apps" && verb === "create") { fly = { volumes: [], secrets: [], image: undefined, certificate: false }; return answer(); }
    if (!fly) return { ok: false, out: "", error: "Could not find App" };
    if (noun === "apps" && verb === "destroy") { fly = undefined; return answer(); }
    if (noun === "volumes" && verb === "create") fly.volumes.push({ id: "vol_1", state: "created", region: after("--region")!, size_gb: Number(after("--size")), auto_backup_enabled: !words.includes("--scheduled-snapshots=false") });
    if (noun === "volumes" && verb === "update") fly.volumes[0]!.auto_backup_enabled = !words.includes("--scheduled-snapshots=false");
    if (noun === "volumes") return answer(fly.volumes);
    if (noun === "secrets" && verb === "import") fly.secrets = input!.trim().split("\n").map(line => line.split("=")[0]!);
    if (noun === "secrets") return answer(fly.secrets.map(name => ({ name })));
    if (noun === "deploy") {
      if (deployFails) return { ok: false, out: "", error: "timeout reached waiting for health checks to pass" };
      fly.image = after("--image")!.split(":")[1]!;
      return answer();
    }
    if (noun === "machine") return answer(fly.image ? [{ id: "m1", state: "started", image_ref: { tag: fly.image }, checks: [{ status: "passing" }] }, { id: "m0", state: "destroyed", image_ref: {} }] : []);
    if (noun === "certs" && verb === "add") fly.certificate = true;
    if (noun === "certs") return answer(fly.certificate ? [{ hostname: "nami.otel.cc" }] : []);
    if (noun === "ips") return answer([{ Type: "v6" }, { Type: "shared_v4" }]);
    return { ok: false, out: "", error: `not played: ${words.join(" ")}` };
  },
  async git([verb]) {
    if (verb === "log") return { ok: true, out: [DOCS_ONLY, NEWEST, OTHER].join("\n") };
    return { ok: verb === "cat-file" ? knowsFly : verb === "diff" ? sameTables : true, out: "" };
  },
  async fetch(address) {
    const { host, pathname } = new URL(address);
    if (host === "ghcr.io") return pathname === "/token" ? Response.json({ token: "t" }) : new Response(null, { status: pathname.endsWith(tag(DOCS_ONLY)) ? 404 : 200 });
    if (host !== "nami.otel.cc" || !named || !fly?.image || !fly.certificate) throw new TypeError("Unable to connect");
    return pathname === "/health" ? Response.json({ status: "healthy" }) : pathname === "/mcp" ? new Response(null, { status: 401 })
      : new Response(pathname === "/privacy" ? "Frankfurt in Germany, which is in the EU" : '{"resource":"https://nami.otel.cc/mcp"}');
  },
  async wrongKey(family) { const who = allAreOne || family === 4 ? 0 : 1; return wrong[who]!++ < 10 ? 403 : 429; },
  resolves: async () => named,
  // Somebody makes the DNS record while the script waits for it.
  async wait() { named = ++waits >= 3; },
  say(line) { printed.push(line); },
});
/** One run of the command: its exit code, what it asked Fly.io to change, and what a person read. */
async function run(words: string, environment?: Record<string, string>, atOnce = false) {
  calls = []; printed = [];
  if (!atOnce) wrong.fill(0);
  const code = await main(words.split(" ").filter(Boolean), world(environment));
  return { code, asked: calls.length, changes: calls.filter(call => !/ list\b|^auth whoami|^certs check/.test(call)), printed: printed.join("\n") };
}

const seen: Record<string, unknown> = {};
seen.plan = await run("");
seen.upWithoutYes = await run("up");
seen.withoutContact = await run("up --yes", { NAMI_HOSTED_OPERATOR: OPERATOR });
deployFails = true;
seen.failed = await run("up --yes");
deployFails = false;
seen.again = await run("up --yes");
seen.onceMore = await run("up --yes");
fly!.volumes[0]!.auto_backup_enabled = true;
seen.snapshotsOn = await run("check");
seen.snapshotsOff = await run("up --yes");
seen.visitors = await run("check --visitors");
seen.visitorsAtOnceAgain = await run("check --visitors", undefined, true);
allAreOne = true;
seen.allAreOne = await run("check --visitors");
seen.allAreOneAtOnceAgain = await run("check --visitors", undefined, true);
allAreOne = false;
seen.nonsense = await run("check --visitor");
knowsFly = false;
seen.imageBeforeFly = await run(`up --yes --image ${tag(OTHER)}`);
knowsFly = true; sameTables = false;
seen.otherTables = await run(`up --yes --image ${tag(OTHER)}`);
seen.otherTablesChecked = await run(`up --yes --image ${tag(OTHER)} --store-checked`);
seen.downWithoutYes = await run("down");
seen.down = await run("down --yes");
seen.downAgain = await run("down --yes");
seen.inputs = inputs;
seen.newest = tag(NEWEST);
seen.other = tag(OTHER);
console.log(JSON.stringify(seen));
