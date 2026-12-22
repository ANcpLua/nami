// The rules of the sign-in that the published host cannot show from outside: what depends on time, on where a request
// comes from, and on what somebody could do who has read the store. Runs nami's own classes with a clock this file
// turns and a claude.ai it plays. Prints one JSON object; SignInClockTests judges it.
import { createHash } from "node:crypto";
import { join } from "node:path";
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
const exchange = (given: string) => signIns.exchange(given, "client", null, verifier);
const signIn = (): Tokens => exchange(code())!;
const works = (tokens: Tokens) => signIns.access(tokens.access_token) !== undefined;
const seen: Record<string, unknown> = {};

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

const from = (peer: string | undefined, headers: Record<string, string> = {}, onRailway = false) => caller(peer, new Headers(headers), onRailway);
seen.callers = {
  direct: from("203.0.113.7"),
  directThatClaimsAnother: from("203.0.113.7", { "x-real-ip": "198.51.100.1", "x-forwarded-for": "198.51.100.1" }),
  directThatClaimsAnotherOnRailway: from("203.0.113.7", { "x-real-ip": "198.51.100.1" }, true),
  throughRailway: from("100.64.0.3", { "x-real-ip": "198.51.100.1" }, true),
  throughRailwayMapped: from("::ffff:100.64.0.3", { "x-real-ip": "::ffff:198.51.100.1", "x-forwarded-for": "192.0.2.9" }, true),
  throughAProxyThatPassesRealIpOn: from("172.18.0.1", { "x-real-ip": "192.0.2.9", "x-forwarded-for": "198.51.100.1" }),
  throughAProxyThatAppends: from("172.18.0.1", { "x-forwarded-for": "192.0.2.9, 198.51.100.1" }),
  throughAProxyThatSaysNonsense: from("127.0.0.1", { "x-forwarded-for": "nonsense" }),
  throughAProxyThatWritesHex: from("127.0.0.1", { "x-forwarded-for": "::ffff:c633:6401" }),
  overIpv6: from("2001:db8::a:b:c:d"),
  overIpv6Neighbour: from("2001:db8:0:0:1:2:3:4"),
  overIpv6Elsewhere: from("2001:db8:0:1::1"),
  unknown: from(undefined),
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
console.log(JSON.stringify(seen));
