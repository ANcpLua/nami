# Start here: what nami is for, what works, what comes next

As of 2026-12-18, after `Nami.Instrumentation` packaging and generator/runtime ABI versioning (step 2, now ABI `3`), real-app trials on `ANcpLua/Paperless` (`145b2c8` and `4b5befe`, step 3), and Step 1 Slice 1 through PR #86 (`b5183e7`: `instrumentation_status`, GenAI sessions with `telemetry_source`/`unobserved_fields`, `ILogger` + `UnhandledException` OTLP log export, `Microsoft.Agents.AI` `invoke_agent`, multi-root `root_count`, `session_id` GenAI pivoting, and live dogfooding fixes under Alexander's confirmed forks `1A`–`7A` in [specs/agent-tools.md](specs/agent-tools.md)). Written for the next agent, whichever model it is, so that nobody needs an old chat to go on. When you finish a step, change this file in the same pull request: a list that is wrong is worse than none.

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

## What nami is for, in Alexander's words (2026-12-16)

- "es gint nur ein ziel mach das es für agenten ein nützliches tool ist"
- "Nami soll Agenten verlässliche, zusammenhängende und semantisch korrekte Beobachtungsdaten liefern – ohne dass die
  Agenten dafür ihrerseits riesige Mengen an Kontext und Integrationswissen benötigen."
- "ich will das du verhinderst dass nami seinen agenten etwas als verbindliche wahrheit präsentiert, obwohl sich die
  zugrunde liegende Spezifikation inzwischen geändert haben könnte."
- nami should "instrument the correct tools when asked for information by given agent". Nothing is instrumented
  unasked; the request "kommt per tool über mcp".
- The question that stood open for a year: automatic .NET instrumentation "without a CLR profiler, without runtime IL
  rewriting, and without depending on JIT-based interception, while still supporting NativeAOT".

- "nami is finished 24.12." This is the goal, not a promise. Alexander decides what "finished" includes; the core
  conventions below wait for GenAI and are not part of the date.

Alexander prefers a plain list of what works, what does not and what nobody has tried over "it works".

## What works

- `conventions_check` judges OpenTelemetry names and says how old its own answer is
  ([decision 0005](decisions/0005-every-answer-says-how-old-its-conventions-are.md)). Renovate records new upstream
  releases in `registry/upstream.json`.
- One thin slice of automatic instrumentation ([specification](specs/instrumentation.md)): a .NET app that reaches its
  model through Microsoft.Extensions.AI, with MCP tools and HTTP, sends one connected trace without a line of telemetry.
  One sample, published native, proves it.
- Local NuGet package `Nami.Instrumentation` (`0.1.0`, packed into `artifacts/package/<configuration>/` on build,
  not published to nuget.org): bundles `lib/net11.0/Nami.Instrumentation.dll` (with XML docs and `.snupkg`),
  `analyzers/dotnet/cs/Nami.Instrumentation.Generators.dll`, `buildTransitive/Nami.Instrumentation.targets`
  (appends `Nami.Instrumentation.Generated` to `InterceptorsNamespaces` after the consumer project and exposes
  `NamiExport`), `README.md`, and `OpenTelemetry.Exporter.OpenTelemetryProtocol` as its only NuGet dependency.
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
  `coverage_limits` (7 `kind` values, including `signal_never_seen`, `signal_no_matching_events_in_window`, and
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
  for `genai_spans` (such as `agy`) `effort`, `efforts`, `cost_usd_micros`, `commands`, `commits` and `test_claims`;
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
  - **PR #83 (`9d4b8c9`, Paket A, zero contract change):** `sessions_search` resolves `telemetry_source` against unfiltered snapshot watermarks for parity with `sessions_get` while marking all 15 service-filtered / `bare_logs` fields unobserved; historical `claude_code_logs` sessions without Bash `tool_parameters` list `["commands","commits","test_claims"]` in `unobserved_fields`; `sessions_get` and `traces_get` truncated headlines print `N of M tool_calls/spans (truncated)`; `not_found` errors name active `service`/`session_id`/`attributes` filters; empty-coverage `instrumentation_status` headlines advise widening `since` or dropping filters; and the `unobserved_fields` projection caveat checks the full returned page without firing falsely on all-observed non-zero rows.
  - **PR #84 (`05cd92b`, `Nami.Instrumentation`):** `AppDomain.CurrentDomain.UnhandledException` emits a `LogLevel.Critical` OTLP `exception` log record (`EventId(0, "exception")`, with a type-only fallback if `Exception.Message`/`ToString()` throws) before `try/finally Flush()`, backed by crashing child-process and NativeAOT integration tests.
  - **PR #85 (`7f86133`) & PR #86 (`b5183e7`, contract + storage):** `SlowTrace` and `Trace` expose optional `root_count` when more than one parentless span shares a `trace_id` (MCP headlines print `root_count=N` and `multiple roots (N parentless spans share this trace_id);`, with `duration_ms`/`duration_ns` documented as the full-span envelope across all stored spans); top-level `session_id` matches JSON-string `gen_ai.conversation.id` across read tools while explicit `attributes: [{key: "session.id", ...}]` stays strictly exact-key.
  - Rebuilt local `com.ancplua.nami-mac` on `b5183e7` (with rotated `ingest-key` and `OTEL_LOG_TOOL_DETAILS=1` enabled in `~/.claude/settings.json`) and verified all 9 checks live (F1–F8 + PR #86 exact-key `attributes[{key:"session.id"}]`, 9/9 PASS).
- OTLP client-abort and transport-timeout handling (PR #53 `457a5c3`, test hardened in PR #61 `5015a61`, 2026-12-17):
  `CollectorEndpointExtensions.cs` handles client disconnects and truncated-body `BadHttpRequestException`s cleanly
  instead of logging `400` decode-error stack traces.
- PR #39 commit `9da919b` (`ChatClientFlow.cs`, `InstrumentationAnalyzer.cs`) was reviewed by two Neon reviewers on
  2026-12-16 (PR #49 `bb8177f`), and a second-model Claude review (`@worker98endless`, 2026-12-17) of PRs #47–#59
  caught and fixed the generic/interface `NAMI002` regression, filtered backdated `instrumentation_status` wording,
  SDK recency cap, and `WindowSpec.ResolveStart` overflow (PR #61 `5015a61`, PR #63 `40746e1`); test helpers were
  deduplicated and legacy `CollectionAssert` calls migrated to MSTest 4.5 `Assert.AreSequenceEqual` in PR #64
  (`0085ed1`).

## What does not work, or nobody has tried

- Microsoft Agent Framework: `invoke_agent` is switched on where the app's code runs an agent (ABI 3, 2026-12-17), through
  one pooled `OpenTelemetryAgent` per provider; agents a library runs (workflows, `AsAIFunction`) are not, and a custom
  agent running another agent directly in `RunCoreAsync` counts as one run. Its restated chat metrics are dropped from
  nami's export. OpenAI used directly, without Microsoft.Extensions.AI, is reported only by OpenAI itself behind its switch;
  since 2026-12-17 the build names each such call (`CompleteChat`, `CompleteChatAsync`, `CompleteChatStreaming`, `CompleteChatStreamingAsync`
  on `OpenAI.Chat.ChatClient` 2.15.0, also as a delegate or through a subclass, but not inside the app's own `IChatClient`) with `NAMI002` "Perhaps not
  reported", because OpenAI reports it itself behind `OpenAI.Experimental.EnableOpenTelemetry`, and points to
  `AsIChatClient().AsBuilder().Build()`.
- Anthropic's .NET SDK 13.21.0 makes no call in a native app. Under the JIT it reports itself, and a test covers that.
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
- Nobody has tried the full live Paperless stack with Docker dependencies (PostgreSQL 19, RabbitMQ 4.4.2, MinIO,
  Elasticsearch 9.6.0, Hangfire, real PDF OCR + Gemini GenAI worker), interactive Blazor Server SignalR circuits,
  NativeAOT publish of Paperless apps, Windows, non-`net11.0` target frameworks (`lib/net11.0` only), OTLP/gRPC or
  `ApiKey` auth with Paperless, or a transitive `ProjectReference` chain where only a library project sets
  `PrivateAssets="none"` on `Nami.Instrumentation`.
- The full list is "Offen" in the specification.

## Next steps, in this order

1. **Instrumentation an agent can ask for.** This is the goal above; all ten tools are read-only.
   Three facts bound the design: code that is already published native gets no new interceptor without a new build;
   the PRD keeps the analysis tools read-only; and nami may run on another machine than the code, so it diagnoses
   coverage gaps and names the minimal change while the agent or developer edits locally. Slice 1 shipped in PR #56
   (see "What works" above and [specs/agent-tools.md](specs/agent-tools.md)). Build-time `NAMI001`–`NAMI003` and `NAMI005` over OTLP
   (Fork 4, Option B in [specs/agent-tools.md](specs/agent-tools.md)) is the first candidate after Sunday, because the
   directory connector is remote-only and its users never see build diagnostics; decide it then, not now.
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

Whenever it is possible, independent of the three: **core conventions 1.46.0.** It waits for GenAI to import it: its
pull request 846 was open on 2026-12-16. Until then `conventions_check` says "superseded" by itself. Steps:
[registry/README.md](../registry/README.md). Read what becomes of `session.id`, which Claude Code sends and 1.46.0
moves to another registry.

Settled on 2026-12-16: MCP instrumentation should not create a second span when outer GenAI instrumentation already
traces the tool call. GenAI says so in `mcp.md` at c88deb28, the state nami pins, and since 45c88dc0 of the same day in
`docs/mcp/registry/spans/mcp.client.md`. The slice meets it; the MCP SDK 2.4.1 writes its attributes onto the
`execute_tool` span.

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
