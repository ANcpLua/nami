# Start here: what nami is for, what works, what comes next

As of 2027-01-01, after `personal_numbers` of `sources_status` and numbers of people replaced on arrival, after `repeated_call` of `traces_slowest`, which names a call a slow trace made over and over, after `changed_at` of `errors_recent` and `interfaces_status`, which says whether a fix helped (2027-01-01, under "What works"), after `interfaces_status`, the 11th tool, which says which interface or job is broken, since when and on which side (2026-12-30, under "What works"), after three read tools stopped repeating a service's long name for every row (2026-12-26, under "What works"), after `traces_get` uncovered self-time (`self_time_ns`), `logs_search` opt-in structured `attributes`, and Step 1 empirical tool-use baseline (2026-12-25, under "What works" and "Next steps"), after the `Nami.Instrumentation` audit fixes and transitive `ProjectReference` verification (2026-12-25, under "What works"), after hosted downtime `not_recorded` reporting and wave cursor pagination, truncation and incomplete-window caveats (2026-12-25, under "What works"), after the errors that programs write into their logs (2026-12-23, under "What works"), after what a stranger meets first in the hosted mode (2026-12-23, under "What works"), after the test claims that say only what nami saw (2026-12-22, under "What works"), after the pages and the sample project of the hosted mode (2026-12-22, under "What works"), after the hosted mode for strangers (2026-12-22, under "What works"), after the answers were made to cost fewer tokens (2026-12-22, under "What works"), after the bound on what one export comes to in the store (2026-12-22, under "What works"), after the tools were made ready for the Claude Directory (2026-12-22, under "What works"), after nami's own sign-in on `/mcp` (2026-12-22, under "What works"), after the build's NAMI diagnostics over OTLP for an application and the projects it references (Fork 4 B, 2026-12-21 and 2026-12-22, under "What works") and the MCP skill `nami-debug` (2026-12-21, under "What works"), and of 2026-12-18, after `Nami.Instrumentation` packaging and generator/runtime ABI versioning (step 2, now ABI `3`), real-app trials on `ANcpLua/Paperless` (`145b2c8` and `4b5befe`, step 3), and Step 1 Slice 1 through PR #86 (`b5183e7`: `instrumentation_status`, GenAI sessions with `telemetry_source`/`unobserved_fields`, `ILogger` + `UnhandledException` OTLP log export, `Microsoft.Agents.AI` `invoke_agent`, multi-root `root_count`, `session_id` GenAI pivoting, and live dogfooding fixes under Alexander's confirmed forks `1A`–`7A` in [specs/agent-tools.md](specs/agent-tools.md)). Written for the next agent, whichever model it is, so that nobody needs an old chat to go on. When you finish a step, change this file in the same pull request: a list that is wrong is worse than none.

## The whole goal: five points Alexander set on 2026-12-16

Every step below serves one of them. A change that serves none is not needed.

1. **Public, for every Claude user.** nami is listed in the Claude Directory. Its connector form takes remote servers
   only, so nami cannot reach the user's files. The portal says a review "can take a few weeks, and approval isn't
   guaranteed" (read 2026-11-26): the date below is for nami, not for the listing. Only Alexander can submit.
2. **It does what it promises and no more.** If nami is bad at something, it says so. "Nothing arrived" is an answer
   nami can give; "nothing happened" is not, because it sees only what was sent.
3. **It takes from the agent what the agent would otherwise make up.** An agent has no sense of time and adds up long
   lists badly. nami measures and calculates, and returns the result with what it was calculated from.
4. **An agent can look at itself.** What it did, how long it took, what it cost, what failed. Measured facts about a
   session, nothing about an inner life.
5. **Agents can extend nami without making it drift.** What an agent adds comes from a source that is checked by a
   machine and carries its version and date. A conclusion someone wrote down by hand is what drifts.

Alexander calls all five impossible. One to four are work. Five is the hard one, and how an agent extends a hosted nami
is not designed.

## What nami is for, in Alexander's words (2026-12-16 and 2026-12-22)

- "es gint nur ein ziel mach das es für agenten ein nützliches tool ist"
- "Nami soll Agenten verlässliche, zusammenhängende und semantisch korrekte Beobachtungsdaten liefern – ohne dass die
  Agenten dafür ihrerseits riesige Mengen an Kontext und Integrationswissen benötigen."
- "ich will das du verhinderst dass nami seinen agenten etwas als verbindliche wahrheit präsentiert, obwohl sich die
  zugrunde liegende Spezifikation inzwischen geändert haben könnte."
- nami should "instrument the correct tools when asked for information by given agent". Nothing is instrumented
  unasked; the request "kommt per tool über mcp".
- "yup die message ist so einfach einfach das was euch am besten tut nicht 1000, 10 oder 100, oder?" (typed on
  2026-12-22, about the number of tools). It has a limit, in this file's words: agents measure and propose, and none
  widens its own tools or rights because it would serve an agent. Alexander decides.
- "genau das muss nami dir sagen das was du nicht weißt" (typed on 2026-12-22, after an agent admitted that it asks only when
  it knows that something is missing), and "alles was claude--help dir gibt braucht nami nicht grob gesagt" (typed the same
  day). In this file's words: nami is for what an agent cannot know from the code, the tests and its own transcript, and what
  nami observed. What Claude Code can look up by itself is no reason for a new tool or a promise on the start page.
- The question that stood open for a year: automatic .NET instrumentation "without a CLR profiler, without runtime IL
  rewriting, and without depending on JIT-based interception, while still supporting NativeAOT".

- "nami is finished 24.12." This is the goal, not a promise. Alexander decides what "finished" includes. The core
  conventions 1.46.0, which were not part of the date because they waited for GenAI, are in since 2026-12-19.

Alexander prefers a plain list of what works, what does not and what nobody has tried over "it works".

## What works

- `conventions_check` judges OpenTelemetry names and says how old its own answer is
  ([decision 0005](decisions/0005-every-answer-says-how-old-its-conventions-are.md)). Renovate records new upstream
  releases in `registry/upstream.json`.
- `nami-mcp keys` (2026-12-25, asked for by Alexander that day: agy and Claude can each get themselves a key, and a log says who
  configured what where): `list`, `add`, `rotate` and `revoke` for the keys in `NAMI_OTLP_PROJECT_KEYS`, in
  `src/nami.mcp/src/keys.ts`; the README says how. `KeysCommandTests` runs it against a stand-in that reads its keys only when
  it is started again: a program always has a key nami takes, a failed change leaves everything as it was, and no key is
  shown. That day the command revoked the shared key on the Mac.
- `traces_get` uncovered self-time and `logs_search` structured attributes (2026-12-25, Goal 3): every span in
  `traces_get` with at least one stored direct child span now carries `self_time_ns` (serialized as a decimal
  nanosecond string like `duration_ns`: wall time within the span not covered by any direct child, merging overlapping
  child intervals, clipping children to the parent's bounds, and ignoring self-referencing spans where
  `parent_span_id == span_id`, computed across the full trace before pagination; leaf spans omit `self_time_ns`).
  `logs_search` now returns structured log `attributes` (when present, credential-redacted, value-shortened via
  `ToolAnswerRedactor`, and trimmed with `omitted.attributes` when needed to fit `max_bytes`) when `fields` names
  `"attributes"`, while leaving default `logs_search` responses unchanged and lean (`TraceTablesTests` exercises
  `NamiToolService` directly, sharing `TracesGetTool.BuildTrace` with `ToolOracle.TracesGet`; `RecordedExceptionsTests`
  verifies `logs_search` opt-in `attributes`, redaction, `omitted.attributes` trimming, and `ToolOracle` parity, while
  shared `ToolAnswerRedactor` tests such as `AnswerSizeTests` cover value shortening).
- The wave (2026-12-23, updated 2026-12-25, [specification](specs/wave.md)): a mod for Claude Code that asks the connected nami after each command that
  ran, with each message and before Claude ends such a turn, and tells Claude in one line how many new errors and error logs the program recorded, whether answers were truncated, missed (`not_recorded`), or incomplete (other than a lone unobserved signal), or that nami has no telemetry
  of that service. Claude Code installs it from this repository. Since 2027-01-01 `/wave` says whether a nami is connected and a service named, and when it was last asked.
- `Nami.Instrumentation` audit fixes and transitive `ProjectReference` verification (2026-12-25,
  [specification](specs/instrumentation.md)): parallel `FlushProviders` with a shared 5 s `JoinRemaining` wall-clock
  budget and `s_gate` serialization (`Stop` flushes logs and traces in parallel and lets `sdk.Dispose()` perform the
  single final metric export while keeping POSIX signal handlers registered until `FlushAndDispose` completes),
  `RegisterSignals` resilience (`PlatformNotSupportedException`/`IOException`/`TypeInitializationException`),
  `WebApplicationBuilder` `ConfigureContainer<object>` ordering, `ReportedModelCall` fresh-root handling, `NAMI003`
  expression-tree guard, tightened `InsideChatClient` (`NAMI002` in static helpers and non-`IChatClient` nested types),
  `AsyncLocal` target clearing, analyzer-gated `InterceptorsNamespaces`, OS-aware `ErrorLog` path comparison, and
  `InstrumentationTransitiveTests` (`PrivateAssets="none"` under JIT and NativeAOT; default `PrivateAssets` +
  `NamiExport=false` opt-out, removed-analyzer `_NamiFindAnalyzer` gating, `PrivateAssets="all"`, and direct-app
  inherited/stripped/plain middle-library chains under JIT).
- One thin slice of automatic instrumentation ([specification](specs/instrumentation.md)): a .NET app that reaches its
  model through Microsoft.Extensions.AI, with MCP tools and HTTP, sends one connected trace without a line of telemetry.
  One sample, published native, proves it.
- Local NuGet package `Nami.Instrumentation` (`0.1.0`, packed into `artifacts/package/<configuration>/` on build,
  not published to nuget.org): bundles `lib/net11.0/Nami.Instrumentation.dll` (with XML docs and `.snupkg`),
  `analyzers/dotnet/cs/Nami.Instrumentation.Generators.dll`, `buildTransitive/Nami.Instrumentation.targets`
  (appends `Nami.Instrumentation.Generated` to `InterceptorsNamespaces` before `CoreCompile` only when
  `Nami.Instrumentation.Generators` is in `@(Analyzer)`, and exposes `NamiExport`, `IsTestProject`, and
  `IsTestingPlatformApplication`), `buildTransitive/NamiBuildDiagnostics.cs.txt`, `README.md`, and `OpenTelemetry.Exporter.OpenTelemetryProtocol` as its only NuGet dependency.
  `samples/Nami.Uninstrumented/Nami.Uninstrumented.csproj` references only this package (no project references, no
  `build.props` import) and publishes native end-to-end against nami; `InstrumentationGeneratorTests` and
  `InstrumentationExportTests` consume the packed `.nupkg` the same way.
- Generator/runtime ABI versioning (ABI `3` as of 2026-12-17, shared single source in `src/nami.instrumentation/InstrumentationAbi.cs`,
  stamped as `[assembly: AssemblyMetadata("Nami.Instrumentation.AbiVersion", "3")]` on both assemblies): a mismatch
  at compile time (wrong ABI version, missing ABI metadata, or renamed runtime type) stops the build with
  non-configurable `error NAMI004` naming both `Nami.Instrumentation.Generators` and `Nami.Instrumentation` with
  their versions, skips incompatible code generation, and holds even with `TreatWarningsAsErrors=false`,
  `RunAnalyzers=false`, or `OutputType=Library`.
- Real-app integration on `ANcpLua/Paperless` (`145b2c8`, measured 2026-12-16 with .NET SDK `11.0.101`, runtime /
  ASP.NET Core / EF Core `11.0.1`, `ANcpLua.NET.Sdk` `6.2.10`, `Nami.Instrumentation` `0.1.0`, `OpenTelemetry`
  `1.22.0`, `Microsoft.Extensions.ApiDescription.Server` `11.0.1`, `Npgsql` `11.0.0`, `RabbitMQ.Client` `7.3.1`,
  `Yarp.ReverseProxy` `2.3.0`, `xunit.v3.mtp-v2` `4.0.4`, `Microsoft.Testing.Platform` `2.5.3`):
  - Zero-code build integration into an external multi-project .NET 11 solution (`Paperless.slnx`, Release
    `TreatWarningsAsErrors`): 0 warnings, 0 errors.
  - Build-time OpenAPI generation (`GetDocument.Insider`, `Microsoft.Extensions.ApiDescription.Server` `11.0.1`)
    sends 0 OTLP requests (fixed in PR #47 `dddbbbf`: `NamiStartup` skips export when `Assembly.GetEntryAssembly()`
    is another assembly unless `NamiExport=true`).
  - Test projects stay silent by default (`IsTestProject=true` or `IsTestingPlatformApplication=true`, covering
    `xunit.v3.mtp-v2` `4.0.4`, `MSTest` `4.5.3`, `MSTest.Sdk` `4.5.2`, `MTP` `2.5.3`) unless `NamiExport=true`, and
    receive no false `NAMI003` (fixed in PR #51 `f5a6102`).
  - HTTP 200/404 traces for ASP.NET Core `11.0.1` (`PaperlessUI.Vanilla` with `Yarp.ReverseProxy` `2.3.0`,
    `PaperlessUI.Blazor` with Razor Components), startup-crash exception and metric flushes (`PaperlessREST` without
    Postgres / `Npgsql` `11.0.0`, `PaperlessServices` without RabbitMQ / `RabbitMQ.Client` `7.3.1`), periodic
    Blazor/Vanilla metrics (`OTEL_METRIC_EXPORT_INTERVAL`, default 60s in `OpenTelemetry` `1.22.0`; verified live at
    5s and on `SIGTERM`), and `conventions_check` reported 0 deprecated/removed across 194 examined names.
- Goal-2 `Freshness` fix (PR #52 `d183026`, 2026-12-16): `Freshness.watermark` is nullable (`Min` over observed
  signals, never fabricated `1970-01-01T00:00:00+00:00`), and `unobserved_signals` / `lagging_signals` distinguish
  never-arrived signals ("nothing arrived") from real ingestion lag ("ask again after ingestion catches up").
- `instrumentation_status` (10th read-only MCP tool, Step 1 Slice 1 — PR #56 `fcec15c`, refined in PR #59 `d62515c`,
  PR #61 `5015a61`, and PR #63 `40746e1`, 2026-12-17): reports per-service observed scopes, versions, sample names,
  resource SDK metadata (ordered by recency before the 16-entry cap), active/silent signals, and explicit
  `coverage_limits` (7 `kind` values then, 8 since `build_projects_unchecked` on 2026-12-22, including `signal_never_seen`, `signal_no_matching_events_in_window`, and
  `build_diagnostics_unavailable`), accompanied by [skills/nami-debug/SKILL.md](../skills/nami-debug/SKILL.md) and a
  compact 10-tool MCP `instructions` summary in `src/nami.mcp/src/server.ts`. Verified live on `nami-mac` (`0085ed1`,
  2026-12-17) against `agy` `1.5.32` (`antigravity.language_server`, traces + trace-linked logs,
  `unobserved_signals: ["metrics"]`, no `.NET` `dotnet build` headline noise); `conventions_check` on the same live
  data reports `checked_count: 38` and accurately flags `agy`'s `gen_ai.usage.cache_creation.input_tokens` as
  `removed` (`replaced_by: gen_ai.usage.cache_write.input_tokens`, GenAI `c88deb28`), `event.name` as `deprecated`
  (core `v1.45.0`), and `gen_ai.server.time_to_first_token_ms` as `unknown` (custom attribute; GenAI `c88deb28`
  defines the `gen_ai.server.time_to_first_token` histogram metric in seconds).
- Goal-2/3/4 tool polish verified live on `nami-mac` (`0085ed1`, 2026-12-17):
  - `sessions_search` and `sessions_get` aggregate standard OpenTelemetry GenAI conversation spans
    (`gen_ai.conversation.id`, `chat`, `execute_tool`, `invoke_agent`) alongside Claude Code log sessions without
    double-counting Claude Code (PR #62 `4fabab6`; verified live on `agy-workeropus` session `1198d919`:
    `claude-sonnet-5-5-medium`, `308,114` input / `9,934` output / `1,715,637` cache-read tokens, `19` ordered
    `tool_calls`, `1` failure).
  - `since` accepts ISO-8601 durations without years/months (`PT15M`, `PT24H`, `P1D`) alongside `-15m` and RFC 3339
    timestamps; `max_bytes` can change between paginated `cursor` calls (`4096 -> 16384` verified live on
    `sessions_get`); generic tool headlines (`headline()` in `server.ts`, covering all tools except the dedicated
    `conventions_check` and `instrumentation_status` formatters) explicitly print `X of Y results (truncated)` or
    `1 result (truncated)` when `freshness.truncated` is true; and `traces_slowest` / `traces_get` set
    `root_missing: true` when no parentless root span has arrived (PR #59 `d62515c`, PR #63 `40746e1`).
  - `changes_recent` suppresses multi-instance rolling-upgrade version flapping with a 15-minute coexistence window
    (PR #60 `af61b33`; collapsed live 24h `claude-code` `2.1.347`/`2.1.348` output from `1,010` flip-flop rows to `11`
    version transitions). Since the follow-up fix (2026-12-17) a stored resource row's values hold until the service's
    next row, because storage writes a row only when the resource changes: a version steady for hours no longer
    reads as gone when a rolling upgrade starts, and a switch back within 15 minutes is listed once that window has
    passed, dated when it happened.
- Session sources say what they cannot see (2026-12-17): every `sessions_search` row and `sessions_get` session
  carries `telemetry_source` (`claude_code_logs`, `genai_spans`, or `bare_logs` for other logs that carry only
  `session.id`, such as hook or test logs) and `unobserved_fields`, the fields nami does not observe for that source:
  for `genai_spans` (such as `agy`) `effort`, `efforts`, `cost_usd_micros`, `command` (`commands` until 2026-12-22), `commits` and `test_claims`;
  for `bare_logs` every model, token, cost, effort and tool field. A `0` or an empty array there means "unobserved",
  not "none". The source describes the whole session, also when its Claude Code events or GenAI spans lie outside the
  window or behind a filter, so both tools name the same source. Bare `session.id` logs still appear without a
  `service` filter, now labelled. The MCP headline prints `telemetry_source` and writes `unobserved` for such a field
  instead of `cost_usd_micros=0`; an empty result no longer suggests a listed id that does not exist and points to
  widening `since`, dropping filters or `sources_status`. Build-time wording names `NAMI001-NAMI005`.
- `Nami.Instrumentation` ABI 2 on `ANcpLua/Paperless` `145b2c8`, 2026-12-17 (reported by the orchestrating Neon session,
  not re-measured here): all 6 C# projects built with 0 warnings and 0 errors, `GetDocument.Insider` stayed silent,
  `PaperlessUI.Vanilla` and `PaperlessUI.Blazor` both showed traces, metrics and logs `active` across 13 scopes, and
  `conventions_check` reported 0 findings across 109 and 103 names.
- `Nami.Instrumentation` ABI 3 (`0.1.0`, packed from `fd2487d`) on `ANcpLua/Paperless` `4b5befe`, measured 2026-12-18
  against an isolated loopback `nami` build (`Unsecured`, SDK `11.0.101`, runtime `11.0.1`, `ANcpLua.NET.Sdk` `6.2.16`):
  - Release build with `TreatWarningsAsErrors=true` across all 8 C# projects: 0 warnings, 0 errors, 0 `NAMI001`–`NAMI005`.
    `GetDocument.Insider` and 297 unit tests (`223` in `PaperlessREST.Tests`, `74` in `PaperlessServices.Tests`) sent 0 OTLP requests.
  - Live `PaperlessUI.Vanilla` (17 scopes) and `PaperlessUI.Blazor` (14 scopes) reported `traces`, `metrics` and `logs`
    `active` (`8` `ILogger` records each, carrying category scope names and `IncludeScopes` `RequestPath` attributes);
    crashing `PaperlessREST` (exit 134 without Postgres) flushed traces, metrics, and (`Debug` rerun) `7` `ILogger` records.
  - `Private.InternalDiagnostics.*` (`MsQuic`) came out at 0 scopes and 0 records across all 4 services (`scope_prefix="Private."`),
    while `otel.sdk.experimental` `1.22.0` stayed present in all 4 services.
  - `conventions_check`: `Vanilla` 85 names (0 findings), `Blazor` 73 names (0 findings), `PaperlessREST` 51/63 names
    (1 deprecated metric `db.client.connection.max` → `db.client.connection.limit` from `Npgsql` `11.0.0`; 0 removed/unknown).
- Phase 2 live dogfooding fixes, `UnhandledException` crash log, and live re-verification on `nami-mac` (`b5183e7`, measured 2026-12-18T20:58Z, snapshot `9360ac56`, `contract_revision: sha256:d3379c140ea241e4a6be05ae79ac8d8aab9d8e0349fc1cdb86f2566d15c6601e`):
  - **PR #83 (`9d4b8c9`, Paket A, zero contract change):** `sessions_search` resolves `telemetry_source` against unfiltered snapshot watermarks for parity with `sessions_get` while marking all 15 service-filtered / `bare_logs` fields unobserved; historical `claude_code_logs` sessions without Bash `tool_parameters` list `["commands","commits","test_claims"]` (`command` since 2026-12-22) in `unobserved_fields`; `sessions_get` and `traces_get` truncated headlines print `N of M tool_calls/spans (truncated)`; `not_found` errors name active `service`/`session_id`/`attributes` filters; empty-coverage `instrumentation_status` headlines advise widening `since` or dropping filters; and the `unobserved_fields` projection caveat checks the full returned page without firing falsely on all-observed non-zero rows.
  - **PR #84 (`05cd92b`, `Nami.Instrumentation`):** `AppDomain.CurrentDomain.UnhandledException` emits a `LogLevel.Critical` OTLP `exception` log record (`EventId(0, "exception")`, with a type-only fallback if `Exception.Message`/`ToString()` throws) before `try/finally Flush()`, backed by crashing child-process and NativeAOT integration tests.
  - **PR #85 (`7f86133`) & PR #86 (`b5183e7`, contract + storage):** `SlowTrace` and `Trace` expose optional `root_count` when more than one parentless span shares a `trace_id` (MCP headlines print `root_count=N` and `multiple roots (N parentless spans share this trace_id);`, with `duration_ms`/`duration_ns` documented as the full-span envelope across all stored spans); top-level `session_id` matches JSON-string `gen_ai.conversation.id` across read tools while explicit `attributes: [{key: "session.id", ...}]` stays strictly exact-key.
  - Rebuilt local `com.ancplua.nami-mac` on `b5183e7` (with rotated `ingest-key` and `OTEL_LOG_TOOL_DETAILS=1` enabled in `~/.claude/settings.json`) and verified all 9 checks live (F1–F8 + PR #86 exact-key `attributes[{key:"session.id"}]`, 9/9 PASS).
- Live Railway hosted `nami` (`f25a0a5`) + full 7-service `ANcpLua/Paperless` (`4b5befe`) ABI 3 + PR #84 trial, measured 2026-12-18 (ephemeral project `nami-paperless-trial`, deleted cleanly after capture; zero commits to `Paperless` `main`):
  - Deployed `nami` with persistent Railway Volume mounted at `/data`, `RAILWAY_RUN_UID=0`, `NAMI_BIND_ADDRESS=::`, `overlapSeconds=0`, `drainingSeconds=60`, `NAMI_OTLP_AUTH_MODE=ApiKey`, and `NAMI_OTLP_PROJECT_KEYS` interpolating `${{NAMI_INGEST_KEY}}` and `${{NAMI_READ_KEY}}`, alongside PostgreSQL 19, RabbitMQ 4.4.2, MinIO, Elasticsearch 9.6.0, `paperless-rest`, and `paperless-services` (both referencing only local `Nami.Instrumentation` `0.1.0` ABI 3 with zero telemetry code).
  - Proven live invariants: (1) DuckDB `/data/nami.duckdb` + WAL (`1.8 MB`) persisted cleanly across `railway restart --service nami --yes` with zero manual `chown` and `/health` returning `200 healthy` (`3.49 ms`); (2) Railway's `${{...}}` interpolation inside `NAMI_OTLP_PROJECT_KEYS` JSON worked out of the box, letting sibling services reference `${{nami.NAMI_INGEST_KEY}}` directly while public HTTPS `/mcp` returned `401` (no key), `403` (ingest key), and `200` (read key); (3) IPv6 private-network OTLP ingestion (`http://${{nami.RAILWAY_PRIVATE_DOMAIN}}:4318`) delivered traces, metrics, and logs from both services.
  - Real `sample.pdf` upload completed end-to-end OCR (`Completed`, `"Paperless e2e fixture"`), producing a 6-span cross-service trace (`06ca411d`, `552.85 ms`: `POST /api/v1/documents/` → MinIO → Postgres `INSERT` → RabbitMQ `publish`/`deliver` in `paperless-services`), and an intentional background-thread crash proved PR #84's live `Critical` `UnhandledException` OTLP log record (`scope: Nami.Instrumentation.NamiInstrumentation`, `errors_recent` `error_type=InvalidOperationException`) persisted across `nami`'s restart.
  - Independent read-only Claude Sonnet 5.5 verification over public HTTPS `/mcp` (`snapshot 097c256f`): all 6 signals (`traces`, `metrics`, `logs` on `paperless-rest` 45 scopes / 1,252 records and `paperless-services` 24 scopes / 99 records) active, `Private.InternalDiagnostics.*` = `0`, `otel.sdk.experimental` retained (`1.22.0`), `conventions_check` 179 + 111 names (0 removed/unknown, 8 upstream library deprecations surfaced), and root-caused a live Elasticsearch `connection_refused` 500 trace (`a00d01cb`).
  - Standalone Railway deployment guide added in [deploy-railway.md](deploy-railway.md) and multi-arch (`linux/amd64` + `linux/arm64`) GHCR publish added to [`.github/workflows/container.yml`](../.github/workflows/container.yml) for the Railway OSS Partner template track.
- OTLP client-abort and transport-timeout handling (PR #53 `457a5c3`, test hardened in PR #61 `5015a61`, 2026-12-17):
  `CollectorEndpointExtensions.cs` handles client disconnects and truncated-body `BadHttpRequestException`s cleanly
  instead of logging `400` decode-error stack traces.
- PR #39 commit `9da919b` (`ChatClientFlow.cs`, `InstrumentationAnalyzer.cs`) was reviewed by two Neon reviewers on
  2026-12-16 (PR #49 `bb8177f`), and a second-model Claude review (`@worker98endless`, 2026-12-17) of PRs #47–#59
  caught and fixed the generic/interface `NAMI002` regression, filtered backdated `instrumentation_status` wording,
  SDK recency cap, and `WindowSpec.ResolveStart` overflow (PR #61 `5015a61`, PR #63 `40746e1`); test helpers were
  deduplicated and legacy `CollectionAssert` calls migrated to MSTest 4.5 `Assert.AreSequenceEqual` in PR #64
  (`0085ed1`).
- The investigation playbook ships inside nami (2026-12-21): `nami-mcp` serves
  [skills/nami-debug/SKILL.md](../skills/nami-debug/SKILL.md) as the MCP skill `nami-debug` through the Skills extension
  (`io.modelcontextprotocol/skills`, SEP-2640, `@modelcontextprotocol/server` `2.6.0`), compiled into the binary from that
  one file by `src/nami.mcp/src/skills.ts`. A client that implements the extension gets the playbook from the server
  over stdio or Streamable HTTP without installing a plugin (goal 1), and what it gets is the repository file, not a
  second copy kept by hand. MCP `instructions` stays the short summary. `McpSkillTests` checks over stdio and Streamable
  HTTP that the server declares the extension, that `skills/list` names `nami-debug` with the size and SHA-256 digest of
  the repository file, and that `resources/read` returns that file byte for byte. Measured the same day with Claude Code
  `2.1.353` over stdio against a locally built `nami-mcp`: an interactive session called `skills/list`, listed
  `/nami:nami-debug` in the `/` menu and read `skill://nami-debug/SKILL.md` when it was invoked; `claude -p` called
  `resources/list` and `tools/list` but not `skills/list`, and its `init` event listed no nami skill. Over Streamable
  HTTP, against `nami-mac` rebuilt on `c78ce52` (2026-12-21), an interactive Claude Code `2.1.353` session negotiated
  MCP `2026-07-28`, listed `/nami:nami-debug` and loaded it; `claude -p` was not run again over HTTP. Claude.ai through a remote connector, and Cowork, are not
  measured yet ([specs/agent-tools.md](specs/agent-tools.md), "Unverified assumptions and open limits", item 5).
- What the build reports travels with the export (2026-12-21, since 2026-12-22 with the referenced projects; Fork 4 B in
  [specs/agent-tools.md](specs/agent-tools.md#build-time-diagnostics-over-otlp-fork-4-b)): a .NET application built with
  `Nami.Instrumentation` puts the `NAMI001`, `NAMI002` and `NAMI005` of its project and of the projects it references on
  the resource (`nami.build.*`, `telemetry.distro.*`), each with its project. The package's targets read them from the
  compiler's error logs after the compile and hand them to the application as runtime settings, which NativeAOT compiles
  into the binary. `instrumentation_status` returns them as `coverage.build_diagnostics` from the service's latest
  resource: up to 10 entries of 512 characters and up to 20 projects, with the totals beside them. A remote agent reads
  the build's message and the minimal change it names without `dotnet build` (goal 1).
  - A referenced project without proof that nami's analyzer ran is not counted as clean: it reads `checked: false`, and
    `coverage_limits` names it (`build_projects_unchecked`). `build_diagnostics_unavailable` stands only where no report
    came, and says whether the resource names `Nami.Instrumentation`.
  - Not carried: `NAMI003` (nami does not export), `NAMI004` (no binary), projects of the solution the application does
    not reference, NuGet packages and prebuilt assemblies.
  - `NAMI005` is looked for in executables only, because the generator adds nami's logger provider only there. A library's
    `0` says nothing about a logger factory or host it builds itself; nobody has decided whether the build should name
    those as well.
  - Proved under the JIT and native by `InstrumentationBuildReportTests`, incremental builds included.
  - Read from `ANcpLua/Paperless` `b27f71c` on 2026-12-22 (throwaway clone and loopback nami, `Nami.Instrumentation`
    `0.1.0` packed locally, SDK `11.0.101`, runtime `11.0.1`): its four applications each returned `count: 0` for 1
    project. They reference no other project, so the test host `PaperlessServices.Tests` (`NamiExport=true`) stood in for
    one that does: `count: 0` for 3 projects; with one `new LoggerFactory()` planted in `PaperlessServices`, `count: 1`
    with that project's name; and with the package left out of the two referenced projects, both named as not checked.
  - MSBuild for .NET Framework, Visual Studio, Rider and Windows are not measured yet.

- nami signs people in itself (2026-12-22, decision 0002, [specs/sign-in.md](specs/sign-in.md)): with `NAMI_SIGN_IN=on`,
  `nami-mcp` is the OAuth authorization server for its own `/mcp`, so Claude can connect to a copy at a public address
  without a key in a header (goal 1). The person types the project's read key into nami's page; the token reads this one
  project at this one address. Off by default, and a header with a key works as before either way. Proved by
  `SignInTests` against the published native binary (discovery, client document, registration, PKCE S256, code, token,
  rotation, revocation and the refusals) and by `SignInClockTests`; an independent reviewer attacked it, and Claude Code
  `2.1.354` signed in to a local copy, called a tool, refreshed and logged out.
- One export cannot take the machine any more (2026-12-22). OTLP sends a resource once for all its records and the store
  writes it into every row, so an export of 1.1 MiB, a resource of 0.9 MiB with 3,000 small log records, was inside every
  bound and held the engine of `8b655d13` for more than 50 s until the Mac ran out of memory. nami now counts what a
  request comes to in the store, once right after it has parsed it, entity references included, and once while its
  rows are made, by the UTF-8 bytes of their texts and eight for each other column, and refuses more than 32 MiB (`NAMI_INGEST_MAX_STORED_BYTES`, README, "What one export request may
  hold"); `StoredSizeBoundTests` holds the case with a bound on what the refusal allocates. An independent reader found
  what the first count missed, and one statement that copied the exemplars of a data point once for each of them. Two more costs of an export are gone: the catalog of attribute names, which grew
  on disk and in the engine's memory with every new name and which no tool read (216,000 new names: 96 MiB of store
  before, 12 MiB after), and one query for each change of resource inside an export (2,000 changes: 0.9 s before, 0.1 to
  0.2 s after; both macOS arm64). What becomes of a name is
  still in the answers that said so: `traces_get` and `conventions_check` derive it when they read.
- A small export cannot make one question hold gigabytes that way any more (2026-12-26). The export fuzz test found one of
  2.3 MB, a `service.name` of 256 KiB and about 17,500 attribute names on one data point, after which one
  `conventions_check` allocated 9.3 GB, held 16 GB at once and took 34 s: every name came out of the store with a copy of
  its service's name. The store now counts the names under the service, or under its SHA-256 where that has fewer bytes, and
  a long name comes once for each signal, and once with each record where SQL cannot decide a filter. The same answer
  allocates 50 MB, holds less than 10 MB at once and takes 0.2 s (macOS arm64, background class). `changes_recent` and
  `errors_recent` had the same product: each `cicd.*` key of a resource and each kind of exception on a span became a row
  of JSON, with the service in it, before the page was cut. A row now becomes JSON when the page gets to it
  (`AnswerCostTests`). What is left is `logs_search`: at the default size it reads up to 10,924 hits, more than a page could
  hold if each were empty, and each brings a copy of its service's name.

- The ten tools keep to what the Claude Directory checks (2026-12-22, goal 1; the map of the submission is
  [directory-submission.md](directory-submission.md)). Each has a title, in its own field and in the annotations. A
  description says what the tool does and for which question; it names no other tool and tells the model nothing to do
  (`ToolDescriptionTests`). `max_bytes` ends at 49,152, because nami sends a result twice and chat takes about 150,000
  characters; measured with Claude Code `2.1.354`, which reads the structured content alone and moves more than 50,000
  characters to a file. No row blocks the ones after it: `sessions_get` pages `commits`, `test_claims` and
  `tool_calls` (before, a session with 300 commands was refused at the default size), and a row larger than a page is
  shortened, with the size in each cut value and `omitted` counting the entries that were left out
  (`AnswerSizeTests`). An error carries no structured content any more, because MCP Inspector checked it against the
  output schema and showed the mismatch instead of the message; where the input schema refuses the value of an argument,
  the hint is the contract's description of it, and for an unknown argument the accepted ones are listed. All ten ran
  through MCP Inspector `2.20.0` with valid calls and typical mistakes.
- One nami at one address can serve strangers (2026-12-22, goal 1, [specs/hosted.md](specs/hosted.md), decision 0006): with
  `NAMI_HOSTED=on` somebody who found it in the Claude Directory creates a project on nami's page, sends Claude Code's
  telemetry to the same address over HTTPS and asks Claude about it. No account, no email address, no payment. The
  engine holds every limit, for a project and for the whole copy, and an answer over a time in which telemetry was refused
  says so (`not_recorded`), also after a stop. A project that nobody uses goes by itself, and time in which nami was off does not count
  against it. Proved by `HostedTests` against the published native binary and by a session of Claude Code
  `2.1.354`; an independent reader attacked it. Since 2026-12-25, a hosted copy that restarts after being off for more than 60 seconds also records `"nami was not running"`
  in `not_recorded` (`complete: false`) for projects created before the restart (non-hosted copies still do not), proved by `HostedTests.Downtime_StoppedAndRestartedHostedNami_ReportsNotRunningForPreOutageProjectOnly` (backdating `running_time.last_utc_unix_nano`) and `HostedProjectsTests`. Off by default, and deployed nowhere yet.
- What a stranger, an administrator and a reviewer read and try is part of the hosted mode (2026-12-22, goal 1): a start page
  (since 2026-12-23 two short sentences and one button; the documentation is on `/docs`), a privacy page written from the list of what nami
  keeps, with the settings of the copy in it, a support page and the icon. "Try it with sample data" on the consent page opens a made-up web shop that nami fills by itself every 15 minutes, so a reviewer needs no key
  and no account ([specs/hosted.md](specs/hosted.md#the-sample-project)). The texts for the directory's form, and what `claude -p` answered to
  its three prompts: [directory-submission.md](directory-submission.md#9-the-texts-for-the-connector-form).
- `sessions_get` says something about a commit only when nami recognized a test run for it (2026-12-22, goals 2 and 4,
  [specs/agent-tools.md](specs/agent-tools.md#test-claims)). Before, every commit of every project but nami read `unverified`, also after
  a green `dotnet test`. Now `test_claims` has `passed` or `failed` for a commit whose files a plain `dotnet test`, `cargo test`, `npm test`,
  `bun test`, `pytest`, `python -m unittest` or `go test ./...` ran on, before or after the commit, by the success Claude Code reports alone; the other
  commits are counted once in `test_claims_note`. A run whose time was up does not count: Claude Code moves it to the background and
  reports success, measured the same day. A client that read `verified`, `contradicted` or `unverified`, or
  `session_id` in `evidence`, has to follow. Not recognized, because their status is not that of the tests or not of all tests: a pipe into `tail`, `cd … &&`,
  a filter, one project. Agents write those often, and then the answer says that it recognized nothing.

- An answer says once what its rows share (2026-12-22, goal 1; policy 5B of the directory asks for it). `traces_get` lists each
  resource and scope once a page and spans point to them, attributes that all spans of a resource, two or more, carry
  alike stand on the resource, and the keys that are not stable are listed once. The Claude Code capture's largest trace went from 45,588
  to 13,925 tokens and from four pages to one, a trace of five services from 153,911 to 32,286. `sessions_get` no longer lists
  Bash calls a second time under `commands`. What was measured, what the other tools cost and why they stayed as they are:
  [directory-submission.md](directory-submission.md#what-an-answer-costs); `eng/scripts/answer_tokens.py` measures it again.
  `TraceTablesTests` puts every span together again from the answer. This changed the shape of both results. A client has to
  follow that read `resource`, `instrumentation_scope` or `trace_id` of a span, `attributes` as a list with `stability`,
  attributes of `root_span`, `resource_attributes` or `scope_attributes` in `omitted`, or `commands` of a session. The same day, on one trace of 20,124 spans, the first page took about
  390 ms instead of 860 and the engine held 1.1 GB instead of 2.2 (JIT build, one run of each).
- What a stranger meets first in the hosted mode, after a rehearsal in the night to 2026-12-23 (goals 1 and 2, [specs/hosted.md](specs/hosted.md#the-sample-project)).
  Claude says that the sample is made up: the server tells it on connecting and in every answer, and the names of the shop's services and of the sessions begin with `sample-`; before, none of eleven answers
  said so. The sample took 1,114 visitors in a row instead of 34, and leaves the projects half of what the copy can answer. After its allowance a project rests
  until ten minutes after something is left again (for the sample more than half), and Claude stopped at the first refusal and named the time, where 38 of its 43 calls had been refused before. Each tool says that telemetry
  text can come from strangers ([what was tried](directory-submission.md#text-of-strangers)); no run obeyed planted text, before or after.
- "No errors" is no more than nami knows (2026-12-23, goal 2, [specs/agent-tools.md](specs/agent-tools.md#what-counts-as-an-error)). `errors_recent`
  counted a log record only when it was named `exception`, which .NET's `LogError(exception, …)` and Python's `logging.exception(…)` don't do. In a
  rehearsal a shop lost 8 of 300 orders that way, and five of five answers of Claude Sonnet 5.6 found nothing. Now a log record that carries an exception is an
  error, once with the same exception on its span, and the same five questions got five right answers. A failed span stays an error whatever a log inside it
  says, and a record whose severity is only a text has that severity in every answer, where nami knows the text. `error_logs_without_exception` and `examined` in
  `errors_recent` and `error_records` in `sources_status` say what "none" rests on. `logs_search` searches exceptions and shows them, the stack trace when `fields` names it, and
  lists by `min_severity`; its `query` is optional. `sources_status` names no service on an empty project any more. `RecordedExceptionsTests` holds it on what
  both SDKs really send.

- `interfaces_status`, the 11th read-only tool, answers "which of our interfaces is broken right now, since when, and is it us or the other side?" (2026-12-30,
  goals 2 and 3, [specs/agent-tools.md](specs/agent-tools.md#which-interface-is-broken)) for applications that send plain OpenTelemetry, .NET 8 or 10, Kotlin or anything else. Before,
  no answer named the partner of a call, because client spans are named `POST`; an import that failed for two nights in a log line only was in no answer with the default window, and that
  one had not run last night no answer said. One row for each call and job says failing, silent, slow, nothing in the window, some failed or no failure seen, the last success, the last error, and what the
  other side recorded of the same calls. The names come from the conventions through the registry. `InterfacesStatusTests` holds it on what .NET 10, Npgsql, Quartz and OkHttp really send,
  against a second count in loops. Nothing is written into the store for it: no new column, no migration. Asked the question on two weeks of such
  telemetry, Claude Sonnet 5.6 found everything with the ten tools as well, in 19 and 25 turns instead of 17 and 13; Haiku 5.5 did not.

- `changed_at` in `errors_recent` and `interfaces_status` answers "did my fix help?" (2027-01-01, goals 2 and 3, [specs/agent-tools.md](specs/agent-tools.md#whether-a-fix-helped)):
  `HOLDS`, `GONE` or `UNCLEAR`, with what ran on both sides of the change. `GONE` takes as many operations without the error as luck does not explain, calculated from how often it came
  before; an operation that has not run since, that fails earlier now, or whose failure would not have ended yet is `UNCLEAR` and says so; a call that works proves nothing about another path, statement or server. Asked whether four errors are fixed, Claude Haiku 5.5 called unproven ones fixed in two of three answers without it and in none of three with it; Sonnet 5.6 was right both ways. An argument and a member of each row, no 12th tool, no new column. `SinceChangeTests` holds it against a second count in loops.

- `repeated_call` in `traces_slowest` names the call a slow trace made over and over, how often and how much of its time that took (2027-01-01, goal 3,
  [specs/agent-tools.md](specs/agent-tools.md#the-same-call-over-and-over)): a loop that asks the database once for every row is one line in the code and 412 spans in the trace. Calls that
  differ only in their values are one. `RepeatedCallTests` holds it against a second count in loops. No new column.

- nami keeps no number of a person that can be checked by calculation (2027-01-01, goal 2, [specs/agent-tools.md](specs/agent-tools.md#numbers-of-people)): an Austrian social security number, an IBAN and
  the number of a payment card are replaced on arrival, as credentials are, and `personal_numbers` in `sources_status` names the places a program wrote them to, without the number. Of random ids of ten digits 3 in
  1,000 are taken for one, of 16 digits 2 in 100; of two million real values with long digits none was taken for a social security number or an IBAN by mistake. No new column.

## What does not work, or nobody has tried

- `since_change` does not know why an error stayed away, nor whether the operations since had the input that caused it. The mod `nami-wave` does not use it yet: it says when something
  broke and not when a fix is proven, for which it would have to know the moment of the change.

- `interfaces_status` sees spans, and log records only inside a span: a job without a span of its own shows as the calls it makes, a message that is linked and not a child has no other side,
  and what a sampler leaves out is not counted. A holiday reads as `silent`. Two weeks of history were made up; no real application has been watched with it for as long, and no messaging
  or gRPC library was recorded, only what the conventions say they send.

- One visitor who asks the sample without end keeps it closed for the others most of the time; there is no limit for a single visitor
  ([specs/hosted.md](specs/hosted.md#what-a-stranger-can-still-do)).
- The sign-in has not been tried from Claude on the web or in the desktop app, nor on Railway or Fly.io: all of these need a copy at a public
  HTTPS address ([deploy-fly.md](deploy-fly.md) prepares one), which is the next item of [checklist.md](checklist.md#5-agent-distribution--claude-connector). nami has no
  list of its sign-ins; replacing a project's read key stops all that were made with it.
- The listing itself: no public address at which the hosted mode runs ([deploy-fly.md](deploy-fly.md) has the steps), no contact address, Alexander's word on the privacy page, and
  no try from Claude's chat. The table "The connector form, field by field" in
  [directory-submission.md](directory-submission.md#the-connector-form-field-by-field) says whose each item is. Not known: which of the
  two copies of a result Claude's chat reads.
- A span with more than one page of attributes, events or links, together with its resource and scope (about 48 KB
  with their texts cut to 128 bytes), is answered with the entries that fit and the count of the rest; no tool returns the
  rest.
- Claude Code `2.1.354` hands the model the structured content of a result and not the headline, so the headline's
  hints ("Next: …", "N of M (truncated)") reach only clients that read the texts, and errors.
- Microsoft Agent Framework: `invoke_agent` is switched on where the app's code runs an agent (ABI 3, 2026-12-17), through
  one pooled `OpenTelemetryAgent` per provider; agents a library runs (workflows, `AsAIFunction`) are not, and a custom
  agent running another agent directly in `RunCoreAsync` counts as one run. Its restated chat metrics are dropped from
  nami's export. OpenAI used directly, without Microsoft.Extensions.AI, is reported only by OpenAI itself behind its switch;
  since 2026-12-17 the build names each such call (`CompleteChat`, `CompleteChatAsync`, `CompleteChatStreaming`, `CompleteChatStreamingAsync`
  on `OpenAI.Chat.ChatClient` 2.15.0, also as a delegate or through a subclass, but not inside an instance member of the app's own `IChatClient`) with `NAMI002` "Perhaps not
  reported", because OpenAI reports it itself behind `OpenAI.Experimental.EnableOpenTelemetry`, and points to
  `AsIChatClient().AsBuilder().Build()`.
- Anthropic's .NET SDK is pinned at 13.25.0 and tested under the JIT (where it reports itself); native failure (no call before throwing) was last measured on 13.21.0 on 2026-12-16 and has not been re-tested on 13.25.0.
- An app that sets up OpenTelemetry itself gets no export from nami, so nami stays empty for it until that export goes
  to nami too, with `AddSource("*")` and `AddMeter("*")`. The build says so (`NAMI003`); `NamiExport` decides otherwise.
- Inside an app nami listens to everything. Nobody can choose a part of it.
- `Nami.Instrumentation` exports the application's `ILogger` records since ABI 2 (2026-12-17): the generator adds one
  logger provider where the app builds its host, service provider or logger factory, after the app's own setup: the
  builders' `Build`, `WebApplication.Create` (rebuilt from `CreateBuilder` and `Build`, bound to ASP.NET Core 11.0.1 by
  a test), the host builder's `RunConsoleAsync`, `Start` and `StartAsync`, `BuildServiceProvider` and
  `LoggerFactory.Create`. Named by the build with `NAMI005`: `new LoggerFactory(...)` and its subclasses, a root taken
  as a delegate, a root in an expression tree, and every root below C# 12. Not reached and not named: a host or
  container built inside a library, a non-Microsoft DI container, and a logger factory replaced wholesale (such as
  Serilog's `UseSerilog`).
- Default 60s `OTEL_METRIC_EXPORT_INTERVAL` in `OpenTelemetry` `1.22.0` makes metrics look `silent` in short-lived
  runs (<60s) until shutdown unless configured lower (measured 2026-12-16).
- Since 2026-12-17 nami drops every `Private.InternalDiagnostics.*` meter from its export (.NET `11.0.1` names its
  private networking diagnostics so; `...System.Net.Quic.MsQuic` sent 32 metrics on Paperless on 2026-12-16).
  `otel.sdk.experimental` (`OpenTelemetry` `1.22.0`, 1 metric) stays on purpose: its processor counters carry
  `error.type=queue_full` when spans or logs are dropped before export, the only sign of that loss. Other noisy meters
  a library adds are exported as the library reports them.
- Other languages are not started. `Nami.Instrumentation` is packed locally and not published to nuget.org (no
  publish workflow yet).
- `NAMI004` checks generator/library ABI compatibility at compile time only: nothing checks a pre-compiled third-party
  library built against an older ABI when loaded at runtime beside a newer `Nami.Instrumentation.dll`.
- Direct CLI builds of `samples/Nami.Uninstrumented` read `artifacts/package/release` (with an isolated
  `artifacts/sample-packages` cache in `samples/Nami.Uninstrumented/NuGet.Config`), so packing Release first is
  required before building the sample directly; `UninstrumentedApplicationTests` passes the active build configuration's
  package folder and a temporary cache.
- Nobody has yet tried interactive Blazor Server SignalR circuits, NativeAOT publish of Paperless apps, Windows, non-`net11.0` target frameworks (`lib/net11.0` only), or OTLP/gRPC with Paperless. (The full 7-service Docker Paperless stack with PostgreSQL 19, RabbitMQ 4.4.2, MinIO, Elasticsearch 9.6.0, real PDF OCR, `ApiKey` auth, Railway Volume persistence, and PR #84 live container crash flush was verified on Railway on 2026-12-18; in transitive `ProjectReference` chains verified on 2026-12-25 in `InstrumentationTransitiveTests`, `PrivateAssets="none"` was verified under both JIT and NativeAOT, while default `PrivateAssets` / `NamiExport=false`, removed-analyzer gating, `PrivateAssets="all"`, and the direct-app middle-library case were verified under JIT only.)
- The full list is "Offen" in the specification.

## Distribution and business model tracks (2026-12-18)

Keep the three distribution paths separate so documentation, templates, and product decisions never conflate them (see also [distribution.md](distribution.md), [directory-submission.md](directory-submission.md) and [deploy-railway.md](deploy-railway.md)):

1. **Public MIT core + published Railway template (shipping now):** `nami` stays MIT open source with a public multi-arch container image (`ghcr.io/ancplua/nami:latest`). Users deploy an isolated `nami` container + DuckDB volume into their own Railway project (per `docs.railway.com/pricing/free-plan` and `pricing/plans`, read 2026-12-18: Free `$0/mo` with `$5/mo` grant sleeps after 5–10 min without outbound traffic; Hobby `$5/mo` runs always-on; Pro `$20/mo` adds team controls and up to 1 TB volumes) with zero-egress private OTLP (`http://${{nami.RAILWAY_PRIVATE_DOMAIN}}:4318`) and read-key HTTPS `/mcp`. Monetization here is Railway's two programs behind the deploy button (read 2026-12-22, [distribution.md](distribution.md#where-the-numbers-and-claims-come-from)): the **template kickback** (15% + 10% for support = up to 25% of the template's usage, as credits or in cash, withdrawals from 100 USD) and, through the referral code in the link, the **affiliate commission** (15% of a new customer's invoices in the first 12 months)—zero multi-tenant data liability, zero custom billing stack, and the MIT image is never locked behind a private Docker image. The image is public and the template is published at `https://railway.com/deploy/nami` (both seen 2026-12-22). Open: the Open Source Partner verification at `railway.com/partners`.
2. **Claude Directory Remote MCP (separate after-Sunday decision):** Hosted OAuth 2.0 remote MCP server for Claude.ai users who want click-to-connect without managing a container. The sign-in it needs is built since 2026-12-22 ([specs/sign-in.md](specs/sign-in.md)) and serves self-run copies as well; since the same day a copy can also take strangers, each with a project of their own and without an account ([specs/hosted.md](specs/hosted.md), decision 0006). Its pages and a sample project are part of it. What is missing is the deploy on Fly.io, which is one command ([deploy-fly.md](deploy-fly.md)), and before it Fly.io's data processing agreement, the contact address and Alexander's word on the privacy page.
3. **Optional future Open-Core / Pro tier (strictly later, only if team demand materializes):** Only distinct team-only features (multi-user OAuth/RBAC, team dashboards, cold archive to R2/S3, alerting) would justify a separate commercial image; never conflate this with the MIT core.

## Next steps, in this order

1. **Instrumentation an agent can ask for.** This is the goal above; all eleven tools are read-only.
   Three facts bound the design: code that is already published native gets no new interceptor without a new build;
   the PRD keeps the analysis tools read-only; and nami may run on another machine than the code, so it diagnoses
   coverage gaps and names the minimal change while the agent or developer edits locally. Slice 1 shipped in PR #56
   (see "What works" above and [specs/agent-tools.md](specs/agent-tools.md)). Fork 4, Option B, the build's diagnostics
   over OTLP, shipped on 2026-12-21, and on 2026-12-22 the referenced projects and the trial on `ANcpLua/Paperless`
   (under "What works"). Both items this step had named as open until then are done.

   Still open: Alexander's idea of a tool with small tools nested in it. Alexander named Datadog as the one product
   that does this right (2026-12-16), and Datadog's documentation bears that out: one tool, `execute_code`, runs a
   script that calls many small functions, and more than 40 toolsets keep the menu short (read 2026-12-22). An agent's
   answer that denied it had been filed as Alexander's words and the idea as retired (corrected on 2026-12-22, see
   [specs/agent-tools.md](specs/agent-tools.md#what-an-agent-wrote-about-datadogs-tools)).

   How many tools nami has and what shape they take follows from what serves an agent best (Alexander's sentence of
   2026-12-22 above), so measure before you design. Candidates are a tool that runs a script over small functions,
   toolsets (planned past about 12 tools in [specs/agent-tools.md](specs/agent-tools.md), Fork 3A), both, or neither.
   The model Claude Fable 5.2 suggested the measure in a chat with Alexander, who said "yup" to it the same day: wrong
   picks, repeated calls and refusals per task. For a Claude Code session, `sessions_get` lists the tool calls in
   order with their outcome, so repeated and failed calls can be counted today. Which pick was wrong and where one
   task ends it doesn't say. First empirical baseline measured on Alexander's Mac on 2026-12-25 across 40 local
   sessions (`232` unique `nami` MCP tool calls): in Claude Code (`~/.claude/projects`, `2026-12-18`–`2026-12-23`, 32
   sessions, `153` calls), `3` refusals (`2.0%`, all 3 in one verification session `4e0f8493` probing error paths) and
   `26` consecutive same-tool calls (`17.0%`, all with different arguments; `0` identical retries; `1` `cursor`
   pagination call); in `agy` (`~/.gemini/antigravity-cli/brain`, `2026-12-16`–`2026-12-25`, 8 sessions, `79` calls
   covering all 10 tools), `0` refusals and `16` consecutive same-tool calls (`15` different arguments, `1` identical).
   Note: in Claude Code `2.1.352` (captured 2026-12-18) and `2.1.357` (captured 2026-12-24, verified in live local
   `nami` telemetry on 2026-12-25; see
   [claude-code-anthropic-reference.md](telemetry/claude-code-anthropic-reference.md#32-claude-code-cli)),
   `claude_code.tool_result` OTel log events log `"tool_name": "mcp_tool"` without the MCP server or tool name, while
   MCP calls' `claude_code.tool` spans carry `anthropic.mcp.server.name`, `gen_ai.tool.name` (unprefixed), and
   `tool_name` (`mcp__<server>__<tool>`). Because `sessions_get` reads `tool_result` logs, per-tool counts for Claude
   Code came from local session transcripts rather than `sessions_get`.
2. ~~**A package, with a version between generator and library.**~~ Done on 2026-12-16 (local pack, not published to
   nuget.org yet): `Nami.Instrumentation` packs library, generator, `buildTransitive/Nami.Instrumentation.targets` and
   `README.md`; `samples/Nami.Uninstrumented` and the instrumentation tests consume the `.nupkg`; mismatched generator
   and library ABI versions stop the build with `error NAMI004` naming both. Publishing to nuget.org remains open until
   decided.
3. ~~**One real application**~~ Done on 2026-12-16 on `ANcpLua/Paperless` `145b2c8` (.NET SDK `11.0.101`, runtime
   `11.0.1`, `Nami.Instrumentation` `0.1.0`, `OpenTelemetry` `1.22.0`): proved zero-code Release integration across a
   multi-project solution (`TreatWarningsAsErrors`, 0 warnings/errors), live HTTP traces, startup-crash flushes,
   periodic metrics, and 0 deprecated/removed conventions across 194 examined names, and produced three fixes — PR #47
   (`dddbbbf`, `GetDocument.Insider` guard), PR #51 (`f5a6102`, test-project silence), and PR #52 (`d183026`, nullable
   `Freshness.watermark` and `unobserved_signals`/`lagging_signals`).

Independent of the three: ~~**core conventions 1.46.0.**~~ Done on 2026-12-19 (`6e1b2da`), the day after GenAI imported
them (its pull request 846). `session.id`, which Claude Code sends, moved from core to OpenTelemetry's client-side
conventions: nami stores and reads it as before, and `conventions_check` calls it `deprecated` and says where it went.
Steps for the next pin move: [registry/README.md](../registry/README.md).

Settled on 2026-12-16: MCP instrumentation should not create a second span when outer GenAI instrumentation already
traces the tool call. GenAI says so in `mcp.md` at c88deb28, the state nami pinned then, and since 45c88dc0 of the same
day in `docs/mcp/registry/spans/mcp.client.md` (also at 7b535d4a, the pin since 2026-12-19). The slice meets it; the MCP
SDK 2.5.0 (initially measured on 2.4.1 on 2026-12-16) writes its attributes onto the `execute_tool` span.

## What cost the most time

- A green test run under the JIT says nothing about the native app. Run `./eng/build.sh PublishNative --Configuration
  Release`, then the EndToEnd suite.
- Listen to what a library reports, then switch on what it can report, and intercept only what is left. One owner per
  span. No `UnsafeAccessor` on other people's private names.
- A list someone has to update by hand goes stale and blocks Renovate. Derive it from the pins or the sources.
- `git grep -E` on Alexander's Mac does not know `\b` and finds nothing without saying so. Use `-P`.
- Every claim about a library or a specification carries its version and the day it was read. A confident text without
  a date, from any model, is a lead and not a source.
- Too many readers. Second readers found real faults in both large pull requests of 2026-12-16 after every test was
  green, a crash among them. On pull request 39 rounds two and three then mostly repaired code written for the round
  before, with four sessions on one change. Alexander's order since: "build it reuse the verifycation tool, review it
  send it", each once. A merge to `main` publishes nothing and can be reverted.
- Work handed from chat to chat lost its goal on the way. One session keeps a change until it is merged.

How a change lands: [testing.md](testing.md#landing-a-change).
