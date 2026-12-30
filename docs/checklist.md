# Nami implementation checklist

The approved scope is defined by [the PRD](prd/nami.md) and its
[request/response review](prd/nami-request-response-review.md); current user decisions take
precedence. Nami owns its Collector. TypeScript/Bun MCP, the C# NativeAOT engine, TypeSpec
contracts, compile-time application instrumentation and explicit observation lifetime remain
the agreed architecture and product scope.

The [I1–I18 / D1–D6 evidence matrix](integration/requirement-evidence.md) records actual source
owners, existing tests and remaining proof for every requirement. A checked item below means
only its stated scope is implemented and evidenced; it does not complete a broader I/D row.

## Current implementation versus target

The two-process MCP/engine stack, own OTLP Collector, DuckDB persistence and eleven read-only tools
exist. TypeSpec generates application structures, structural mappings, configuration metadata,
wire schemas and C#/TypeScript consumers. TypeSpec-generated C# rows feed the existing Roslyn
generator for DuckDB DDL, binders, readers and persistence metadata. Identity algorithms, query
and retention logic, transactions and transport execution still have authored implementations.

Nami's own tool operations emit telemetry. A product generator that instruments supported
applications and a project-bound observation lifetime manager are still open. Test capture
helpers and generated fixture projects do not implement those product features.

The test counts the gate must see are in [`eng/test-baseline.json`](../eng/test-baseline.json)
and, as the floors the test runner enforces, in [`eng/test-suites.json`](../eng/test-suites.json);
the two must agree. The baseline's `measured` block records the last gate measured in full.

## 1. Product and architecture documentation

- [x] Document agent-operated debugging with eleven read-only tools and no analysis dashboard.
- [x] Keep the own Collector, TypeScript MCP, native engine and TypeSpec/Weaver ownership explicit.
- [x] Retain all I1–I18 and D1–D6, including their limits and separate self/application scopes.
- [x] Map each requirement to actual implementation, existing evidence and remaining work;
      do not require an existing test to have the illustrative PRD method name.
- [x] Distinguish snapshot completeness, producer capture, export acceptance and loss-free delivery.

## 2. Contract generation — `contracts/`, `internal/nami.contracts/`

- [x] Generate the eleven tool input/result associations, shared values, errors, field selections,
      TypeScript code/JSON forms and C# forms from TypeSpec.
- [x] Generate ingestion values/provenance, stored JSON, DuckDB row structures, structural mappings,
      options/defaults/environment names and their actual consumer outputs.
- [x] Model private `call`, `health`, `cancel`, responses and limits; distinguish raw input from
      validated tool calls. Snapshot identifiers exist; observation lifetimes remain I11/I12 work.
- [x] Generate a shared wire-schema revision, excluding documentation and internal-only schema
      additions from that hash. Both peers check it; adversarial mismatch proof remains D2 work.
- [x] Exercise encoded names, absent/null/value, exact Int64 bounds, nullable arrays/maps and
      invalid representations in generated C# and TypeScript codecs (I8 evidence).
- [x] Exercise current C# union defaults/unknown tags, compiler exhaustiveness and actual NativeAOT
      writers; keep simple storage writers free of the global named-float policy (I9 evidence).
- [ ] Complete shared, manifest-driven C#/TypeScript fixtures for the entire promised I8/I9 scope.
- [x] Regenerate through `./eng/build.sh Contracts`; verify deterministic outputs, schemas and
      source-generated JSON metadata through the contract gate.

The [consumer manifest](../contracts/generated/model-manifest.json) lists the generated models and who uses
them. Its count is no claim of full instrumentation coverage.

## 3. TypeScript MCP and engine — `src/nami.mcp/`, `src/nami/`

- [x] Use the official v2 SDK, generated schemas, bounded results and eleven read-only tools;
      C# owns ingestion, storage and analysis.
- [x] Exercise HTTP/stdio tool discovery, structured result parity, real OTLP/DuckDB and snapshot
      replay/restart against the published native engine and TypeScript adapter.
- [x] Implement private JSONL revision checks, frame/pending limits, correlation, cancellation,
      backpressure and process supervision; keep stdout/private frames/diagnostics separate.
- [ ] Complete remaining published-stack incompatible-peer, oversize-reply, slow-peer, exact
      `collector_contract_mismatch` pipe error-code, and sustained multi-transport load proofs
      (D2–D4; fixture-engine, published-engine, in-process, and Streamable-HTTP proofs for
      revision/schema mismatches, oversize engine replies, exact frame boundaries, distinguishable
      concurrent IDs, slow/stalled stdout, end-to-end cancellation, and mid-execution engine SIGKILL
      landed in `d3dbcb23`).
- [x] Exercise credential roles, cross-project reads, valid/missing/malformed trace parents, and
      concurrent multi-project reads, reconnects, tampered snapshot/cursor/`session_id`/`trace_id`
      state IDs, and concurrent `sources_status` `traceparent`/parent-span isolation (`d3dbcb23`, D5).
- [ ] Complete observation-identifier isolation (D5, depends on I11) and nested/concurrent
      product-operation error/cancellation and before/after `Activity.Current` ambient-context proofs
      before application wrappers (I6).
- [x] Build MCP as a `.esproj` member of `nami.slnx`; compile `nami-mcp` with
      `bun build src/cli.ts --compile --aot --trim --outfile dist/nami-mcp` and copy it beside the
      native engine (`artifacts/publish/nami-mcp` and `/app/nami-mcp`). The Dockerfile uses
      `oven/bun:1.5.0` only in the `mcp` build stage; the runtime stage
      (`mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled`) no longer includes Bun.
- [x] Verify the distributable in a clean environment without installed .NET, including its
      native libraries (D6): the container workflow on linux/amd64 and linux/arm64 (initially batch
      m8a; post-`a650d409` `11.0.1-resolute-chiseled` + AOT `/app/nami-mcp` image green in runs
      `51800785160` on `d3dbcb23` and `51846832592` on `e1a3e070`, 2026-12-25).
- [x] Verify channel separation: diagnostic output corrupts neither MCP stdout nor private
      frames (D6): `ChannelSeparationTests` over stdio, with the private frames recorded on both
      sides of the engine.

`src/nami.mcp/nami.mcp.esproj` integrates the existing Bun/package.json build into `nami.slnx`.
The JavaScript SDK is pinned and npm install is disabled. CLI build verification does not by itself
prove Rider's live indexing state.

## 4. Application instrumentation and observation lifetime

- [ ] Resolve markers to pinned semantic contracts and a complete executable target manifest
      with explicit exclusions; enforce requested Stable-only selection (I1–I3).
- [ ] Generate supported call-site wrappers preserving evaluation, exact-once execution,
      return values, exceptions, cancellation and true async/enumeration completion (I4/I5).
- [ ] Prove declared signal shapes and nested/concurrent context across the application scope
      (I6/I7). Existing SDK/receiver fixtures and own-tool spans are narrower evidence.
- [ ] Exercise a genuinely generated application operation through the published stack (I10/I16).
- [ ] Implement explicit authorized project-bound observation identity, XML-configured absolute
      and inactivity deadlines, renewal and idempotent end, including beyond 15 minutes (I11/I12).
- [ ] Measure monotonic durations and acceptance-to-query visibility under declared load (I13).
      The existing last-seen timestamp test is not a one-second end-to-end latency proof.
- [ ] Prove complete promised recording including unsampled parents, metric aggregates and
      dimensions, retry/rejection/drop accounting, finite self-observation and accountable
      shutdown drain (I14/I15/I17/I18).

Snapshots, retention, capture-fixture lifetimes and request timeouts do not substitute for an
observation lifetime. The eleven read-only tools gain no hidden start/stop/write operations.

## 5. Agent distribution — Claude connector

nami reaches Claude as a remote connector; an OpenAI plugin is not part of nami. The items follow
the order of work in [decision 0001](decisions/0001-remote-connector-and-who-pays.md).

- [x] Sign-in on `/mcp` by nami's own authorization server, with project-bound access
      ([decision 0002](decisions/0002-sign-in-is-built-into-nami.md), [specs/sign-in.md](specs/sign-in.md)):
      built on 2026-12-22, off by default (`NAMI_SIGN_IN=on`), proved end to end against the published native
      binary and signed in to from Claude Code 2.1.354 on loopback. Claude on the web and in the desktop app is the
      next item: both need a public HTTPS address.
- [ ] Alexander's private custom connector at a public HTTPS address, signed in from Claude on
      the web, in the desktop app and in Claude Code.
- [ ] The template for copies that other people run, with nothing of Alexander's in it.
- [x] The hosted mode: a stranger creates a project of their own, with limits the engine holds
      ([decision 0006](decisions/0006-a-hosted-project-is-its-two-keys.md), [specs/hosted.md](specs/hosted.md)); built and
      tested on 2026-12-22, off by default.
- [x] The pages of the hosted copy (start, privacy, support, icon), a sample project that needs no key, and the texts for the
      directory's form ([directory-submission.md](directory-submission.md#9-the-texts-for-the-connector-form)); 2026-12-22.
- [ ] The hosted copy at its public address, with Alexander's word on the privacy page and a contact, and its directory listing.
- [ ] A skills-only plugin bundle that points at the same server and is submitted with the
      listing: skills and metadata for agents to build, run, inspect and query the stack within
      their authorized scope. Since 2026-12-21 the server itself serves the investigation playbook
      `nami-debug` as an MCP skill to clients that read MCP skills; which Claude clients do is
      measured only for Claude Code ([agent-tools.md](specs/agent-tools.md), "Playbook / skills"
      and "Unverified assumptions and open limits", item 5).
- [x] Titles, descriptions, result sizes and errors of the tools as the directory asks, run through MCP Inspector
      ([directory-submission.md](directory-submission.md), 2026-12-22).
- [ ] Prove eleven-tool schemas, errors, freshness, bounds and annotations from those Claude
      clients (D1). Local MCP fixtures are existing evidence, not hosted acceptance.
- [ ] Record unavailable credentials, deployment and host review as remaining external proof.

## 6. Verification and handover

- [x] Fail the gate on every warning or error of the build and of Rider's inspections (`ref warnings`).
- [x] Maintain Unit/Integration/EndToEnd evidence for existing contracts, registry, storage,
      compiler, clock, transport and published-stack behavior; see [testing.md](testing.md).
- [x] Provide isolated fixture/capture/process ownership, observed readiness, deadline-bound
      evidence waits and teardown; verify the helpers themselves independently of product lifetimes.
- [x] Reject empty selections and ignored MTP exit codes; retain failure and missing-evidence
      policy checks. A test name, serialization or flush success alone is not requirement completion.
- [x] Record the gate's test counts in [`eng/test-baseline.json`](../eng/test-baseline.json) and keep
      its diagnostics visible.
- [ ] Close the remaining I/D matrix gaps with behavior-specific evidence and rerun the affected
      checks and complete code gate before claiming the corresponding product work complete.

## Repository conventions

- Work in this repository; no other checkout is a dependency.
- Keep the pinned .NET 11 toolchain, MSTest 4.5.3 and native MTP. `Nami.Tests` is shared support;
  `Nami.UnitTests`, `Nami.IntegrationTests` and `Nami.EndToEndTests` are executable suites.
- No custom test `Main`, VSTest fallback or ignored MTP exit code. Reject empty/skipped runs.
- Use the repository build and test entry points and preserve their exit codes. Do not
  edit sources during verification or reuse changed source fingerprints as passing evidence.
- Do not overlap full IDE analysis and the full gate. Earlier workstream plans do not instruct parallel agent work.
- TypeSpec owns configuration structures/defaults/environment metadata. Generated constants live in
  `src/nami.collector.ingestion/Generated/CollectorConfigurationKeys.g.cs`; authored partial
  option types retain semantic validation. Change the TypeSpec definition/emitter and regenerate.
- Weaver owns the semantic vocabulary, its stability and successors; it decides nothing about what is stored. Regenerate it with `registry/generate.sh`.
- What Claude Code sends is pinned by the scrubbed capture in
  [`tests/Nami.IntegrationTests/Fixtures/ClaudeCodeOtlp`](../tests/Nami.IntegrationTests/Fixtures/ClaudeCodeOtlp/README.md)
  and described in the [telemetry reference](telemetry/claude-code-anthropic-reference.md). When a Claude Code
  release changes its telemetry, record the capture again first, as its README says under "Re-recording"; ingest,
  storage and tools change only after the capture shows what is sent.
- Keep permanent decisions in [decisions](decisions/README.md) and current evidence in the
  [requirement matrix](integration/requirement-evidence.md).
- Work on a branch; `check.yml` runs on pull requests, pushes to `main`, and manual dispatches
  (parallelizing the gate's steps for code changes and enforcing
  [Decision 0004](decisions/0004-nami-serves-claude-only.md) even when code jobs are skipped).
  `main` moves only by a merge after green required checks (`check` and `proofs`). Preserve unrelated
  changes.
