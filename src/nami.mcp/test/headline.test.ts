import { describe, expect, test } from "bun:test";
import { createMcpHandler } from "@modelcontextprotocol/server";
import type { Engine } from "../src/engine.js";
import { createServer } from "../src/server.js";

async function callHeadline(
  tool: string,
  payload: Record<string, unknown>,
  args: Record<string, unknown> = {},
): Promise<string> {
  const fakeEngine = { async call() { return { isError: false, result: payload }; } } as unknown as Engine;
  const handler = createMcpHandler(() => createServer(fakeEngine, undefined));
  const response = await handler.fetch(new Request("http://localhost/mcp", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      Accept: "application/json, text/event-stream",
      "MCP-Protocol-Version": "2025-11-25",
    },
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method: "tools/call", params: { name: tool, arguments: args } }),
  }));
  const body = await response.text();
  await handler.close();
  const dataLine = body.split("\n").find((line) => line.startsWith("data: "));
  const parsed = JSON.parse(dataLine ? dataLine.slice(6) : body) as { result: { content: { type: string; text: string }[] } };
  return parsed.result.content[0]!.text;
}

describe("headline honesty", () => {
  test("windowStatus keeps unobserved_signals and lagging_signals beside not_recorded", async () => {
    const text = await callHeadline("errors_recent", {
      snapshot_id: "snap-1",
      groups: [],
      error_logs_without_exception: 0,
      freshness: {
        watermark: "2027-01-01T11:55:00Z",
        complete: false,
        unobserved_signals: ["logs"],
        lagging_signals: ["traces"],
        not_recorded: [{ since: "2027-01-01T11:10:00Z", until: "2027-01-01T11:15:00Z", reason: "nami was not running" }],
        examined: 10,
        matched: 0,
        returned: 0,
        truncated: false,
      },
    });
    expect(text).toContain("INCOMPLETE: nami was not running during part of this window");
    expect(text).toContain("no logs received yet (nothing arrived)");
    expect(text).toContain("traces behind window; ask again after ingestion catches up");
  });

  test("conventions_check with checked_count 0 does not claim no deprecated names, and names overflow past 5 outdated", async () => {
    const empty = await callHeadline("conventions_check", {
      snapshot_id: "snap-1",
      checked_count: 0,
      names: [],
      specifications: [{ specification: "core", version: "1.46.0", as_of: "2026-12-19", age_days: 13, status: "current", changes_url: "https://example.test/core" }],
      freshness: { watermark: null, complete: false, unobserved_signals: ["traces", "metrics", "logs"], examined: 0, matched: 0, returned: 0, truncated: false },
    });
    expect(empty).toContain("nothing examined in the window");
    expect(empty).not.toContain("no deprecated or removed name in the window");

    const many = await callHeadline("conventions_check", {
      snapshot_id: "snap-2",
      checked_count: 7,
      names: [
        { name: "a.1", status: "deprecated" },
        { name: "a.2", status: "deprecated" },
        { name: "a.3", status: "deprecated" },
        { name: "a.4", status: "deprecated" },
        { name: "a.5", status: "deprecated" },
        { name: "a.6", status: "removed" },
        { name: "a.7", status: "unknown" },
      ],
      specifications: [{ specification: "core", version: "1.46.0", as_of: "2026-12-19", age_days: 13, status: "current", changes_url: "https://example.test/core" }],
      freshness: { watermark: "2027-01-01T12:00:00Z", complete: true, examined: 7, matched: 7, returned: 7, truncated: false },
    });
    expect(many).toContain("(+2 more)");
  });

  test("interfaces_status shows failures_in_a_row on failing items and qualifies paginated states and verdicts", async () => {
    const text = await callHeadline("interfaces_status", {
      snapshot_id: "snap-1",
      kept_since: "2026-12-20T09:00:00Z",
      next_cursor: "page-2",
      interfaces: [
        {
          service: "orders",
          side: "caller",
          operation: "POST",
          attributes: { "server.address": "erp.example.test" },
          state: "failing",
          failing_since: "2026-12-20T09:00:00Z",
          failures_in_a_row: 1,
          recent: { since: "2026-12-20T09:00:00Z", operations: 1, failed: 1 },
          since_change: { verdict: "GONE", before: { since: "2027-01-01T11:00:00Z", operations: 10, failed: 5 }, after: { since: "2027-01-01T11:30:00Z", operations: 20, failed: 0 } },
        },
      ],
      freshness: { watermark: "2027-01-01T12:00:00Z", complete: true, examined: 30, matched: 4, returned: 1, truncated: true },
    }, { changed_at: "2027-01-01T11:30:00Z" });
    expect(text).toContain("1 failure only");
    expect(text).toContain("1 failing on this page");
    expect(text).toContain("since the change 1 GONE on this page");
  });

  test("errors_recent qualifies paginated since_change verdicts as on this page", async () => {
    const text = await callHeadline("errors_recent", {
      snapshot_id: "snap-1",
      next_cursor: "page-2",
      error_logs_without_exception: 0,
      groups: [
        {
          service: "orders",
          error_type: "TimeoutException",
          operation: "POST /pay",
          count: 5,
          since_change: { verdict: "GONE", before: { since: "2027-01-01T11:00:00Z", operations: 10, failed: 5 }, after: { since: "2027-01-01T11:30:00Z", operations: 20, failed: 0 } },
        },
      ],
      freshness: { watermark: "2027-01-01T12:00:00Z", complete: true, examined: 30, matched: 2, returned: 1, truncated: true },
    }, { changed_at: "2027-01-01T11:30:00Z" });
    expect(text).toContain("since the change 1 GONE on this page");
  });

  test("sources_status surfaces silent signals and flags issues on services beyond the first three", async () => {
    const text = await callHeadline("sources_status", {
      snapshot_id: "snap-1",
      services: [
        {
          service: "alpha",
          signals: [
            { signal: "traces", kind: "active", last_seen: "2027-01-01T11:59:00Z", error_records: 0 },
            { signal: "logs", kind: "silent", last_seen: "2027-01-01T06:00:00Z", silent_for: "PT6H" },
          ],
        },
        { service: "beta", signals: [{ signal: "traces", kind: "active", last_seen: "2027-01-01T11:59:00Z", error_records: 0 }] },
        { service: "gamma", signals: [{ signal: "traces", kind: "active", last_seen: "2027-01-01T11:59:00Z", error_records: 0 }] },
        {
          service: "zeta",
          signals: [
            { signal: "traces", kind: "active", last_seen: "2027-01-01T11:59:00Z", error_records: 42 },
            { signal: "logs", kind: "silent", last_seen: "2027-01-01T10:00:00Z", silent_for: "PT2H" },
          ],
          personal_numbers: [{ signal: "logs", place: "log body", kind: "iban", records: 3 }],
        },
      ],
      freshness: { watermark: "2027-01-01T12:00:00Z", complete: true, examined: 4, matched: 4, returned: 4, truncated: false },
    });
    expect(text).toContain("silent: logs");
    expect(text).toContain("zeta");
    expect(text).toContain("42");
    expect(text).toContain("numbers of people replaced: iban in 3 logs");

    const withProjectWideUnobserved = await callHeadline("sources_status", {
      snapshot_id: "snap-2",
      services: [
        {
          service: "checkout",
          signals: [
            { signal: "traces", kind: "silent", silent_for: "PT1H" },
            { signal: "metrics", kind: "silent", silent_for: "PT1H" },
            { signal: "logs", kind: "active", last_seen: "2027-01-01T11:59:00Z", error_records: 1 },
          ],
        },
      ],
      freshness: { watermark: "2027-01-01T12:00:00Z", complete: false, unobserved_signals: ["traces", "metrics"], examined: 1, matched: 1, returned: 1, truncated: false },
    });
    expect(withProjectWideUnobserved).toContain('service="checkout", error_records: logs 1 ');
    expect(withProjectWideUnobserved).not.toContain("silent: traces, metrics");
  });

  test("changes_recent includes from, to, observed_at and warns when examined is 0", async () => {
    const withChange = await callHeadline("changes_recent", {
      snapshot_id: "snap-1",
      changes: [
        { service: "orders", kind: "version", from: "1.0.0", to: "2.0.0", observed_at: "2027-01-01T11:30:00Z" },
      ],
      freshness: { watermark: "2027-01-01T12:00:00Z", complete: true, examined: 2, matched: 1, returned: 1, truncated: false },
    });
    expect(withChange).toContain("from=\"1.0.0\"");
    expect(withChange).toContain("to=\"2.0.0\"");
    expect(withChange).toContain("observed_at=\"2027-01-01T11:30:00Z\"");

    const noneExamined = await callHeadline("changes_recent", {
      snapshot_id: "snap-2",
      changes: [],
      freshness: { watermark: "2027-01-01T12:00:00Z", complete: true, examined: 0, matched: 0, returned: 0, truncated: false },
    });
    expect(noneExamined).toContain("No resource observations recorded in scope, so this says nothing about changes.");
  });
});
