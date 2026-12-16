# Start here: what nami is for, what works, what comes next

As of 2026-12-16, `main` at 3ada416. Written for the next agent, whichever model it is, so that nobody needs an
old chat to go on. When you finish a step, change this file in the same pull request: a list that is wrong is
worse than none.

## What nami is for, in Alexander's words (2026-12-16)

- "es gint nur ein ziel mach das es für agenten ein nützliches tool ist"
- "Nami soll Agenten verlässliche, zusammenhängende und semantisch korrekte Beobachtungsdaten liefern – ohne dass die
  Agenten dafür ihrerseits riesige Mengen an Kontext und Integrationswissen benötigen."
- "ich will das du verhinderst dass nami seinen agenten etwas als verbindliche wahrheit präsentiert, obwohl sich die
  zugrunde liegende Spezifikation inzwischen geändert haben könnte."
- nami should "instrument the correct tools when asked for information by given agent".
- The question that stood open for a year: automatic .NET instrumentation "without a CLR profiler, without runtime IL
  rewriting, and without depending on JIT-based interception, while still supporting NativeAOT".

Alexander prefers a plain list of what works, what does not and what nobody has tried over "it works".

## What works

- `conventions_check` judges OpenTelemetry names and says how old its own answer is
  ([decision 0005](decisions/0005-every-answer-says-how-old-its-conventions-are.md)). Renovate records new upstream
  releases in `registry/upstream.json`.
- One thin slice of automatic instrumentation ([specification](specs/instrumentation.md)): a .NET app that reaches its
  model through Microsoft.Extensions.AI, with MCP tools and HTTP, sends one connected trace without a line of telemetry.
  One sample, published native, proves it.

## What does not work, or nobody has tried

- Microsoft Agent Framework: `invoke_agent` is not switched on. OpenAI used directly, without Microsoft.Extensions.AI,
  is neither reported nor named by the build.
- Anthropic's .NET SDK 13.21.0 makes no call in a native app. Under the JIT it reports itself, and a test covers that.
- Other languages are not started. No package is published. No real application has used it.
- The full list is "Offen" in the specification.

## Next steps, in this order

1. **A version between generator and library.** Alexander asked for it ("Version the generator/runtime ABI") and it was
   missed: neither project holds one (searched 2026-12-16). Done when a generator and a library that do not fit
   together stop the build with a message that names both, and a test shows it.
2. **Instrumentation an agent can ask for.** All nine tools only read, and nothing can be asked to observe something.
   Two facts bound the design: code that is already published native gets no new interceptor without a new build, and
   the PRD keeps the analysis tools read-only. A possible first step, not decided: a read-only answer to "what of this
   service is observed, by which library, and what is missing", because NAMI001 to NAMI003 stand only in the build and
   an agent that reads nami alone never sees them. Alexander also has an idea of one tool with small tools nested in
   it, as Datadog does it, and has two quotes on it. They are in no file here: ask for them before designing.
3. **Core conventions 1.46.0.** Waits for GenAI to import it: its pull request 846 was open on 2026-12-16. Until then
   `conventions_check` says "superseded" by itself. Steps: [registry/README.md](../registry/README.md). Read what
   becomes of `session.id`, which Claude Code sends and 1.46.0 moves to another registry.
4. **One real application**, before more library coverage.

Settled, no need to check again for that state: GenAI's `mcp.md` at c88deb28 says MCP instrumentation should not
create a second span when outer GenAI instrumentation already traces the tool call. The slice meets it; the MCP SDK
2.4.1 writes its attributes onto the `execute_tool` span.

## What cost the most time

- A green test run under the JIT says nothing about the native app. Run `./eng/build.sh PublishNative --Configuration
  Release`, then the EndToEnd suite.
- Listen to what a library reports, then switch on what it can report, and intercept only what is left. One owner per
  span. No `UnsafeAccessor` on other people's private names.
- A list someone has to update by hand goes stale and blocks Renovate. Derive it from the pins or the sources.
- `git grep -E` on Alexander's Mac does not know `\b` and finds nothing without saying so. Use `-P`.
- Every claim about a library or a specification carries its version and the day it was read. A confident text without
  a date, from any model, is a lead and not a source.
- Let someone else read the change. On 2026-12-16 second readers found real faults in both large pull requests after
  every test was green.

How a change lands: [testing.md](testing.md#landing-a-change).
