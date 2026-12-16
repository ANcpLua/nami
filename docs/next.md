# Start here: what nami is for, what works, what comes next

As of 2026-12-16, after `Nami.Instrumentation` packaging and generator/runtime ABI versioning (step 2). Written for the next agent, whichever model it is, so that nobody needs an old chat to go on. When you finish a step, change this file in the same pull request: a list that is wrong is worse than none.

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

## What does not work, or nobody has tried

- Microsoft Agent Framework: `invoke_agent` is not switched on. OpenAI used directly, without Microsoft.Extensions.AI,
  is neither reported nor named by the build.
- Anthropic's .NET SDK 13.21.0 makes no call in a native app. Under the JIT it reports itself, and a test covers that.
- An app that sets up OpenTelemetry itself gets no export from nami, so nami stays empty for it until that export goes
  to nami too, with `AddSource("*")` and `AddMeter("*")`. The build says so (`NAMI003`); `NamiExport` decides otherwise.
- Inside an app nami listens to everything. Nobody can choose a part of it.
- The last commit of pull request 39 (9da919b: `ChatClientFlow.cs`, `InstrumentationAnalyzer.cs`) was read by nobody but
  its author. Its tests and CI were green. A wrong NAMI002 comes from there.
- Other languages are not started. `Nami.Instrumentation` is packed locally and not published to nuget.org (no
  publish workflow yet). No real application has used it.
- `NAMI004` checks generator/library ABI compatibility at compile time only: nothing checks a pre-compiled third-party
  library built against an older ABI when loaded at runtime beside a newer `Nami.Instrumentation.dll`.
- Direct CLI builds of `samples/Nami.Uninstrumented` read `artifacts/package/release` (with an isolated
  `artifacts/sample-packages` cache in `samples/Nami.Uninstrumented/NuGet.Config`), so packing Release first is
  required before building the sample directly; `UninstrumentedApplicationTests` passes the active build configuration's
  package folder and a temporary cache.
- Nobody has tried `Nami.Instrumentation` in an external repository outside this checkout (only `samples/Nami.Uninstrumented`
  and isolated `FixtureProject` builds against a local directory feed), on Windows, on any target framework other than
  `net11.0` (`lib/net11.0` only), or through a transitive `ProjectReference` chain where only a library project sets
  `PrivateAssets="none"` on the package.
- The full list is "Offen" in the specification.

## Next steps, in this order

1. **Instrumentation an agent can ask for.** This is the goal above, and nothing does it: all nine tools only read.
   Three facts bound the design. Code that is already published native gets no new interceptor without a new build.
   The PRD keeps the analysis tools read-only. nami may run on another machine than the code, so it can say which line
   an app needs, and the agent writes it. A possible first step, not decided: a read-only answer to "what of this
   service is observed, by which library, and what is missing", because NAMI001 to NAMI003 stand only in the build and
   an agent that reads nami alone never sees them. Alexander also has an idea of one tool with small tools nested in
   it, as Datadog does it, and has two quotes on it. They are in no file here: ask for them before designing.
2. ~~**A package, with a version between generator and library.**~~ Done on 2026-12-16 (local pack, not published to
   nuget.org yet): `Nami.Instrumentation` packs library, generator, `buildTransitive/Nami.Instrumentation.targets` and
   `README.md`; `samples/Nami.Uninstrumented` and the instrumentation tests consume the `.nupkg`; mismatched generator
   and library ABI versions stop the build with `error NAMI004` naming both. Publishing to nuget.org remains open until
   decided.
3. **One real application**, before more library coverage.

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
