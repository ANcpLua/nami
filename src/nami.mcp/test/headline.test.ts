import { describe, expect, test } from "bun:test";
import { createMcpHandler } from "@modelcontextprotocol/server";
import type { Engine } from "../src/engine.js";
import { createServer } from "../src/server.js";

const fresh = { watermark: "2027-01-01T12:00:00Z", complete: true, examined: 9, matched: 1, returned: 1, truncated: false };

/** The sentence an agent reads before the result, for an answer of the engine. */
async function headlineOf(tool: string, result: Record<string, unknown>): Promise<string> {
  const engine = { call: async () => ({ isError: false, result: { snapshot_id: "snap-1", freshness: fresh, ...result } }) } as unknown as Engine;
  const handler = createMcpHandler(() => createServer(engine, undefined));
  const response = await handler.fetch(new Request("http://localhost/mcp", {
    method: "POST",
    headers: { "Content-Type": "application/json", Accept: "application/json, text/event-stream", "MCP-Protocol-Version": "2025-11-25" },
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method: "tools/call", params: { name: tool, arguments: {} } }),
  }));
  const answer = JSON.parse((await response.text()).split("data: ").at(-1)!) as { result: { content: { text: string }[] } };
  await handler.close();
  return answer.result.content[0]!.text;
}

const active = (signal: string, errors: number) => ({ signal, kind: "active", last_seen: "2027-01-01T11:59:00Z", error_records: errors });
const change = { verdict: "GONE", before: { since: "2027-01-01T11:00:00Z", operations: 10, failed: 5 }, after: { since: "2027-01-01T11:30:00Z", operations: 20, failed: 0 } };

describe("what the headline must not leave out", () => {
  test("a window with a gap may miss signals beside it", async () => {
    const text = await headlineOf("errors_recent", {
      groups: [], error_logs_without_exception: 0,
      freshness: {
        ...fresh, complete: false, matched: 0, returned: 0, unobserved_signals: ["logs"], lagging_signals: ["traces"],
        not_recorded: [{ since: "2027-01-01T11:10:00Z", until: "2027-01-01T11:15:00Z", reason: "nami was not running" }],
      },
    });
    expect(text).toContain("INCOMPLETE: nami was not running");
    expect(text).toContain("; no logs received yet (nothing arrived); traces behind window");
  });

  test("more than five outdated names are counted", async () => {
    const text = await headlineOf("conventions_check", {
      checked_count: 7, names: Array.from({ length: 7 }, (_, index) => ({ name: `old.${index}`, status: "deprecated" })),
      specifications: [{ specification: "core", version: "1.46.0", as_of: "2026-12-19", age_days: 13, status: "current", changes_url: "https://example.test/core" }],
    });
    expect(text).toContain("old.4 deprecated; and 2 more. Judged by");
  });

  test("a page counts its own rows, and one failure is one failure", async () => {
    const text = await headlineOf("interfaces_status", {
      kept_since: "2026-12-20T09:00:00Z", next_cursor: "page-2", freshness: { ...fresh, matched: 4, truncated: true },
      interfaces: [{
        service: "orders", side: "caller", operation: "POST", attributes: { "server.address": "erp.example.test" }, state: "failing",
        failing_since: "2026-12-20T09:00:00Z", failures_in_a_row: 1, since_change: change,
      }],
    });
    expect(text).toContain("1 of 4 interfaces (1 failing on this page); since the change 1 GONE on this page; ");
    expect(text).toContain("\"erp.example.test\" (one failure)");
  });

  test("the last page says nothing of a page", async () => {
    const group = { service: "orders", error_type: "TimeoutException", operation: "POST /pay", count: 5, since_change: change };
    expect(await headlineOf("errors_recent", { groups: [group], error_logs_without_exception: 0 })).toContain("since the change 1 GONE; ");
  });

  test("a service with errors or a signal that stopped is named before three that are well", async () => {
    const text = await headlineOf("sources_status", {
      freshness: { ...fresh, matched: 5, returned: 5 },
      services: [
        ...["alpha", "beta", "gamma"].map((service) => ({ service, signals: [active("traces", 0), { signal: "metrics", kind: "silent", silent_for: "PT1H" }] })),
        { service: "orders", signals: [active("traces", 42)] },
        { service: "zeta", signals: [active("traces", 0), { signal: "logs", kind: "silent", last_seen: "2027-01-01T06:00:00Z", silent_for: "PT6H" }] },
      ],
    });
    expect(text).toContain("service=\"orders\", error_records: traces 42; service=\"zeta\", error_records: traces 0, silent: logs since 2027-01-01T06:00:00Z; service=\"alpha\", error_records: traces 0");
  });

  test("a change says from what to what", async () => {
    const text = await headlineOf("changes_recent", {
      changes: [{ service: "orders", kind: "version", from: "1.0.0", to: "2.0.0", observed_at: "2027-01-01T11:30:00Z" }],
    });
    expect(text).toContain("from=\"1.0.0\", to=\"2.0.0\", observed_at=\"2027-01-01T11:30:00Z\"");
  });

  test("no change among nothing recorded is no news", async () => {
    const text = await headlineOf("changes_recent", { changes: [], freshness: { ...fresh, examined: 0, matched: 0, returned: 0 } });
    expect(text).toContain("so this says nothing about changes.");
  });
});
