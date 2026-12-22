#!/usr/bin/env bun
import { timingSafeEqual } from "node:crypto";
import { resolve } from "node:path";
import { createMcpHandler } from "@modelcontextprotocol/server";
import { serveStdio } from "@modelcontextprotocol/server/stdio";
import { CONFIG, CONFIG_DEFAULTS, CONTRACT_REVISION } from "./contracts/generated/manifest.js";
import type { EngineProject } from "./contracts/generated/api.js";
import type { HealthReport, ProjectKeyDocument } from "./contracts/generated/json.js";
import { Engine, EngineError, type Credential } from "./engine.js";
import { dnsRebindingResponse, isLoopbackBindHost, isWildcardHost, requestNames } from "./http-security.js";
import { Intake } from "./hosted/intake.js";
import { Projects } from "./hosted/projects.js";
import { platformOf } from "./platform.js";
import { configuredPort } from "./port.js";
import { removeReadyManifest, writeReadyManifest } from "./ready.js";
import { refuse } from "./refuse.js";
import { createServer } from "./server.js";
import { openSignIn, signInProblem, type SignIn } from "./sign-in/sign-in.js";
import { stdioTransport } from "./stdio.js";
import { Wave } from "./wave.js";

const args = process.argv.slice(2);
const engineIndex = args.indexOf("--engine");
const enginePath = engineIndex >= 0 ? args[engineIndex + 1] : undefined;
if (!enginePath) throw new Error("Pass --engine with the published NativeAOT engine path.");
const stdio = args.includes("--stdio");
// The ready manifest (ready.ts). One left behind by a nami that was killed is removed before the engine starts,
// so whoever waits for the file never reads the addresses of an earlier run.
const readyIndex = args.indexOf("--ready-file");
const readyOption = readyIndex >= 0 ? args[readyIndex + 1] : process.env[CONFIG.ReadyFile];
if (readyIndex >= 0 && !readyOption) throw new Error("Pass a file path after --ready-file.");
const readyFile = readyOption ? resolve(readyOption) : undefined;
if (readyFile) removeReadyManifest(readyFile);
// The host answers /mcp before the engine sees a call, so it repeats three engine rules on purpose: the default mode
// (CollectorAuthExtensions: ApiKey unless NAMI_OTLP_AUTH_MODE says otherwise; no environment name turns Unsecured
// on), the loopback rule of Unsecured (UnsecuredLoopbackRule) and the key match (OtlpApiKeyValidator.Resolve: every
// key compared in fixed time). The engine refuses blank keys at startup and checks the read role of every call again,
// so a drift between the copies can refuse a call early but never admit one the engine refuses.
const mode = process.env[CONFIG.AuthMode] ?? "ApiKey";
// One address for the MCP listener and the engine's two OTLP listeners.
const bindAddress = process.env[CONFIG.BindAddress] ?? CONFIG_DEFAULTS.BindAddress;
// Unsecured takes every request without a key, so the bind address is its only guard. With --stdio too: the
// engine's OTLP listeners take the same address.
if (mode.toLowerCase() === "unsecured" && !isLoopbackBindHost(bindAddress))
  throw new Error(`${CONFIG.AuthMode}=Unsecured takes requests without a key, so nami accepts it only on loopback, but ${CONFIG.BindAddress} is '${bindAddress}'. `
    + `Set ${CONFIG.BindAddress}=127.0.0.1 (or ::1) to stay Unsecured on this machine, `
    + `or set ${CONFIG.AuthMode}=ApiKey and ${CONFIG.ProjectKeys} to listen on '${bindAddress}'.`);
// Stdio carries no credential, and in ApiKey mode the engine answers every call without one "unauthorized".
if (stdio && mode.toLowerCase() === "apikey")
  throw new Error(`--stdio cannot be used with ${CONFIG.AuthMode}=ApiKey: stdio carries no project key, so every tool call would be refused. `
    + `Serve Streamable HTTP and send a project's read key in x-otlp-api-key, or set ${CONFIG.AuthMode}=Unsecured for a local engine with the default project.`);
// The engine reads the same variable and refuses the same values (CollectorStopOptions.cs): one spelling for
// both, decimal digits and nothing else. Number() alone also takes 0x10, 1e1 and 10.0, which the engine does not.
const stopBudgetText = process.env[CONFIG.StopBudgetSeconds] ?? CONFIG_DEFAULTS.StopBudgetSeconds;
const stopBudget = /^[0-9]+$/.test(stopBudgetText) ? Number(stopBudgetText) : Number.NaN;
if (!Number.isInteger(stopBudget) || stopBudget < 1 || stopBudget > 3600)
  throw new Error(`${CONFIG.StopBudgetSeconds} must be a whole number of seconds from 1 to 3600. Write it in decimal digits only.`);
// A bad port stops the host before the engine starts, with the reason as its only line.
const port = stdio ? 0 : (() => { try { return configuredPort(process.env); } catch (error) { refuse((error as Error).message); } })();
// A blank value means no keys, as in the engine (ProjectKeysParser.cs). Parse and validate before the engine
// starts so malformed or non-object JSON is refused in one line against both the real engine and the fixture.
const keysText = process.env[CONFIG.ProjectKeys]?.trim() || "{}";
let keyDocument: unknown;
try { keyDocument = JSON.parse(keysText); }
catch { refuse(`${CONFIG.ProjectKeys} must be a JSON object of project keys; leave it blank or unset it for none.`); }
if (typeof keyDocument !== "object" || keyDocument === null || Array.isArray(keyDocument) ||
    !Object.values(keyDocument).every(entries => Array.isArray(entries) && entries.every(entry =>
      typeof entry === "object" && entry !== null && typeof (entry as { key?: unknown }).key === "string" &&
      Array.isArray((entry as { roles?: unknown }).roles) &&
      (entry as { roles: unknown[] }).roles.every(role => typeof role === "string"))))
  refuse(`${CONFIG.ProjectKeys} must be a JSON object of project keys; leave it blank or unset it for none.`);
const keys = Object.entries(keyDocument as ProjectKeyDocument).flatMap(([project, entries]) => entries.map(entry =>
  ({ project, key: entry.key, bytes: Buffer.from(entry.key), read: entry.roles.includes("read"), ingest: entry.roles.includes("ingest") })));
const readKeys = keys.filter(key => key.read);
// nami's own sign-in for Claude's connectors (docs/specs/sign-in.md), off unless it is asked for.
const signInText = process.env[CONFIG.SignIn]?.trim().toLowerCase() || "off";
if (signInText !== "on" && signInText !== "off") refuse(`${CONFIG.SignIn} must be on or off; leave it blank or unset it for off.`);
// The hosted mode (docs/specs/hosted.md): strangers create projects of their own here. The engine checks its limits.
const hostedText = process.env[CONFIG.Hosted]?.trim().toLowerCase() || "off";
if (hostedText !== "on" && hostedText !== "off") refuse(`${CONFIG.Hosted} must be on or off; leave it blank or unset it for off.`);
const hosted = hostedText === "on";
const operator = process.env[CONFIG.HostedOperator]?.trim() ?? "", contact = process.env[CONFIG.HostedContact]?.trim() ?? "";
if (hosted && signInText !== "on") refuse(`${CONFIG.Hosted}=on needs ${CONFIG.SignIn}=on: people create their projects where they sign in.`);
if (hosted && operator === "") refuse(`${CONFIG.Hosted}=on needs ${CONFIG.HostedOperator}, the name of who runs this copy: its privacy page says who answers for people's data.`);
if (hosted && !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(contact))
  refuse(`${CONFIG.Hosted}=on needs ${CONFIG.HostedContact}, the email address at which people reach who runs this copy: its privacy and support pages show it.`);
if (signInText === "on") {
  const problem = signInProblem(readKeys, mode.toLowerCase() === "apikey", stdio, hosted);
  if (problem) refuse(`${CONFIG.SignIn}=on ${problem}`);
}
const engine = new Engine(resolve(enginePath), stopBudget * 1000, hosted ? 8 : 0);
await engine.ready;

let projects: Projects | undefined;
function configured(supplied: string): (typeof keys)[number] | undefined {
  const bytes = Buffer.from(supplied);
  let match: (typeof keys)[number] | undefined;
  for (const key of keys) if (bytes.length === key.bytes.length && timingSafeEqual(bytes, key.bytes)) match = key;
  return match;
}
async function credential(request: Request): Promise<Credential | Response> {
  if (mode.toLowerCase() !== "apikey") return null;
  const supplied = request.headers.get("x-otlp-api-key") ?? "";
  // A key the operator did not configure may be one of a project somebody created here.
  let project: EngineProject | undefined;
  try { project = configured(supplied) ? undefined : await projects?.find(supplied); } catch (error) {
    // The engine could not say whose key it is; the sign-in answers the same (SignIn.access).
    if (error instanceof EngineError) return new Response(null, { status: 503, headers: { "Retry-After": "1" } });
    throw error;
  }
  const match = project ? { read: project.role === "read" } : configured(supplied);
  return !match || !match.read ? new Response(null, { status: match ? 403 : 401,
    headers: { "WWW-Authenticate": 'x-otlp-api-key realm="nami"' } }) : supplied;
}

// GET /health always answers with a health report: the engine's own, or this one with 503 when the engine cannot
// give one because it has stopped, is closing, or already holds its limit of waiting requests. The route needs no
// key, so all requests to it share one engine request (Engine.health) and can never use up the places tool calls
// wait in; a caller that goes away leaves that shared request to the others.
function unhealthy(description: string, started: number): Response {
  const elapsed = performance.now() - started;
  const report: HealthReport = { status: "unhealthy", total_duration_ms: elapsed, contract_revision: CONTRACT_REVISION,
    entries: { engine: { status: "unhealthy", description, duration_ms: elapsed } } };
  return Response.json(report, { status: 503 });
}
// On a hosted copy strangers may ask as often as they like, and an answer costs the engine a look into the store: there the
// last good one serves for five seconds.
let lastHealth: { result: unknown; until: number } | undefined;
async function health(): Promise<Response> {
  const started = performance.now();
  if (lastHealth && lastHealth.until > started && !closing) return Response.json(lastHealth.result);
  try {
    const reply = await engine.health();
    if (hosted && !reply.isError) lastHealth = { result: reply.result, until: started + 5000 };
    if (!reply.isError) return Response.json(reply.result);
    const result: unknown = reply.result;
    return typeof result === "object" && result !== null && "status" in result && "entries" in result
      ? Response.json(result, { status: 503 }) : unhealthy("The engine refused the health request.", started);
  } catch (error) {
    return unhealthy(error instanceof EngineError ? error.message : "The engine is unavailable.", started);
  }
}

// Ends the transport: at once, or (force false, HTTP only) after the requests being answered have their answers.
let closeTransport: (force?: boolean) => Promise<void>;
let closing = false;
let signIn: SignIn | undefined;
// The MCP URL of the ready manifest; stdio has none.
let mcpUrl: string | null = null;
if (stdio) {
  const handle = serveStdio(() => createServer(engine), { onerror: report, transport: stdioTransport(report) });
  closeTransport = () => handle.close();
} else {
  const hostname = bindAddress;
  // Port 0 lets the operating system choose; the ready manifest then names the port. Without a manifest nobody
  // could find the listener, and the container's health probe (healthcheck.ts) would fail for good.
  if (port === 0 && !readyFile)
    throw new Error(`${CONFIG.Port}=0 leaves the port to the operating system; name a ready manifest with --ready-file or ${CONFIG.ReadyFile}, which is where the port is written.`);
  const domain = process.env[CONFIG.RailwayPublicDomain];
  const publicUrl = process.env[CONFIG.PublicUrl] ?? (domain ? `https://${domain}` : undefined);
  const localOrigins = ["localhost", "127.0.0.1", "[::1]"];
  let publicOrigin: URL | undefined;
  if (publicUrl) {
    const origin = new URL(publicUrl);
    // Plain HTTP is an origin only for this machine itself: a container whose MCP port is published on the host's
    // loopback (-p 127.0.0.1:5100:5100) is reached at http://127.0.0.1:5100. Anything else needs TLS in front.
    const loopback = origin.protocol === "http:" && localOrigins.includes(origin.hostname);
    if ((origin.protocol !== "https:" && !loopback) || origin.username || origin.password || origin.search || origin.hash || origin.pathname !== "/")
      throw new Error("NAMI_PUBLIC_URL must be an HTTPS origin, or an HTTP origin on localhost, 127.0.0.1 or [::1], without credentials, query or path.");
    if (isWildcardHost(origin.hostname))
      throw new Error("NAMI_PUBLIC_URL names a wildcard address; name the host at which clients reach MCP.");
    publicOrigin = origin;
  }
  if (!isLoopbackBindHost(hostname) && !publicUrl)
    throw new Error("A non-loopback listener requires NAMI_PUBLIC_URL.");
  const names = requestNames(hostname, publicOrigin);
  // A connection that stays silent is closed after the longest idle time Bun allows (its default of 10 seconds cut
  // every call that ran longer). A call being served is exempt, and for revision 2026-07-28 it has to be: the
  // SDK's per-request transport answers such a call with application/json once the result exists, so its client
  // gets no byte, not even the status line, before that (measured with the engine stopped: 0 bytes in 17
  // seconds). A proxy in front of nami must allow such a call a silent connection for as long as it may take.
  // A call without a version header is answered as an event stream: its headers go out at once and a keep-alive
  // comment follows every 5 seconds (keepAliveMs below), under the 10 seconds at which this server used to and
  // many proxies do close a silent stream.
  // Nothing this listener answers carries a path or a stack: no development error page, and an unexpected
  // failure is a JSON-RPC internal error.
  const failure = (status: number, code: number, message: string) =>
    Response.json({ jsonrpc: "2.0", error: { code, message }, id: null }, { status });
  const bound = signInText === "on" ? await engine.listeners : undefined;
  const dataPath = bound?.data_path;
  let intake: Intake | undefined;
  if (hosted && bound?.hosted) {
    const { records, megabytes, days, round_minutes: roundMinutes, idle_days: idleDays, unused_days: unusedDays, sending_days: sendingDays, request_bytes: requestBytes } = bound.hosted;
    projects = new Projects(engine, { records, megabytes, days, roundMinutes, idleDays, unusedDays, sendingDays, requestBytes });
    intake = new Intake(projects, bound.otlp_http, key => configured(key)?.ingest === true);
  }
  // Claude Code's hooks bring commands, their output and the person's messages along. So nami waves only where they never
  // leave the machine: a listener on loopback that no public address leads to.
  const wave = isLoopbackBindHost(hostname) && !publicOrigin && signInText !== "on" ? new Wave(engine) : undefined;
  const server = Bun.serve({
    hostname, port, idleTimeout: 255, development: false,
    error(error) { report(error); return failure(500, -32603, "Internal error."); },
    async fetch(request, listener) {
      // Host and Origin are judged before the URL is read: with a malformed Host header the URL does not parse.
      let url: URL;
      try {
        const refused = dnsRebindingResponse(request, names);
        if (refused) return refused;
        url = new URL(request.url);
      } catch { return failure(400, -32600, "Invalid Host header or request target."); }
      if (url.pathname === "/health") return health();
      if (wave && url.pathname === "/wave") {
        const reader = await credential(request);
        return reader instanceof Response ? reader : wave.answer(request, url, reader);
      }
      if (url.pathname !== "/mcp")
        return await intake?.answer(request, url) ?? await signIn?.answer(request, url, listener.requestIP(request)?.address) ?? new Response(null, { status: 404 });
      // A request with a key is judged by its key, whether the sign-in is on or off.
      const access = signIn && request.headers.get("x-otlp-api-key") === null ? await signIn.access(request) : await credential(request);
      if (access instanceof Response) return access;
      listener.timeout(request, 0);
      // Stateless factory: both modern discovery and legacy initialize use the official SDK.
      return createMcpHandler(() => createServer(engine, access), { onerror: report, keepAliveMs: 5000 }).fetch(request);
    }
  });
  closeTransport = async (force = true) => { await server.stop(force); };
  // A wildcard listener is reached over loopback.
  const reachable = hostname === "0.0.0.0" ? "127.0.0.1" : hostname === "::" ? "::1" : hostname;
  mcpUrl = `http://${reachable.includes(":") ? `[${reachable}]` : reachable}:${server.port}/mcp`;
  // The sign-ins lie beside the telemetry store, whose lock the engine holds by now: one nami writes both. Without a
  // public address nami listens on loopback only, and people sign in at the address it is reached by. The listener
  // answers nothing before this line: it was bound in the same task.
  if (dataPath !== undefined) {
    const path = `${dataPath}.sign-in`;
    try {
      signIn = openSignIn({ origin: publicOrigin?.origin ?? new URL(mcpUrl).origin, path, keys: readKeys,
        platform: platformOf(process.env), report: message => console.error(message),
        ...(projects ? { hosted: { projects, listener: bound!.otlp_http, site: { operator, contact } } } : {}) });
    } catch (error) {
      refuse(`${path} cannot be opened (${error instanceof Error ? error.message : "unknown error"}). It holds the sign-ins only: `
        + "move it away and nami starts without them, and everybody signs in again.");
    }
  }
}
// Ready: the engine has reported the addresses it bound, and the MCP listener (if any) is bound.
if (readyFile) writeReadyManifest(readyFile, mcpUrl, await engine.listeners);
// Removes the ready manifest when nami stops. A manifest that cannot be removed is reported on standard error
// and left behind; it never stops the stop.
function forgetReady(file: string) {
  try { removeReadyManifest(file); } catch (error) { report(error); }
}
async function close() {
  if (closing) return;
  closing = true;
  if (readyFile) forgetReady(readyFile);
  // The engine is told to stop whatever the transport does while it closes.
  try { await closeTransport(); } finally { await engine.close(); }
}
// The first signal closes; a second one while that is under way ends the host at once. The handlers stay
// registered, so the second signal still exits through the "exit" listener that takes the engine with it.
function stop() {
  if (closing) process.exit(1);
  void close().catch(report);
}
process.on("SIGINT", stop);
process.on("SIGTERM", stop);
// The engine failed by itself. Until its process is gone the host keeps answering: /health with 503, tool calls
// with collector_unavailable. Then it ends non-zero, so that whatever started it starts both again.
void engine.failed.then(async (error) => {
  process.exitCode = 1;
  console.error("The native engine failed: " + error.message);
  if (!closing) {
    closing = true;
    // The calls this failure rejected are being answered right now: they get their answer, within two seconds.
    await Promise.race([closeTransport(false), new Promise(resolve => setTimeout(resolve, 2000))]).catch(report);
  }
  if (readyFile) forgetReady(readyFile);
  process.exit(1);
});
if (stdio) {
  process.stdin.once("end", () => { void close().catch(report); });
  process.stdin.resume();
}
function report(error: unknown) { console.error(error instanceof Error ? error.message : "MCP transport failure."); }
