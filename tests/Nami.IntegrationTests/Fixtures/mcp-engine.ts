import { appendFileSync, existsSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { createInterface } from "node:readline";
import { CONTRACT_REVISION, ENGINE_LIMITS } from "../../../src/nami.mcp/src/contracts/generated/manifest.ts";

const [mode, state] = process.argv.slice(2) as [string, string];
const reply = (id: string, result: unknown, isError = false) => console.log(JSON.stringify({
  id, revision: CONTRACT_REVISION, is_error: isError, result
}));
const result = {
  freshness: { watermark: "2026-10-30T00:00:00Z", complete: true, examined: 0, matched: 0, returned: 0, truncated: false },
  snapshot_id: "fixture-snapshot", services: []
};
let held: string | undefined;
// Mode "holding" keeps every tool call waiting until the file "release" appears; it records the
// ids it received in "calls" and the cancelled ids in "cancels", one per line.
const holding: string[] = [];
let released = false;
// In every mode, health requests wait from the moment the file "hold-health" exists until "release-health"
// appears; their ids are recorded in "healths", one per line.
const heldHealth: string[] = [];
let healthReleased = false;
const answerHealth = (id: string) => mode === "unhealthy"
  ? reply(id, { status: "unhealthy", total_duration_ms: 0, contract_revision: CONTRACT_REVISION, entries: {} }, true)
  : reply(id, { pid: process.pid });
function holdHealth(id: string) {
  appendFileSync(join(state, "healths"), id + "\n");
  if (heldHealth.push(id) > 1) return;
  const releasing = setInterval(() => {
    if (!existsSync(join(state, "release-health"))) return;
    clearInterval(releasing);
    healthReleased = true;
    for (const waiting of heldHealth.splice(0)) answerHealth(waiting);
  }, 10);
}
// Modes "stubborn" and "gone" ignore SIGTERM and end of input; only SIGKILL ends them.
const resistant = mode === "stubborn" || mode === "gone";
if (resistant) process.on("SIGTERM", () => writeFileSync(join(state, "term"), "received"));

function readCommands() {
  const input = createInterface({ input: process.stdin });
  input.on("line", line => {
    const command = JSON.parse(line);
    if (command.method === "cancel") {
      writeFileSync(join(state, "cancel"), command.id);
      appendFileSync(join(state, "cancels"), command.id + "\n");
    } else if (command.method === "health") {
      if (!healthReleased && existsSync(join(state, "hold-health"))) holdHealth(command.id);
      else answerHealth(command.id);
    } else if (mode === "bad-revision") {
      console.log(JSON.stringify({
        id: command.id,
        revision: "sha256:0000000000000000000000000000000000000000000000000000000000000000",
        is_error: false,
        result: { ...result, snapshot_id: "UNVALIDATED_LEAK_BAD_REVISION" }
      }));
    } else if (mode === "bad-schema") {
      if (command.input?.service === "valid-after") {
        reply(command.id, result);
      } else if (command.input?.service === "bad-error") {
        reply(command.id, { leaked: "UNVALIDATED_LEAK_BAD_ERROR_SCHEMA" }, true);
      } else {
        reply(command.id, {
          freshness: { complete: "not-a-boolean" },
          snapshot_id: "UNVALIDATED_LEAK_BAD_SCHEMA",
          secret: "DO_NOT_LEAK_THIS_PAYLOAD"
        });
      }
    } else if (mode === "bad-project-schema" &&
        (command.method === "find_project" || command.method === "create_project" || command.method === "delete_project")) {
      const keyHash = command.key_hash ?? command.read_key_hash;
      if (keyHash === "bad-role") {
        reply(command.id, { project_id: "proj-x", role: "superadmin", leaked: "UNVALIDATED_LEAK_BAD_PROJECT_ROLE" });
      } else {
        reply(command.id, { project_id: 42, role: "read", leaked: "UNVALIDATED_LEAK_BAD_PROJECT_ID" });
      }
    } else if (mode === "oversize-reply") {
      if (command.input?.service === "unterminated") {
        process.stdout.write(
          `{"id":${JSON.stringify(command.id)},"revision":${JSON.stringify(CONTRACT_REVISION)},"is_error":false,"result":{"snapshot_id":"UNVALIDATED_LEAK_OVERSIZE_${"x".repeat(ENGINE_LIMITS.max_frame_bytes + 64)}"}}`
        );
      } else {
        reply(command.id, {
          ...result,
          snapshot_id: "UNVALIDATED_LEAK_OVERSIZE_" + "x".repeat(ENGINE_LIMITS.max_frame_bytes + 64)
        });
      }
    } else if (mode === "slow") {
      // A tool call that takes 15 seconds, longer than the idle time at which a silent stream is cut.
      setTimeout(() => reply(command.id, result), 15_000);
    } else if (mode === "recording") {
      // Every call frame as the host wrote it, one JSON line each; a row with an astral character on request.
      appendFileSync(join(state, "frames"), JSON.stringify({ id: command.id, name: command.name, input: command.input,
        traceparent: command.traceparent, tracestate: command.tracestate }) + "\n");
      reply(command.id, command.input?.service === "emoji-svc"
        ? { ...result, freshness: { ...result.freshness, returned: 1 }, services: [{ service: "x".repeat(94) + "\u{1F600}" + "Error" }] }
        : result);
    } else if (mode === "holding") {
      appendFileSync(join(state, "calls"), command.id + "\n");
      if (released) reply(command.id, result);
      else holding.push(command.id);
    } else if (command.name === "hold") {
      held = command.id;
      writeFileSync(join(state, "held"), "received");
    } else if (command.name === "release") {
      if (held) reply(held, result);
      held = undefined;
      reply(command.id, result);
    } else if (command.name === "malformed") {
      console.log("not-json");
    } else if (command.name === "oversize-line" || command.input?.service === "oversize-reply") {
      process.stdout.write(JSON.stringify({ id: command.id, revision: CONTRACT_REVISION, is_error: false,
        result: { ...result, pad: "x".repeat(1_048_600) } }) + "\n");
    } else if (command.name === "oversize-stream") {
      const chunk = Buffer.alloc(65_536, 0x78);
      for (let i = 0; i < 17; i++) process.stdout.write(chunk);
    } else if (command.name === "chunked") {
      // ~512 KB valid reply with multi-byte UTF-8 ("ü" = 0xC3 0xBC) cut across small pipe writes, followed by a coalesced reply.
      const payload = Buffer.from(JSON.stringify({
        id: command.id, revision: CONTRACT_REVISION, is_error: false,
        result: { ...result, snapshot_id: "grüße-" + "a".repeat(200_000) + "-ü-" + "b".repeat(200_000) }
      }) + "\n", "utf8");
      const split = payload.indexOf(0xc3) + 1;
      const chunks: Buffer[] = [payload.subarray(0, split)];
      for (let offset = split; offset < payload.length; offset += 2048)
        chunks.push(payload.subarray(offset, Math.min(payload.length, offset + 2048)));
      (async () => {
        for (const chunk of chunks) {
          process.stdout.write(chunk);
          await new Promise(resolve => setImmediate(resolve));
        }
      })();
    } else {
      reply(command.id, result);
    }
  });
  input.on("close", () => { if (!resistant) process.exit(0); });
}

if (mode === "paused") {
  const waiting = setInterval(() => {
    if (!existsSync(join(state, "resume"))) return;
    clearInterval(waiting);
    readCommands();
  }, 10);
} else readCommands();
if (resistant) setInterval(() => {}, 1000);
if (mode === "gone") {
  // One line that is not JSON once the file "break" appears: the host must treat its engine as gone.
  const breaking = setInterval(() => {
    if (!existsSync(join(state, "break"))) return;
    clearInterval(breaking);
    console.log("not-json");
  }, 10);
}
if (mode === "holding") {
  const releasing = setInterval(() => {
    if (!existsSync(join(state, "release"))) return;
    clearInterval(releasing);
    released = true;
    for (const id of holding.splice(0)) reply(id, result);
  }, 10);
}
writeFileSync(join(state, "engine.json"), JSON.stringify({ pid: process.pid }));
reply("ready", { pid: process.pid });
