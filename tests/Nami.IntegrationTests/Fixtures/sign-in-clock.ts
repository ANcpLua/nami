// The rules of the sign-in that the published host cannot show from outside: what depends on time, on where a request
// comes from, and on what somebody could do who has read the store. Runs nami's own classes with a clock this file
// turns and a claude.ai it plays. Prints one JSON object; SignInClockTests judges it.
import { createHash } from "node:crypto";
import { join } from "node:path";
import { platformOf, type Platform } from "../../../src/nami.mcp/src/platform.js";
import { EngineError, type Engine } from "../../../src/nami.mcp/src/engine.js";
import { Intake, refusal } from "../../../src/nami.mcp/src/hosted/intake.js";
import { Projects } from "../../../src/nami.mcp/src/hosted/projects.js";
import { allowsRedirect, Clients } from "../../../src/nami.mcp/src/sign-in/clients.js";
import { caller, Tries } from "../../../src/nami.mcp/src/sign-in/key-check.js";
import { SignIns, type ReadKey, type Tokens } from "../../../src/nami.mcp/src/sign-in/store.js";

const MINUTE = 60_000, DAY = 24 * 60 * MINUTE;
let now = Date.UTC(2026, 11, 22);
const reports: string[] = [];
const key: ReadKey = { project: "alpha", key: "fake-alpha-read-key-0123456789abcdef" };
const open = () => new SignIns(join(process.argv[2]!, "clock.sign-in"), "https://nami.example/mcp", [key], text => reports.push(text), () => now);
const signIns = open();
const verifier = "v".repeat(43), challenge = createHash("sha256").update(verifier).digest("base64url");
const code = () => signIns.start({ key, client: "client", redirectUri: "http://localhost/callback", challenge });
const exchange = (given: string) => signIns.exchange(given, "client", "http://localhost/callback", verifier);
const signIn = (): Tokens => exchange(code())!;
const works = (tokens: Tokens) => signIns.access(tokens.access_token) !== undefined;
const seen: Record<string, unknown> = {};

// RFC 6749 §4.1.3: omitting redirect_uri must fail unconditionally and consume the code.
const omittedRedirect = code();
seen.missingRedirectUriRejected = signIns.exchange(omittedRedirect, "client", null, verifier) === undefined;
seen.missingRedirectUriConsumedCode = exchange(omittedRedirect) === undefined;

const late = code(), inTime = code();
now += 5 * MINUTE - 1;
seen.codeInTime = exchange(inTime) !== undefined;
now += 1;
seen.codeTooLate = exchange(late) !== undefined;

const first = signIn();
now += 55 * MINUTE;
const second = signIns.refresh(first.refresh_token, "client")!;
seen.earlierAccessWithinItsHour = works(first);
now += 30_000;
const repeated = signIns.refresh(first.refresh_token, "client");
seen.repeatWithinAMinuteIsTheSameAnswer = repeated?.refresh_token === second.refresh_token && repeated.access_token === second.access_token;
seen.repeatCountsDown = repeated?.expires_in;
seen.repeatAfterARestartIsTheSameAnswer = open().refresh(first.refresh_token, "client")?.refresh_token === second.refresh_token;
now += 5 * MINUTE;
seen.earlierAccessAfterItsHour = works(first);
seen.accessWithinItsHour = works(second);
now += 55 * MINUTE;
seen.accessAfterItsHour = works(second);

const lost = signIn();
const kept = signIns.refresh(lost.refresh_token, "client")!;
now += MINUTE;
seen.repeatAfterAMinute = signIns.refresh(lost.refresh_token, "client") !== undefined;
seen.keptAfterThatReplay = works(kept);
seen.reports = [...reports];

let used = signIn();
const idle = signIn();
for (let round = 0; round < 3; round++) { now += 29 * DAY; used = signIns.refresh(used.refresh_token, "client")!; }
seen.usedForMonths = works(used);
seen.idleForThirtyDays = signIns.refresh(idle.refresh_token, "client") !== undefined;

const wrong = new Tries(10, 15 * MINUTE, () => now);
for (let attempt = 0; attempt < 10; attempt++) wrong.count("guesser");
seen.waitAtOnce = wrong.wait("guesser");
seen.waitOfAnother = wrong.wait("owner");
now += 15 * MINUTE;
seen.waitAfterTheWindow = wrong.wait("guesser");
wrong.count("one"); now += 10 * MINUTE; wrong.count("two"); now += 5 * MINUTE; wrong.forget();
seen.addressesKept = wrong.size;

// A hosted project's key: at most twenty sign-ins, the oldest go first, all of them with the project, and none past its time.
const strangers = { project: "p", key: "", hash: "ab".repeat(32) };
const signInOfStranger = () => { now += 1; return exchange(signIns.start({ key: strangers, client: "client", redirectUri: "http://localhost/callback", challenge }))!; };
const theirs = Array.from({ length: 21 }, signInOfStranger);
seen.oldestOfTwentyOne = works(theirs[0]!);
seen.secondOfTwentyOne = works(theirs[1]!);
seen.keyOfAStranger = signIns.access(theirs[20]!.access_token)?.key.hash === strangers.hash;
// Three at most, of which two are in use: a code nobody redeemed yet is newer than both and stays, the older of the two goes.
signIns.endAllOf(strangers.hash);
const older = signInOfStranger(), newer = signInOfStranger();
const consent = { key: strangers, client: "client", redirectUri: "http://localhost/callback", challenge, most: 3 };
const waiting = (now += 1, signIns.start(consent));
now += 1; signIns.start(consent);
seen.codeAtTheLimit = exchange(waiting) !== undefined;
seen.atTheLimit = [works(older), works(newer)];
signIns.endAllOf(strangers.hash);
seen.afterTheProjectIsGone = theirs.filter(works).length;

const from = (peer: string | undefined, headers: Record<string, string> = {}, platform?: Platform["name"]) => caller(peer, new Headers(headers), platform);
seen.callers = {
  direct: from("203.0.113.7"),
  directThatClaimsAnother: from("203.0.113.7", { "x-real-ip": "198.51.100.1", "x-forwarded-for": "198.51.100.1" }),
  directThatClaimsAnotherOnRailway: from("203.0.113.7", { "x-real-ip": "198.51.100.1" }, "railway"),
  throughRailway: from("100.64.0.3", { "x-real-ip": "198.51.100.1" }, "railway"),
  throughRailwayMapped: from("::ffff:100.64.0.3", { "x-real-ip": "::ffff:198.51.100.1", "x-forwarded-for": "192.0.2.9" }, "railway"),
  directThatClaimsAnotherOnFly: from("203.0.113.7", { "fly-client-ip": "198.51.100.1" }, "fly"),
  // The last entry is an address of Fly.io's own, the same for everybody.
  throughFly: from("172.19.17.177", { "fly-client-ip": "198.51.100.1", "x-forwarded-for": "198.51.100.1, 2001:db8:f::1" }, "fly"),
  throughAProxyThatPassesFlyClientIpOn: from("172.18.0.1", { "fly-client-ip": "192.0.2.9", "x-forwarded-for": "198.51.100.1" }),
  throughAProxyThatPassesRealIpOn: from("172.18.0.1", { "x-real-ip": "192.0.2.9", "x-forwarded-for": "198.51.100.1" }),
  throughAProxyThatAppends: from("172.18.0.1", { "x-forwarded-for": "192.0.2.9, 198.51.100.1" }),
  throughAProxyThatSaysNonsense: from("127.0.0.1", { "x-forwarded-for": "nonsense" }),
  throughAProxyThatWritesHex: from("127.0.0.1", { "x-forwarded-for": "::ffff:c633:6401" }),
  overIpv6: from("2001:db8::a:b:c:d"),
  overIpv6Neighbour: from("2001:db8:0:0:1:2:3:4"),
  overIpv6Elsewhere: from("2001:db8:0:1::1"),
  nonCanonicalMappedA: from("0:0:0:0:0:ffff:192.0.2.1"),
  nonCanonicalMappedB: from("0:0:0:0:0:ffff:192.99.99.99"),
  compressedMappedA: from("0::ffff:1.2.3.4"),
  compressedMappedB: from("0::ffff:1.9.9.9"),
  ipv4Compatible: from("::1.2.3.4"),
  embeddedIpv4: from("2001:db8::192.0.2.1"),
  unknown: from(undefined),
};
const on = (environment: NodeJS.ProcessEnv) => { const platform = platformOf(environment); return platform ? `${platform.name} ${platform.region}` : "nowhere"; };
seen.platforms = {
  railway: on({ RAILWAY_PUBLIC_DOMAIN: "nami.example", RAILWAY_REPLICA_REGION: "europe-west4-drams3a" }),
  fly: on({ FLY_APP_NAME: "nami", FLY_REGION: "fra" }),
  aMacThatUsesFly: on({ FLY_REGION: "fra" }),
};

// Claude's document while claude.ai has trouble, and strangers who ask for it without end.
const id = "https://claude.ai/oauth/claude-code-client-metadata";
let asked = 0, status = 200;
globalThis.fetch = (async () => {
  asked++;
  return new Response(JSON.stringify({ client_id: id, client_name: "Claude Code", redirect_uris: ["http://localhost/callback"] }),
    { status, headers: { "cache-control": "max-age=300" } });
}) as unknown as typeof fetch;
const clients = new Clients(signIns, () => now);
const found = async (who = id) => { try { return (await clients.find(who)).name; } catch { return null; } };
seen.document = await found();
await found();
seen.askedWhileFresh = asked;
status = 403;
now += 6 * MINUTE;
seen.documentWhileOutOfOrder = await found();
for (let ask = 0; ask < 100; ask++) await found();
seen.askedWhileOutOfOrder = asked;
now += DAY;
seen.documentAfterADayOutOfOrder = await found();
status = 200;
now += MINUTE;
seen.documentAfterwards = await found();

// Somebody who has read the store knows its secret and can seal what they like, but not name an address of theirs.
const forged = await clients.find(`nami_client_${signIns.seal("client", JSON.stringify(["Claude", ["https://evil.example/cb", "http://localhost/callback"]]))}`);
seen.forgedClientMaySendTo = ["https://evil.example/cb", "http://localhost/callback"].filter(uri => allowsRedirect(forged, uri));

// Protobuf refusal varint encoding for messages >= 16,384 bytes (3-byte varint).
const longMsg = "x".repeat(20_000);
const protoBytes = new Uint8Array(await refusal("application/x-protobuf", 403, longMsg).arrayBuffer());
// Field 2 wire type 2 => tag 0x12 (18), varint(20000) => [0xa0, 0x9c, 0x01], then 20000 'x' bytes.
seen.longProtoRefusalValid = protoBytes.byteLength === 4 + 20_000 && protoBytes[0] === 18
  && protoBytes[1] === ((20_000 & 0x7f) | 0x80) && protoBytes[2] === (((20_000 >>> 7) & 0x7f) | 0x80)
  && protoBytes[3] === (20_000 >>> 14) && Buffer.from(protoBytes.subarray(4)).toString("utf8") === longMsg;

// Intake eviction byte accounting: evicting stale slow readers must release held bytes synchronously so held never exceeds 32 MiB.
let perfNow = 0;
const origPerfNow = performance.now.bind(performance);
performance.now = () => perfNow;
const origFetch = globalThis.fetch;
try {
  globalThis.fetch = (async () => new Response("{}", { status: 200, headers: { "content-type": "application/json" } })) as unknown as typeof fetch;
  const fakeProjects = { limits: { requestBytes: 4 * 1024 * 1024 }, find: async (k: string) => ({ projectId: k, role: "ingest", refusal: null, retryAfter: null }) };
  const intake = new Intake(fakeProjects as never, "http://127.0.0.1:1", () => false);
  const controllers: ReadableStreamDefaultController<Uint8Array>[] = [];
  const slowPromises: Promise<Response | undefined>[] = [];
  // Fill all 32 MiB across 8 distinct senders (4 MiB each, 1 chunk written and stream left open).
  for (let i = 0; i < 8; i++) {
    const stream = new ReadableStream<Uint8Array>({ start(c) { controllers.push(c); c.enqueue(new Uint8Array(4 * 1024 * 1024)); } });
    slowPromises.push(intake.answer(new Request("http://nami.example/v1/logs", { method: "POST", headers: { "x-otlp-api-key": `p_${i}` }, body: stream }), new URL("http://nami.example/v1/logs")));
  }
  // Wait for all 8 readers to ingest their 4 MiB chunk.
  for (let t = 0; t < 20; t++) await Promise.resolve();
  // Advance past PATIENCE_MS (2000 ms) so the 8 slow readers become evictable, then send a 9th 4 MiB request.
  perfNow = 3_000;
  let maxHeld = 0;
  const heldRef = intake as unknown as { held: number };
  const ninthStream = new ReadableStream<Uint8Array>({
    start(c) {
      c.enqueue(new Uint8Array(4 * 1024 * 1024));
      c.close();
    },
  });
  const ninthPromise = intake.answer(new Request("http://nami.example/v1/logs", { method: "POST", headers: { "x-otlp-api-key": "p_fast" }, body: ninthStream }), new URL("http://nami.example/v1/logs"));
  // Poll held across microtasks during eviction and completion.
  for (let t = 0; t < 20; t++) { maxHeld = Math.max(maxHeld, heldRef.held); await Promise.resolve(); }
  const ninth = await ninthPromise;
  maxHeld = Math.max(maxHeld, heldRef.held);
  // Close remaining slow streams cleanly.
  for (const c of controllers) { try { c.close(); } catch { /* already cancelled */ } }
  const slowAnswers = await Promise.all(slowPromises);
  seen.intakeEvictionFastStatus = ninth?.status ?? 0;
  seen.intakeEvictionEvictedCount = slowAnswers.filter(r => r?.status === 408).length;
  seen.intakeMaxHeldWithinLimit = maxHeld <= 32 * 1024 * 1024;
  seen.intakeHeldAfterCleanup = heldRef.held;
} finally {
  performance.now = origPerfNow;
  globalThis.fetch = origFetch;
}

// Projects.byHash concurrency cap: at most MAX_LOOKUPS (8) distinct uncached lookups in flight at once;
// duplicates coalesce and excess distinct lookups fail fast with EngineError("collector_unavailable").
{
  const resolvers: Array<() => void> = [];
  const fakeEngine = {
    project: () => new Promise(resolve => {
      resolvers.push(() => resolve({ isError: true, code: "not_found", message: "no such project" }));
    }),
  } as unknown as Engine;
  const projects = new Projects(fakeEngine, {
    records: 1000, megabytes: 10, days: 7, requestBytes: 4 * 1024 * 1024,
    idleDays: 14, unusedDays: 1, sendingDays: 30, roundMinutes: 60,
  });
  const pending: Array<Promise<unknown>> = [];
  for (let i = 0; i < 8; i++) pending.push(projects.byHash(`k_${i}`));
  // Duplicate of an in-flight lookup coalesces onto the same promise.
  const coalesced = projects.byHash("k_0");
  let rejectedCodes: string[] = [];
  for (const extra of ["k_8", "k_9"]) {
    try {
      await projects.byHash(extra);
    } catch (error) {
      rejectedCodes.push(error instanceof EngineError ? error.code : "other");
    }
  }
  seen.projectsMaxLookupsEngineCalls = resolvers.length;
  seen.projectsCoalescedSamePromise = coalesced === pending[0];
  seen.projectsExcessRejectedCodes = rejectedCodes;
  // Releasing one slot allows the next distinct lookup to proceed.
  resolvers[0]!();
  await pending[0];
  const afterFree = projects.byHash("k_10");
  seen.projectsAcceptedAfterSlotFreed = resolvers.length === 9;
  for (let i = 1; i < resolvers.length; i++) resolvers[i]!();
  await Promise.all([...pending.slice(1), afterFree]);
}
console.log(JSON.stringify(seen));
