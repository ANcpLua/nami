# Start here: what nami is for, what works, what comes next

As of 2026-12-17, after `Nami.Instrumentation` packaging and generator/runtime ABI versioning (step 2), the first real-app trial on `ANcpLua/Paperless` `145b2c8` (step 3), and Step 1 Slice 1 (`instrumentation_status`, PR #56 `fcec15c` under Alexander's confirmed forks `1A`–`7A` in [specs/agent-tools.md](specs/agent-tools.md)). Written for the next agent, whichever model it is, so that nobody needs an old chat to go on. When you finish a step, change this file in the same pull request: a list that is wrong is worse than none.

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
- Generator/runtime ABI versioning (ABI `1`, shared single source in `src/nami.instrumentation/InstrumentationAbi.cs`,
  stamped as `[assembly: AssemblyMetadata("Nami.Instrumentation.AbiVersion", "1")]` on both assemblies): a mismatch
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
- `instrumentation_status` (10th read-only MCP tool, Step 1 Slice 1 — PR #56 `fcec15c`, 2026-12-17): reports per-service
  observed scopes, versions, sample names, resource SDK metadata, active/silent signals, and explicit `coverage_limits`
  (6 `kind` values, including `signal_never_seen` and `build_diagnostics_unavailable`), accompanied by
  [skills/nami-debug/SKILL.md](../skills/nami-debug/SKILL.md) and a compact MCP `instructions` summary in
  `src/nami.mcp/src/server.ts`. Verified live on `nami-mac` against `agy` `1.5.32` (`antigravity.language_server`,
  traces + trace-linked logs, `unobserved_signals: ["metrics"]`, 2026-12-17); `conventions_check` on the same live
  data accurately flags `agy`'s `gen_ai.usage.cache_creation.input_tokens` as `removed` (`replaced_by:
  gen_ai.usage.cache_write.input_tokens`, GenAI `c88deb28`), `event.name` as `deprecated` (core `v1.45.0`), and
  `gen_ai.server.time_to_first_token_ms` as `unknown` (custom attribute; GenAI `c88deb28` defines the
  `gen_ai.server.time_to_first_token` histogram metric in seconds).
- OTLP client-abort and transport-timeout handling (PR #53 `457a5c3`, 2026-12-16): `CollectorEndpointExtensions.cs`
  handles client disconnects and truncated-body `BadHttpRequestException`s cleanly instead of logging `400` decode-error
  stack traces.
- PR #39 commit `9da919b` (`ChatClientFlow.cs`, `InstrumentationAnalyzer.cs`) was reviewed by two Neon reviewers on
  2026-12-16; all 4 behavior bugs and cleanups were fixed with regression tests in PR #49 (`bb8177f`).

## What does not work, or nobody has tried

- Microsoft Agent Framework: `invoke_agent` is not switched on. OpenAI used directly, without Microsoft.Extensions.AI,
  is neither reported nor named by the build.
- Anthropic's .NET SDK 13.21.0 makes no call in a native app. Under the JIT it reports itself, and a test covers that.
- An app that sets up OpenTelemetry itself gets no export from nami, so nami stays empty for it until that export goes
  to nami too, with `AddSource("*")` and `AddMeter("*")`. The build says so (`NAMI003`); `NamiExport` decides otherwise.
- Inside an app nami listens to everything. Nobody can choose a part of it.
- `Nami.Instrumentation` `0.1.0` wires tracing (`AddSource("*")`) and metrics (`AddMeter("*")`) only — no `ILogger` /
  OpenTelemetry logging bridge yet (`logs` stays permanently `silent` for apps relying solely on
  `Nami.Instrumentation`, measured 2026-12-16).
- Default 60s `OTEL_METRIC_EXPORT_INTERVAL` in `OpenTelemetry` `1.22.0` makes metrics look `silent` in short-lived
  runs (<60s) until shutdown unless configured lower (measured 2026-12-16).
- `AddMeter("*")` exports noisy internal meters (`Private.InternalDiagnostics.System.Net.Quic.MsQuic` 32 metrics,
  `otel.sdk.experimental` 1 metric on .NET `11.0.1` / `OpenTelemetry` `1.22.0`, measured 2026-12-16).
- Live `agy` `1.5.32` OTLP export and 10-tool MCP trial (Claude Sonnet 5.5 Medium on `nami-mac` `fcec15c`,
  2026-12-17): `agy` sends `invoke_agent antigravity` + `chat <model>` traces (`gen_ai.*`, `antigravity.*`) and
  trace-linked logs, no metrics — surfacing concrete Goal 2 / 3 / 4 gaps across the read tools:
  (1) `sessions_search` / `sessions_get` aggregate Claude Code log events rather than `gen_ai.conversation.id` spans,
      and without `service: "claude-code"` they include non-Claude services (`agy` chats, local hook logs) showing
      `0` tokens / `0` cost / `0` tool calls instead of saying those sessions are unreadable (forcing manual multi-page
      summing across `traces_get`); `sessions_get` also leaves `commands`, `commits`, and `test_claims` empty without
      distinguishing "none happened" from "not exported";
  (2) `since` rejects ISO-8601 durations like `PT15M` even though `sources_status` returns `silent_for: "PT1H"`;
  (3) `traces_slowest` / `traces_get` carry no `in_flight` / missing-root flag when a trace is still running (an
      in-flight trace was named after its 26 ms child span and grew from 8.1 s to 11.8 s across snapshots), and
      `traces_get` cursor mismatches do not name which parameter (`max_bytes`) differed;
  (4) `changes_recent` tracks a single `prior` value per `service.name`, so concurrent instances running two versions
      during a rolling upgrade (observed on `claude-code` `2.1.347` and `2.1.348` on 2026-12-16) emit alternating
      flip-flop `kind: version` rows (`1,010` matches in 24h), burying real deploys;
  (5) tool headlines print `"complete window"` even when `freshness.truncated` is `true` (e.g. `21` of `333` matched),
      `instrumentation_status` prints the `dotnet build` / `NAMI001`–`NAMI003` hint for non-.NET services, and
      `conventions_check` does not report how many distinct names were checked and found clean.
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
   (see "What works" above and [specs/agent-tools.md](specs/agent-tools.md)). Build-time `NAMI001`–`NAMI003` over OTLP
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
