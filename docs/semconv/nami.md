# `nami` semantic conventions

Generated from Nami's pinned Weaver registry. Do not edit.

## Attributes

| Key | Type | Stability | Deprecated | Brief | Examples | Annotations |
| --- | --- | --- | --- | --- | --- | --- |
| `nami.attribute.key` | `string` | development |  | An attribute key observed during attribute discovery, as the sender wrote it. | `"http.request.method"`, `"db.query.parameter.id"` | `nami.source_schema`: `"https://ancplua.github.io/nami/schemas/0.5.0"` |
| `nami.attribute.namespace` | `string` | development |  | The namespace of an attribute key observed during attribute discovery. | `"http.request"`, `"gen_ai.usage"` | `nami.source_schema`: `"https://ancplua.github.io/nami/schemas/0.5.0"` |
| `nami.build.diagnostic.count` | `int` | development |  | How many diagnostics of nami's instrumentation analyzer the build of the service reported (NAMI001 to NAMI005). | `0`, `2` | `nami.source_schema`: `"https://ancplua.github.io/nami/schemas/0.5.0"` |
| `nami.build.diagnostics` | `string[]` | development |  | The diagnostics of nami's instrumentation analyzer that the build of the service reported, as the compiler printed them. | `["Program.cs(12,5): warning NAMI005: Logs not reported by nami: a LoggerFactory made with new keeps the providers it is given. Make it with LoggerFactory.Create, or take it from a host [Shop.Api]"]` | `nami.source_schema`: `"https://ancplua.github.io/nami/schemas/0.5.0"` |
| `nami.build.project.count` | `int` | development |  | How many projects the build report of the service speaks of: the application project and every project it references, also through another one. | `3` | `nami.source_schema`: `"https://ancplua.github.io/nami/schemas/0.5.0"` |
| `nami.build.projects` | `string[]` | development |  | The projects the build report of the service speaks of, each with what nami's instrumentation analyzer reported there. | `["Shop.Api: 1","Shop.Legacy: unknown","Shop.Domain: 0"]` | `nami.source_schema`: `"https://ancplua.github.io/nami/schemas/0.5.0"` |
| `nami.gen_ai.tool.call.arguments_hash` | `string` | development |  | A hash of the tool call arguments; never the arguments themselves. | `"sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08"` | `nami.source_schema`: `"https://ancplua.github.io/nami/schemas/0.5.0"` |
| `nami.project.id` | `string` | development |  | The nami project a resource belongs to. | `"tomo"`, `"nami"` | `nami.source_schema`: `"https://ancplua.github.io/nami/schemas/0.5.0"` |
| `nami.record.rejection.reason` | `string` | development |  | Why ingest rejected an individual OTLP record via partialSuccess (`future_timestamp` when a timestamp exceeds collector receipt time plus the configured clock-skew bound). | `"future_timestamp"` | `nami.source_schema`: `"https://ancplua.github.io/nami/schemas/0.5.0"` |
| `nami.value.replacement.reason` | `string` | development |  | Why ingest replaced a value and kept what carries it. | `"depth"`, `"invalid_utf16"` | `nami.source_schema`: `"https://ancplua.github.io/nami/schemas/0.5.0"` |

## Metrics

| Name | Instrument | Unit | Stability | Deprecated | Brief |
| --- | --- | --- | --- | --- | --- |
| `nami.collector.attributes.coalesced` | counter | `{attribute}` | development |  | Alias attributes coalesced into a canonical semantic convention key. |
| `nami.collector.attributes.dropped` | counter | `{attribute}` | development |  | Attributes removed by a size bound of ingest. |
| `nami.collector.attributes.sanitization_failed` | counter | `{attribute}` | development |  | Strings the credential stage could not process. |
| `nami.collector.records.rejected` | counter | `{record}` | development |  | Individual OTLP records rejected at ingest via partialSuccess because a timestamp exceeded the configured future clock-skew bound. |
| `nami.collector.values.replaced` | counter | `{value}` | development |  | Values ingest replaced while keeping what carries them (an attribute key or value, a name, a status message). |
