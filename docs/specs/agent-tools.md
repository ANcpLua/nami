# Agent tools

Status: Confirmed by Alexander on 2026-12-16 (all 7 forks: `1A`–`7A`); Slice 1 (`instrumentation_status`, [`skills/nami-debug/SKILL.md`](../../skills/nami-debug/SKILL.md), and compact MCP `instructions`) shipped in PR #56 (`fcec15c`, 2026-12-17). Fork 4, Option B (the build's `NAMI001`, `NAMI002` and `NAMI005` over OTLP, `coverage.build_diagnostics`) was ordered by Alexander on 2026-12-21, covers the projects an application references since 2026-12-22, and is described in [Build-time diagnostics over OTLP (Fork 4 B)](#build-time-diagnostics-over-otlp-fork-4-b).

Audience: Alexander and the agent implementing [docs/next.md](../next.md) step 1 ("Instrumentation an agent can ask for") under the confirmed decisions in [Product forks for Alexander's confirmation](#product-forks-for-alexanders-confirmation). Unless noted otherwise, every repository, schema, and library claim below was verified on 2026-12-16 against commit `671c929` of `ANcpLua/nami`.

## What an agent wrote about Datadog's tools

An agent on claude.ai that used Datadog's MCP server wrote these three texts, in answer to Alexander (so Alexander on 2026-12-22). Alexander pasted them in the nami session on 2026-12-16 20:27 Europe/Vienna (`2026-12-16T19:27:36Z`) without a word of their own. The answer carries no date. Datadog's documentation, read on 2026-12-22, says otherwise than the second text on the point that matters here: its [`execute_code`](https://docs.datadoghq.com/mcp_server/tools/) runs a script the agent writes, in which "a `dd.*` namespace" reaches logs, metrics, traces, monitors and more, so that one tool uses many small ones, and it is in the default `core` toolset. The toolsets the first text describes exist as well: more than 40, chosen with `?toolsets=` in the address, only `core` on by default ([setup](https://docs.datadoghq.com/bits_ai/mcp_server/setup/)).

Until 2026-12-22 this section was called "Alexander's quotes", and the principles below used the texts to retire Alexander's own idea of a tool with small tools nested in it. That was wrong twice: the words are the agent's, and no message Alexander typed retires the idea (searched on 2026-12-22 in the Claude Code and Antigravity transcripts kept on Alexander's Mac; web chats are not among them). It is open, see [docs/next.md](../next.md), step 1.

Text 1:

> What makes it work well for Claude? Claude doesn't love it, but it is built the way an LLM needs tools built, and that's rarer than it sounds. Most "wrap our REST API in MCP" servers are terrible for a model: hundreds of endpoints with near-identical names, and every call returns a wall of JSON that eats the context window. Datadog's design choices counter exactly those failure modes. The tools are grouped into toolsets you switch on per task (in Claude Code you run /ddtoolsets to enable or disable groups of product-specific tools, like apm or llmobs), so the model sees a small, relevant menu instead of the whole catalog. The tools let the model query and filter rather than dump, so it asks for the ten error logs it needs instead of receiving ten thousand lines. Everything in Datadog shares one tag vocabulary (service, env, version), so a service name pulled from a monitor is the same string that works in a log search or a trace query, which lets the model pivot between signals without translation. And the Claude Code plugin bundles skills, which are written instructions telling Claude how to run an investigation with those tools, not just what the tools are. That last part is underrated: a model with good tools and no playbook still flails.

Text 2:

> The Swiss army knife thing: close, but the blades don't use each other. It's one server exposing many small, single-purpose tools (search logs, get monitor, query metric, get trace). The orchestration happens in Claude: it decides the sequence, calls one tool, reads the result, decides the next one. The one real "tool that uses tools" element is MCP Apps, where a tool result carries a rendered UI card instead of plain text, and you can then ask follow-ups about what the card shows.

Text 3:

> Fusing them gives you a service whose SLO is "ingest 2M spans/s" and "answer a log search in 300ms" at the same time, with one auth model for two threat surfaces. Datadog separates these; so does every serious backend. The MCP server is a thin adapter over the query engine, nothing more.

## Baseline as of 2026-12-16

Conclusion: nami already ships nine narrow, read-only MCP tools over a thin TypeScript/Bun adapter and a NativeAOT DuckDB query engine, and DuckDB already persists `scope_name`, `scope_version`, `scope_schema_url`, `scope_attributes_json`, `service_name`, and `resource_json` across traces, logs, and metrics. What is missing is a read-only blade that shows *which* libraries and instrumentation scopes reported for a service, *which* signals stayed silent, and *where* telemetry stops short of build-time diagnostics.

### Existing nine MCP tools

Verified on 2026-12-16 from [`contracts/emit-config.tsp`](../../contracts/emit-config.tsp) (`@@tool` registrations), [`src/nami.mcp/src/contracts/generated/manifest.ts`](../../src/nami.mcp/src/contracts/generated/manifest.ts), [`contracts/models/tools.tsp`](../../contracts/models/tools.tsp), [`contracts/models/sessions.tsp`](../../contracts/models/sessions.tsp), and [`src/nami/Tools/ToolDispatcher.cs`](../../src/nami/Tools/ToolDispatcher.cs):

| Tool wire name | Question answered | Extra inputs beyond `ToolReadInput` | Signals read | Pagination mode (`ToolPaginator`) |
| --- | --- | --- | --- | --- |
| `changes_recent` | Which deploy-like resource attributes changed (`vcs.ref.head.revision`, `service.version`, `deployment.environment.name`, `cicd.*`)? | None | `traces`, `metrics`, `logs` (via `resource_observations_at`) | List (`changes`) |
| `conventions_check` | Are named OTel attributes/metrics/spans/events current, deprecated, removed, or unknown — or which outdated names did services send — and how old is the pinned spec? | `names?` (1–64) | `traces`, `metrics`, `logs` | List (`names`) + `specifications` context |
| `errors_recent` | Which exceptions (since 2026-12-23 also those in ordinary log records, [what counts](#what-counts-as-an-error)) and error-status spans occurred, grouped by `(service, error_type, operation)` (`service` added 2026-12-22)? | None | `traces`, `logs` | List (`groups`) |
| `logs_search` | Which log records hold a literal case-sensitive substring in their body or, since 2026-12-23, in their exception? | `query?` (1–4096 chars, required until 2026-12-23), `min_severity?` | `logs` | List (`records`) |
| `sessions_get` | What happened in one Claude Code or OTel GenAI session (metrics, `telemetry_source`, `unobserved_fields`, tool calls with their Bash commands, commits, and [what test runs say about them](#test-claims))? | `session_id` (required; overrides optional `ToolReadInput.session_id`) | `logs`, `traces` | Single (`session`), pages `tool_calls`, since 2026-12-22 `commits`, `test_claims` and `tool_calls` |
| `sessions_search` | Which Claude Code (`claude_code_logs`), OTel GenAI (`genai_spans`), or bare `session.id` (`bare_logs`) sessions were active in the window, with `telemetry_source` and `unobserved_fields`? | `agent_name?` | `logs`, `traces` | List (`sessions`) |
| `sources_status` | Which services sent telemetry, is each signal (`traces`, `metrics`, `logs`) `active` or `silent`, and, since 2026-12-23, how many records of an active signal tell of an error? | None | `traces`, `metrics`, `logs` | List (`services`) |
| `traces_get` | What are the root span, duration, services, error flag, and spans of one trace? | `trace_id` (required, 32 lowercase hex) | `traces` | Single (`trace`), pages `spans` |
| `traces_slowest` | Which traces had the longest duration in the window? | `operation?`, `limit?` (1–100, default 10) | `traces` | List (`traces`) |

All nine baseline tools (following `<plural_noun>_<verb_or_qualifier>` snake_case naming; joined on 2026-12-17 by `instrumentation_status` as the 10th tool) carry `readOnlyHint: true`, `idempotentHint: true`, `destructiveHint: false`, and `openWorldHint: false` in [`src/nami.mcp/src/server.ts`](../../src/nami.mcp/src/server.ts) (PRD invariant T10 in [`docs/prd/nami.md`](../prd/nami.md)), and run on `@modelcontextprotocol/server` `2.6.0` (2026-12-17, PR #76) / Bun `1.5.0` (AOT-compiled `nami-mcp`; `mise.toml` PR #92 `c0c9722` on 2026-12-19, `src/nami/Dockerfile` PR #94 `8ad6abb` on 2026-12-18, `@types/bun` `1.5.0` in `src/nami.mcp/package.json` PR #98 `9071ddd` on 2026-12-19; `2.5.0` / `1.4.5` at `671c929`) over a `.NET 11.0.1` NativeAOT engine (`Version.props`) backed by `DuckDB.NET.Data.Full` `2.0.1` (`Directory.Packages.props`).

#### Test claims

What `sessions_get` says about the commits of a Claude Code session, since 2026-12-22 ([`SessionClaimCheck.cs`](../../src/nami/Tools/SessionClaimCheck.cs)). Until then every commit had a claim, and it was `unverified` unless nami's own `./eng/test.sh` or `./eng/build.sh Check` or `Publish` ran after it: in every other project an accusation nami had no evidence for.

- **A commit has a claim only when nami recognized a test run for it.** `status` is how the last such run ended, `passed` or `failed`, and `evidence` lists the runs. The commits without one are counted in one sentence, `test_claims_note`, which says that this is no finding about them and comes with `test_claims` also when `fields` names only that. `evidence` holds the last ten runs at most. They replace the statuses `verified`, `contradicted` and `unverified`.
- **What counts as a test run:** one of these commands, alone in a Bash call in the foreground, because then the success Claude Code reports is the command's exit status: `dotnet test`, `cargo test`, `npm test`, `npm run test`, `bun test`, `bun run test`, `pytest`, `python -m pytest` and `python -m unittest` (both also with `python3`), `go test ./...`, and nami's own `./eng/test.sh` and `./eng/build.sh Check`. The options that leave every test in are in `IsTestCommand`. A pipe, `&&`, a redirection, a filter or a path makes it a command like any other: `dotnet test | tail` reports the status of `tail`, and `dotnet test tests/Orders.Tests` runs one project. `heavy`, a wrapper on Alexander's Mac that waits for a free slot, may stand before any of them; when it fails, perhaps no slot came, so how that run ended is unknown.
- **A run has to end in time.** When the time of a command is up, Claude Code moves it to the background and reports success, whatever becomes of it: `sleep 9; exit 1` with a timeout of 3,000 ms arrived as `success` `"true"` with `duration_ms` `"3106"` (Claude Code `2.1.354`, 2026-12-22). So a run counts only when it took less than the `timeout` of its call, or two minutes without one, ten at most, and three minutes for a subagent ([tools reference](https://code.claude.com/docs/en/tools-reference), read 2026-12-22). After a run whose end is unknown, whichever agent made it, an earlier one no longer counts either.
- **Which commit a run belongs to:** the one made from the same working files. Run and commit are by the same agent, and between them the session made no call that could have changed files, whichever of the two came first. Of several commits without such a call in between, the last one has the runs and the others are counted in `test_claims_note`. nami knows a few calls that leave the files alone (reading tools, the task list, starting an agent, whose own calls are listed, and commands such as `cat`, `git add`, `git commit`, `git push` or `git checkout -b`); every other call counts as a change, also when it only overlapped the run or the commit, and so does a `git commit` that recorded no commit, because a hook may have rewritten the files. Agents test and then commit, so the rule until 2026-12-22, only runs after the commit, would have left out most runs and given a commit the run of the next change.
- **What it does not know:** Claude Code sends no exit code, no directory and no state of the files with a tool call ([monitoring page](https://code.claude.com/docs/en/monitoring-usage), read 2026-12-22). So `failed` may be a command that found no tests or could not start, and `passed` may be a script that tests nothing, tests in another directory, or tests that saw a file the commit left out. What a hook, an editor, another session or a command in the background changed goes unseen, and so does a run that somebody moved to the background by hand or that a shorter `BASH_DEFAULT_TIMEOUT_MS` moved there. The claim names the command, so the reader can judge.
- **Gone with it:** runs of other sessions as evidence. nami matched them by a revision on the run, and Claude Code sends one only with the commit itself, so none was ever found.

#### What counts as an error

What `errors_recent` counts, since 2026-12-23 ([`RecordedErrors.cs`](../../src/nami/Tools/RecordedErrors.cs)). Until then a log record counted only when its event name was `exception`. Loggers don't name it so: .NET's `LogError(exception, …)` and Python's `logging.exception(…)` put the exception into the attributes of a record that has no event name or one of the logger's own. In a rehearsal on 2026-12-22 a shop caught an exception for 8 of 300 orders, logged it and answered 200 OK, and five of five answers of Claude found no error.

- **An error is an exception the program recorded**, as an exception event on a span or in a log record, or a span with status error that recorded none; such a span counts at its start, or at its end when it began before the window. A log record carries an exception when it has an `exception.type` or `exception.message` that is not empty, or when its event name is `exception`. OpenTelemetry is moving exceptions from spans into logs: version 1.46.0 calls the page on [exceptions on spans](https://github.com/open-telemetry/semantic-conventions/blob/v1.46.0/docs/exceptions/exceptions-spans.md) deprecated, and the one on [exceptions in logs](https://github.com/open-telemetry/semantic-conventions/blob/v1.46.0/docs/exceptions/exceptions-logs.md) recommends event names such as `http.client.request.exception` (both read 2026-12-23).
- **A caught exception counts.** nami cannot see whether the program made up for it, and the lost orders were caught exceptions. What nami can see is what the program called it: a group has the highest `severity` of its log records, so a warning reads as one. An exception logged at DEBUG or TRACE does not count, because the conventions keep DEBUG for "exceptions that don't indicate an actual issue".
- **On one span of one service, the same class and message is one error**, however many places wrote it down: the span, the logger that caught it, the web server's logger after it was thrown on. The class is compared without its namespace, because the .NET and the Python SDK (1.22.0 and 1.46.2) name one exception `StockMissingException` in the log and `Shop.StockMissingException` on the span. A place that wrote it down several times saw it several times: three parcels that fail alike in one request are three records of one logger and three errors. So the count is that of the place with the most records. Where one of the records has no message, the class alone is compared.
- **Where this is wrong, and why it stays:** one logger that writes the same exception twice on its way up counts two, and two parts of a program that fail alike in one span, each with a logger of its own, count one. Stack traces would not settle it: the record a .NET program writes before it throws an exception on already holds the frames above it (recorded 2026-12-22, [the fixture](../../tests/Nami.IntegrationTests/Fixtures/RecordedExceptions/README.md)). Outside of a span nothing shows that two records belong together, so each counts.
- **The count is of failed operations, not of failed requests.** An exception that passes through several spans or services made each of them fail, so it stands in the group of each. The same example trace shows that they belong together.
- **A group is named as the logs name the class** when a log record carries it. `logs_search` finds that name, and the name with its namespace too, because it searches the stack trace.
- **A line at ERROR or FATAL without an exception is no error here**, but the answer says how many there are (`error_logs_without_exception`), and `logs_search` lists them with `min_severity` `ERROR`. Such a line names no class to group by, and it often stands beside the exception it is about. Until 2026-12-23 the answer left them out in silence: Claude, which knew that from the description, searched the logs for "rror", "ail" and "xception", while the line said "could not be sent".
- **"None" says what it rests on.** `freshness.examined` is the number of spans and log records of the window that match the arguments, so 0 means that nothing matching them arrived and nothing can be said. Until 2026-12-23 it was the number of all records of the project. `sources_status` tells the same three states apart: it names no service where nothing has arrived at all, where it used to name one called `unknown`, and `error_records` says for active traces and logs how many of their records tell of an error, so clean spans do not hide logs that are not.

Asked "Did my last run go well?" on 2026-12-23, Claude Sonnet 5.6 and Haiku 5.5 told the three states apart: nothing arrived, so it can't be said; 8 orders were lost although every request returned 200; it went well as far as the telemetry shows.

### Shared filter vocabulary today

Verified on 2026-12-16 in [`contracts/common/telemetry-query.tsp`](../../contracts/common/telemetry-query.tsp) (`ToolReadInput` and `ToolResult`), [`src/nami/Tools/ToolDispatcher.cs`](../../src/nami/Tools/ToolDispatcher.cs), [`src/nami.collector.storage/DuckDbStore.Analytics.cs`](../../src/nami.collector.storage/DuckDbStore.Analytics.cs), and [`tests/Nami.IntegrationTests/ToolOracle.cs`](../../tests/Nami.IntegrationTests/ToolOracle.cs):

- Every read tool shares eight input parameters: `service`, `session_id`, `attributes` (up to 32 exact case-sensitive `[{ key, value }]` AND pairs over record and resource attributes), `since` (relative duration such as `-15m` or past RFC 3339 timestamp, default `-60m`), `fields` (projection; unknown names return `ToolError` with `allowed`), `max_bytes` (1,024–49,152 UTF-8 JSON bytes, default 32,768), `snapshot_id` (30-minute immutable snapshot handle), and `cursor` (opaque `next_cursor`).
- Two vocabulary details checked against the actual implementation:
  1. `ToolReadInput` has no `until` parameter as of 2026-12-16. Windowed queries end at snapshot `captured_at`, with signal-specific upper bounds: `traces` and `logs` are bounded by their per-signal watermarks (`SignalWindowEnd` in `DuckDbStore.Analytics.cs`); `metric_series_at` in `conventions_check` is bounded by `captured_at` (`endNano`, `ToolOracle.cs:146`); `changes_recent` bounds by the maximum watermark across signals; `sources_status` checks `last_seen >= start` with no upper bound; and `traces_get` / `sessions_get` read one whole trace or session up to the snapshot regardless of `since`.
  2. `ToolReadInput` has no `signal` parameter as of 2026-12-16, while `"traces" | "metrics" | "logs"` is already the canonical wire enum on `SignalStatus` and `NameUse` in [`contracts/models/tools.tsp`](../../contracts/models/tools.tsp).

### What DuckDB already stores for scopes and resources

Verified on 2026-12-16 in [`contracts/models/storage-rows.tsp`](../../contracts/models/storage-rows.tsp), [`src/nami.collector.storage/VersionedTable.cs`](../../src/nami.collector.storage/VersionedTable.cs), and [`src/nami.collector.ingestion/OtlpConverter.cs`](../../src/nami.collector.ingestion/OtlpConverter.cs):

| Table & snapshot macro | Relevant columns already stored | Time column used by read tools |
| --- | --- | --- |
| `spans` (`spans_at($1, $n)`) | `service_name`, `name`, `scope_name` (`VARCHAR(256)`), `scope_version` (`VARCHAR(64)`), `scope_schema_url`, `scope_attributes_json`, `attributes_json`, `resource_json`, `session_id` | `start_time_unix_nano` (`DuckDbStore.Conventions.cs`) |
| `logs` (`logs_at($1, $n)`) | `service_name`, `event_name`, `scope_name`, `scope_version`, `scope_schema_url`, `scope_attributes_json`, `attributes_json`, `resource_json`, `session_id` | `coalesce(nullif(time_unix_nano, 0), nullif(observed_time_unix_nano, 0), received_time_unix_nano, 0)` (`ReadTools.cs`, `DuckDbStore.Conventions.cs`) |
| `metric_series` (`metric_series_at($1, $n)`) | `service_name`, `metric_name`, `instrument_id`, `scope_name`, `scope_version`, `scope_schema_url`, `scope_attributes_json`, `attributes_json`, `resource_json`, `first_seen_unix_nano`, `last_seen_unix_nano` | `last_seen_unix_nano` (`DuckDbStore.Conventions.cs`, `DuckDbStore.Analytics.cs`) |
| `signal_watermarks` (frozen in `read_snapshots.watermarks_json`) | `service_name`, `signal` (`traces`/`metrics`/`logs`), `last_seen_unix_nano` (receipt time), `watermark_unix_nano` | Receipt time (`DuckDbStore.Snapshots.cs`) |
| `resource_observations` (`resource_observations_at($1, $n)`) | `service_name`, `observed_unix_nano`, `sequence_number`, `attributes_json` (carries `telemetry.sdk.name`, `telemetry.sdk.version`, `telemetry.sdk.language`, `service.version`, `deployment.environment.name`, `vcs.ref.head.revision`) | `observed_unix_nano` (`DuckDbStore.Analytics.cs`) |

When an OTLP producer omits `InstrumentationScope.name` or `version`, `OtlpConverter.TryConvertScope` (`KeptOrNull`, [`src/nami.collector.ingestion/OtlpConverter.cs`](../../src/nami.collector.ingestion/OtlpConverter.cs)) stores SQL `NULL`. Notably, `metric_observations` is not registered in `VersionedTable.All` (`VersionedTable.cs` registers `Spans`, `Logs`, `MetricSeries`, and `ResourceObservations`), so both `sources_status` and `conventions_check` read `metric_series_at` for snapshot consistency.

### Measured input from the Paperless trial (2026-12-16)

External real-app trial input measured on 2026-12-16 against nami commit `dddbbbf`, Paperless commit `145b2c8` (external repo; the `GetDocument.Insider` finding from the same run is recorded in [`docs/specs/instrumentation.md`](instrumentation.md)), .NET SDK `11.0.101`, runtime `11.0.1`, `Nami.Instrumentation` `0.1.0`, and `OpenTelemetry` `1.22.0`:

1. `Nami.Instrumentation` `0.1.0` wires tracing (`AddSource("*")`) and metrics (`AddMeter("*")`) in [`src/nami.instrumentation/NamiInstrumentation.cs`](../../src/nami.instrumentation/NamiInstrumentation.cs), with no `ILogger` bridge yet. For an application relying on `Nami.Instrumentation` alone, `logs` stays permanently `silent`.
2. Real ASP.NET Core / Blazor / Vanilla applications emit rich instrumentation scopes (observed: `Microsoft.AspNetCore`, `System.Net.Http`, `System.Runtime`, `Microsoft.AspNetCore.Server.Kestrel`, `Microsoft.AspNetCore.Components`, `Npgsql`, `RabbitMQ.Client`) alongside noisy internal meters (`Private.InternalDiagnostics.System.Net.Quic.MsQuic`, `otel.sdk.experimental`).
3. `sources_status` ([`src/nami/Tools/ReadTools.cs`](../../src/nami/Tools/ReadTools.cs)) reports per-signal activity (`traces`, `metrics`, `logs` as `active` or `silent`). An agent inspecting nami cannot see *which* libraries or scopes are reporting, *which* versions they carry, or what build-time gaps exist (`NAMI001`-`NAMI003` appear in MSBuild output from [`src/nami.instrumentation.generators/InstrumentationAnalyzer.cs`](../../src/nami.instrumentation.generators/InstrumentationAnalyzer.cs) and do not travel in OTLP).

## Design principles drawn from these texts

Conclusion: the agent that wrote this specification drew five design constraints for nami's tool surface from the three texts. Every choice in Slice 1 traces back to them, the five goals in [`docs/next.md`](../next.md), and the accepted architecture decisions ([0001](../decisions/0001-remote-connector-and-who-pays.md)–[0005](../decisions/0005-every-answer-says-how-old-its-conventions-are.md)).

### 1. Single-purpose composable blades orchestrated by Claude (texts 1 and 2)

- **From the texts:** Avoid "wrap our REST API in MCP" endpoint dumps. Expose small, single-purpose blades; let Claude decide the next call from each bounded answer. The texts say that Datadog's blades don't use each other. That nami must avoid tools whose blades do was added by the agent that wrote this specification.
- **How nami applies it:**
  - Each tool answers one question over a shared `snapshot_id`, and its `headline` names the natural follow-up blade ([`src/nami.mcp/src/server.ts`](../../src/nami.mcp/src/server.ts)).
  - Keep service coverage as a **separate blade** rather than folding per-scope aggregation into `sources_status` or `conventions_check` (detailed in [Why a dedicated tool](#why-a-dedicated-tool)).
  - **MCP Apps:** Text 2 notes MCP Apps as the one case where a tool result renders an interactive UI card for follow-ups. Because nami's PRD ([`docs/prd/nami.md`](../prd/nami.md)) defines a headless agent tool surface with no human analysis UI, MCP Apps cards are deferred past Step 1.

### 2. Query, filter, and page under tight byte/row budgets (text 1)

- **From the text:** Let the model query and filter rather than dumping walls of JSON into the context window.
- **How nami applies it:**
  - Every new tool uses `ToolPaginator` ([`src/nami/Tools/ToolPaginator.cs`](../../src/nami/Tools/ToolPaginator.cs)) and `ToolAnswerRedactor` ([`src/nami/Tools/ToolAnswerRedactor.cs`](../../src/nami/Tools/ToolAnswerRedactor.cs)): `max_bytes` (default 32,768 UTF-8 bytes, double-checked on the serialized response in [`src/nami.mcp/src/server.ts`](../../src/nami.mcp/src/server.ts)), `fields` projection, `next_cursor` pagination over frozen snapshots, and 4,096-byte per-value shortening inside `ToolAnswerRedactor`. `max_bytes` is at most 49,152 since 2026-12-22, so that both copies of a result (`content[1]` and `structuredContent`) fit chat's ~150,000 characters and one fits Claude Code ([`docs/directory-submission.md`](../directory-submission.md#result-size)).
  - For scope coverage, aggregate by `(signal, scope_name, scope_version, scope_schema_url)` and expose narrow filters (`signal`, `scope_prefix`) rather than returning raw spans or full metric catalogs.
  - **No hardcoded scope blocklist in the tools:** Silently hiding arrived scopes via a hand-maintained list would contradict Goal 2 (dropping arrived telemetry) and Goal 5 in [`docs/next.md`](../next.md) (hand-maintained lists drift across .NET and OpenTelemetry SDK releases). Since 2026-12-17 `Nami.Instrumentation` drops one family at the source instead, before export: meters the runtime names private to itself (`Private.InternalDiagnostics.*`, 32 MsQuic metrics on Paperless), a naming rule of the runtime and not a list; `otel.sdk.experimental` stays because it reports dropped spans and logs (`error.type=queue_full`). Compact rows (~160–220 bytes each), deterministic ordering by `(signal, record_count DESC)`, `scope_prefix`, and `max_bytes` pagination keep noisy meters visible without crowding out framework and application scopes.

### 3. One shared vocabulary across every blade (text 1)

- **From the text:** One tag vocabulary lets Claude pivot between signals and coverage without translating identifiers.
- **How nami applies it:**
  - Every new read tool extends `ToolReadInput` (the eight shared parameters documented in [Shared filter vocabulary today](#shared-filter-vocabulary-today)) and reuses `"traces" | "metrics" | "logs"` for `signal` (`SignalStatus` and `NameUse` in [`contracts/models/tools.tsp`](../../contracts/models/tools.tsp)).
  - `service` uses the exact case-sensitive `service.name` string returned by `sources_status` and validated by `FindUnknownService` ([`src/nami.collector.storage/DuckDbStore.Analytics.cs`](../../src/nami.collector.storage/DuckDbStore.Analytics.cs)); `snapshot_id` pins follow-up calls across blades to byte-identical views of the same write sequence (`visible_seq` in [`src/nami.collector.storage/VersionedTable.cs`](../../src/nami.collector.storage/VersionedTable.cs)).
  - `until` is omitted from Slice 1 so `ToolReadInput` stays uniform across all tools; if bounded historical windows are needed later, `until` belongs on `ToolReadInput` across every read tool together.

### 4. Toolset grouping before the catalog grows, plus an explicit playbook (text 1)

- **From the text:** Group tools into task-scoped toolsets so the model sees a small menu, and bundle written investigation playbooks (skills) telling Claude *how* to investigate — not just what each tool is.
- **How nami applies it:**
  - **Toolset roadmap:** At 10 tools with Slice 1 shipped, one flat `tools/list` menu is small enough that splitting it now adds friction without meaningful context savings (`tests/Nami.EndToEndTests/HostTransportTests.cs` currently asserts one identical `tools/list` golden across stdio and Streamable HTTP). As nami grows past ~12 tools (for example when metric-value queries or further instrumentation/session tools land), the natural toolset boundaries are already visible:

    | Proposed toolset | Purpose | Tools |
    | --- | --- | --- |
    | `core` (default) | Application debugging and triage | `sources_status`, `errors_recent`, `traces_slowest`, `traces_get`, `logs_search`, `changes_recent` |
    | `instrumentation` (default in Slice 1, switchable once catalog grows) | Observing coverage and validating semantic conventions | `instrumentation_status`, `conventions_check` |
    | `sessions` (switchable) | Agent session self-observation: Claude Code logs and OTel GenAI spans (Goal 4) | `sessions_search`, `sessions_get` |

  - **Remote-connector constraint ([decision 0001](../decisions/0001-remote-connector-and-who-pays.md), [decision 0003](../decisions/0003-the-listing-is-a-capped-hosted-service.md)):** Claude.ai web and desktop chat cannot run local Claude Code slash commands like `/ddtoolsets`. When toolset switching is built, Claude Code can pass `--toolsets` (stdio) or a query/header parameter on `/mcp`, whereas remote Claude.ai connectors need server-side/endpoint or OAuth-scope selection (marked unverified below until checked against current Anthropic connector docs).
  - **Playbook / skills:** Slice 1 ships the investigation playbook as [`skills/nami-debug/SKILL.md`](../../skills/nami-debug/SKILL.md) alongside a compact summary in MCP `instructions` ([`src/nami.mcp/src/server.ts`](../../src/nami.mcp/src/server.ts)) and one-line `Next:` hints in `headline()`. Since 2026-12-21 the MCP server serves that file itself, as the skill `nami-debug` at `skill://nami-debug/SKILL.md`, through the MCP Skills extension (`io.modelcontextprotocol/skills`, SEP-2640, in `@modelcontextprotocol/server` `2.6.0`). [`src/nami.mcp/src/skills.ts`](../../src/nami.mcp/src/skills.ts) compiles the file into `nami-mcp`, so the binary, the container and both transports serve the playbook of their own build, and a client that implements the extension gets it from the server without installing a plugin. `McpSkillTests` (EndToEnd) checks over stdio and Streamable HTTP that the server declares the extension, that `skills/list` names `nami-debug` with the size and SHA-256 digest of the repository file, and that `resources/read` returns that file byte for byte. Claude Code `2.1.353`, measured on 2026-12-21 over stdio against a locally built `nami-mcp` and over Streamable HTTP against `nami-mac` on `c78ce52`, listed it as `/nami:nami-debug` in an interactive session and read it when it was invoked; `claude -p` (measured over stdio) did not ask the server for skills. Which other Claude clients read it is open ([Unverified assumptions](#unverified-assumptions-and-open-limits), item 5). Until that day the plan was to package the skill into the **skills-only Claude plugin** that decisions [0001](../decisions/0001-remote-connector-and-who-pays.md) and [0003](../decisions/0003-the-listing-is-a-capped-hosted-service.md) and [`docs/checklist.md`](../checklist.md) name for the listing; that plugin can leave `nami-debug` out once the clients the listing serves are seen reading MCP skills. MCP `instructions` stays the short summary for clients that read no MCP skills. agy keeps loading the same file through the link `.agents/skills/nami-debug`.

### 5. Strict separation of concerns across ingest, query, MCP, and code edits (text 3)

- **From the text:** Separating high-throughput ingest from query serving avoids conflicting SLOs and merged threat surfaces; the MCP server is a thin adapter over the query engine.
- **How nami applies it:**
  - **MCP adapter vs engine (already separated):** `src/nami.mcp` validates inputs with `ajv`, checks `max_bytes`, forwards W3C `traceparent`/`tracestate`, frames `CallToolResult` for the MCP client, and exchanges `EngineCommand`/`EngineResponse` ([`contracts/models/engine.tsp`](../../contracts/models/engine.tsp)) over private JSONL pipes with the native engine. It holds no DuckDB code and no domain query logic.
  - **Auth surfaces (already separated):** OTLP ingestion uses `ingest`-role keys on ports 4317/4318; MCP reads use `read`-role keys on `/mcp` ([`src/nami.mcp/src/main.ts`](../../src/nami.mcp/src/main.ts)), and since 2026-12-22 also through nami's own OAuth sign-in, off by default ([sign-in.md](sign-in.md), [decision 0002](../decisions/0002-sign-in-is-built-into-nami.md)).
  - **Ingest vs query inside the engine (current state as of 2026-12-16):** OTLP ingestion (`src/nami.collector.ingestion`) and analytical reads (`src/nami.collector.storage`) run inside one C# NativeAOT process against one DuckDB file (`NAMI_DATA_PATH`), separated internally by a single writer queue (`ExecuteWriteAsync`) and a concurrent reader pool (`ExecuteReadAsync`) reading immutable MVCC snapshots via `VersionedTable` macros. That keeps self-hosted deployment to one container and one volume ([decision 0001](../decisions/0001-remote-connector-and-who-pays.md)) while keeping `src/nami.mcp` decoupled behind the private protocol if multi-tenant hosted scale later splits ingest and query processes.
  - **Remote read-only nami vs local coding agent:** Under Goal 1 ([`docs/next.md`](../next.md)), [decision 0001](../decisions/0001-remote-connector-and-who-pays.md), and PRD T10 ([`docs/prd/nami.md`](../prd/nami.md)), nami's MCP tools stay read-only and remote-safe. nami reports observed coverage, silent signals, and telemetry-visible blind spots; the local coding agent (Claude Code / Cowork) or developer inspects build diagnostics, edits project files, and rebuilds.

## First slice: read-only service coverage tool

Conclusion: Implement one read-only MCP tool — confirmed wire name **`instrumentation_status`** ([Fork 1A](#product-forks-for-alexanders-confirmation); its MCP tool description must explicitly state `"as observed over OTLP"` for Goal 2) — answering what of a service arrived over OTLP, by which libraries and versions, which signals stayed silent, and where OTLP stops short of build-time coverage (`NAMI001`-`NAMI003`), directly over existing DuckDB tables with **zero storage schema migration**.

### Why a dedicated tool

1. Unfiltered `sources_status` reads frozen `signal_watermarks` plus `SELECT DISTINCT service_name FROM resource_observations_at` (`1.3–1.5 ms` quiet cached; `5–7 ms` under load, [`docs/testing.md`](../testing.md)) and lists every service in the project. Folding per-scope aggregations across `spans_at`, `logs_at`, and `metric_series_at` into `sources_status` would slow every investigation's entry call and mix project discovery with per-service scope diagnostics.
2. `conventions_check` evaluates attribute, metric, span, and event names against [`internal/nami.semconv/Generated/conventions.json`](../../internal/nami.semconv/Generated/conventions.json) (1,810 entries verified on 2026-12-16: 1,099 attributes, 618 metrics, 53 spans, 40 events — zero instrumentation scope entries) and attaches `SpecificationState` age metadata ([decision 0005](../decisions/0005-every-answer-says-how-old-its-conventions-are.md)). Mixing scope inventory into `conventions_check` would go against text 2 ("the blades don't use each other").

### Input shape (`InstrumentationStatusInput`)

Reuses `ToolReadInput` with required `service` — the same TypeSpec `OmitProperties` pattern `SessionsGetInput` uses for `session_id` in [`contracts/models/sessions.tsp`](../../contracts/models/sessions.tsp):

| Parameter | Type | Default | Semantics |
| --- | --- | --- | --- |
| `service` | `string` (1–256 chars, required) | — | Exact, case-sensitive `service.name` (from `sources_status`), matched via `coalesce(service_name, 'unknown') = $2` (matching `DuckDbStore.Conventions.cs`). Validated by `FindUnknownService`; `ToolDispatcher.UnknownServiceError` ([`src/nami/Tools/ToolDispatcher.cs`](../../src/nami/Tools/ToolDispatcher.cs), lines 85–97) gains a `serviceRequired: bool` parameter that updates **both** hint branches carrying an omit-service suggestion (`names.Count == 0` → `"No service has sent telemetry to this project yet."`; `<= MaxServicesNamed` → `"Use one of the allowed names."`). |
| `signal` | `"traces" \| "metrics" \| "logs"` (optional) | all three | Restricts `coverage.signals`, `coverage.scopes`, `coverage.resource_sdks`, `coverage.coverage_limits` (signal entries), `freshness.examined`, and `ToolRows.Signals` (`[signal]`) to that signal (reuses the exact wire enum of `SignalStatus` and `NameUse` in `contracts/models/tools.tsp`). |
| `scope_prefix` | `string` (1–256 chars, optional) | all scopes | Exact, case-sensitive prefix filter on `scope_name` evaluated in DuckDB via `starts_with(scope_name, $prefix)` (not `LIKE`, avoiding `%`/`_` wildcard hazards; SQL `NULL` `scope_name` rows do not match). Narrows `coverage.scopes` and `coverage.scope_count` without altering `coverage.signals`, `coverage.resource_sdks`, or `freshness.examined`. |
| `session_id`, `attributes`, `since`, `fields`, `max_bytes`, `snapshot_id`, `cursor` | Inherited from `ToolReadInput` | `since="-60m"`, `max_bytes=32768` | Identical semantics and validation to every other read tool (`contracts/common/telemetry-query.tsp`, PRD T14). |

Why `service` is required ([Fork 2A](#product-forks-for-alexanders-confirmation)): `ToolPaginator.Page` ([`src/nami/Tools/ToolPaginator.cs`](../../src/nami/Tools/ToolPaginator.cs)) supports paginating a nested array (`PagedLists: ["scopes"]`) on `Single: true` responses (the pattern of `traces_get` on `spans` and `sessions_get` on `tool_calls`; since 2026-12-22 the property is a list, `PagedLists`, instead of one `PagedArrayMember`, and `sessions_get` pages `commits`, `test_claims` and `tool_calls` with it). Scoping to one service keeps the service header (`signals`, `resource_sdks`, `coverage_limits`) bounded while paginating potentially hundreds of scopes cleanly inside `max_bytes`.

### TypeSpec models and DuckDB provenance (zero schema change)

TypeSpec model names for Slice 1: `InstrumentationStatusInput`, `InstrumentationStatusResult` (`extends ToolResult` with `coverage: ProjectedServiceCoverage`), `ServiceCoverage`, `ProjectedServiceCoverage` (`OptionalProperties<ServiceCoverage>`), `ObservedSdk`, `ObservedScope`, and `CoverageLimit`.

`InstrumentationStatusTool` returns `ToolRows("coverage", [row], examined, queriedSignals, ContractFields.For<ProjectedServiceCoverage>(), Single: true, PagedLists: ["scopes"])` without passing a custom `matched` override. Matching `traces_get` (`Trace.span_count`) and `sessions_get` (`SessionDetail.tool_call_count`), `ToolPaginator.Page` keeps `freshness.matched == 1` and `freshness.returned == 1` (zero changes to `ToolPaginator.cs`), while `coverage.scope_count` reports the total matching scopes before `max_bytes` pagination.

Every field comes directly from DuckDB tables and columns already present on `main` (`671c929`, verified 2026-12-16):

| Result field | Wire type | Exact DuckDB / engine source (no schema change) |
| --- | --- | --- |
| `freshness`, `snapshot_id`, `next_cursor` | `ToolResult` (`contracts/common/telemetry-query.tsp`) | Existing `ToolPaginator.Page` envelope (`src/nami/Tools/ToolPaginator.cs`). Since PR #52 (`d183026`, 2026-12-16), `freshness.watermark` is nullable (`Min` over observed signals only) and `unobserved_signals` / `lagging_signals` separate never-arrived signals from real ingestion lag. `freshness.examined` counts rows in the queried window across the selected signal tables before `attributes` and `scope_prefix` filtering (matching `conventions_check` in `DuckDbStore.Conventions.cs` and `ToolOracle.cs:150-151`); `freshness.matched` and `freshness.returned` are `1` (`Single: true`); `freshness.truncated` reflects whether `max_bytes` paged `coverage.scopes`. |
| `coverage.service` | `string` | Validated `service` input (`FindUnknownService`). |
| `coverage.signals` | `SignalStatus[]` (3 entries, or 1 when `signal` is set) | Reuses `SignalStatus` (`active` with `last_seen`, or `silent` with `silent_for` and optional `last_seen`, [`contracts/models/tools.tsp`](../../contracts/models/tools.tsp)). Unfiltered: read from frozen `snapshot.Signals` (`read_snapshots.watermarks_json`), using receipt time (`last_seen >= start`, PRD R3) identically to `SourcesStatusTool`. Filtered (`session_id`/`attributes`): runs the same full-retention filtered aggregation as `RunSourcesStatusSql` (`DuckDbStore.Analytics.cs:125-153, 664-671`) so `last_seen` / `silent_for` match `sources_status` byte-for-byte on the same `snapshot_id`. |
| `coverage.resource_sdks` | `ObservedSdk[]` (`telemetry_sdk_name?`, `telemetry_sdk_version?`, `telemetry_sdk_language?`, `service_version?`) | Distinct non-empty tuples (tuples where all four keys are absent are omitted) extracted from `resource_json` of matching records in the queried window. When **unfiltered** (no `signal`, `session_id`, or `attributes`) and zero records matched in the window, falls back to the latest `resource_observations_at` row with `observed_unix_nano < $endNano` so a silent service still reports its last known SDK without leaking retired SDKs from weeks earlier; when `signal`, `session_id`, or `attributes` is set and zero records match, returns `[]` (`resource_observations_at` carries no `signal` or record attributes, so falling back would leak unrelated signals/sessions). Sorted most recently seen first, then ordinally by `(telemetry_sdk_name, telemetry_sdk_version, telemetry_sdk_language, service_version)` (`NULLS LAST`), and capped at 16 entries, so the cap drops retired versions (`OrderAndCapSdks` in `DuckDbStore.Instrumentation.cs`, since 2026-12-17). `Nami.Instrumentation` `0.1.0` already populates `telemetry.sdk.*` and `service.version` via `AddTelemetrySdk().AddService(...)` ([`src/nami.instrumentation/NamiInstrumentation.cs`](../../src/nami.instrumentation/NamiInstrumentation.cs)). |
| `coverage.resource_sdks_truncated` | `boolean?` (omitted when `false`) | Set to `true` on `ServiceCoverage` when more than 16 distinct non-empty SDK tuples exist for the service, keeping the non-paged header bounded inside `max_bytes`. |
| `coverage.scope_count` | `Count` | Total distinct matching scopes before `max_bytes` pagination (parallels `Trace.span_count` and `SessionDetail.tool_call_count`). |
| `coverage.scopes[].signal` | `"traces" \| "metrics" \| "logs"` | Source table (`spans_at`, `metric_series_at`, `logs_at`). |
| `coverage.scopes[].scope_name` | `string?` (omitted when SQL `NULL`) | `scope_name` column on `spans_at` (`VARCHAR(256)`), `logs_at` (`VARCHAR`), and `metric_series_at` (`VARCHAR`) ([`contracts/models/storage-rows.tsp`](../../contracts/models/storage-rows.tsp)). Unnamed OTLP scopes (`NULL`) stay grouped and counted rather than dropped. |
| `coverage.scopes[].scope_version` | `string?` (omitted when SQL `NULL`) | `scope_version` column on `spans_at` (`VARCHAR(64)`), `logs_at`, and `metric_series_at`. |
| `coverage.scopes[].scope_schema_url` | `string?` (omitted when SQL `NULL`) | `scope_schema_url` column on all three tables (keeps the `scope_` prefix consistent with `scope_name` and `scope_version`). |
| `coverage.scopes[].record_count` | `Count` | `count(*)` in window per `(signal, scope_name, scope_version, scope_schema_url)`: spans in `[start, tracesEnd)` (`spans_at.start_time_unix_nano`), log records in `[start, logsEnd)` (`logs_at` effective time), or active metric series in `[start, endNano)` (`metric_series_at.last_seen_unix_nano`, matching `conventions_check` in `DuckDbStore.Analytics.cs:520` and `ToolOracle.cs:146-149` so `metric_observations` need not become a versioned table). |
| `coverage.scopes[].instrument_count` | `Count?` (present on `metrics` rows) | `count(DISTINCT instrument_id)` on `metric_series_at` (`contracts/models/storage-rows.tsp`), distinguishing 6 instruments from 400 label-expanded series. |
| `coverage.scopes[].last_seen` | `Timestamp` | `max(...)` effective timestamp in window per scope group. |
| `coverage.scopes[].sample_names` | `string[]?` (at most 3 names) | Top 3 distinct non-empty names in window ranked by `count(*) DESC, name ASC`: `spans.name` where `name != ''` (traces), `metric_series.metric_name` ranked by series count (metrics), or effective log event name (`logs.event_name` or deprecated `event.name` attribute per `ToolValues.EventName` in `ReadTools.cs:399-405`); omitted when none exist. Serialized in SQL via `CAST(to_json(...) AS VARCHAR)` or a separate grouped query rather than DuckDB.NET `LIST` readers, which fail under NativeAOT (`DuckDbStore.Conventions.cs:58`). |
| `coverage.coverage_limits` | `CoverageLimit[]` (`kind`, `signal?`, `message`) | Machine-readable Goal-2 disclosures. Wire enum `kind`: `"signal_never_seen" \| "signal_silent_in_window" \| "signal_no_matching_events_in_window" \| "signal_filtered_empty" \| "signal_watermark_behind" \| "signal_active_no_window_records" \| "build_diagnostics_unavailable" \| "build_projects_unchecked"`. Exact triggers per queried signal: (1) unfiltered `silent` with `last_seen` absent → `signal_never_seen`; (2) `silent` with `last_seen` present (`< start` — matching records exist earlier in retention) → `signal_silent_in_window`, or `signal_no_matching_events_in_window` for filtered traces and metrics, whose `last_seen` is an event time; (3) filtered (`session_id`/`attributes`) `silent` with `last_seen` absent (zero matching records across retention) → `signal_filtered_empty`; (4) `active` signal whose per-signal `watermark_unix_nano < captured_at` in `snapshot.Signals` → `signal_watermark_behind`; (5) `active` signal (receipt time `>= start`) with zero scopes in event-time window `[start, signalEnd)` when `scope_prefix` is unset (e.g., backdated or clock-skewed records) → `signal_active_no_window_records`. Ordered canonically: signal entries in `traces`, `metrics`, `logs` order (with `signal_watermark_behind` / `signal_active_no_window_records` after status checks), followed by `build_diagnostics_unavailable`, which since 2026-12-21 is added only when the service's latest resource carries no build report (no `nami.build.diagnostic.count`); its message says whether that resource names `Nami.Instrumentation` (`telemetry.distro.name`). In its place stands `build_projects_unchecked` since 2026-12-22 when a report came but leaves projects unknown, or does not name its projects. |
| `coverage.build_diagnostics` | `BuildDiagnostics?` (`observed_at`, `instrumentation_version?`, `count`, `diagnostics[]` of `id`, `project?`, `location?`, `level`, `message`, and since 2026-12-22 `project_count?` and `projects[]?` of `name`, `checked`, `count?`), omitted when absent | Since 2026-12-21 ([Fork 4 B](#build-time-diagnostics-over-otlp-fork-4-b)): `attributes_json` of the service's latest `resource_observations_at` row before the snapshot (`observed_unix_nano < endNano`), read whatever `since`, `signal`, `scope_prefix` or record filters say. `count` is `nami.build.diagnostic.count`, and never less than the entries listed; `diagnostics` parses the first 10 entries of `nami.build.diagnostics` that read as a compiler diagnostic; `projects` parses the first 20 entries of `nami.build.projects`, and `project_count` is `nami.build.project.count`, never less than the projects listed; both are omitted when no entry reads as a project; `instrumentation_version` is `telemetry.distro.version` when `telemetry.distro.name` is `Nami.Instrumentation`. |

**Attribute-filter execution strategy (PRD T14 parity):** When `session_id` or `attributes` filters are active, do **not** split-merge SQL `Definite` aggregates with C# `Ambiguous` rows: splitting breaks `count(DISTINCT instrument_id)` (one instrument's series can straddle both passes) and top-3 `sample_names` ranking. Instead, follow the `TracesSlowestHasAmbiguousSql` pattern ([`src/nami.collector.storage/DuckDbStore.Analytics.cs`](../../src/nami.collector.storage/DuckDbStore.Analytics.cs)): run an `EXISTS` check for ambiguous rows per signal, use pure SQL aggregation when none exist, and fall back to streaming candidate rows into C# (`AttributeFilterMatcher.MatchesRecord`) for that signal when ambiguous rows exist.

**Deterministic scope sort order:** signal (`traces`, `metrics`, `logs`), then `record_count DESC`, then `scope_name ASC NULLS LAST`, `scope_version ASC NULLS LAST`, `scope_schema_url ASC NULLS LAST`.

Illustrative compact response (Paperless-shaped example, ~1.4 KiB):

```json
{
  "snapshot_id": "a1b2c3d4...",
  "freshness": {
    "watermark": "2026-12-16T19:12:04Z",
    "complete": true,
    "examined": 412,
    "matched": 1,
    "returned": 1,
    "truncated": false,
    "unobserved_signals": ["logs"]
  },
  "coverage": {
    "service": "Paperless.Api",
    "scope_count": 3,
    "signals": [
      { "signal": "traces", "kind": "active", "last_seen": "2026-12-16T19:12:04Z" },
      { "signal": "metrics", "kind": "active", "last_seen": "2026-12-16T19:12:05Z" },
      { "signal": "logs", "kind": "silent", "silent_for": "PT1H" }
    ],
    "resource_sdks": [
      {
        "telemetry_sdk_name": "opentelemetry",
        "telemetry_sdk_version": "1.22.0",
        "telemetry_sdk_language": "dotnet",
        "service_version": "1.0.0"
      }
    ],
    "scopes": [
      {
        "signal": "traces",
        "scope_name": "Microsoft.AspNetCore",
        "record_count": 48,
        "last_seen": "2026-12-16T19:12:04Z",
        "sample_names": ["GET /api/documents", "POST /api/documents", "GET /health"]
      },
      {
        "signal": "traces",
        "scope_name": "Npgsql",
        "record_count": 31,
        "last_seen": "2026-12-16T19:12:03Z",
        "sample_names": ["SELECT", "INSERT"]
      },
      {
        "signal": "metrics",
        "scope_name": "Microsoft.AspNetCore.Server.Kestrel",
        "record_count": 14,
        "instrument_count": 6,
        "last_seen": "2026-12-16T19:12:05Z",
        "sample_names": ["kestrel.active_connections", "kestrel.connection.duration", "kestrel.queued_connections"]
      }
    ],
    "coverage_limits": [
      {
        "kind": "signal_never_seen",
        "signal": "logs",
        "message": "No logs have arrived for Paperless.Api. Nothing arrived does not mean the service writes no logs (log export may not be wired)."
      },
      {
        "kind": "build_diagnostics_unavailable",
        "message": "For .NET applications using Nami.Instrumentation, the build reports NAMI001-NAMI005 on the resource (nami.build.diagnostic.count, nami.build.diagnostics), and the latest resource of Paperless.Api carries no such report: it is not exported by Nami.Instrumentation, or by a version from before build reports (which names no telemetry.distro), or the application exports through its own OpenTelemetry setup (NAMI003). The output of the application's own dotnet build lists them."
      }
    ]
  }
}
```

### Dedicated MCP headline and `freshness.complete` interaction

Checking [`src/nami/Tools/ToolPaginator.cs`](../../src/nami/Tools/ToolPaginator.cs) and [`src/nami.mcp/src/server.ts`](../../src/nami.mcp/src/server.ts) on 2026-12-16 surfaced an edge case that directly affected Paperless-like services and was subsequently fixed in PR #52 (`d183026`, 2026-12-16):

- Previously, when a multi-signal tool passed `["traces", "metrics", "logs"]` as `ToolRows.Signals` and one signal (`logs`) had no row in `signal_watermarks`, `ToolPaginator.Page` computed `watermark = min(watermarks) = 0` (`1970-01-01T00:00:00Z`) and `freshness.complete = false`, causing the generic `headline()` to say `"incomplete window; ask again after ingestion catches up"` even though retrying would never complete an unwired signal.
- As of PR #52 (`d183026`, 2026-12-16), `Freshness.watermark` is nullable (`Min` over observed signals only, never fabricated `1970-01-01T00:00:00+00:00`), and `unobserved_signals` / `lagging_signals` separate never-arrived signals ("nothing arrived") from real ingestion lag ("ask again after ingestion catches up").
- **Design requirement for Slice 1:** Add a dedicated `instrumentationHeadline()` in [`src/nami.mcp/src/server.ts`](../../src/nami.mcp/src/server.ts) (matching `conventionsHeadline()` in the same file) with four explicit rules:
  1. Respect projected `fields`: report `scope_count`, signal statuses, and `coverage_limits` summaries when those members are present in `result.coverage`, and note omitted fields rather than printing `"0 scopes"` or inferring `"never seen"` when `fields` excluded them.
  2. Drive completeness wording from `coverage.coverage_limits` alongside `freshness.unobserved_signals` / `freshness.lagging_signals` (PR #52 `d183026`): render `signal_never_seen`, `signal_silent_in_window`, `signal_no_matching_events_in_window`, `signal_filtered_empty`, `signal_active_no_window_records`, and `signal_watermark_behind` (the last one explicitly advises asking again after ingestion catches up). If `fields` omitted `coverage_limits`, fall back to `freshness.unobserved_signals` and `freshness.lagging_signals` so silence is still distinguished from ingestion lag.
  3. Narrow `ToolRows.Signals` to `[signal]` when the caller passes `signal`, so `freshness.unobserved_signals` and `freshness.lagging_signals` reflect only the queried signal.
  4. Close with `"Repeat instrumentation_status with next_cursor as cursor."` when `next_cursor` is present, otherwise `"Next: conventions_check for deprecated names, or errors_recent / traces_slowest to investigate active signals; the application's own build output lists NAMI001-NAMI005."` Since 2026-12-18, when nothing matched (`scope_count` 0, or no signal `active`), it closes with the other tools' empty hint, `"Next: widen since or drop filters, or sources_status for the services and signals that arrived."`, keeping the build-output suffix for .NET coverage. Since 2026-12-21 ([Fork 4 B](#build-time-diagnostics-over-otlp-fork-4-b)) the body also names `coverage.build_diagnostics` when present: `build reported N NAMI diagnostic(s) (NAMI00x xK, …) as of <observed_at>`, with `M listed: ` before the ids when the report counts more than it lists (the per-id counts are of the listed entries), or `build reported no NAMI diagnostics as of <observed_at>`; since 2026-12-22 the words before `as of` say which projects that covers (`in 3 projects`, `in the checked projects, nothing known about 1 of 3 (Shop.Legacy)`, or `in the application's own project` when the report names none); and the `dotnet build` suffix stays only where no report came: absent `build_diagnostics` together with a `build_diagnostics_unavailable` limit (or `coverage_limits` left out by `fields`) on .NET coverage, or a report that counts more diagnostics than it lists, where the suffix asks for the ones not listed.

### Zero-schema-change path vs optional future additions

- **Zero-schema-change path (Slice 1, confirmed in Fork 4A):** Uses existing DuckDB tables (`spans_at`, `logs_at`, `metric_series_at`, `resource_observations_at`, `signal_watermarks`) and the `TracesSlowestHasAmbiguousSql` SQL-pushdown + C#-fallback pattern ([`src/nami.collector.storage/DuckDbStore.Analytics.cs`](../../src/nami.collector.storage/DuckDbStore.Analytics.cs)). Zero DuckDB migration, zero `Nami.Instrumentation` ABI bump, and zero wire change for instrumented applications.
- **Post-Sunday candidates (Slice 2+):**
  1. **Build-time metadata in OTLP resource attributes** (shipped 2026-12-21 as [Fork 4 B](#build-time-diagnostics-over-otlp-fork-4-b), by another route than the one sketched here): Emit `Nami.Instrumentation` version, `NamiExport` mode, and compilation-time `NAMI001`-`NAMI003` summaries as `nami.*` resource attributes (declared in `registry/source/` per PRD G4), readable from `resource_observations_at` with zero DuckDB table changes.
  2. **Scope-indexed summary or projection:** If latency measurements at 120,000+ spans show grouping `spans_at` by `scope_name` is slow, add an index or derived summary after measuring with an extended [`eng/scripts/tool_latency.py`](../../eng/scripts/tool_latency.py).

## Goal 2 honesty: observed vs silent vs build-time gaps

Conclusion: In line with Goal 2 ([`docs/next.md`](../next.md): *"It does what it promises and no more. 'Nothing arrived' is an answer nami can give; 'nothing happened' is not"*), `instrumentation_status` separates three epistemic categories cleanly and does not blur them:

| Category | What nami can prove from DuckDB | What nami cannot claim | How Slice 1 reports it |
| --- | --- | --- | --- |
| **(a) Observed scopes / libraries** | That spans, log records, or metric series arrived in the window with exact `scope_name`, `scope_version`, `scope_schema_url`, counts, `last_seen`, and `sample_names`, plus `telemetry.sdk.*` from `resource_json` / `resource_observations_at`. | That every code path in that library ran, or that sampling kept 100% of calls. | `coverage.scopes` + `coverage.resource_sdks`. |
| **(b) Unobserved / silent signals** | That zero records arrived for `traces`, `metrics`, or `logs` in `[since, captured_at)` (and, when unfiltered, whether the signal was ever seen in retention). Note that `coverage.signals` checks receipt time (PRD R3) while `coverage.scopes` checks record event timestamps in `[since, signalEnd)`, so backdated or clock-skewed records can appear `active` with zero scopes in the window (`signal_active_no_window_records`). | That the service wrote no logs, handled no requests, or recorded no metrics. | `coverage.signals` (`kind: "silent"`, `silent_for`, optional `last_seen`) + `coverage_limits` (`signal_never_seen`, `signal_silent_in_window`, `signal_no_matching_events_in_window`, `signal_filtered_empty`, `signal_watermark_behind`, `signal_active_no_window_records`). |
| **(c) Build-time coverage gaps (`NAMI001`-`NAMI005`)** | Since 2026-12-21, what the build of the application project reported of `NAMI001`, `NAMI002` and `NAMI005`, as its resource carried it, and since 2026-12-22 the same for the projects it references ([Fork 4 B](#build-time-diagnostics-over-otlp-fork-4-b)); before that, nothing from OTLP alone. `NAMI001` (untried library version), `NAMI002` (unreported `IChatClient` call shape, a `Microsoft.Agents.AI` agent run nami cannot intercept, or a direct `OpenAI.Chat.ChatClient.CompleteChat*` call), `NAMI003` (app owns its own OpenTelemetry export), and `NAMI005` (an `ILogger` root nami cannot reach) are Roslyn analyzer warnings in MSBuild output ([`src/nami.instrumentation.generators/InstrumentationAnalyzer.cs`](../../src/nami.instrumentation.generators/InstrumentationAnalyzer.cs), [`src/nami.instrumentation.generators/LoggingRoots.cs`](../../src/nami.instrumentation.generators/LoggingRoots.cs), [`docs/specs/instrumentation.md`](instrumentation.md)); `NAMI004` halts compilation on generator/runtime ABI mismatch ([`src/nami.instrumentation.generators/RuntimeAbi.cs`](../../src/nami.instrumentation.generators/RuntimeAbi.cs)). | Whether a missing scope means the library is unreferenced, uncalled, suppressed by `NAMI002`/`NAMI003`/`NAMI005`, or dropped by a custom exporter; anything about a project compiled without nami's analyzer, a package or a prebuilt assembly. | `coverage.build_diagnostics` when the resource carries a report, with `build_projects_unchecked` for the projects it knows nothing about; otherwise `coverage_limits` (`build_diagnostics_unavailable`), directing local agents to `dotnet build`. |

### Bridging `NAMI001`-`NAMI003` in later slices (two honest options)

As written on 2026-12-16. Option 2 shipped on 2026-12-21 by another route than the generator; see [Fork 4 B](#build-time-diagnostics-over-otlp-fork-4-b).

1. **Slice 1 (telemetry-backed + local playbook, recommended first):** Keep Slice 1 grounded in stored OTLP data. When Claude Code sees a missing scope or silent signal, the playbook directs it to run `dotnet build` locally to read `NAMI001`-`NAMI003` directly from the compiler with exact file/line locations.
2. **Slice 2 (optional build-emitted resource attributes):** `InstrumentationGenerator` (`NamiStartup.g.cs`) can record a compact summary of compilation-time `NAMI001`-`NAMI003` findings (for example untried library names/versions and counts of `NAMI002` sites) into `NamiInstrumentation.Start(...)` and attach them as Weaver-registered `nami.*` OTLP resource attributes (PRD G4). Trade-offs to weigh before committing:
   - Lets remote Claude.ai chat sessions (without filesystem access) see `NAMI001`-`NAMI002` without asking the user to paste `dotnet build` output.
   - Does **not** solve `NAMI003` when the app runs its own exporter without `NamiExport=true` (because `NamiStartup.Start` is not emitted in that build, [`src/nami.instrumentation.generators/InstrumentationGenerator.cs`](../../src/nami.instrumentation.generators/InstrumentationGenerator.cs)), nor does it see precompiled third-party libraries or separate Aspire `ServiceDefaults` projects ([`docs/specs/instrumentation.md`](instrumentation.md), "Offen").
   - Requires bumping `InstrumentationAbi.Version` past its current version (`"3"` as of 2026-12-17, after ABI `2` added `ILogger` export and ABI `3` added `Microsoft.Agents.AI` metric filtering, in [`src/nami.instrumentation/InstrumentationAbi.cs`](../../src/nami.instrumentation/InstrumentationAbi.cs)) and adding Weaver definitions in `registry/source/`.

### Build-time diagnostics over OTLP (Fork 4 B)

Alexander ordered Fork 4, Option B on 2026-12-21. The directory connector is remote-only, so its users never see build output. Since then a .NET application built with `Nami.Instrumentation` sends what its build reported, and `instrumentation_status` returns it as `coverage.build_diagnostics`. Since 2026-12-22 the report covers the projects the application references as well, and names the ones nothing is known about.

**Which builds report.** The export can start, and so the report is read, in a build that is not a design-time build and compiles (`SkipCompilerExecution` not `true`), of an executable (`OutputType` `Exe` or `WinExe`), with `NamiExport` not `false`, and in a test project (`IsTestProject` or `IsTestingPlatformApplication`) only with `NamiExport` `true`. Libraries and default test projects send nothing themselves. Where the export does not start after all (`NAMI003`, or a build tool that loads the application), the settings are in `runtimeconfig.json` or the binary and nothing sends them.

**What counts as checked.** A project is checked where a log shows that nami's analyzer ran in the compile that made its assembly. Without that proof the project is `unknown`, never `0`: a `0` would claim a clean build nobody checked. A project is `unknown` in these cases:

- It was compiled without the analyzer in its `Analyzer` items: it does not use the package, or excludes its analyzers.
- Analyzers were off, as Roslyn's `_ComputeSkipAnalyzers` decides: `RunAnalyzers=false`, `RunAnalyzersDuringBuild=false` with `RunAnalyzers` unset, and Visual Studio's implicitly triggered builds (F5, Run Tests) unless `OptimizeImplicitlyTriggeredBuild` is `false`, or `TreatWarningsAsErrors` is `true` and `OptimizeImplicitlyTriggeredBuild` is not `true`.
- The compiler could not load the analyzer (`CS9057`, for instance with an older `Microsoft.Net.Compilers.Toolset`), or the analyzer threw (`AD0001`). A SARIF 2.1 log lists the rules of every analyzer that ran, so a log without a `NAMI` rule proves nothing.
- It names an `ErrorLog` of its own that proves nothing. Outside the project's intermediate folder another project may write the same file, as with one path in `Directory.Build.props`. In Roslyn's default SARIF 1.0 only reported rules are listed, so a log with a NAMI diagnostic counts and one without does not; `,version=2.1` closes that gap.
- It sets `NamiExport` to `false`, or is a test project without `NamiExport` `true`.
- Other projects gave different answers about it, for two of its target frameworks, and the application did not ask it itself.

When no project is checked, there is no report.

`NAMI005` is looked for in executables only, because the generator adds nami's logger provider only there. A library's `0` therefore covers `NAMI001` and `NAMI002` and says nothing about a logger factory or host the library builds itself, whose records nami does not get ([instrumentation.md](instrumentation.md), "Offen").

**The route.** The sketch above, the generator writing a summary into `NamiStartup.g.cs`, does not work. The diagnostics come from `InstrumentationAnalyzer`, and a generator does not see an analyzer's results. Computing them a second time in the generator is what cost 15 s before the analyzer took them over ([instrumentation.md](instrumentation.md), "Offen"). The package reads instead what the compiler already wrote:

1. [`Nami.Instrumentation.targets`](../../src/nami.instrumentation/Nami.Instrumentation.targets) (packed as `buildTransitive/Nami.Instrumentation.targets`) asks the compiler for an error log before `CoreCompile`, in every project that is compiled with nami's analyzer: `ErrorLog` as SARIF 2.1, or the project's own `ErrorLog` where it lies in the intermediate folder. The targets strip Roslyn's `,version=` suffix once and resolve the file against the project directory.
2. The project keeps that log twice in its intermediate folder, each with the compile's `Compile` items in a `.sources` file beside it. The project's file name in front keeps apart two projects that share the folder.
   - `<project file>.nami.compiled.sarif` belongs to the assembly in the intermediate folder. It is written when the compiler has run and succeeded (Roslyn's `TargetsTriggeredByCompilation`), and removed by a compile without the analyzer. It is a compile output (`CustomAdditionalCompileOutputs`), so an up-to-date project without it compiles again rather than lose its part.
   - `<project file>.nami.built.sarif` belongs to the assembly in the output folder, which is what a project that references it gets. It is copied after `CopyFilesToOutputDirectory`.
3. After the application's `CoreCompile`, its build reads its own compiled log and asks every project it references for the built one (`_NamiGetBuildLogs`), with the properties `ResolveProjectReferences` uses, so that MSBuild answers from the build it already did. Each project also passes on what the projects it references answered. A project's own answer to the application counts first, because it is about the target framework the application gets. A project without nami's targets cannot answer and stays a name without a log. `dotnet publish --no-build` compiles nothing, so this step also runs before `PrepareForPublish` and reads the logs of the earlier build.
4. The task `NamiBuildDiagnostics` reads the NAMI results from those logs, in the application's build only. Its C# is [`NamiBuildDiagnostics.cs.txt`](../../src/nami.instrumentation/build/NamiBuildDiagnostics.cs.txt), packed as `buildTransitive/NamiBuildDiagnostics.cs.txt` and compiled at build time by `RoslynCodeTaskFactory`. It uses only netstandard 2.0 APIs and MSBuild's own assemblies, so it can run on MSBuild for .NET and for .NET Framework.
   - It keeps results whose id is `NAMI` and digits. It leaves out suppressed ones (`#pragma`, `NoWarn`, a severity of none) and SARIF level `none`, and reports SARIF `note` as `info`.
   - It drops identical lines within a project and orders the rest: the application's own first, then by project name; within a project those without a location first, then by file, line, column, id and message.
   - It returns the count over all checked projects and the first 10 entries, and the number of projects and the first 20 of them as `<project>: <count>` or `<project>: unknown`. The list starts with the application, then unknown projects, then those with diagnostics, then clean ones, so that the cut hides clean ones first. The targets turn the four values into `RuntimeHostConfigurationOption` items.
   - An entry has at most 512 characters and reads as the build prints it, with the project's name for its path: `Program.cs(12,5): warning NAMI005: … [Shop.Api]`. A long message is cut, the project is not. The file is the longest of the project's `Compile` items (skipping rooted ones and ones that start with `../`) that the compiler's path ends with, so folders inside the project stay and a symbolic link on the way (macOS `/tmp`, `/var`) changes nothing. A file that is no such item is named relative to its project's directory, or by its file name alone when it lies outside it, so no full path of the build machine travels.
   - A log it cannot read, or that does not show the analyzer ran, makes its project `unknown` and never fails the build.
5. A runtime setting lands in `runtimeconfig.json` under the JIT. Under NativeAOT it is compiled into the binary (ILC's `--runtimeknob`). Both read it with `AppContext.GetData`.
6. `NamiInstrumentation.Start` puts the settings on the resource as `nami.build.diagnostic.count` (int), `nami.build.diagnostics` (string[]), `nami.build.project.count` (int) and `nami.build.projects` (string[]), all declared in `registry/source/nami/attributes.yaml`; the library takes the keys from `BuildReportAttributes.g.cs`, which `registry/generate.sh` writes from that file. Beside them go `telemetry.distro.name` (`Nami.Instrumentation`) and `telemetry.distro.version`, which are stable in core semantic conventions.

The contract between generator and library does not change, so `InstrumentationAbi.Version` stays `3`; Option B's text assumed the generator route when it named a bump. The targets and the library that reads their settings ship in one package. As of 2026-12-22 that package is still `0.1.0`, and no version on nuget.org carries the report yet.

**Why the report of a referenced project is sound.** A log changes only together with its assembly, and the application reads the one that lies beside the assembly it gets:

| Case | What the application's report says |
| --- | --- |
| The library is up to date and not compiled | The log of its last compile, which made the assembly in use. |
| The library is compiled again, the application is not | The new log: the application's build reads the logs also when its own compile is skipped. |
| The library's compile fails, or a later step does before the assembly is copied, and the application is then built alone (`--no-dependencies`) | The log of the assembly that is still in the output folder. |
| Two applications share a library | Both read the same log and each carries the library's diagnostics, named with its project. |
| The library has two target frameworks, and a library between uses the other one | The log of the framework the application gets. |
| `RunAnalyzers=false` on an up-to-date project | The kept log, because the assembly was made with the analyzer. A rebuild with that setting removes it. |

**What the list of projects can miss.** The SDK adds the projects behind a reference to `ProjectReference`, but not always: `DisableTransitiveProjectReferences` switches it off, `PrivateAssets="all"` hides a project, and NuGet of SDK 11.0.101 wrote an assets file without any project when the folder was reached through a symbolic link (macOS `/tmp`, 2026-12-22). That is why each project answers for its own references. The application's build also names the projects NuGet resolved (`_TransitiveProjectReferences`), without a log when nobody answered for them. What remains is a project that is reachable only through one without nami's targets, so it lies behind a project the report calls `unknown`.

**The answer.** `coverage.build_diagnostics` lists the projects as `projects[]` (`name`, `checked`, and `count` where checked) with `project_count`, and each diagnostic names its `project`. Where a project is unknown, `coverage_limits` holds `build_projects_unchecked` with the names and the change that would close the gap. The same kind says so when a report does not name its projects at all; that count is taken as the application's own project only. The MCP headline names the unknown projects too.

**What does not travel.** These stay in the build output only:

- `NAMI003`: the application exports through its own OpenTelemetry setup, so nami does not export at all.
- `NAMI004`: it stops the build.
- Projects of the solution the application does not reference, and references with `ReferenceOutputAssembly="false"` (analyzers, build tools, Aspire resources): they are not part of the application.
- NuGet packages and prebuilt assemblies (`<Reference>` with a `HintPath`): they arrive compiled, and no log of that compile comes with them. The report does not list them; the contract's descriptions say so.

A count of `0` means the build reported none in the checked projects. A missing count means no report came.

**Why these bounds.** Storage keeps `resource_json` on every span, log record and metric series, and `instrumentation_status` parses it per record for `resource_sdks`. So the build side caps the entries at 10 of 512 characters and the projects at 20 with names of 128, and the read side reads the report once, from the latest `resource_observations_at` row. Any sender can set these attributes, so the read side holds the same bounds: it lists at most 10 entries and 20 projects, cuts a longer entry or name, and takes a count above 2^53 − 1, which the contract cannot carry, as none.

**Cost and evidence, on macOS arm64 with SDK 11.0.101:**

- `NamiBuildDiagnostics` took about 300 ms in a new MSBuild node, where it is compiled, and 11 ms after (2026-12-21).
- A rebuild of `ANcpLua/Paperless`' `PaperlessServices.Tests` with its two referenced projects took 3.35, 3.32 and 3.73 s with the logs and 2.70, 2.76 and 3.22 s with `NamiExport=false`, which asks for none (2026-12-22, new MSBuild nodes, the runs alternating). That was the first version of the change. The final one was measured while other work kept the machine busy, and six runs each spread wider than the difference: 3.87 to 5.42 s with the logs, 3.81 to 5.23 s without. The logs took 3.7 MB in `obj`, most of it the list of every rule the compiler knows.
- `InstrumentationBuildReportTests` (Integration, 2026-12-22) builds an application with two libraries, one of them without the package, and a third behind the other. Under the JIT and published native it checks the count, the entries with their projects, and the list `Shop.Api: 2`, `Shop.Legacy: unknown`, `Shop.Assistant: 1`, `Shop.Domain: 0`. In between, the library silences its call: only the library is compiled again, and the application's report follows.
- The same class covers an application alone: two reported `NAMI005` (one in `Program.cs`, one in `Logging/Factory.cs`) and one `#pragma`-suppressed under the JIT and native; a clean build that sends `0` and no list; the project's own SARIF 1.0 log in its intermediate folder; a build with `RunAnalyzers=false` that sends no count; and `NamiExport=false`, which writes no setting. `BuildReport_CallsAProjectUnknown_WhereItsLogProvesNothing` covers a clean SARIF 1.0 log and a log outside the intermediate folder.
- By hand on a scratch solution (2026-12-22): two applications sharing their libraries in one solution build, a failed library compile followed by `--no-dependencies`, `RunAnalyzers=false` on an up-to-date build and on a rebuild, `DisableTransitiveProjectReferences=true`, `PrivateAssets="all"` on a project reference, a graph build with `-isolate`, a build through the `/tmp` link, `dotnet publish --no-build -p:PublishAot=true` after a build with the same runtime identifier, and what an independent reviewer had found wrong in the first version: a library with two target frameworks behind one that uses the other framework, analyzers removed after nami's target had looked, a compiler too old for the analyzer (`Microsoft.Net.Compilers.Toolset` 5.0.0, `CS9057`), two projects in one folder with one `obj`, a build that fails between compile and copy, and a graph publish with `-isolate`, with and without `NoBuild`.
- `InstrumentationStatusTests` checks the read side against the test oracle: `BuildDiagnostics_ComeFromTheLatestResource_AndTheLimitSaysWhyNoneCame` (the latest resource wins, at most 10 entries, a malformed entry is skipped, both unavailable messages, a report without projects) and `BuildDiagnostics_NameTheirProjects_AndTheLimitNamesTheUnknownOnes`.
- `InstrumentationStatus_ListsTheBuildReport_TheResourceCarries` (EndToEnd) checks the MCP answer and its headline.

**Read from a real application, 2026-12-22.** `ANcpLua/Paperless` `b27f71c` in a throwaway clone, against `Nami.Instrumentation` `0.1.0` packed from this change and a throwaway loopback nami (`Unsecured`, published native): SDK `11.0.101`, runtime `11.0.1`, `ANcpLua.NET.Sdk` `6.2.17`. Paperless' four applications reference no other project, so its test host `PaperlessServices.Tests`, built with `NamiExport=true`, stood for an application with references.

| Build | What `coverage.build_diagnostics` said |
| --- | --- |
| The package in all C# projects but the build script (Release, warnings as errors, 0 warnings) | `PaperlessREST`, `PaperlessServices`, `PaperlessUI.Vanilla` and `PaperlessUI.Blazor`: `count` 0, 1 project each. `PaperlessServices.Tests`: `count` 0, 3 projects, all checked. |
| The same with one `new LoggerFactory()` planted in `PaperlessServices` (Debug) | `PaperlessServices` and `PaperlessServices.Tests` both returned `count` 1: `NAMI005` in project `PaperlessServices` at `Planted.cs(5,46)`. |
| The package only in the test hosts (Debug) | `PaperlessServices.Tests`: `count` 0, 3 projects, `PaperlessServices` and `Paperless.TestSupport` not checked, and `build_projects_unchecked` naming both. |

`PaperlessREST` and `PaperlessServices` ended with exit code 134, as they do without their database and message queue, and their reports arrived before that. Nothing was committed to Paperless.

**Not tried:** MSBuild for .NET Framework, Visual Studio and Rider builds, Windows, and a referenced project in F# or Visual Basic, which nami's C# analyzer cannot check and which should therefore read `unknown`.

## How "ask for instrumentation" crosses the remote read-only boundary

Conclusion: nami stays a read-only remote advisor; the coding agent (Claude Code / Cowork) or developer applies code edits and rebuilds locally. For NativeAOT applications, new compile-time interceptors require a new build and publish ([`docs/next.md`](../next.md), [`docs/prd/nami.md`](../prd/nami.md)).

```mermaid
sequenceDiagram
    participant Agent as Claude (Claude Code / Claude.ai)
    participant MCP as nami MCP (read-only)
    participant Repo as App Repository & Build (local)

    Agent->>MCP: sources_status()
    MCP-->>Agent: services, signals (active/silent), snapshot_id
    Agent->>MCP: instrumentation_status(service, snapshot_id)
    MCP-->>Agent: observed scopes/versions, SDK, silent signals, build_diagnostics, coverage_limits
    opt Before writing or fixing OTel names
        Agent->>MCP: conventions_check(service or names, snapshot_id)
        MCP-->>Agent: status, replaced_by, specification age & changes_url
    end
    alt Claude Code / Cowork (has local repo)
        Agent->>Repo: dotnet build (NAMI001-NAMI005 not in build_diagnostics)
        Agent->>Repo: Edit .csproj / C# (minimal instrumentation change)
        Agent->>Repo: Rebuild / PublishAot (required for native interceptors)
        Agent->>Repo: Exercise failing path -> exports OTLP to nami
        Agent->>MCP: instrumentation_status(service) [fresh snapshot]
        MCP-->>Agent: confirms new scope / signal arrived
    else Claude.ai chat / desktop (remote connector)
        Agent-->>Agent: Draft exact .csproj / code patch from build_diagnostics, or a dotnet build check for developer
    end
```

### Investigation and instrumentation playbook ([`skills/nami-debug/SKILL.md`](../../skills/nami-debug/SKILL.md))

To counter text 1's failure mode (*"a model with good tools and no playbook still flails"*), the accompanying skill/playbook encodes five steps:

1. **Discover and pin a snapshot:** Call `sources_status`. Keep the returned `snapshot_id` and exact `service` name for follow-up calls so answers are mutually consistent.
2. **Check coverage before trusting absence:** Whenever a signal is `silent` or an expected dependency (database, HTTP client, AI model, MCP tool, logs) does not appear in `errors_recent` or `traces_slowest`, call `instrumentation_status(service, snapshot_id)` before concluding nothing happened.
3. **Separate telemetry silence from build-time gaps:**
   - If a signal is `silent` with no `last_seen` (for example `metrics` on `agy` `1.6.0`, or `logs` on a `.NET` app when `OTEL_LOGS_EXPORTER=none` or an `ILogger` root is not reached), state that nothing arrived and check whether that signal's exporter is wired (`Nami.Instrumentation` `0.1.0` ABI `2`+ exports `ILogger` records by default; see `NAMI005` and wholesale replacements such as `UseSerilog`).
   - If a library scope is absent on a .NET app using `Nami.Instrumentation`, read `coverage.build_diagnostics` first (since 2026-12-21, with the referenced projects since 2026-12-22); where the service carries no build report, `build_projects_unchecked` names the project in question, or `count` exceeds the listed entries, run `dotnet build` locally (when available) to check `NAMI001`-`NAMI005` (`NAMI002` flags unintercepted `IChatClient` shapes, agent runs and direct OpenAI `CompleteChat*` calls; `NAMI003` flags apps with their own `AddOpenTelemetry` / `Sdk.Create*` setup needing `AddSource("*")` + `AddMeter("*")` or `NamiExport`).
4. **Follow nami's listen -> switch on -> intercept rule ([`docs/specs/instrumentation.md`](instrumentation.md)):** Before adding manual spans or attributes, call `conventions_check` (and read `changes_url` when `status` is `superseded` or `check_upstream`, [decision 0005](../decisions/0005-every-answer-says-how-old-its-conventions-are.md)). Prefer enabling a library's own OpenTelemetry switch over wrapping it with duplicate spans.
5. **Rebuild and verify on a fresh snapshot:** After editing a .NET app (mandatory for NativeAOT binaries, which gain no new interceptors without a rebuild), rebuild, reproduce the operation, and call `instrumentation_status` *without* the old `snapshot_id` to confirm the expected scope arrived.

## Unverified assumptions and open limits

Recorded per `writing-documents` so open checks stay explicit:

1. **Query latency of scope grouping at scale:** Grouping `spans_at`, `logs_at`, and `metric_series_at` by `(scope_name, scope_version, scope_schema_url)` plus top-3 `sample_names` has not been timed on DuckDB `2.0.1`. Note that [`eng/scripts/tool_latency.py`](../../eng/scripts/tool_latency.py) as of 2026-12-16 hardcodes 7 tools, emits a single scope (`"tool_latency"`), and seeds zero metrics. *What settles it:* extend `tool_latency.py` with multi-scope spans and metric series and benchmark `instrumentation_status` at 20,000 / 60,000 / 120,000 spans in a follow-up benchmark.
2. **High scope cardinality under `ILogger` export:** In .NET's OpenTelemetry logging bridge (shipped in `Nami.Instrumentation` ABI `2`, PR #69 `bee6e48`, 2026-12-17; observed active across 13 scopes on `ANcpLua/Paperless`), each `ILogger<T>` category commonly becomes an OTLP `InstrumentationScope.name`, so larger ASP.NET Core apps can emit dozens to hundreds of distinct log scopes. Pagination via `PagedLists: ["scopes"]`, `signal`, and `scope_prefix` is designed for this and remains open to benchmark at high scope counts.
3. **Remote connector toolset selection in Claude.ai:** MCP `2026-07-28` is stateless; how Anthropic's directory connector surface supports switching toolsets (endpoint path/query parameters, OAuth scopes, or multiple connectors) has not been checked against Anthropic's connector docs as of 2026-12-16. *What settles it:* read Anthropic's current connector docs before building toolset toggles (Slice 1 joined the default 10-tool menu).
4. **Build-time coverage gaps on remote-only Claude.ai chat:** Since 2026-12-21 ([Fork 4 B](#build-time-diagnostics-over-otlp-fork-4-b)) a remote session reads the application project's `NAMI001`, `NAMI002` and `NAMI005` in `coverage.build_diagnostics`, and since 2026-12-22 those of the projects it references, with the unchecked ones named. `NAMI003`, `NAMI004` and projects compiled without the package still need `dotnet build` in the repository. `ANcpLua/Paperless` was read on 2026-12-22. Not measured yet: a build on MSBuild for .NET Framework (Visual Studio), where `RoslynCodeTaskFactory` compiles the task, which keeps to netstandard 2.0 APIs. *What settles it:* build there and read `instrumentation_status`.
5. **Which Claude clients read the MCP skill `nami-debug`:** As of 2026-12-21 one client was measured, Claude Code `2.1.353`, over both transports:
   - **stdio**, against a locally built `nami-mcp`: an interactive session called `skills/list`, listed `/nami:nami-debug` and read `skill://nami-debug/SKILL.md` when it was invoked; `claude -p` of the same version called `resources/list` and `tools/list` but not `skills/list`.
   - **Streamable HTTP**, against the Mac's `nami-mac` rebuilt on `c78ce52` (`serverInfo` `nami` `0.1.0`, `127.0.0.1:5100/mcp`, read key in `x-otlp-api-key`), measured 2026-12-21 between 18:05 and 18:08 UTC. Server first: `server/discover` with `MCP-Protocol-Version: 2026-07-28` returned `supportedVersions: ["2026-07-28"]`, declared `io.modelcontextprotocol/skills` (`{"directoryRead": true}`) and named itself in `_meta["io.modelcontextprotocol/serverInfo"]`. The request was answered only with the per-request `_meta` envelope and an `Mcp-Method: server/discover` header: without `_meta` the server answered `400` (`-32602`), without the header `400` (`-32020`). Of the envelope's keys `@modelcontextprotocol/server` `2.6.0` requires `io.modelcontextprotocol/protocolVersion` and `io.modelcontextprotocol/clientCapabilities` (`REQUIRED_ENVELOPE_KEYS`); `io.modelcontextprotocol/clientInfo` is optional. A legacy `initialize` with `2025-11-25` is still answered and declares the same extension. Client second: an interactive session run in tmux, with nami added at local scope in a scratch directory and removed afterwards, showed no trust or approval prompt. It ran with bypass permissions, and the documentation names an approval prompt for project-scoped servers from `.mcp.json`, not for local scope. Its MCP log (`~/Library/Caches/claude-cli-nodejs/<project>/mcp-logs-nami/*.jsonl`) records `protocolEra: "modern"` and `negotiatedProtocolVersion: "2026-07-28"`, and its `/mcp` page shows `Protocol: 2026-07-28` and `10 tools · 1 resource · 1 skill`. Then the session found one skill via `skills/list`, listed `/nami:nami-debug` in the `/` menu, loaded it from `skill://nami-debug/SKILL.md` when invoked, and answered with the file's first heading verbatim.

   Claude Code's documentation, read on 2026-12-21 at [code.claude.com/docs/en/mcp](https://code.claude.com/docs/en/mcp), agrees with both results. MCP skills need `v2.1.331` or later and run in interactive terminal, VS Code and Desktop sessions, not in `claude -p`, GitHub Actions or the Agent SDK. Since `v2.1.323` Claude Code asks HTTP and stdio servers for revision `2026-07-28`. The troubleshooting table points a missing **Protocol** row on the `/mcp` page to a server without `2026-07-28`. Claude.ai on the web and in the desktop app through a remote connector, and Cowork, have not been measured. *What settles it:* connect each of them to a nami that serves the skill and record whether it lists `nami:nami-debug`. Until then remote connector users have MCP `instructions` for certain, and the skill where their client reads it.

## Product forks for Alexander's confirmation

Confirmed by Alexander on 2026-12-16 (**all 7 forks: `1A`–`7A`**; Slice 1 shipped in PR #56):

1. **Tool wire name — Confirmed: Option A (`1A`)**
   - **Option A (confirmed, 2026-12-16):** `instrumentation_status` — parallels `sources_status`, directly answers the coverage question, and naturally holds scopes, silent signals, SDK identity, and any future Slice-2 build metadata. **Requirement for Goal 2:** the tool description must explicitly state `"as observed over OTLP"` so agents do not mistake it for source-code inspection.
   - **Option B (not chosen):** `scopes_status` or `scopes_list` — shorter, plural noun matching all nine existing tools, and signals OTLP scopes without implying source-code inspection.
2. **Required vs optional `service` (pagination shape) — Confirmed: Option A (`2A`)**
   - **Option A (confirmed, 2026-12-16):** Required `service` (`Single: true, PagedLists: ["scopes"]`, matching `traces_get` and `sessions_get`), returning one service's `signals`, `resource_sdks`, `coverage_limits`, and paginated `scopes` with zero `ToolPaginator.cs` changes.
   - **Option B (not chosen):** Optional `service` (`Single: false`, matching the other seven list/search tools), returning a flat paginated `scopes` array carrying `service` on each row and leaving per-service silent signals to `sources_status`.
3. **Toolset placement — Confirmed: Option A (`3A`)**
   - **Option A (confirmed for Slice 1, 2026-12-16):** Join the default flat tool list (10 tools total), keeping `HostTransportTests`'s single cross-transport `tools/list` golden until the catalog grows past ~12 tools and Anthropic's remote-connector toolset-selection mechanism is verified.
   - **Option B (not chosen):** Introduce CLI/HTTP toolset filtering (`core`, `instrumentation`, `sessions`) in Slice 1 (requires checking Anthropic's remote connector behavior first and updating `HostTransportTests`).
4. **Slice 1 scope and build-time `NAMI001`-`NAMI003` over OTLP — Confirmed: Option A (`4A`) for Saturday; Option B is the first candidate after Sunday**
   - **Option A (confirmed 2026-12-16; shipped in PR #56):** Ship Slice 1 strictly over already-stored DuckDB columns (zero storage schema change, zero `Nami.Instrumentation` ABI change) and leave `NAMI001`-`NAMI003` to local `dotnet build` + playbook for now.
   - **Option B (ordered by Alexander on 2026-12-21, built as [Fork 4 B](#build-time-diagnostics-over-otlp-fork-4-b); first candidate after Sunday on 2026-12-16):** Stamp compilation-time `NAMI001`-`NAMI003` and `NAMI005` summaries into Weaver-registered `nami.*` OTLP resource attributes (bumping `InstrumentationAbi` past its current version — `"3"` as of 2026-12-17; originally noted as `1` to `2` on 2026-12-16). Recorded as the first post-Sunday candidate because the directory connector is remote-only and its users never see build diagnostics; decided on 2026-12-21, by another route (no generator summary, no ABI bump).
   - **Option C (not chosen):** Defer Slice 1 until DuckDB scope reporting and OTLP build-metadata emission ship together.
5. **Convention-age / outdated-name summary inline vs separate `conventions_check` — Confirmed: Option A (`5A`)**
   - **Option A (confirmed, 2026-12-16):** Keep `instrumentation_status` free of semantic-convention verdicts; agents pivot to `conventions_check` on the same `service` and `snapshot_id`. Avoids duplicating Decision 0005's `SpecificationState` block on every page and keeps blades single-purpose (text 2; `conventions.json` covers attributes, metrics, spans, and events rather than scope names).
   - **Option B (not chosen):** Add `outdated_name_count` per scope and attach `specifications: SpecificationState[]` inline on every `instrumentation_status` page (required by [decision 0005](../decisions/0005-every-answer-says-how-old-its-conventions-are.md) whenever convention judgments appear).
6. **Investigation and instrumentation playbook location — Confirmed: Option A (`6A`)**
   - **Option A (confirmed, 2026-12-16):** Author the full playbook as a skill inside `ANcpLua/nami` (for example `skills/nami-debug/SKILL.md`, ready for the skills-only Claude plugin planned in decisions [0001](../decisions/0001-remote-connector-and-who-pays.md) and [0003](../decisions/0003-the-listing-is-a-capped-hosted-service.md) and [`docs/checklist.md`](../checklist.md)) **and** update MCP `instructions` in [`src/nami.mcp/src/server.ts`](../../src/nami.mcp/src/server.ts) with a concise 3–4 sentence summary for remote Claude.ai chat users who connect without installing a plugin.
   - **Option B (not chosen):** Keep workflow guidance in MCP `instructions` and tool descriptions until the skills-only plugin is built.
   - **Option C (not chosen):** Host the skill in `ANcpLua/claude-skills` (marketplace-synced to Claude) alongside updated MCP `instructions` — note this diverges from Decisions 0001/0003 (`docs/checklist.md`), which package the skills-only plugin with nami's directory listing.
7. **Read-only boundary for Step 1 (`docs/next.md` `"kommt per tool über mcp"`) — Confirmed: Option A (`7A`)**
   - **Option A (confirmed, 2026-12-16):** Confirm that asking for instrumentation over MCP means nami diagnoses coverage gaps and recommends the minimal change over read-only MCP (`readOnlyHint: true`, PRD T10, Decision 0001), while the coding agent or developer edits code and rebuilds locally (mandatory for NativeAOT).
   - **Option B (not chosen):** Explore a separate local-only or write-capable orchestration mechanism outside the remote read-only connector (requires revisiting PRD T10 and Decision 0001).
