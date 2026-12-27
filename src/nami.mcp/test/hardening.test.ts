import { describe, expect, test } from "bun:test";
import { createHash } from "node:crypto";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { createMcpHandler } from "@modelcontextprotocol/server";
import type { Engine } from "../src/engine.js";
import { healthUrl } from "../src/healthcheck.js";
import { Intake } from "../src/hosted/intake.js";
import type { Projects } from "../src/hosted/projects.js";
import { Sample, SAMPLE_NOTE, SLOT } from "../src/hosted/sample.js";
import { createServer } from "../src/server.js";
import { keyDigest, typedKey } from "../src/sign-in/key-check.js";
import { SignIns, type ReadKey } from "../src/sign-in/store.js";

describe("hosted/sample.ts", () => {
  test.each(["corrupt", "NaN", "Infinity", "-Infinity"])(
    "recovers when stored sample note is %s instead of halting generation",
    async (corruptValue) => {
      const sentSignals: string[] = [];
      const server = Bun.serve({
        hostname: "127.0.0.1",
        port: 0,
        async fetch(request) {
          sentSignals.push(new URL(request.url).pathname);
          await request.arrayBuffer();
          return Response.json({});
        },
      });
      try {
        const notes = new Map<string, string>([["sample", corruptValue]]);
        const reports: string[] = [];
        const projects = {
          async byHash() { return { projectId: "p_sample", role: "read", refusal: null, retryAfter: null }; },
          async create() { throw new Error("project already exists"); },
        } as unknown as Projects;
        const sample = new Sample(
          projects,
          `http://127.0.0.1:${server.port}`,
          { recall: (name) => notes.get(name), note: (name, value) => { notes.set(name, value); } },
          "read-key",
          "send-key",
          (msg) => reports.push(msg),
        );
        const now = Date.UTC(2026, 11, 27, 12, 0, 0);
        await sample.goOn(now);

        expect(reports).toEqual([]);
        expect(sentSignals.length).toBeGreaterThan(0);
        const saved = Number(notes.get("sample"));
        expect(Number.isFinite(saved)).toBe(true);
        expect(saved).toBe(Math.floor(now / SLOT) * SLOT);
      } finally {
        await server.stop(true);
      }
    },
  );
});

describe("hosted/intake.ts", () => {
  test("assigns distinct sender buckets to distinct operator keys", async () => {
    const server = Bun.serve({
      hostname: "127.0.0.1",
      port: 0,
      async fetch(request) {
        await request.arrayBuffer();
        return Response.json({});
      },
    });
    const controllers: ReadableStreamDefaultController<Uint8Array>[] = [];
    try {
      const projects = {
        limits: { requestBytes: 4 * 1024 * 1024 },
        async find() { return undefined; },
      } as unknown as Projects;
      const operatorSet = new Set(["op-key-alpha", "op-key-beta"]);
      const intake = new Intake(projects, `http://127.0.0.1:${server.port}`, (k) => operatorSet.has(k));

      // Fill all 8 concurrent slots for op-key-alpha with open streams.
      const pendingAlpha: Promise<Response | undefined>[] = [];
      for (let i = 0; i < 8; i++) {
        const stream = new ReadableStream<Uint8Array>({
          start(controller) { controllers.push(controller); },
        });
        pendingAlpha.push(intake.answer(
          new Request("http://nami.example/v1/logs", {
            method: "POST",
            headers: { "x-otlp-api-key": "op-key-alpha", "content-type": "application/json" },
            body: stream,
          }),
          new URL("http://nami.example/v1/logs"),
        ));
      }

      // 9th concurrent export for op-key-alpha must be refused with 503.
      const ninthAlpha = await intake.answer(
        new Request("http://nami.example/v1/logs", {
          method: "POST",
          headers: { "x-otlp-api-key": "op-key-alpha", "content-type": "application/json" },
          body: "{}",
        }),
        new URL("http://nami.example/v1/logs"),
      );
      expect(ninthAlpha?.status).toBe(503);

      // op-key-beta must have its own sender bucket and succeed immediately with 200.
      const betaAnswer = await intake.answer(
        new Request("http://nami.example/v1/logs", {
          method: "POST",
          headers: { "x-otlp-api-key": "op-key-beta", "content-type": "application/json" },
          body: "{}",
        }),
        new URL("http://nami.example/v1/logs"),
      );
      expect(betaAnswer?.status).toBe(200);

      for (const controller of controllers) controller.close();
      const alphaAnswers = await Promise.all(pendingAlpha);
      for (const answer of alphaAnswers) expect(answer?.status).toBe(200);
    } finally {
      for (const controller of controllers) { try { controller.close(); } catch { /* closed */ } }
      await server.stop(true);
    }
  });

  test("forwards x-nami-project header to the engine when present and omits it when absent", async () => {
    const seenProjects: (string | null)[] = [];
    const server = Bun.serve({
      hostname: "127.0.0.1",
      port: 0,
      async fetch(request) {
        seenProjects.push(request.headers.get("x-nami-project"));
        await request.arrayBuffer();
        return Response.json({});
      },
    });
    try {
      const projects = {
        limits: { requestBytes: 4 * 1024 * 1024 },
        async find() { return { projectId: "p_beta", role: "ingest", refusal: null, retryAfter: null }; },
      } as unknown as Projects;
      const intake = new Intake(projects, `http://127.0.0.1:${server.port}`, () => false);

      const withHeader = await intake.answer(
        new Request("http://nami.example/v1/logs", {
          method: "POST",
          headers: { "x-otlp-api-key": "send-beta", "x-nami-project": "operator", "content-type": "application/json" },
          body: "{}",
        }),
        new URL("http://nami.example/v1/logs"),
      );
      expect(withHeader?.status).toBe(200);

      const withoutHeader = await intake.answer(
        new Request("http://nami.example/v1/logs", {
          method: "POST",
          headers: { "x-otlp-api-key": "send-beta", "content-type": "application/json" },
          body: "{}",
        }),
        new URL("http://nami.example/v1/logs"),
      );
      expect(withoutHeader?.status).toBe(200);
      expect(seenProjects).toEqual(["operator", null]);
    } finally {
      await server.stop(true);
    }
  });
});

describe("server.ts", () => {
  test("preserves TypeSpec contract that sample note comes on top of max_bytes while enforcing engine payload budget", async () => {
    // contracts/common/telemetry-query.tsp:115 — "sample" comes on top of max_bytes.
    const pad = "a".repeat(730);
    const enginePayload = {
      snapshot_id: "snap-1",
      services: [{ service: pad, signals: [] }],
      freshness: { watermark: null, complete: true, examined: 1, matched: 1, returned: 1, truncated: false },
    };
    const rawBytes = Buffer.byteLength(JSON.stringify(enginePayload));
    const wrappedBytes = Buffer.byteLength(JSON.stringify({ sample: SAMPLE_NOTE, ...enginePayload }));
    expect(rawBytes).toBeLessThanOrEqual(1024);
    expect(wrappedBytes).toBeGreaterThan(1024);

    let currentPayload = enginePayload;
    const fakeEngine = {
      async call() { return { isError: false, result: currentPayload }; },
    } as unknown as Engine;

    const invoke = async (credential: Parameters<typeof createServer>[1], maxBytes: number) => {
      const handler = createMcpHandler(() => createServer(fakeEngine, credential));
      try {
        const response = await handler.fetch(new Request("http://localhost/mcp", {
          method: "POST",
          headers: {
            "Content-Type": "application/json",
            Accept: "application/json, text/event-stream",
            "MCP-Protocol-Version": "2025-11-25",
          },
          body: JSON.stringify({
            jsonrpc: "2.0",
            id: 1,
            method: "tools/call",
            params: { name: "sources_status", arguments: { max_bytes: maxBytes } },
          }),
        }));
        const body = await response.text();
        const dataLine = body.split("\n").find((line) => line.startsWith("data: "));
        return JSON.parse(dataLine ? dataLine.slice(6) : body).result as {
          isError?: boolean;
          content: { type: string; text: string }[];
        };
      } finally {
        await handler.close();
      }
    };

    // Sample wrapper comes on top of max_bytes, so an engine payload within 1024 bytes still succeeds.
    const sampleWithinEngineBudget = await invoke({ signedIn: "ab".repeat(32), sample: SAMPLE_NOTE }, 1024);
    expect(sampleWithinEngineBudget.isError).toBe(false);
    const okPayload = JSON.parse(sampleWithinEngineBudget.content[1]!.text) as { sample: string };
    expect(okPayload.sample).toBe(SAMPLE_NOTE);

    // When the engine payload itself exceeds max_bytes, server.ts refuses with response_too_large and preserves sample.
    currentPayload = { ...enginePayload, services: [{ service: "a".repeat(1200), signals: [] }] };
    const oversized = await invoke({ signedIn: "ab".repeat(32), sample: SAMPLE_NOTE }, 1024);
    expect(oversized.isError).toBe(true);
    const refusalPayload = JSON.parse(oversized.content[1]!.text) as { code: string; sample: string };
    expect(refusalPayload.code).toBe("response_too_large");
    expect(refusalPayload.sample).toBe(SAMPLE_NOTE);
  });
});

describe("healthcheck.ts", () => {
  test.each([
    ["[::1]", "5100", "http://[::1]:5100/health"],
    ["[2001:db8::1]", "5100", "http://[2001:db8::1]:5100/health"],
    ["[::]", "5100", "http://[::1]:5100/health"],
    ["::1", "5100", "http://[::1]:5100/health"],
    ["2001:db8::1", "5100", "http://[2001:db8::1]:5100/health"],
    ["::", "5100", "http://[::1]:5100/health"],
    ["0.0.0.0", "5100", "http://127.0.0.1:5100/health"],
    ["127.0.0.1", "5100", "http://127.0.0.1:5100/health"],
  ])("formats bind address %s without double-bracketing IPv6", (bind, port, expected) => {
    expect(healthUrl({ NAMI_BIND_ADDRESS: bind, NAMI_PORT: port })).toBe(expected);
  });
});

describe("sign-in/store.ts", () => {
  test("verifies code, access, and refresh tokens via static patterns and rejects cross-kind tokens", () => {
    const dir = mkdtempSync(join(tmpdir(), "nami-store-test-"));
    try {
      const key: ReadKey = { project: "alpha", key: "fake-alpha-read-key-0123456789abcdef", digest: keyDigest("fake-alpha-read-key-0123456789abcdef") };
      const now = Date.UTC(2026, 11, 27);
      const store = new SignIns(join(dir, "sign-in.db"), "https://nami.example/mcp", [key], () => {}, () => now);
      const verifier = "v".repeat(43);
      const challenge = createHash("sha256").update(verifier).digest("base64url");

      const code = store.start({ key, client: "c1", redirectUri: "http://localhost/cb", challenge });
      expect(code.startsWith("nami_code_")).toBe(true);
      // Presenting a code token where an access or refresh token is expected must fail.
      expect(store.access(code)).toBeUndefined();
      expect(store.refresh(code, "c1")).toBeUndefined();

      const tokens = store.exchange(code, "c1", "http://localhost/cb", verifier);
      expect(tokens).toBeDefined();
      expect(tokens!.access_token.startsWith("nami_access_")).toBe(true);
      expect(tokens!.refresh_token.startsWith("nami_refresh_")).toBe(true);
      expect(store.access(tokens!.access_token)?.key.project).toBe("alpha");
      // Cross-kind rejection: refresh token is not an access token, access token is not a refresh token.
      expect(store.access(tokens!.refresh_token)).toBeUndefined();
      expect(store.refresh(tokens!.access_token, "c1")).toBeUndefined();

      const refreshed = store.refresh(tokens!.refresh_token, "c1");
      expect(refreshed).toBeDefined();
      expect(store.access(refreshed!.access_token)?.key.project).toBe("alpha");

      store.end(refreshed!.access_token);
      expect(store.access(refreshed!.access_token)).toBeUndefined();
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});

describe("sign-in/key-check.ts", () => {
  test("matches pre-hashed and cached keys across differing key lengths using fixed-length digests", () => {
    const shortKey = "short-key-0123456789abcdef012345";
    const longKey = "much-longer-key-0123456789abcdef0123456789abcdef0123456789abcdef";
    const prehashed: readonly (ReadKey & { readonly read: boolean })[] = [
      { project: "p1", key: shortKey, digest: keyDigest(shortKey), read: true },
      { project: "p2", key: longKey, digest: keyDigest(longKey), read: true },
    ];

    expect(typedKey(prehashed, shortKey)?.project).toBe("p1");
    expect(typedKey(prehashed, longKey)?.project).toBe("p2");
    expect(typedKey(prehashed, "")).toBeUndefined();
    expect(typedKey(prehashed, "x")).toBeUndefined();
    expect(typedKey(prehashed, shortKey + "x")).toBeUndefined();
    expect(typedKey(prehashed, "y".repeat(200))).toBeUndefined();

    // Plain ReadKey objects without pre-computed digest still match and work across repeated lookups.
    const plain: readonly ReadKey[] = [{ project: "p3", key: shortKey }];
    expect(typedKey(plain, shortKey)?.project).toBe("p3");
    expect(typedKey(plain, shortKey)?.project).toBe("p3");
    expect(typedKey(plain, longKey)).toBeUndefined();
    expect(typedKey([], shortKey)).toBeUndefined();
  });
});
