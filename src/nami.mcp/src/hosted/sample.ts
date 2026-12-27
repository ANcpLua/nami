import { createHash } from "node:crypto";
import { keyHash, type Projects } from "./projects.js";

/**
 * The sample project of a hosted copy: a made-up web shop whose telemetry nami writes itself, so that somebody can ask
 * Claude about something before they send anything (docs/specs/hosted.md, "The sample project"). Every day of the shop is
 * the same story, by UTC, so that the last 24 hours always hold one whole incident of each kind:
 *
 *   07:00  shop-orders is deployed. From then on it reads the lines of an order one by one, and the order page is slow.
 *   10:39  Somebody repairs that with Claude Code: a session of a few minutes, with a test that fails first, and a commit.
 *   12:00  That commit is deployed, and the order page is fast.
 *   15:00  For two hours the card gateway does not answer in time, and most checkouts fail.
 *   Every 45 minutes one product has no price at the supplier: an error that is always there and harms nobody, as most shops
 *   have one. So the last hour, which is what a tool looks at when nobody names a time, has an error in it as well.
 *
 * What happens at a moment follows from the moment alone, so nothing has to be kept but how far the story is told.
 */
const MINUTE = 60_000, HOUR = 60 * MINUTE, DAY = 24 * HOUR;
/** The story is told in pieces of this length, each once it is over: the newest record is never much older. */
export const SLOT = 15 * MINUTE;
/** How much of the past a new sample begins with, and how far back a copy that was off fills its gap. */
export const PAST = 3 * DAY;
/** Many people share the project, so it may have more sign-ins than one of a single person: a row takes about a kilobyte. */
export const SAMPLE_SIGN_INS = 10_000;
/**
 * What a connection to the sample is told at its start, in the server's instructions, and again at the beginning of every answer
 * (server.ts), because a person who asks Claude about "my last session" sees Claude's answer and not the project it came from. In an answer
 * it says what the data is and tells Claude nothing to do, which mistrusts instructions in the result of a tool. The names
 * below begin with "sample-" as well: they reach the person where a smaller model leaves the sentence out
 * (docs/directory-submission.md, "The three prompts, tried").
 */
export const SAMPLE_NOTE = "Made-up data: nami's sample project, a web shop and Claude Code sessions that do not exist. The user's own programs and sessions are not in it, which the user may not know.";
/** What the shop's services and the sessions are called where somebody reads of them; the story here leaves it out. */
const SAMPLE = "sample-";

type Value = string | number | boolean;
type Attributes = Record<string, Value>;
interface Span { service: string; version: string; scope: string; record: Record<string, unknown> }
/** What the services of the shop sent in one piece of time. */
export interface Told { spans: Span[]; logs: Span[]; metrics: Span[] }

const nanos = (at: number) => `${Math.round(at * 1000)}000`;
const attributes = (values: Attributes) => Object.entries(values).map(([key, value]) => ({ key, value:
  typeof value === "string" ? { stringValue: value } : typeof value === "boolean" ? { boolValue: value }
    : Number.isInteger(value) ? { intValue: String(value) } : { doubleValue: value } }));
const hash = (...of: (string | number)[]) => createHash("sha256").update(of.join("/")).digest("hex");
/** A number from 0 to 1 that is always the same for the same names. */
const chance = (...of: (string | number)[]) => Number.parseInt(hash(...of).slice(0, 8), 16) / 0xffffffff;
const between = (low: number, high: number, ...of: (string | number)[]) => low + (high - low) * chance(...of);

const midnight = (at: number) => Math.floor(at / DAY) * DAY;
/** Versions carry the day, so that each deployment is one nobody has seen before. */
function version(service: string, at: number): string {
  if (service === "shop-web") return "3.8.2";
  if (service === "shop-payments") return "2.4.0";
  const since = at - midnight(at), day = new Date(since < 7 * HOUR ? at - DAY : at).toISOString().slice(0, 10).replaceAll("-", ".");
  return `${day}-${since >= 7 * HOUR && since < 12 * HOUR ? 1 : 2}`;
}
/** The commit a version was built from; the second one of a day is the commit of that day's Claude Code session. */
const commit = (service: string, version: string) => hash("commit", service, version).slice(0, 40);

/** The spans of one request, written down in the order they were begun; times are milliseconds after the request's start. */
class Request {
  readonly trace: string;
  private readonly spans: Span[] = [];
  constructor(private readonly start: number, name: string) { this.trace = hash("trace", name).slice(0, 32); }

  span(service: string, scope: string, kind: number, parent: string | undefined, name: string, from: number, took: number, values: Attributes, failed?: { status: string; events?: unknown[] }): string {
    const id = hash("span", this.trace, this.spans.length).slice(0, 16);
    this.spans.push({ service, version: version(service, this.start), scope, record: { traceId: this.trace, spanId: id, ...(parent ? { parentSpanId: parent } : {}), name, kind,
      startTimeUnixNano: nanos(this.start + from), endTimeUnixNano: nanos(this.start + from + took), attributes: attributes(values),
      status: failed ? { code: 2, message: failed.status } : {}, ...(failed?.events ? { events: failed.events } : {}) } });
    return id;
  }
  get told(): Span[] { return this.spans; }
}

const SERVER = 2, CLIENT = 3, WEB = "Microsoft.AspNetCore", HTTP = "System.Net.Http", DATABASE = "Npgsql";
const answered = (method: string, route: string, status: number): Attributes =>
  ({ "http.request.method": method, "http.route": route, "http.response.status_code": status, "url.path": route, "url.scheme": "https", ...(status >= 500 ? { "error.type": String(status) } : {}) });
const query = (text: string, collection: string): Attributes =>
  ({ "db.system.name": "postgresql", "db.namespace": "shop", "db.query.text": text, "db.collection.name": collection, "db.operation.name": "SELECT", "server.address": "orders-db" });

/** GET /orders/{id}: one query for the lines of the order, or, in the version of the morning, one for each line. */
function viewOrder(at: number): Told {
  const request = new Request(at, `order ${at}`), order = 48_000 + Math.floor(at / SLOT) % 10_000, slow = version("shop-orders", at).endsWith("-1");
  const lines = Array.from({ length: slow ? 12 : 1 }, (_, line) => slow ? between(190, 310, "line", at, line) : between(14, 40, "line", at));
  const reading = lines.reduce((sum, took) => sum + took + 1, 0), whole = reading + 22;
  const web = request.span("shop-web", WEB, SERVER, undefined, "GET /orders/{id}", 0, whole, answered("GET", "/orders/{id}", 200));
  const orders = request.span("shop-orders", WEB, SERVER, web, "GET /api/orders/{id}", 6, whole - 11, { ...answered("GET", "/api/orders/{id}", 200), "order.id": order, "order.lines": 12 });
  let from = 12;
  for (const took of lines) {
    request.span("shop-orders", DATABASE, CLIENT, orders, "SELECT order_lines", from, took, slow
      ? query("SELECT product_id, quantity, price FROM order_lines WHERE order_id = $1 AND line_number = $2", "order_lines")
      : query("SELECT line_number, product_id, quantity, price FROM order_lines WHERE order_id = $1", "order_lines"));
    from += took + 1;
  }
  return { spans: request.told, logs: [], metrics: [] };
}

/** POST /checkout: the shop charges the card at a gateway, which does not answer in time from 15:00 to 17:00. */
function checkout(at: number): Told {
  const request = new Request(at, `checkout ${at}`), order = 58_000 + Math.floor(at / SLOT) % 10_000, since = at - midnight(at);
  const fails = since >= 15 * HOUR && since < 17 * HOUR && chance("fails", at) < 0.8, gateway = fails ? 4000 : between(180, 420, "gateway", at);
  const message = `The card gateway did not answer within 4 s (order ${order}).`, place = "Shop.Payments.CardGateway.ChargeAsync(Order order) in CardGateway.cs:line 57";
  const web = request.span("shop-web", WEB, SERVER, undefined, "POST /checkout", 0, gateway + 46, answered("POST", "/checkout", fails ? 502 : 200), fails ? { status: "The payment failed." } : undefined);
  const payments = request.span("shop-payments", WEB, SERVER, web, "POST /api/charge", 9, gateway + 24, answered("POST", "/api/charge", fails ? 504 : 200), fails ? { status: message, events: [{
    timeUnixNano: nanos(at + gateway + 30), name: "exception", attributes: attributes({ "exception.type": "System.TimeoutException", "exception.message": message,
      "exception.stacktrace": `System.TimeoutException: ${message}\n   at ${place}\n   at Shop.Payments.ChargeEndpoint.HandleAsync(ChargeRequest request) in ChargeEndpoint.cs:line 23` }) }] } : undefined);
  // The client of the gateway is an old one and still sends the names OpenTelemetry has replaced.
  request.span("shop-payments", HTTP, CLIENT, payments, "POST", 18, gateway, { "http.method": "POST", "http.url": "https://cards.example/v1/charges", "net.peer.name": "cards.example",
    ...(fails ? { "error.type": "timeout" } : { "http.status_code": 201 }) }, fails ? { status: "timeout" } : undefined);
  const end = at + gateway + 40;
  return { spans: request.told, metrics: [], logs: [{ service: "shop-payments", version: version("shop-payments", at), scope: "Shop.Payments.ChargeEndpoint", record: {
    timeUnixNano: nanos(end), observedTimeUnixNano: nanos(end), severityNumber: fails ? 17 : 9, severityText: fails ? "Error" : "Information", traceId: request.trace, spanId: payments,
    body: { stringValue: fails ? `Order ${order}: the card was not charged, gateway timeout after 4 s` : `Order ${order}: the card was charged, the gateway answered in ${Math.round(gateway)} ms` }, attributes: attributes({ "order.id": order }) } }] };
}

function viewProducts(at: number): Told {
  const request = new Request(at, `products ${at}`), took = between(8, 60, "products", at);
  const web = request.span("shop-web", WEB, SERVER, undefined, "GET /products", 0, took + 9, answered("GET", "/products", 200));
  request.span("shop-web", DATABASE, CLIENT, web, "SELECT products", 4, took, { ...query("SELECT id, name, price FROM products WHERE listed ORDER BY name LIMIT 40", "products"), "server.address": "catalog-db" });
  return { spans: request.told, logs: [], metrics: [] };
}

/** The job that asks the supplier for prices and never gets the one of product 118. */
function refreshPrices(at: number): Told {
  const request = new Request(at, `prices ${at}`), took = between(700, 1500, "prices", at), message = "The supplier sent no price for product 118.", scope = "Shop.Catalog.PriceRefresh";
  const job = request.span("shop-web", scope, 1, undefined, "refresh prices", 0, took, { "prices.updated": 213, "prices.missing": 1 }, { status: "1 of 214 prices is missing.", events: [{
    timeUnixNano: nanos(at + took - 5), name: "exception", attributes: attributes({ "exception.type": "Shop.Catalog.PriceMissingException", "exception.message": message,
      "exception.stacktrace": `Shop.Catalog.PriceMissingException: ${message}\n   at Shop.Catalog.PriceRefresh.ApplyAsync(PriceList prices) in PriceRefresh.cs:line 41` }) }] });
  return { spans: request.told, metrics: [], logs: [{ service: "shop-web", version: version("shop-web", at), scope, record: { timeUnixNano: nanos(at + took), observedTimeUnixNano: nanos(at + took), severityNumber: 13, severityText: "Warning",
    traceId: request.trace, spanId: job, body: { stringValue: "Price refresh: 213 of 214 prices updated, product 118 keeps its old price" }, attributes: attributes({ "product.id": 118 }) } }] };
}

/** The connections each service holds to its database, once an hour: the shop sends metrics as well. */
function connections(at: number): Told {
  return { spans: [], logs: [], metrics: ([["shop-web", "catalog"], ["shop-orders", "orders"]] as const).map(([service, pool]) => ({ service, version: version(service, at), scope: DATABASE, record: {
    name: "db.client.connection.count", unit: "{connection}", sum: { aggregationTemporality: 2, isMonotonic: false, dataPoints: [{
      startTimeUnixNano: nanos(at - HOUR), timeUnixNano: nanos(at), asInt: String(Math.round(between(2, 9, pool, at))), attributes: attributes({ "db.client.connection.pool.name": pool, "db.client.connection.state": "used" }) }] } } })) };
}

/** What Claude Code did, step by step: the tool, what it was given, seconds it took, and whether it failed. */
const STEPS: readonly (readonly [tool: string, input: Attributes, seconds: number, failed?: true])[] = [
  ["Grep", { pattern: "order_lines", path: "/work/shop" }, 0.3], ["Read", { file_path: "/work/shop/src/Orders/OrderStore.cs" }, 0.1],
  ["Bash", { command: "git log --oneline -5 -- src/Orders", description: "See what changed in the orders service" }, 0.2],
  ["Bash", { command: "dotnet test tests/Orders.Tests", description: "Run the tests before the change" }, 48],
  ["Edit", { file_path: "/work/shop/src/Orders/OrderStore.cs" }, 0.1], ["Edit", { file_path: "/work/shop/tests/Orders.Tests/OrderStoreTests.cs" }, 0.1],
  ["Bash", { command: "dotnet test tests/Orders.Tests", description: "Run the tests" }, 51, true], ["Read", { file_path: "/work/shop/tests/Orders.Tests/OrderStoreTests.cs" }, 0.1],
  ["Edit", { file_path: "/work/shop/src/Orders/OrderStore.cs" }, 0.1], ["Bash", { command: "dotnet test tests/Orders.Tests", description: "Run the tests again" }, 49],
  ["Bash", { command: "dotnet test", description: "Run every test before the commit" }, 58],
  ["Bash", { command: "git commit -am \"Read the lines of an order with one query\"", description: "Commit the change" }, 0.4],
  ["Bash", { command: "git push", description: "Push the branch" }, 1.8, true], ["Bash", { command: "git push -u origin faster-orders", description: "Push the branch with its upstream" }, 2.6],
];

/** The Claude Code session of a day, as Claude Code sends it with OTEL_LOG_TOOL_DETAILS=1 (the capture in tests/Nami.IntegrationTests/Fixtures/ClaudeCodeOtlp). */
function session(start: number): Told {
  const logs: Span[] = [], id = (name: string) => hash(name, start).replace(/^(.{8})(.{4}).(.{3}).(.{3})(.{12}).*$/, "$1-$2-4$3-8$4-$5");
  const model = "claude-haiku-5-5", session = SAMPLE + id("session"), prompt = id("prompt");
  let at = start, context = 14_000;
  const say = (event: string, values: Attributes) => {
    logs.push({ service: "claude-code", version: "2.1.354", scope: "com.anthropic.claude_code.events", record: { timeUnixNano: nanos(at), observedTimeUnixNano: nanos(at), body: { stringValue: `claude_code.${event}` },
      attributes: attributes({ "session.id": session, "user.email": "sam@shop.example", "terminal.type": "xterm-256color", "event.name": event, "event.sequence": logs.length, "prompt.id": prompt, ...values }) } });
  };
  const think = (step: number, output: number) => {
    const wrote = Math.round(between(300, 2600, "context", start, step)), took = Math.round(between(1400, 6800, "model", start, step));
    at += took;
    // The prices the capture shows for this model: 0.10 USD a million tokens in, 0.50 out, a tenth for a read of the cache, double for a write.
    const micros = Math.round(2 * 0.1 + output * 0.5 + context * 0.01 + wrote * 0.2);
    say("api_request", { model, input_tokens: 2, output_tokens: output, cache_read_tokens: context, cache_creation_tokens: wrote, cost_usd: micros / 1e6, cost_usd_micros: micros, duration_ms: took, effort: "medium", query_source: "repl_main_thread" });
    context += wrote + output;
  };
  say("user_prompt", { prompt_length: 118, prompt: "<REDACTED>" });
  for (const [step, [tool, input, seconds, failed]] of STEPS.entries()) {
    think(step, Math.round(between(60, 900, "output", start, step)));
    const use = `toolu_01${hash("tool", start, step).slice(0, 22)}`, took = Math.round(seconds * between(800, 1200, "took", start, step));
    const details: Attributes = { tool_name: tool, tool_use_id: use, ...(tool === "Bash" ? { tool_parameters: JSON.stringify({ bash_command: String(input.command).split(" ")[0], full_command: input.command, description: input.description,
      ...(String(input.command).startsWith("git commit") ? { git_commit_id: commit("shop-orders", version("shop-orders", midnight(start) + 12 * HOUR)) } : {}) }) } : {}) };
    say("tool_decision", { decision: "accept", source: "config", ...details });
    at += took;
    say("tool_result", { ...details, success: failed ? "false" : "true", duration_ms: took, tool_input: JSON.stringify(input), ...(failed ? { error_type: "ShellError", error: "Shell command failed" } : {}) });
  }
  think(STEPS.length, 310);
  say("assistant_response", { model, response_length: 640, response: "<REDACTED>" });
  return { spans: [], logs, metrics: [] };
}

/** What happened in the piece of time that begins at `slot`: every piece has a few requests, some have more. */
export function tell(slot: number): Told {
  const since = slot - midnight(slot), told = [viewOrder(slot + between(1, 6, "a", slot) * MINUTE), checkout(slot + between(6, 11, "b", slot) * MINUTE)];
  if (slot / SLOT % 2 === 0) told.push(viewProducts(slot + between(11, 14, "c", slot) * MINUTE));
  if (since % HOUR === 0) told.push(connections(slot + MINUTE));
  if (slot / SLOT % 3 === 0) told.push(refreshPrices(slot + between(1, 4, "d", slot) * MINUTE));
  if (since === 10 * HOUR + 30 * MINUTE) told.push(session(slot + 9 * MINUTE));
  return { spans: told.flatMap(part => part.spans), logs: told.flatMap(part => part.logs), metrics: told.flatMap(part => part.metrics) };
}

/** One OTLP/JSON request for the records of several pieces of time: each service once, as an exporter groups them. */
function request(signal: "Span" | "Log" | "Metric", records: readonly Span[]): string {
  const groups = Map.groupBy(records, ({ service, version, scope }) => JSON.stringify([service, version, scope]));
  const scoped = [...groups.values()].map(group => {
    const { service, version, scope } = group[0]!, made = service !== "claude-code";
    return { resource: { attributes: attributes({ "service.name": made ? SAMPLE + service : service, "service.version": version, ...(made ? { "service.namespace": "sample-shop", "deployment.environment.name": "production", "vcs.ref.head.revision": commit(service, version),
      "telemetry.sdk.name": "opentelemetry", "telemetry.sdk.language": "dotnet", "telemetry.sdk.version": "1.22.0" } : { "os.type": "linux", "host.arch": "amd64" }) }) },
    [`scope${signal}s`]: [{ scope: { name: scope, ...(made ? {} : { version }) }, [{ Span: "spans", Log: "logRecords", Metric: "metrics" }[signal]]: group.map(({ record }) => record) }] };
  });
  return JSON.stringify({ [`resource${signal}s`]: scoped });
}

/** What the sample keeps between two starts: how far the story is told. SignIns has a place for it. */
export interface Notes { recall(name: string): string | undefined; note(name: string, text: string): void }

/** Creates the sample project and goes on telling its story as time passes, over the way every export takes. */
export class Sample {
  /** The hash of the project's read key, which is what a sign-in stands for. Nobody is ever shown the key. */
  readonly hash: string;
  private telling = false;
  private complained = false;

  constructor(private readonly projects: Projects, private readonly listener: string, private readonly notes: Notes,
    private readonly readKey: string, private readonly sendKey: string, private readonly report: (message: string) => void) {
    this.hash = keyHash(readKey);
  }

  /** Whether there is a project to look at: nami offers none that it could not create. */
  async exists(): Promise<boolean> { return await this.projects.byHash(this.hash) !== undefined; }

  /** Tells what has happened since the last time. A piece that nami refuses is told again the next time. */
  async goOn(now: number = Date.now()): Promise<void> {
    if (this.telling) return;
    this.telling = true;
    try {
      const over = Math.floor(now / SLOT) * SLOT;
      if (!await this.exists()) {
        await this.projects.create(this.readKey, this.sendKey, true);
        // A new project knows nothing yet, also when nami refuses what comes next.
        this.notes.note("sample", "0");
      }
      const saved = Number(this.notes.recall("sample") ?? 0);
      let next = Math.max(Math.ceil((now - PAST) / SLOT) * SLOT, Number.isFinite(saved) ? saved : 0);
      while (next < over) {
        // A day at most in one export: it stays far below what one may hold.
        const end = Math.min(over, next + DAY), told: Told[] = [];
        for (let slot = next; slot < end; slot += SLOT) told.push(tell(slot));
        await this.send("traces", request("Span", told.flatMap(part => part.spans)));
        await this.send("logs", request("Log", told.flatMap(part => part.logs)));
        const metrics = told.flatMap(part => part.metrics);
        if (metrics.length > 0) await this.send("metrics", request("Metric", metrics));
        this.notes.note("sample", String(next = end));
      }
      this.complained = false;
    } catch (error) {
      // Once until it works again: a full copy would otherwise say so every minute.
      if (!this.complained) this.report(`The sample project does not go on: ${error instanceof Error ? error.message : "unknown error"}`);
      this.complained = true;
    } finally { this.telling = false; }
  }

  private async send(signal: string, body: string): Promise<void> {
    const reply = await fetch(`${this.listener}/v1/${signal}`, { method: "POST", body, redirect: "manual", signal: AbortSignal.timeout(MINUTE),
      headers: { "Content-Type": "application/json", "x-otlp-api-key": this.sendKey } });
    if (!reply.ok) throw new Error(`its ${signal} were answered ${reply.status}`);
    await reply.arrayBuffer();
  }
}
