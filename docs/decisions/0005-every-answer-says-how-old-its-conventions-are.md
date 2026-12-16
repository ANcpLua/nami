# 0005. The conventions change under nami, so every judgement says how old it is

- Status: accepted
- Date: 2026-12-16
- Decided by: Alexander

## Question

nami tells agents whether an OpenTelemetry name is valid. It is built with one state of the
conventions, and the conventions go on: GenAI changes almost daily, core releases every six or seven
weeks. What does nami say when the truth may have moved since?

## What mattered

- Alexander, 2026-12-16: "ich will das du verhinderst dass nami seinen agenten etwas als verbindliche
  wahrheit präsentiert, obwohl sich die zugrunde liegende Spezifikation inzwischen geändert haben
  könnte". An agent should notice that its knowledge no longer fits today's date, correct it and hand
  it on clean, instead of ignoring it.
- What an agent brings along is older still: the names of its training. Until this day nami answered
  `unknown` for `gen_ai.system` and `gen_ai.usage.prompt_tokens`, which core had renamed, and for
  `gen_ai.client.token.usage`, which GenAI had replaced.
- nami must stay true without care: for a build nobody has updated for a year, and for a repository in
  which nobody remembers why a name went.

## Options

- **Keep the pin fresh.** Necessary, and no answer: a running nami is as old as its build, and on
  2026-12-16 core v1.46.0 could not be taken because GenAI did not import it yet.
- **Ask upstream at run time.** The newest answer, but nami would call out of its host, answer the
  same question differently without its data changing, and fail where there is no network.
- **Say what is known, how old it is, and where to check.**

## Decision

The third. `conventions_check` judges names and states, for core and GenAI, the version, its day, its age
on the day of the question and whether a newer release is known. Nothing but the date is needed to
lower the trust: after 45 days (core) or 14 (GenAI) the state reads `check_upstream`, a known newer
release makes it `superseded`, and both carry the address that shows every change since. Names that
are gone stay known, with their successor where the conventions declare one and with the conventions'
own words where they do not. nami never picks a successor itself.

Nothing of this is kept by hand. The history of names comes out of the pinned sources at every pin
move (`registry/conventions.py`), and Renovate records new releases in `registry/upstream.json`.

## What follows from it

- A name that leaves the conventions is recorded, not forgotten: `registry/removed.json` only grows.
- A successor nami names is valid in the same state; generation fails otherwise.
- `superseded` is not an error of the build. Moving the pin is a change of its own, with the steps in
  [registry/README.md](../../registry/README.md).
- A new answer that repeats what a specification says owes the same: which state, and how old.
