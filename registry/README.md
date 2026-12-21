# Nami telemetry registry

`registry/` is a self-contained Weaver publication. Its `manifest.yaml` points to the
committed `resolved.json`, so the canonical registry can be validated without fetching
or reparsing external definitions:

```sh
weaver registry check --future --v2 -r registry -p registry/policies
```

Authored definitions live in `registry/source/`. They define nami's own `nami.*` attributes, its
project entity and the collector's counters, and import the pinned GenAI registry. The registry
names what nami itself emits and the conventions its tools read; it does not decide what is stored
and describes no sender. What Claude Code and the Claude API send is recorded in
[`docs/telemetry/claude-code-anthropic-reference.md`](../docs/telemetry/claude-code-anthropic-reference.md).
GenAI imports OpenTelemetry core v1.46.0. Core is deliberately not a second
direct dependency: Weaver reported ambiguous GenAI attribute references when both (checked on 0.28.0)
registries are imported directly.

Run from the repository root:

```sh
registry/generate.sh          # validate source and regenerate the publication, C#, Markdown and the library's keys
registry/generate.sh --check  # validate source and compare all outputs without editing them
```

The script requires Python 3, git, bun, and the Weaver version `mise.toml` pins. It reads exact git objects from existing
sibling checkouts when available; otherwise it fetches the pinned public repositories into
`artifacts/registry-source-cache`. Uncommitted changes in sibling checkouts are never used.
Edit files under `source/`, a template, or a pin; do not edit the publication by hand.

The outputs, one Weaver template folder under `templates/registry/` each: `csharp` writes
`internal/nami.semconv/Generated/` (with `conventions.json` and `registry-inventory.json`), `markdown` writes
`docs/semconv/`, and `instrumentation` writes `src/nami.instrumentation/Generated/BuildReportAttributes.g.cs`. The last one
holds only the `nami.build.*` keys, since 2026-12-21, because `Nami.Instrumentation` ships alone and carries no copy of
the catalog.

## Materialization of the pinned mixed-format sources

The raw authored upstream trees are not accepted by Weaver 0.30.0's `--future` check: Weaver
promotes its v1/v2 migration notices to errors. Core has a mixed v1/v2 tree; both core and GenAI
include `definition/2` files and omit manifest `file_format` tags; core signals still author the
removed signal-level `requirement_level` and four deprecated `faas` attributes lack `stability`;
and a GenAI identity attribute (`gen_ai.main_agent.id`) still sets `requirement_level`.

The entrypoint therefore performs these explicit steps:

1. Resolve the exact pinned authored registries with Weaver. Unexpected diagnostics fail.
   Only the enumerated immutable format-migration diagnostics in `generate.py` are accepted;
   authored Nami policy failures and arbitrary duplicate definitions are not waived.
2. Materialize that resolved view into Weaver's `resolved/2.0` format. Excluded legacy definitions
   are removed; derived definitions win in dependency order. Per-signal attribute refinements
   are kept as separate catalog entries. Original schema provenance is retained in the
   `nami.source_schema` annotation, rather than temporary filesystem paths.
3. Strictly validate the materialization with Weaver and Nami's Rego policies, then regenerate
   or compare `registry/manifest.yaml` and `registry/resolved.json`.
4. Strictly validate the committed canonical registry with the direct command above and
   generate C#, Markdown and the build report keys of `Nami.Instrumentation` from the same checked snapshot.

Source registries and their git objects are never edited. The generated publication contains
all effective definitions and provenance annotations; the source files retain the canonical
upstream URLs and exact dependency pin.

Since 16 Nov 2026 the collector stores every key as it was sent, known or not, deprecated or not,
in the type and container it was sent in. No annotation decides what is stored, converted or
bounded: the annotations `nami.persisted`, `nami.token_exempt`, `nami.producer`,
`nami.instrumentation_scope`, `nami.wire_type`, `nami.wire_container` and `nami.max_utf8_bytes`
are gone with their policy rules and generated code (0.5.0). Every string passes the collector's
credential stage before any bound, whatever its key (`CredentialRedaction`); the size bounds are
the same for every key (`IngestLimits`). A `nami.*` key needs a brief and a stability; that is the
whole policy.

The embedded `internal/nami.semconv/Generated/registry-inventory.json` records exact pins and
counts. The effective pinned inventory contains 126 stable nondeprecated attributes, 53 stable
metric instruments, 14 stable span refinements (five base span types), one stable event,
and five stable entities. Development definitions and Nami additions retain explicit stability.

The generation gate verifies that the authored dependency URI and the current CHANGELOG
entry match both exact pinned commits and the selected Weaver version. When a pin moved against
`HEAD`, `registry/generate.sh` runs `weaver registry diff` against the registry committed at `HEAD`
and writes its summary into the current CHANGELOG entry as the line
"- `weaver registry diff` against <previous version>: ...", which `RegistryGateTests` requires; a
run with unmoved pins leaves that line as it is. It validates the
current materialization, publication, policies, and generated outputs without requiring
historical registry copies or stored diff reports. Earlier versions remain in Git history.

## What became of a name

`registry/conventions.py` writes `internal/nami.semconv/Generated/conventions.json`, one name a line:
every name valid today, and every one that stopped being valid, with its successor and the
conventions' own words. Its docstring names the four sources and why the newer one wins. The inputs are
the pinned git objects, so `--check` compares it like the other outputs. It needs `bun` to read
OpenTelemetry's schema file. Two files beside it are inputs:

- `removed.json`: names that vanished at a pin move without any declaration. `generate.sh` appends to
  it when a pin moved against `HEAD`; nobody edits it.
- `upstream.json`: the newest release of each convention repository. Renovate updates it and the pull
  request merges itself. It moves no pin: it lets `conventions_check` say `superseded`.

### When `conventions_check` says superseded or check_upstream

1. Open `changes_url` and read what changed under `model/`.
2. Move the pin in `generate.py` and `source/manifest.yaml`, start a CHANGELOG entry, run
   `registry/generate.sh`. Core follows GenAI's import; a release GenAI does not import yet waits, and
   the CHANGELOG says why.
3. Read the diff of `conventions.json` and `removed.json`: those lines are what agents will be told.

The current GenAI pin is `7b535d4aa23e6d1996b55bf1f40064a6caaace09` (upstream `main` on 2026-12-19);
GenAI imports core v1.46.0 (`e89c49e8010fc5e370b25dbd0b0e038b0bab21e2`, schema URL
`semconv-dev/1.46.0-dev`), and its own schema URL is `semconv-genai-dev/0.2.0-unreleased`.
`CHANGELOG.md` records each pin move and `weaver registry diff` summary. Inspect the exact upstream
comparison when reviewing a pin update, including refinements, descriptions, annotations, and
external JSON-schema changes. The 0.4.0 publication added definitions of Claude Code's telemetry;
0.5.0 removes them again and with them every annotation that steered ingest. `CHANGELOG.md` lists
both.
