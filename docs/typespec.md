# TypeSpec 1.13 to 1.19 in nami: what a coding agent needs to know

For an AI coding agent that edits nami's contracts (`contracts/`), its emitters or `nami-lint`.
After reading it you can tell which TypeSpec features nami uses, what 1.19.0 changed for nami, and
how to check a TypeSpec fact yourself instead of recalling it.

As of 14 Dec 2026 (`main` `b69375b`). nami pins `@typespec/compiler`, `http`, `json-schema`,
`openapi` and `openapi3` at 1.19.0 and `@typespec/versioning` at 0.89.0 since commit `7e29732`
(9 Dec 2026). The npm registry listed 1.19.0 as `latest` (published 9 Dec 2026) and `1.20.0-dev.0`
as `next` on 14 Dec 2026.

Model training ends before TypeSpec 1.13, so nothing below comes from memory:

- The 1.19 section was measured on 14 Dec 2026 with nami's installed compiler on a scratch contract
  and read in nami's sources (`e4c671b`, `59a40ba`, `ce3b277`, `f778109`, `b69375b`). Each
  statement says which.
- The sections on `auto dec`, `typeref`, `union … extends` and declaration expressions are from the
  note of 17 Nov 2026, written against 1.18.0; decorator counts and compiler behavior were verified
  again on 14 Dec 2026.

Paths without a leading `~` are relative to `contracts/`, for example `emit-config.tsp`,
`models/tools.tsp`, `scripts/emit-schemas.mjs`, `generated/exact-schema.json` and
`emitters/csharp/src/emitter.ts`. `eng/` is one level up, in the repository root.

## How to work with TypeSpec in nami

| You want to | Do this |
|---|---|
| Compile, lint and regenerate | In `contracts/`: `bun run compile`. It builds the emitters (`tsc -b`), runs the lint tests, compiles with `--warn-as-error` and regenerates the schemas. |
| Lint without emitting | `bun run lint` (0 suppressions on `main` as of 14 Dec 2026) |
| Format | `bun run format` (two passes of `tsp format "**/*.tsp"`); `bun run lint` and `bun run compile` start with `bun run format:check` and fail on a file the formatter would change (since 14 Dec 2026) |
| Ask the compiler about one type | From the repository root: `mise agent -- type-info Nami.Api.Contracts.Common.ToolReadInput.maxBytes` |
| List the code fixes TypeSpec offers | From the repository root: `mise agent -- codefixes` |
| Look for a newer TypeSpec | `../eng/typespec.sh --check`, then `--apply` (from `contracts/`) |
| Check that a function exists | `grep -rn "export declare function getDocData" node_modules/@typespec/compiler/dist --include='*.d.ts'` shows its file and signature. `typespec-api-reference.json` lists which import paths each package offers. |
| Try something outside the contract | A scratch folder (see below) or the living playground on `ANcpLua/typespec` branch `playground/neon` (`BIS.md`). |

Things that hold on this Mac and are easy to get wrong:

- **Runtime.** `node` is not on `PATH` in local agent shells (checked 14 Dec 2026). The `bun run`
  scripts work anyway: `bun run lint` exits 0 (`Suppressions: 0 total, 0 used, 0 unused, 0 undecidable.`).
  Only when calling the compiler directly, as in a scratch folder, start it with bun:
  `bun --bun node_modules/@typespec/compiler/cmd/tsp.js compile main.tsp`.
- **`mise agent`.** A task in nami's `mise.toml` that runs `eng/agent.sh`, the CLI of
  `contracts/agent-control` (`src/cli.ts`, run with bun). What follows `--` goes to that program.
  The script asks for `mise agent -- prepare` once before the other commands.
- **Warnings are errors.** `--warn-as-error` is on, so an experimental feature without its flag, or
  a second inline application of an `auto` decorator, fails the compile.
- **Upgrades.** `typespec-packages.json` is the policy a person edits; `--apply` installs exact
  versions and rewrites `typespec-api-reference.json`.
- **Verified on 14 Dec 2026** (each exit 0):
  - `mise agent -- type-info Nami.Api.Contracts.Common.ToolReadInput.maxBytes` printed
    ``Nami contract: ToolReadInput.maxBytes``, ``JSON key: `max_bytes` `` and `Required: false`.
  - `mise agent -- codefixes` printed nothing (the contract has no diagnostic with a fix).
  - `./eng/typespec.sh --check` listed the six packages as `1.19.0 -> 1.19.0` (versioning
    `0.89.0 -> 0.89.0`) and ended with `CURRENT`. It also prints `PACKAGE EXPORT MISSING:
    @typespec/compiler ./module-resolver:types` (already missing in 1.18.0).
- **Scratch experiments.** A throwaway folder outside the repository with a `main.tsp`, a
  `tspconfig.yaml` and a link named `node_modules` to `contracts/node_modules` compiles with the
  pinned versions, using the direct bun command above. Since 1.19 a decorator can live in a single
  `.mts` file next to it, with no build step.

## Experimental features

Switched on per project or library in `tspconfig.yaml`:

```yaml
kind: project        # required: without it the compiler rejects `features` (config-project-only-option)
features:
  - auto-decorators
```

| Feature | Flag | Since | In nami |
|---|---|---|---|
| `auto dec` | `auto-decorators` | 1.14 | in use since `f186830` (`emitters/csharp/tspconfig.yaml`) |
| Type info provider | `type-info-provider` | 1.17 or earlier | in use in `contracts/agent-control` |
| `union … extends` | `union-extends` | 1.16 | not used; does not fit today |
| Declaration expressions | `declaration-expressions` | 1.17 | not used; does not fit |
| `typeref` | `typeref` | 1.18 | not used; a candidate (N114) |
| Function declarations | `function-declarations` | 1.17 or earlier | not used; not looked into for this note |

1.19.0 added no feature flag: the compiler's list (`dist/src/core/features.js`) is the same six
names in 1.18.0 and 1.19.0.

## 1.19.0: what changes for nami

| Change | Effect on nami today | What to do |
|---|---|---|
| JSON Schema `file-name` & `T \| null` type arrays | **in use on `main` (`e4c671b`)**: `tspconfig.yaml` uses `file-name: "{name}.schema.{ext}"` emitting 12 per-type files under `json-schema/raw/<Type>.schema.json` | expect `{ "type": ["string", "null"] }` when a `@jsonSchema` type adds a plain nullable primitive (`$ref \| null` keeps `anyOf`) |
| Numeric defaults under `@encode(string)` are strings | **verified & kept on `main` (`ce3b277`)**: no encoded number has a default today | holds only when `@encode(string)` sits on the property or its own scalar; `exact-schema.ts` stays because an inherited encoding still emits a JSON number |
| Augmenting a template parameter is an error | none: every augment in `emit-config.tsp` compiles | do not write `@@dec(Model.prop::type, …)` when `prop`'s type is a template parameter |
| `DocData.sourceTarget` | **in use on `main` (`59a40ba`)**: `confusable-identity-documented` reports on `docData.sourceTarget` when `writtenOn(scalar, sourceTarget)` holds | use `sourceTarget` only for text written inside the declaration itself so `#suppress` on the declaration keeps working |
| HTTP queries return diagnostics instead of reporting them | none | keep discarding them only where the HTTP library's validation also runs |
| `.mts` decorator modules | none: nami compiles `.ts` via `tsc -b` (`f778109`) | useful for scratch experiments and `playground/neon` |
| Formatter fixes | none seen | `bun run format` no longer breaks on comments in imports or empty literals |

### JSON Schema: per-type files and nullable primitives

Measured on 1.19.0 with `@typespec/json-schema`:

| TypeSpec | Emitted |
|---|---|
| `plain: string \| null` | `{ "type": ["string", "null"] }` |
| `@maxLength(5) limited: string \| null` | `{ "type": ["string", "null"], "maxLength": 5 }` |
| `two: string \| int32 \| null` | `anyOf` of `{ "type": ["string", "null"] }` and the bounded integer |
| `ref: Ref \| null` | `anyOf` of `{ "$ref": … }` and `{ "type": "null" }`, as before |

Since `e4c671b`, `tspconfig.yaml` sets `file-name: "{name}.schema.{ext}"` under
`@typespec/json-schema`, writing 12 per-type declaration files under `json-schema/raw/<Type>.schema.json`
(`ChangesRecentInput.schema.json` … `TracesSlowestResult.schema.json`) instead of a single
`nami-tools` bundle.

The published tool schemas (`json-schema/<tool>.input.json`, `.result.json`) still route through
OpenAPI 3.2 in `scripts/emit-schemas.mjs`: on 1.19.0 the JSON Schema emitter still ignores
`@encodedName("application/json", "wire_name")` and keeps the TypeSpec property name, while OpenAPI
uses `wire_name` and preserves `anyOf` for nullable primitives.

### `@encode(string)`: numeric defaults and examples

Before 1.19 a default or example on a string-encoded number was written as a JSON number, and an
`int64` above 2^53 was written as `null` (release notes). On 1.19.0:

```typespec
@encode(string) big: int64 = 9007199254740993;
// -> { "type": "string", "format": "int64", "default": "9007199254740993" }
```

In nami, 7 places use `@encode(string)` (`models/metric-points.tsp`, `ingestion-metrics.tsp`,
`storage-json.tsp`, `common/types.tsp`) and none has a default today (`generated/exact-schema.json`
holds no `default` entry).

nami's own default handling in `emitters/csharp/src/exact-schema.ts` and `scripts/emit-schemas.mjs`
stays on `main` (`ce3b277`, nullable outer-default fix in `db0f41e`, measured 14 Dec 2026):

| Where `@encode(string)` sits | TypeSpec 1.19.0 writes | nami's code |
|---|---|---|
| on the property (`int64` above 2^53, negative, from a typed `const`) | the exact string | changes nothing |
| on the property's own scalar (`DurationNs`) | the exact string | changes nothing |
| on a nullable property (`int64 \| null = 7`) | the string, at the property | rewrites on the outer union node only (no inner copy, `db0f41e`) |
| on the base of the property's scalar (`scalar ProbeDerived extends DurationNs; x?: ProbeDerived = 5`) | `"default": 5`, a number, beside a schema of type `string` | corrects it to `"5"` |

TypeSpec looks for `@encode(string)` on the property and on its scalar, not on the scalar's base,
while nami's emitter follows base scalars.

### Augmenting a template parameter is now an error

```typespec
model Box<T> { a: T; }
model Bar is Box<Ref>;
@@doc(Bar.a::type, "…");   // error augment-decorator-target: Cannot augment a template parameter.
```

nami has 66 augment decorators in `emit-config.tsp` (counted 14 Dec 2026) and all compile. Use `@@doc(Bar.a, "…")` for one
property and `@@doc(Ref, "…")` for the type itself.

### `DocData.sourceTarget`: report where documentation was written

`getDocData`, `getReturnsDocData` and `getErrorsDocData` return an optional `sourceTarget`: the
comment or decorator that supplied the text (typings in `dist/src/core/intrinsic-type-state.d.ts`).

`emitters/nami-lint/src/rules/confusable-identity-documented.ts` uses `getDocData` and `sourceTarget`
on `main` (`59a40ba`), guarded by `writtenOn(scalar, docData.sourceTarget)`:

| Declaration | Diagnostic target |
|---|---|
| `@doc("…") scalar RunnerSessionId extends string;` | `@doc("…")` |
| `/** … */ scalar RunnerSessionId extends string;` | the doc comment |
| a scalar without documentation | the scalar |
| a scalar documented from outside with `@@doc(Scalar, "…")` | the scalar (not `@@doc`, so `#suppress` on the scalar still applies) |

### HTTP library: diagnostics are returned, not reported twice

Queries resolving file bodies and status codes now return `[value, diagnostics]` instead of also
reporting diagnostics. `emitters/csharp/src/emitter.ts` calls `getAllHttpServices(program)` and
discards diagnostics because `@typespec/http`'s own validation runs on the contract. New accessors
should follow `[value, diagnostics]` and let one caller report.

### `.mts` decorator modules

A `.tsp` file can import a `.mts` module directly under bun on 1.19.0 (`export const $decorators =
{ Namespace: { name: $fn } }`). nami keeps compiled `.ts` libraries built via `tsc -b` (`f778109`),
which also type-checks them; use `.mts` for scratch experiments.

### Formatter

Comments inside an `import` statement or inside an empty `#{}` or `#[]` literal no longer crash
`tsp format` or produce invalid TypeSpec.

## What nami's generator does with constructs the language allows

Checked on 14 Dec 2026. "reproduced" rows compiled through nami's two emitters with zero diagnostics
and emitted the shown broken output; "read" rows were identified by reading emitter sources:

| You write | C# output | TypeScript output | State |
|---|---|---|---|
| `model Status { status: string; }` | `class Status` with `string Status` (`CS0542`) | fine | reproduced |
| `removed: never;` | `public required void Removed { get; init; }` | `"removed": never;` | reproduced |
| `detail: { code: string; };` (inline model) | `Nami.Api.Contracts.OTel.Traces. Detail` (empty type name) | `"detail": ;` | reproduced |
| `union U { text: string, num: float64, obj: M }` as property type | `object` (no union type, no diagnostic) | `string \| number \| M` | reproduced |
| model without `namespace` or `@@csharpNamespace` | no declaration, references stay | no declaration, references stay | read |
| `@encode(...)` on a date, `bytes` or 32-bit integer | throws `String encoding needs a converter for …` | `string` | read |
| `total: int64;` without `@encode(string)` | `long` as JSON number; on a type that reaches the OpenAPI output `emit-schemas.mjs` then stops with `numeric 64-bit values need explicit safe-integer bounds` | `number` (loses precision > 2^53) | read |
| `model Tags is string[];` | empty `class Tags {}` beside `IReadOnlyList<string>` | nothing | read |
| names such as `` `content-type` ``, `$schema`, `` `2fa` `` | invalid C# identifiers | property keys quoted, type names not | read |

Two rows were compiled again through the C# emitter on 14 Dec 2026 (`71ed3d9`), in a scratch folder as
described under "How to work with TypeSpec in nami":

- The first row needs a property whose PascalCase name equals the model's name. `model ProbeStatus {
  status: string; }`, which this table named until then, emits a valid `class ProbeStatus` with
  `string Status`.
- A named union in the shape `AttributeValue` has (`null`, `string`, `boolean`, an array of itself and a
  tagged union) became a `closed class`. With a `float64` variant beside the tagged union, or with a
  model that has no tag, the property was `object` and no diagnostic appeared.

Until the generator reports these, keep using named models, no `never` properties, no property named
like its enclosing model, `@discriminated` unions (which emit C# 15 `union` types since `e4c671b`),
and `@encode(string)` on every 64-bit integer.

## `auto dec`: decorators that only store data

Declared with `auto dec` (requires `features: [auto-decorators]` in `tspconfig.yaml`) and read via
`hasAutoDecorator`, `getAutoDecoratorValue`, and `getAutoDecoratorTargets`.

- 23 of the C# emitter's 24 decorators are `auto`, plus `tsBrand` in the TypeScript emitter
  (`catalogValue` stays `extern` because its JS validates its argument).
- A second inline application warns (fails under `--warn-as-error`); a second augment (`@@x(...)`)
  is silent and last-write-wins.
- A library's `tspconfig.yaml` applies only when imported as a package (`import "emitters/csharp"`),
  not by file path; any diagnostic in `tspconfig.yaml` silently drops its `features`.
- `tspd gen-extern-signature` generates typed accessors for auto decorators. It belongs to the package
  `@typespec/tspd`, which nami does not install (14 Dec 2026); nami types the stored records by hand in
  `contracts/emitters/csharp/src/decorators.ts` (`DecoratorArguments`).

## Type info provider: what `mise agent -- type-info` runs on

`contracts/agent-control` exports `$provideTypeInfo = defineTypeInfoProvider(…)` (flag
`type-info-provider` in its `tspconfig.yaml`). `mise agent -- type-info <QualifiedName>` prints the
contract metadata via `program.getTypeInfo`.

## Unused experimental features in nami

- **`typeref` (`typeref`):** Candidate (N114) to replace string index column names in `@duckDbTable`
  with compile-checked type/property references. Wait until non-experimental or verified in
  `playground/neon`.
- **`union … extends` (`union-extends`):** Requires a named base model (rejects model expressions);
  nami spreads an alias (`EngineEnvelope`) on purpose so no extra base type is emitted. C# 15 unions
  need no base class.
- **`declaration-expressions`:** `nami-lint`'s whole-program rules walk `namespace.models` / `unions`
  / `enums` / `scalars` and would skip named inline declarations; keep off until N111 is fixed.

## References

- 1.19.0 release notes: https://typespec.io/release-notes/typespec-1-19-0/
- Earlier release notes: 1.14 (`auto dec`), 1.16 (`union extends`), 1.17 (`declaration-expressions`),
  1.18 (`typeref`)
- Auto decorators: https://typespec.io/docs/extending-typespec/create-decorators/#auto-decorators
- `typeref` and values: https://typespec.io/docs/language-basics/values/
- Union `extends`: https://typespec.io/docs/language-basics/unions/
