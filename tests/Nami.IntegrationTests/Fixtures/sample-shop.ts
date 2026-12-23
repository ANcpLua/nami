// The sample project of a hosted copy, over more time than a test can wait for: what its story holds on any day, and that
// it is told once, also after a time in which nami was off or refused it. Runs nami's own classes with a clock this file
// turns and an engine it plays. Prints one JSON object; SampleShopTests judges it.
import { PAST, Sample, SLOT, tell } from "../../../src/nami.mcp/src/hosted/sample.js";
import type { Projects } from "../../../src/nami.mcp/src/hosted/projects.js";

const HOUR = 3_600_000, DAY = 24 * HOUR, first = Date.UTC(2026, 11, 22);
const seen: Record<string, unknown> = {};
interface Read { name: string; start: number; end: number; status: number | undefined; trace: string; id: string; values: Record<string, string> }
const read = (record: Record<string, unknown>): Read => ({ name: String(record.name), start: Number(record.startTimeUnixNano) / 1e6, end: Number(record.endTimeUnixNano) / 1e6,
  status: (record.status as { code?: number }).code, trace: String(record.traceId), id: String(record.spanId), values: read2(record.attributes) });
const read2 = (list: unknown) => Object.fromEntries((list as { key: string; value: Record<string, unknown> }[]).map(({ key, value }) => [key, String(Object.values(value)[0])]));

// Forty days of the story, piece by piece.
const slots = Array.from({ length: 40 * DAY / SLOT }, (_, index) => first + index * SLOT);
const told = slots.map(slot => ({ slot, part: tell(slot) }));
const size = ({ part }: (typeof told)[number]) => part.spans.length + part.logs.length + part.metrics.length;
seen.recordsOfTheFullestMonth = told.slice(0, (31 * DAY + PAST) / SLOT).reduce((sum, piece) => sum + size(piece), 0);
seen.emptyPieces = told.filter(piece => size(piece) === 0).length;
seen.sameTwice = JSON.stringify(tell(slots[41]!)) === JSON.stringify(told[41]!.part);
const spans = told.flatMap(({ slot, part }) => part.spans.map(({ service, version, record }) => ({ slot, service, version, ...read(record) })));
seen.idsTwice = spans.length - new Set(spans.map(span => span.id)).size;
seen.outsideTheirPiece = spans.filter(span => span.start < span.slot || span.end > span.slot + SLOT).length;

// Whenever somebody asks, the last 24 hours hold both incidents and the session.
let slow = Infinity, failed = Infinity, sessions = Infinity, versions = Infinity;
for (let asked = DAY / SLOT; asked < told.length; asked++) {
  const from = slots[asked - DAY / SLOT]!, recent = spans.filter(span => span.slot >= from && span.slot < slots[asked]!);
  slow = Math.min(slow, recent.filter(span => span.name === "GET /orders/{id}" && span.end - span.start > 2000).length);
  failed = Math.min(failed, recent.filter(span => span.name === "POST /checkout" && span.status === 2).length);
  versions = Math.min(versions, new Set(recent.filter(span => span.service === "shop-orders").map(span => span.version)).size);
  sessions = Math.min(sessions, told.slice(asked - DAY / SLOT, asked).filter(({ part }) => part.logs.some(log => log.service === "claude-code")).length);
  if (asked > 3 * DAY / SLOT) break;
}
Object.assign(seen, { slow, failed, sessions, versions });
const day = spans.filter(span => span.slot < first + DAY), slowest = day.filter(span => span.name === "GET /orders/{id}" && span.end - span.start > 2000);
seen.queriesOfASlowOrder = day.filter(span => span.trace === slowest[0]!.trace && span.name === "SELECT order_lines").length;
seen.slowOutsideTheMorning = slowest.filter(span => span.slot < first + 7 * HOUR || span.slot >= first + 12 * HOUR).length;
seen.failedOutsideTheAfternoon = day.filter(span => span.status === 2 && span.name !== "refresh prices" && (span.slot < first + 15 * HOUR || span.slot >= first + 17 * HOUR)).length;
// The last hour of whoever asks holds the three pieces that were told last, and a part of the one that is still going on.
seen.lastHoursWithoutAnError = slots.slice(3, DAY / SLOT).filter(asked => !day.some(span => span.status === 2 && span.slot >= asked - 3 * SLOT && span.slot < asked)).length;
const commit = JSON.stringify(told.slice(0, DAY / SLOT).flatMap(({ part }) => part.logs)).match(/git_commit_id\\\\?":\\\\?"([0-9a-f]{40})/)?.[1];

// The teller: a new project, a while, a time in which nami refuses, and a restart. The engine counts what arrives.
let now = first + 13 * HOUR, exists = false, refuses = false, created = 0;
const arrived: Record<string, unknown>[] = [], notes = new Map<string, string>(), reports: string[] = [];
const engine = Bun.serve({ hostname: "127.0.0.1", port: 0, async fetch(request) {
  const body = await request.json() as { resourceSpans?: { resource: { attributes: unknown }; scopeSpans: { spans: Record<string, unknown>[] }[] }[] };
  if (refuses || request.headers.get("x-otlp-api-key") !== "send") return new Response(null, { status: 403 });
  for (const { resource, scopeSpans } of body.resourceSpans ?? []) for (const { spans } of scopeSpans) for (const span of spans) arrived.push({ ...span, resource: read2(resource.attributes) });
  return Response.json({});
} });
const projects = { async byHash() { return exists ? { projectId: "p" } : undefined; }, async create(readKey: string, sendKey: string, sample: boolean) { if (sample) created++; exists = true; return { id: "p", readKey, ingestKey: sendKey }; } } as unknown as Projects;
const open = () => new Sample(projects, `http://127.0.0.1:${engine.port}`, { recall: name => notes.get(name), note: (name, text) => { notes.set(name, text); } }, "read", "send", text => reports.push(text));
const until = () => Math.max(...arrived.map(span => read(span).end));
let sample = open();
await Promise.all([sample.goOn(now), sample.goOn(now)]);
seen.hoursOfPast = Math.round((now - Math.min(...arrived.map(span => read(span).start))) / HOUR);
seen.minutesBehind = Math.round((now - until()) / 60_000);
seen.commitIsDeployed = commit !== undefined && arrived.some(span => { const { "service.name": service, "service.version": version, "vcs.ref.head.revision": revision } = span.resource as Record<string, string>; return service === "sample-shop-orders" && version === "2026.12.22-2" && revision === commit; });
const before = arrived.length;
await sample.goOn(now += 60_000);
seen.toldWithinTheSamePiece = arrived.length - before;
refuses = true;
await sample.goOn(now += HOUR);
await sample.goOn(now += HOUR);
seen.reports = [...reports];
refuses = false;
sample = open();
await sample.goOn(now);
seen.minutesBehindAfterTheRefusal = Math.round((now - until()) / 60_000);
await sample.goOn(now += 10 * DAY);
seen.told = arrived.length;
seen.toldTwice = arrived.length - new Set(arrived.map(span => span.spanId)).size;
// Made anew, and nami refuses the first export: the past is told as soon as it takes it.
exists = false;
refuses = true;
await sample.goOn(now);
refuses = false;
arrived.length = 0;
await sample.goOn(now += 60_000);
seen.created = created;
seen.hoursOfPastAfterARefusedStart = Math.round((now - Math.min(...arrived.map(span => read(span).start))) / HOUR);
await engine.stop(true);
console.log(JSON.stringify(seen));
