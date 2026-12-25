# Claude Code & Anthropic OTLP Telemetry — Semantic Convention Reference

**Core OpenTelemetry Semantic Conventions:**
[`v1.46.0`](https://github.com/open-telemetry/semantic-conventions/releases/tag/v1.46.0)  
**GenAI Semantic Conventions:**
[`open-telemetry/semantic-conventions-genai`](https://github.com/open-telemetry/semantic-conventions-genai) commit
[`7b535d4a`](https://github.com/open-telemetry/semantic-conventions-genai/tree/7b535d4aa23e6d1996b55bf1f40064a6caaace09)
(19 Dec 2026), the commit `registry/generate.py` pins. The core repository deprecated every `gen_ai.*` definition and moved it there. Every `gen_ai.*` name
below has Development stability.
- The GenAI repository's only release is [`v0.1.0`](https://github.com/open-telemetry/semantic-conventions-genai/tree/v0.1.0)
  (21 Nov 2026); the changes after it used here are unreleased, and their dates name the day they reached `main`.
- `7b535d4a` declares core v1.46.0 as its dependency (`model/manifest.yaml`), so this pairing is the one upstream
  declares. GenAI `main` moved to it on 18 Dec
  ([#846](https://github.com/open-telemetry/semantic-conventions-genai/pull/846)); `v0.1.0` declares v1.45.0.
- Until 19 Dec nami pinned v1.45.0 and
  [`c88deb28`](https://github.com/open-telemetry/semantic-conventions-genai/tree/c88deb2806025eff4778cf9e5ab09994072f0c47),
  and this document followed them. Compared on 22 Dec, the move changed three things below:
  - core v1.46.0 deprecates `session.id`, which Claude Code sends (§3.2), and moves it to
    [semantic-conventions-client-side](https://github.com/open-telemetry/semantic-conventions-client-side);
  - `gen_ai.tool.call.result` is an object around the result (§2);
  - Anthropic's token rule names the field of the Messages API (§2).
- The GenAI docs moved on 16 Dec (#797): the attribute registry is `docs/gen-ai/registry/README.md`, the Anthropic page
  `docs/anthropic/README.md`. The links below name the pinned commit, so a further move does not break them.  
**Protocol:** [OpenTelemetry Protocol (OTLP)](https://opentelemetry.io/docs/specs/otlp/)  
**Vendor sources, read on 16 Dec 2026:**
- Claude Code: [Monitoring](https://code.claude.com/docs/en/monitoring-usage).
- Claude API: [OpenTelemetry span reference](https://platform.claude.com/docs/en/api/opentelemetry/spans) and
  [OpenTelemetry tracing](https://platform.claude.com/docs/en/manage-claude/opentelemetry).
- Claude Code: [changelog](https://github.com/anthropics/claude-code/blob/main/CHANGELOG.md), read up to
  2.1.348 on 16 Dec 2026.
- Observed: the capture of Claude Code 2.1.348 of 16 Dec 2026 in
  `tests/Nami.IntegrationTests/Fixtures/ClaudeCodeOtlp`. When a release changes the telemetry, record the capture
  again as that folder's README says ("Re-recording"), then bring this document up to what was sent. It replaced the
  capture of 2.1.346 of 11 Dec 2026, which had replaced the one of 2.1.331 of 23 Nov 2026; where a statement below
  names 2.1.331 or 2.1.346, it was observed in that earlier capture. 2.1.348 sent the same records and keys as
  2.1.346; only the value of `gen_ai.response.id` changed (Spans).
- Observed outside that capture: one recording of the sessions s4 to s7 on 24 Nov 2026 (2.1.331, not kept), which
  that README describes under "Sessions outside the fixture". The background Bash command and
  `claude_code.skill_activated` in §3.2 come from it. The MCP tool-call span and log note in §3.2 and §4 comes from
  separate live captures of 2.1.352 (2026-12-18) and 2.1.357 (2026-12-24), verified on 2026-12-25 outside the
  `Fixtures/ClaudeCodeOtlp` folder.

Claude Code traces are beta, and Claude API tracing follows development-stability GenAI conventions (§3.3), so
attribute and span names can still change between versions.

This document separates three kinds of name: **standard OTLP fields**, **OpenTelemetry semantic-convention
attributes**, and **vendor-defined fields**. The vendor fields come from two emitters: the **Claude Code CLI**, and the
**Anthropic SDK together with the Claude API's server-side tracing**. The vendor names are kept from the supplied
telemetry inventory and the vendor documentation above. OpenTelemetry guarantees neither their presence nor their
meaning.

This document records names and meanings only. It does not define application-specific schemas, capture modes,
persistence policies or verification states. It renames nothing: data keeps the name it was sent with. Where a vendor
name and a convention name describe the same or a related quantity, §4 states how they relate.

## 1. OTLP Data Model

- OTLP traces include resource and instrumentation-scope information, spans, span events and span links.
  - Span **name** and span **kind** are separate fields. `anthropic.messages.create` with kind CLIENT and
    `anthropic.messages.create` with kind SERVER are two spans with one name.
  - A registry group id such as `span.anthropic.messages.create.client` is not a span name.
  - Vendor-supplied instrumentation-scope names and span names are not standardized semantic conventions.
- OTLP attributes are key/value entries whose values use `opentelemetry.proto.common.v1.AnyValue`. The variants are
  `string_value`, `bool_value`, `int_value`, `double_value`, `array_value`, `kvlist_value` and `bytes_value`. This is
  distinct from `google.protobuf.Any` and from the Protobuf wire type.
- Native timestamps:
  - Log records carry `time_unix_nano` and `observed_time_unix_nano`; span events carry `time_unix_nano`.
  - Claude Code's `event.timestamp` is a vendor attribute holding an ISO 8601 string on its log events. It is neither
    native field.
- Event names:
  - Claude Code documents its log events by prefixed names such as `claude_code.tool_result`.
  - The same records carry an `event.name` attribute with the unprefixed value, such as `tool_result`.
  - Read the record's own event name field and body per version before relying on either.
- In protobuf JSON mapping, `int64` is a decimal string; this does not change the decoded `AnyValue` variant. A
  `string_value` that contains digits stays a string-valued attribute.
  - Claude Code sent some numbers as strings in older versions.
  - Its changelog says numeric attributes on `api_request` and `api_error` events are now emitted as numbers.
- Span links are native OTLP objects. An attribute named `link.type` is a vendor-defined key, not the link model.

### 1.1 Specification rules for values, limits and encodings

These rules come from the current OpenTelemetry Specification, read on 16 Nov 2026, not from the semantic conventions.
The sources are
[Common: AnyValue and attribute limits](https://opentelemetry.io/docs/specs/otel/common/#anyvalue),
[Attribute type mapping](https://opentelemetry.io/docs/specs/otel/common/attribute-type-mapping/),
[Mapping to non-OTLP formats](https://opentelemetry.io/docs/specs/otel/common/mapping-to-non-otlp/) and
[OTLP JSON Protobuf Encoding](https://opentelemetry.io/docs/specs/otlp/#json-protobuf-encoding).

Semantic-convention attributes are not limited to primitives and homogeneous arrays of primitives: core v1.46.0 types
`http.request.body.content`, `http.response.body.content` and `feature_flag.result.value` as `any`, and the GenAI
repository types its nine content attributes (§2) as `any`. Older SDKs applied the value length limit only to strings
and string arrays; maps and arbitrarily nested `AnyValue` structures can be written in the OTLP protobuf model, and the
newer Common Specification defines limits for them recursively. A receiver that accepts them chooses its own handling
and budget. That is the receiver's policy, not a requirement of the conventions.

**Values** (the API and SDK rules: what an SDK must keep and pass on to processors and exporters)
- An attribute value is any `AnyValue`: maps and arrays of `AnyValue` included, nested to any depth. Only primitive
  arrays must be homogeneous.
- Empty values, zero, empty strings and empty arrays are meaningful and MUST be kept. A null inside an array that could
  not be avoided MUST be kept as it is.
- Keys are non-empty, and their case MUST be preserved.

**Limits** (defined for SDKs; a receiver sets its own)
- A count limit discards the attributes beyond it. It applies to top-level attributes only.
- A length limit truncates strings per character and byte arrays per byte, element by element inside arrays and maps.
- A value deeper than the depth limit is replaced by an empty value.
- The defaults are 128 attributes, unlimited length, and depth 64.
- Resource attributes SHOULD be exempt, and metric attributes are exempt for now.

**Mapping data into `AnyValue`**
- Integers in the signed 64-bit range SHOULD be `int_value`; larger ones a decimal `string_value`.
- Invalid UTF-8 SHOULD be `bytes_value`.
- A sender that puts numbers into `string_value` deviates from this. The value is still a string, as sent.

**Non-OTLP formats** (a tool's JSON answer is one)
- Byte arrays SHOULD be Base64. The string form of a value is lossy.
- Dropped counts (`otel.dropped_attributes_count`, `otel.dropped_events_count`, `otel.dropped_links_count`) MUST be
  reported when not zero, unless the format has a direct equivalent field.

**OTLP/JSON**
- `traceId` and `spanId` are hex.
- 64-bit integers are decimal strings, and decoders accept numbers or strings.
- Enums are integers, never names.
- Keys are lowerCamelCase.
- Unknown fields MUST be ignored.
- Requests and responses MUST carry `Content-Type: application/json`.

## 2. Standard OpenTelemetry / GenAI Attributes

The following names are defined by the OpenTelemetry semantic-convention repositories. The `gen_ai.*` conventions are
maintained in
the [dedicated GenAI repository](https://github.com/open-telemetry/semantic-conventions-genai/blob/7b535d4aa23e6d1996b55bf1f40064a6caaace09/docs/gen-ai/registry/README.md).

| Area                             | Standard attribute names                                                                                                                                                           |
|:---------------------------------|:-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| Provider, model, and operation   | `gen_ai.provider.name`, `gen_ai.operation.name`, `gen_ai.request.model`, `gen_ai.response.model`, `gen_ai.request.reasoning.level`, `gen_ai.request.max_tokens`, `gen_ai.request.stream` |
| Service tier                     | `gen_ai.request.service_tier`, `gen_ai.response.service_tier` (since 24 Nov)                                                                                                       |
| Conversation and agent           | `gen_ai.conversation.id`, `gen_ai.conversation.compacted`, `gen_ai.agent.id`, `gen_ai.agent.name`, `gen_ai.agent.invocation.root` (since 4 Dec)                                    |
| Token usage                      | `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`, `gen_ai.usage.cache_read.input_tokens`, `gen_ai.usage.cache_write.input_tokens`, `gen_ai.usage.reasoning.output_tokens` |
| Tool calls                       | `gen_ai.tool.name`, `gen_ai.tool.call.id`, `gen_ai.tool.type`, `gen_ai.tool.definitions`                                                                                           |
| Message content                  | `gen_ai.input.messages`, `gen_ai.output.messages`                                                                                                                                  |
| Response details                 | `gen_ai.response.id`, `gen_ai.response.finish_reasons`, `gen_ai.response.time_to_first_chunk`                                                                                      |
| Resource identity (core semconv) | `service.name`, `service.instance.id`                                                                                                                                              |
| Session (core semconv)           | `session.id` (development in v1.45.0; deprecated in v1.46.0 and moved to `semantic-conventions-client-side`)                                                                       |
| Errors and peers (core semconv)  | `error.type`, `server.address`, `server.port`, all stable                                                                                                                         |

- **Messages and other content.** `gen_ai.system_instructions`, `gen_ai.input.messages`, `gen_ai.output.messages`,
  `gen_ai.tool.definitions`, `gen_ai.tool.call.arguments`, `gen_ai.tool.call.result`, `gen_ai.retrieval.documents`,
  `gen_ai.memory.records` and `gen_ai.prompt.variables` have type `any`
  ([Recording content on attributes](https://github.com/open-telemetry/semantic-conventions-genai/blob/7b535d4aa23e6d1996b55bf1f40064a6caaace09/docs/README.md#recording-content-on-attributes)).
  - They MUST be recorded as `AnyValue` values that conform to the JSON schemas. Since 9 Dec, instrumentations
    SHOULD NOT serialize them to JSON strings; the text names no fallback for spans or events.
  - Properties without a value SHOULD be omitted rather than set to `null`, except optionally in user-provided objects
    such as tool call arguments; `null` elements in arrays SHOULD be kept. Consumers SHOULD NOT rely on `null` and
    absent properties being distinguished (since 9 Dec).
  - Custom message parts, tool definitions, and server tool calls and responses documented by provider conventions SHOULD
    prefix `type` with `gen_ai.provider.name` (for example `anthropic.search_result`). Those that the conventions don't
    document SHOULD be recorded with `type` `_OTHER` and `type_original` set to the provider's wire discriminator, or the
    object's fully qualified type name when none is available (since 9 Dec). `blob` parts may carry additional properties,
    like every other part (since 14 Dec).
  - `gen_ai.tool.call.result` is an object: the result in `value`, as message parts in `parts`, or both (since 16 Dec,
    #676; before, it was the result itself).
  - The Claude API's spans and Claude Code's `gen_ai.tool.definitions` (§3.2) send JSON strings in the schema's
    format. That deviates from the `AnyValue` requirement and SHOULD NOT rule above; the value is still a string, as sent.
  - A vendor string payload under some other key is not a form of the convention.
- **Provider.** `gen_ai.provider.name` identifies the provider and is `anthropic` for Anthropic. `gen_ai.system` is
  the deprecated name it replaced; the GenAI repository does not define `gen_ai.system`.
- **Anthropic's token rule** (GenAI conventions, Anthropic page):
  `gen_ai.usage.input_tokens = input_tokens + cache_read_input_tokens + cache_creation_input_tokens`. Anthropic's own
  `input_tokens` excludes cached tokens.
  - `cache_creation_input_tokens` is the field of the Messages API. Until 18 Dec (#852) the formula of the conventions
    called it `cache_write_input_tokens`.
  - `gen_ai.usage.cache_read.input_tokens` counts tokens read from the provider-managed cache.
  - `gen_ai.usage.cache_write.input_tokens` counts tokens written to it.
  - Reasoning tokens are part of the output tokens. `gen_ai.usage.reasoning.output_tokens` corresponds to
    `usage.output_tokens_details.thinking_tokens` (since 15 Dec), the field §3.2 observed in the CLI's own result.
  - Compaction tokens are outside `gen_ai.usage.*` (see §3.3).
- **Streaming** (since 15 Dec). A streaming inference span ends when the stream completes, fails or is closed by the
  caller; its `gen_ai.usage.*` attributes and token metrics are recorded once when the operation ends from the usage
  reported up to then (including usage reported after the last output chunk), and can be lower than the tokens used if
  the stream ended early.
- **Tool errors** (since 4 Dec). On an `execute_tool` span (and its duration metric) whose tool result indicates an
  error, `error.type` SHOULD be the result's error code when it has one and `_OTHER` otherwise; the conventions name
  Anthropic's `is_error` on a `tool_result` block as such a signal and changed MCP's `CallToolResult.isError` from
  `tool_error` to `_OTHER`.
- Vendor keys containing `cache_creation` remain vendor-specific and are **not** renamed; §4 gives their relation to
  `gen_ai.usage.cache_write.input_tokens`.

## 3. Anthropic / Claude Code Telemetry (Vendor-Defined)

These names are vendor-defined telemetry, including unprefixed keys. Appearing in OTLP does not make them
OpenTelemetry-defined attribute names.

### 3.1 Telling the emitters apart

| Emitter                    | How to recognise it                                                                                                                                                                                                                                                                       |
|:---------------------------|:------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| Claude Code CLI            | `service.name` is `claude-code`, or `claude-code-desktop` for local sessions from the Code tab of the Claude Desktop app (vendor page, 16 Dec 2026), unless the user overrides it. Observed instrumentation scopes (Claude Code 2.1.331 and 2.1.346): `com.anthropic.claude_code` for metrics, `com.anthropic.claude_code.events` for log events, `com.anthropic.claude_code.tracing` for spans. Span, event and metric names start with `claude_code.` |
| Anthropic SDK              | Span names start with `anthropic.`; kind CLIENT for requests, INTERNAL otherwise. Instrumentation scope `com.anthropic.sdk.<language>` or `com.anthropic.sdk.cli`, plus `.<platform>` on a cloud platform's client (span reference, 16 Dec 2026); `service.name` is the application's |
| Claude API (server side)   | Span names start with `anthropic.`, except the MCP client spans, named by MCP method; kind SERVER for requests, CLIENT for MCP client spans, INTERNAL for the steps inside. Delivered through a telemetry destination registered in the Console, parented under the SDK span through `traceparent`. Instrumentation scope `com.anthropic.claude-platform`, `service.name` `claude-platform` (span reference, 16 Dec 2026) |

`app.entrypoint` and `app.version` are opt-in and off by default in Claude Code, so they cannot identify the emitter.

### 3.2 Claude Code CLI

**Spans (traces beta).** Every span carries `span.type` with its own name.

- `claude_code.interaction`: the root, one per user prompt.
- `claude_code.llm_request`.
- `claude_code.tool`, with the children `claude_code.tool.blocked_on_user` and `claude_code.tool.execution`.
- `claude_code.hook`, only with detailed beta tracing.

A subagent's `claude_code.llm_request` and `claude_code.tool` spans nest under the `claude_code.tool.execution` span
of the parent's Agent tool call, not under its `claude_code.tool` span. Every span of the subagent carries
`gen_ai.conversation.id` equal to its `agent_id`. `agent_id` itself is on its events and its `claude_code.llm_request`
and `claude_code.tool` spans, not on its `claude_code.tool.execution` and `claude_code.tool.blocked_on_user` spans, so
`gen_ai.conversation.id` is the key that finds all of them. Observed in 2.1.331 and again in 2.1.346 on the subagent of s2: its two
`claude_code.llm_request` and two `claude_code.tool` spans under the Agent call's `claude_code.tool.execution`, none
under its `claude_code.tool`, and `agent_id` on 4 of its 8 spans.

**GenAI attributes on the spans** (observed in 2.1.346 and 2.1.348). Every span carries `gen_ai.provider.name` and
`gen_ai.conversation.id`, and a copy of each resource attribute set through `OTEL_RESOURCE_ATTRIBUTES`, such as
`gen_ai.agent.name`.

| Span | `gen_ai.operation.name` | Further `gen_ai.*` attributes |
|:-----|:------------------------|:------------------------------|
| `claude_code.interaction` | `invoke_agent` | none; `gen_ai.agent.invocation.root`, which the conventions add for the outermost invocation since 4 Dec, is not in the capture |
| `claude_code.llm_request` | `chat` (since 2.1.331) | `gen_ai.system`, `gen_ai.request.model`. When the request got an answer: `gen_ai.response.id` (since 2.1.347 the API's message id, `msg_…`; before, the request id), `gen_ai.response.finish_reasons` and, since 2.1.331, `gen_ai.response.model`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`, `gen_ai.usage.cache_read.input_tokens` and `gen_ai.usage.cache_write.input_tokens`, all integers. Since 2.1.346 on every request: `gen_ai.request.max_tokens`, `gen_ai.request.reasoning.level`, `gen_ai.request.stream` and, with `OTEL_LOG_TOOL_DETAILS`, `gen_ai.tool.definitions` (see Gates); on an answered request also `gen_ai.response.time_to_first_chunk`, and `gen_ai.usage.reasoning.output_tokens` when the answer had reasoning |
| `claude_code.tool` | `execute_tool` | `gen_ai.tool.name`, `gen_ai.tool.call.id`; since 2.1.346 `gen_ai.tool.type` (`function` on all 16) |
| `claude_code.tool.execution` | | `gen_ai.tool.call.id` |
| `claude_code.tool.blocked_on_user` | | `gen_ai.tool.call.id` since 2.1.346 |

- `claude_code.llm_request` keeps Claude Code's own keys beside the GenAI ones: `model`, `request_id`,
  `input_tokens`, `output_tokens`, `cache_read_tokens` and `cache_creation_tokens`. §4 relates each pair. Since
  2.1.346 it also carries `canonical_model`, `cost_usd`, `cache_outcome` and `cache_ttl` (on 15 of the 17 answered
  requests: `cold` 3 times, `hit` 12 times, `cache_ttl` `1h` on all 15; the two without them are the subagent's, whose
  cache writes were 5-minute ones in `cache_creation_5m_tokens`) and the core keys `server.address` and
  `server.port` (`api.anthropic.com`, `443`).
- Since 2.1.346 `claude_code.tool.execution` and `claude_code.tool.blocked_on_user` carry `tool_name` and
  `tool_name_safe` like `claude_code.tool`; `claude_code.tool.blocked_on_user` also carries `tool_use_id`.
- For MCP tool calls (observed in live captures of 2.1.352 on 2026-12-18 and 2.1.357 on 2026-12-24, verified 2026-12-25),
  `claude_code.tool` also carries `anthropic.mcp.server.name` (the MCP server name), `gen_ai.tool.name` (the unprefixed
  MCP tool name), `tool_name` (`mcp__<server>__<tool>`), and `tool_name_safe` (`mcp_other`), whereas the corresponding
  `claude_code.tool_result` and `claude_code.tool_decision` log events record `"tool_name": "mcp_tool"` without the MCP
  server or tool name.
- `gen_ai.usage.input_tokens` follows Anthropic's token rule (§2): it includes the cache tokens read and written.
  `input_tokens` on the same span does not, so the two numbers differ on every request that used the cache.
- Since 2.1.346 Claude Code sends `gen_ai.usage.reasoning.output_tokens` on a request whose answer had reasoning:
  3 of the 17 answered requests in the capture of 2.1.348 (4 in that of 2.1.346), each count a part of the same
  span's `output_tokens` (131 of 202, for example). The
  changelog does not name it. 2.1.331 sent none; there only the CLI's own result counted thinking tokens
  (`output_tokens_details.thinking_tokens`).
- The `api_request` event and the `claude_code.token.usage` metric carry Claude Code's keys only. Since 2.1.346
  `api_request` also carries `canonical_model`, `cache_outcome`, `cache_ttl` and `context_window_size` (`1000000` on all
  17 requests of Haiku 5.5).
- A span of a request that got an answer has one span link with the attribute `link.type`.

**Status and `error.type`** (since 2.1.346; the changelog: "Failed turns now have the status error, so check
dashboards and alerts that count it")

- A turn that fails sets status error on its `claude_code.interaction` span; 2.1.331 left that status unset. In A
  and B (no credential) the interaction span and the failed `claude_code.llm_request` span both carry status error
  and `error.type` `client_error`; the request span had status error already in 2.1.331, with the SDK's error text
  as its status message.
- A failing tool call's `claude_code.tool.execution` span had status error already in 2.1.331. Since 2.1.346 it
  also carries `error.type` `tool_error` (s1's failing `python3 -m unittest -q`).
- `error.type` is the core conventions' stable attribute (§2). A count of error spans per session changes with this
  release: A and B have two each instead of one.
- `tool_error` does not follow the current GenAI rule: for a tool result that indicates an error, the conventions ask
  for the result's error code or `_OTHER` on the `execute_tool` span (since 4 Dec, §2; `tool_error` was MCP's older
  convention value, and Anthropic's SDK/API spans also still emit it, §3.3). In the capture `error.type` also sits on
  `claude_code.tool.execution`, not on the `claude_code.tool` span that carries `execute_tool`.

**Span events**

- `gen_ai.request.attempt` on `claude_code.llm_request`: one per retry attempt.
- `tool.output` on `claude_code.tool`, with `OTEL_LOG_TOOL_CONTENT=1`.

**Log events.** The table lists the events from the original inventory. The vendor page of 16 Dec 2026 lists
these twelve further ones, all prefixed `claude_code.`: `api_retries_exhausted`, `permission_mode_changed`,
`hook_registered`, `hook_execution_start`, `subagent_completed`, `compaction`, `mcp_server_connection`,
`managed_settings_resolved`, `auth`, `internal_error`, `feedback_survey` and `retention_sweep`.

| Group           | Events                                                                                                                                                                                                                                |
|:----------------|:--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| Prompts and API | `claude_code.user_prompt`, `claude_code.assistant_response`, `claude_code.api_request`, `claude_code.api_error`, `claude_code.api_refusal`, `claude_code.api_request_body`, `claude_code.api_response_body`, `claude_code.system_prompt` |
| Tools           | `claude_code.tool_result`, `claude_code.tool_decision`, `claude_code.at_mention`                                                                                                                                                       |
| Hooks           | `claude_code.hook_execution_complete`, `claude_code.hook_plugin_metrics`                                                                                                                                                              |
| Plugins, skills | `claude_code.plugin_installed`, `claude_code.plugin_loaded`, `claude_code.skill_activated`                                                                                                                                             |
| Safety          | `claude_code.safety_event`                                                                                                                                                                                                            |

- `claude_code.skill_activated` carries `skill.name`, `invocation_trigger` and `skill.source`. In 2.1.331 (s7 of
  24 Nov 2026) they were `calc-summary`, `claude-proactive` and `projectSettings`, and the event came between the
  `tool_decision` and the `tool_result` of the Skill tool call.

**Metrics**

| Metric                              | Unit   | `type` attribute                                                                  |
|:------------------------------------|:-------|:----------------------------------------------------------------------------------|
| `claude_code.session.count`         | –      |                                                                                   |
| `claude_code.lines_of_code.count`   | –      |                                                                                   |
| `claude_code.pull_request.count`    | –      |                                                                                   |
| `claude_code.commit.count`          | –      |                                                                                   |
| `claude_code.cost.usage`            | USD    |                                                                                   |
| `claude_code.token.usage`           | tokens | `input` (excludes prompt-cache tokens), `output`, `cacheRead`, `cacheCreation` (5-minute and 1-hour together) |
| `claude_code.code_edit_tool.decision` | –    |                                                                                   |
| `claude_code.active_time.total`     | s      | `user` or `cli`                                                                   |

Since 2.1.345 (its changelog; observed in 2.1.346) the data points of `cost.usage`, `token.usage`,
`lines_of_code.count` and `code_edit_tool.decision` carry `canonical_model`; `code_edit_tool.decision` also
carries `model`.

**Correlation keys**

| Key                                 | Meaning                                                                                                              |
|:------------------------------------|:---------------------------------------------------------------------------------------------------------------------|
| `session.id`                        | Client-side semconv attribute since core v1.46.0 (§2), used for Claude Code's own session; `/clear` replaces it      |
| `ccr.session.id`                    | The cloud session                                                                                                    |
| `tool_use_id`                       | The model's tool-use block id. It joins `claude_code.tool` spans (and, since 2.1.346, `claude_code.tool.blocked_on_user` spans) to `tool_result` and `tool_decision` events and to hook payloads |
| `request_id`, `client_request_id`, `message.uuid` | Request and message identity                                                                           |
| `event.sequence`, `interaction.sequence` | Ordering counters, per process rather than per session                                                           |
| `agent_id`, `parent_agent_id`       | Subagents and teammates. A subagent's `claude_code.tool.execution` and `claude_code.tool.blocked_on_user` spans carry no `agent_id`; `gen_ai.conversation.id` equals it on all its spans (2.1.331 and 2.1.346, see Spans) |
| `query_source`                      | The issuing subsystem; detailed beta tracing only                                                                    |
| `workflow.run_id`, `workflow.name`  | Agents spawned by a workflow                                                                                         |

**Gates**

- Content and details come only with `OTEL_LOG_USER_PROMPTS`, `OTEL_LOG_ASSISTANT_RESPONSES`, `OTEL_LOG_TOOL_DETAILS`,
  `OTEL_LOG_TOOL_CONTENT`, `OTEL_LOG_MANAGED_SETTINGS`, `OTEL_LOG_RAW_API_BODIES` or, since 2.1.346,
  `OTEL_LOG_SYSTEM_PROMPTS`.
- Since 2.1.346 `OTEL_LOG_TOOL_DETAILS` also puts the tools offered to the model on `claude_code.llm_request` as
  `gen_ai.tool.definitions`: a JSON string of `{"type":"function","name":…}` entries, names only, 414 characters
  for the main agent's eleven tools in the capture. The conventions define the attribute as structured `any`; sending a
  JSON string deviates from §2.
- `OTEL_LOG_SYSTEM_PROMPTS` (2.1.346, off by default) puts custom and appended system prompts on trace spans in
  terminal and SDK sessions. The capture leaves it unset, so their form is not observed here.
- Content is truncated at `CLAUDE_CODE_OTEL_CONTENT_MAX_LENGTH`: 61,440 UTF-16 code units by default, the
  `[TRUNCATED ...]` marker included. The unit is UTF-16 code units, not UTF-8 bytes. One code unit takes at most
  3 UTF-8 bytes, so a value cut at the default is at most 184,320 UTF-8 bytes.
- The documentation's example value for raising the limit is 262,144 code units. At that setting a value can reach
  786,432 UTF-8 bytes.
- A receiver's own byte limit, and its own truncation marker, are separate from Claude Code's. A value can carry
  both markers.

**What is not there.** In the documented tool span and `tool_result` attributes, no attribute carries a Bash exit
code. There are `success`, `error_type` and `error_class`, and `error`, which holds the full message only with
`OTEL_LOG_TOOL_DETAILS`.

Nothing reported how a Bash command run in the background ended (2.1.331, s5 of 24 Nov 2026, one recording). Its
`tool_result` came 344 ms after the call with `success` `"true"`, which says that the command started, not how it
ended. Its `tool_parameters`, `full_command` and `claude_code.tool` span were the same as for a foreground run; only
`tool_input`, sent with `OTEL_LOG_TOOL_DETAILS`, held `"run_in_background":true`. No later event or span carried
the command's outcome.

### 3.3 Anthropic SDK and Claude API spans

| Span name                                                      | Kind                         | Notes                                                                                         |
|:---------------------------------------------------------------|:-----------------------------|:----------------------------------------------------------------------------------------------|
| `anthropic.messages.create`                                    | CLIENT (SDK), SERVER (API)   | token usage                                                                                   |
| `anthropic.chat.completions.create`                            | SERVER (API)                 | OpenAI-compatible `POST /v1/chat/completions`; token usage; `gen_ai.response.finish_reasons` instead of `anthropic.message.stop_reason` (span reference, 16 Dec 2026) |
| `anthropic.model_request`                                      | INTERNAL (API)               | token usage                                                                                   |
| `anthropic.compaction`                                         | INTERNAL (API)               | compaction's model and token usage sit on its child `anthropic.model_request` spans (span reference, 16 Dec 2026); the tracing guide's "Counting tokens" still lists `anthropic.compaction` alongside `anthropic.model_request` and `anthropic.session.outcome_evaluation` |
| `anthropic.session.outcome_evaluation`                         | INTERNAL (API)               | token usage                                                                                   |
| `anthropic.messages.tool_runner`                               | INTERNAL (SDK)               | `gen_ai.operation.name` = `invoke_agent`; no usage attributes                                 |
| `anthropic.tool_use`, `anthropic.mcp_tool_use`, `anthropic.custom_tool_use` | INTERNAL (SDK, API) | `gen_ai.operation.name` = `execute_tool` (`anthropic.custom_tool_use` is SDK only)        |
| `anthropic.<resources>.<method>`                               | CLIENT (SDK)                 | other SDK request methods; resource ids as `anthropic.<resource>.id`                          |
| `anthropic.environment.work`                                   | INTERNAL (SDK, Anthropic CLI `ant`) | self-hosted sandbox work items (span reference, 16 Dec 2026)                           |
| `anthropic.session.turn`                                       | INTERNAL (API)               | `gen_ai.operation.name` = `invoke_agent`, `gen_ai.agent.*`, `anthropic.session.turn.stop_reason` (span reference, 16 Dec 2026) |
| `anthropic.sessions.<method>`                                  | CLIENT (SDK), SERVER (API)   | for example `anthropic.sessions.create`, `anthropic.sessions.events.send`, `anthropic.sessions.update` |
| `anthropic.messages.count_tokens`, `anthropic.messages.batches.<method>` | CLIENT (SDK), SERVER (API) | `anthropic.message.count_tokens.input_tokens` (SDK span only) is a count, not usage |
| MCP client spans: `initialize`, `tools/list`, `tools/call <tool>` | CLIENT (API)              | `mcp.method.name`, `mcp.protocol.version`, `anthropic.mcp.server.name`, `gen_ai.tool.name`, `jsonrpc.request.id`, `rpc.status_code` |

`anthropic.chat.completions.create` is listed for completeness: the Claude API emits this span for its
OpenAI-compatible endpoint. nami still serves Claude only
([decision 0004](../decisions/0004-nami-serves-claude-only.md)) and models no OpenAI client.

The span reference of 16 Dec 2026 still follows the GenAI conventions at commit `e57c543b` of 24 Sep 2026. Against
`7b535d4a` it differs in these points: content as JSON strings; service tier as `anthropic.request.service_tier` and
`anthropic.response.service_tier`; `anthropic.message.stop_reason` (string) on `anthropic.messages.create` instead of
`gen_ai.response.finish_reasons` (array); `anthropic.tool_result.content` (JSON string) on tool spans instead of
`gen_ai.tool.call.result` (an object with `value` or `parts`, §2); server tool calls as `tool_call` and
`tool_call_response`, not `server_tool_call` and `server_tool_call_response`; other blocks as `anthropic_<type>` with no
other fields on the part, instead of `_OTHER` with `type_original` (for undocumented parts) or dot-separated
`anthropic.<type>` (for provider-documented custom parts); `error.type` set to `tool_error` on SDK/agent tool failures
and MCP `tools/call` failures rather than the result's error code or `_OTHER` (Messages API server tools do put the
result's `error_code` in `error.type`, and MCP JSON-RPC errors put the JSON-RPC error code in `error.type`).

**Counting tokens without counting twice**

- When a Messages API request has both an SDK span and an API span, sum the API spans. Both are named
  `anthropic.messages.create`; the CLIENT one is the SDK's and its SERVER child is the API's.
- On SDK spans, add `anthropic.usage.compaction.input_tokens` and `.output_tokens`, because `gen_ai.usage.*` leaves
  compaction out.
- On API spans, sum `anthropic.model_request` (including those under `anthropic.compaction`) and
  `anthropic.session.outcome_evaluation` — or add compaction's child `anthropic.model_request` spans to
  `anthropic.messages.create` SERVER spans — never both SDK and API spans.

### 3.4 Vendor attribute inventory

The supplied inventory, unchanged. It mixes the two emitters:
- Keys with the `anthropic.` prefix are mostly span attributes of the SDK and the API.
- Unprefixed keys are mostly Claude Code's. Claude Code also sends a few undocumented `anthropic.*` attributes, such as
  `anthropic.plan`, which was observed in the capture.

| Domain                              | Anthropic / Claude Code keys from the supplied inventory                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
|:------------------------------------|:------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Session & Request Identity**      | `anthropic.session.id`, `anthropic.session.thread.id`, `ccr.session.id`, `anthropic.request.id`, `request_id`, `client_request_id`, `prompt.id`, `message.uuid`, `anthropic.organization.id`, `anthropic.workspace.id`, `anthropic.environment.id`, `anthropic.environment.work.id`                                                                                                                                                                                                                                                                                                                                                                   |
| **Ordering & Process Scope**        | `event.sequence`, `event.timestamp`, `interaction.sequence`, `interaction.duration_ms`, `app.entrypoint`, `app.version`                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                               |
| **Subagents & Queued Links**        | `agent.name`, `agent.source`, `agent_type`, `parent_agent_id`, `parent.source`, `agent_path_count`, `is_async`, `is_built_in`, `link.type`, `queued_sends`                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| **Model, Effort & Thinking**        | `model`, `final_model`, `model_swapped`, `effort`, `anthropic.thinking.type`, `anthropic.thinking.budget_tokens`, `anthropic.beta`, `anthropic.message.stop_reason`, `anthropic.session.turn.stop_reason`, `anthropic.request.service_tier`, `anthropic.response.service_tier`                                                                                                                                                                                                                                                                                                                                                                        |
| **Tokens, Compaction & Cost**       | `input_tokens`, `output_tokens`, `cache_read_tokens`, `cache_creation_tokens`, `cache_creation_5m_tokens`, `cache_creation_1h_tokens`, `anthropic.usage.cache_creation.ephemeral_5m_input_tokens`, `anthropic.usage.cache_creation.ephemeral_1h_input_tokens`, `anthropic.usage.compaction.input_tokens`, `anthropic.usage.compaction.output_tokens`, `pre_tokens`, `post_tokens`, `precompute_reuse`, `cost_usd_micros`, `cost_usd`, `duration_ms`, `first_content_ms`                                                                                                                                                                               |
| **Tools, Bash, Diffs & Hooks**      | `anthropic.mcp.server.name`, `mcp_server.name`, `mcp_server_scope`, `anthropic.toolset.name`, `anthropic.tool_result.content`, `file_path`, `diff`, `bash_command`, `bash_command_class`, `bash_argv0`, `full_command`, `command`, `command_name`, `command_length`, `command_source`, `command_path_count`, `hook_event`, `hook_name`, `hook_type`, `hook_source`, `hook_matcher`, `hook_definitions`, `num_hooks`, `num_success`, `num_blocking`, `num_non_blocking_error`, `num_cancelled`, `anthropic.skill.id`, `anthropic.skill.version.id`, `plugin.name`, `plugin.version`, `plugin.scope`, `plugin_id_hash`                                  |
| **Permissions & Managed Settings**  | `anthropic.tool.evaluated_permission`, `permission_mode`, `from_mode`, `decision`, `decision_source`, `decision_type`, `managed_only`, `managed_settings.resolved_sha256`, `managed_settings.source_behavior`, `managed_settings.sources`, `managed_settings.trigger`, `managed_settings.helper.applied`, `managed_settings.helper.state`, `managed_settings.helper.path`, `managed_settings.settings`, `managed_settings.settings_truncated`                                                                                                                                                                                                         |
| **Content, Truncation & Redaction** | `prompt`, `prompt_text`, `prompt_length`, `response`, `response_length`, `response.has_tool_call`, `response.model_output`, `response.model_output_original_length`, `response.model_output_truncated`, `content`, `content_original_length`, `content_truncated`, `diff_original_length`, `diff_truncated`, `bash_command_original_length`, `bash_command_truncated`, `file_path_original_length`, `file_path_truncated`, `new_context`, `new_context_message_count`, `new_context_original_length`, `new_context_truncated`, `anthropic.content.truncated`, `body`, `body_length`, `body_ref`, `body_truncated`, `body_withheld`, `request_body_id` |
| **Native Outcome Evaluation**       | `anthropic.session.outcome.id`, `anthropic.session.outcome_evaluation.result`, `anthropic.session.outcome_evaluation.explanation`, `anthropic.session.outcome_evaluation.iteration`                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |

The vendor documentation names further keys that the inventory lacks. The correlation keys `agent_id`, `tool_use_id`
and `query_source` matter most:

| Area                       | Missing keys                                                                                                                                                       |
|:---------------------------|:-------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| Correlation and ordering   | `agent_id`, `tool_use_id`, `query_source`, `workflow.run_id`, `workflow.name`, `llm_request.context`, `span.type`                                                   |
| Tools                      | `tool_name`, `tool_name_safe`, `tool_parameters`, `tool_input`, `tool_input_size_bytes`, `tool_result_size_bytes`, `result_tokens`, `output`                       |
| Outcome                    | `success`, `error`, `error_type`, `error_class`                                                                                                                    |
| Prompts and system prompts | `user_prompt`, `user_prompt_length`, `system_reminders`, `system_prompt_preview`, `user_system_prompt`                                                              |
| Identity and environment   | `organization.id`, `user.id`, `user.email`, `user.account_uuid`, `user.account_id`, `terminal.type`, and the `vcs.*` repository and ref keys                        |

### 3.5 Vendor content and metadata extensions

- **Payload fields** in the supplied inventory: `prompt_text`, `content`, `diff`, `bash_command`, `file_path`,
  `new_context` and `response.model_output`, with their `*_original_length` and `*_truncated` fields where present.
- **Further source-listed indicators:** `body_withheld`, `body_ref`, `body_length`, `body_truncated` and
  `request_body_id`.
- **Content-block annotations.** In the Claude API's GenAI message parts:
  - a `tool_use` block with a toolset name carries `anthropic_toolset_name`;
  - an `mcp_tool_use` block carries `anthropic_mcp_server_name`;
  - a block without a GenAI part type becomes `anthropic_<block type>`, such as `anthropic_image`.

  These identifiers are not OpenTelemetry attributes.
- **Usage and cost fields.** `input_tokens`, `output_tokens`, `cache_read_tokens`, `cache_creation_tokens`,
  `cost_usd`, `cost_usd_micros` and `duration_ms` are not interchangeable with `gen_ai.usage.*` or other standard
  attributes; §4 says exactly how each relates.

## 4. Crosswalk: vendor names and convention names

The relation describes the values, not a renaming. Data keeps its original key.

| Vendor name (emitter)                                  | Convention name                                             | Relation                                                                                                                                                         |
|:-------------------------------------------------------|:------------------------------------------------------------|:-----------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `tool_use_id` (Claude Code)                            | `gen_ai.tool.call.id`                                       | same value; Claude Code sends both on its tool spans                                                                                                             |
| `request_id` (Claude Code)                             | `gen_ai.response.id`                                        | related, not equal: Claude Code sends both on `claude_code.llm_request`; until 2.1.346 both held the request id, since 2.1.347 `gen_ai.response.id` holds the API's message id (`msg_…`, changelog of 2.1.347) and no Claude Code key carries it |
| `model` (Claude Code)                                  | `gen_ai.request.model`, `gen_ai.response.model`             | same value; Claude Code sends all three on `claude_code.llm_request`, the response model since 2.1.331 and only when the request got an answer                   |
| `gen_ai.system` = `anthropic` (Claude Code)            | `gen_ai.provider.name` = `anthropic`                        | deprecated name, same meaning; Claude Code still sends the old name                                                                                              |
| `input_tokens`, `token.usage{type=input}` (Claude Code) | `gen_ai.usage.input_tokens`                                | different meaning: Claude Code excludes cache tokens. The convention's value is `input_tokens + cache_read_tokens + cache_creation_tokens`. Since 2.1.331 Claude Code sends both on `claude_code.llm_request`, each with its own meaning; sum one of them, never both |
| `output_tokens`, `type=output` (Claude Code)           | `gen_ai.usage.output_tokens`                                | same value; Claude Code sends both on `claude_code.llm_request` since 2.1.331                                                                                    |
| `cache_read_tokens`, `type=cacheRead` (Claude Code)    | `gen_ai.usage.cache_read.input_tokens`                      | same quantity, different name; both on `claude_code.llm_request` since 2.1.331                                                                                   |
| `cache_creation_tokens`, `type=cacheCreation` (Claude Code) | `gen_ai.usage.cache_write.input_tokens`                | same quantity, different name; Claude Code adds the 5-minute and 1-hour writes together; both on `claude_code.llm_request` since 2.1.331                          |
| `cache_creation_5m_tokens`, `cache_creation_1h_tokens` (Claude Code) | `anthropic.usage.cache_creation.ephemeral_5m_input_tokens`, `…_1h_…` (API) | vendor to vendor, same split; no GenAI counterpart                                                                                         |
| `effort` (Claude Code)                                 | `gen_ai.request.reasoning.level`                            | same setting (Anthropic's `output_config.effort`), different name; since 2.1.346 Claude Code sends both on `claude_code.llm_request`, `medium` on all 19 in the capture |
| `first_content_ms` (Claude Code)                       | `gen_ai.response.time_to_first_chunk`                       | related, not equal: milliseconds against seconds, and different start points (Claude Code: the successful attempt; the SDK: its first send). Since 2.1.346 Claude Code sends both on an answered `claude_code.llm_request`: they agreed within 1 ms on the 14 requests without reasoning tokens, and the convention's value was 147 to 238 ms later on the 3 with reasoning tokens (capture of 2.1.348; 200 to 243 ms on 4 in that of 2.1.346). The conventions count reasoning output, opaque payloads included, as a chunk, so a later value on exactly the requests with reasoning suggests that Claude Code's convention value skips the reasoning chunks |
| `duration_ms` on `claude_code.llm_request`             | the span's own start and end                                | Claude Code's value includes retries; each retry is a `gen_ai.request.attempt` span event                                                                        |
| `event.timestamp` (Claude Code)                        | the log record's `time_unix_nano`                           | a copy as an ISO 8601 string                                                                                                                                     |
| `event.name` = `tool_result` (Claude Code)             | the event name `claude_code.tool_result`                    | same event, unprefixed in the attribute                                                                                                                          |
| `session.id` (Claude Code)                             | `anthropic.session.id` (API)                                | **different concepts**: a Claude Code CLI session (replaced by `/clear`) against a Managed Agents session. A work session spanning `/clear` needs its own key, for example a run tag in `OTEL_RESOURCE_ATTRIBUTES` |
| `organization.id` (Claude Code)                        | `anthropic.organization.id` (API)                           | vendor to vendor, the same organization; compare the value formats before joining                                                                                |
| `cost_usd`, `cost_usd_micros` (Claude Code)            | none among the names checked                                | vendor only: the same estimate in dollars and in millionths. Since 2.1.346 `cost_usd` is also on `claude_code.llm_request`; in the capture its sum over the spans equals the sum over the `api_request` events and the CLI's total (0.011182935 USD in the capture of 2.1.348) |
| `canonical_model` (Claude Code)                        | none among the names checked                                | vendor only: the model named the same way on every provider (changelog 2.1.345); equal to `model` throughout the capture, on Anthropic's own API |
| `anthropic.request.service_tier`, `anthropic.response.service_tier` (SDK, API) | `gen_ai.request.service_tier`, `gen_ai.response.service_tier` | same values (the request's `service_tier`, the response's `usage.service_tier`), different names |
| `anthropic.message.stop_reason` (SDK, API)             | `gen_ai.response.finish_reasons`                            | related: one string against an array (the API's `anthropic.chat.completions.create` sends `gen_ai.response.finish_reasons` instead) |
| `tool_name` (Claude Code)                              | `gen_ai.tool.name`                                          | same value on `claude_code.tool` for built-in tools; for MCP tool calls (observed in 2.1.352 on 2026-12-18 and 2.1.357 on 2026-12-24, verified 2026-12-25), `tool_name` is `mcp__<server>__<tool>` while `gen_ai.tool.name` is the unprefixed tool name; `claude_code.tool.execution` and `claude_code.tool.blocked_on_user` carry only `tool_name` and `tool_name_safe` (since 2.1.346) |
| `cache_outcome`, `cache_ttl`, `context_window_size` (Claude Code) | none among the names checked                     | vendor only, since 2.1.346                                                                                                                                       |

## 5. Upstream References

1. [OpenTelemetry Semantic Conventions v1.46.0 release](https://github.com/open-telemetry/semantic-conventions/releases/tag/v1.46.0)
2. [OpenTelemetry GenAI Semantic Conventions — attribute registry](https://github.com/open-telemetry/semantic-conventions-genai/blob/7b535d4aa23e6d1996b55bf1f40064a6caaace09/docs/gen-ai/registry/README.md)
3. [OpenTelemetry GenAI Semantic Conventions — Anthropic](https://github.com/open-telemetry/semantic-conventions-genai/blob/7b535d4aa23e6d1996b55bf1f40064a6caaace09/docs/anthropic/README.md)
4. [Core registry: deprecated GenAI attributes (`gen_ai.system`)](https://github.com/open-telemetry/semantic-conventions/blob/v1.46.0/docs/registry/attributes/gen-ai.md).
   Its text, which allows JSON strings on spans as a fallback, is the deprecated core wording, not the GenAI repository's.
5. [OTLP Specification](https://opentelemetry.io/docs/specs/otlp/)
6. [OTLP common.proto (`AnyValue`)](https://github.com/open-telemetry/opentelemetry-proto/blob/main/opentelemetry/proto/common/v1/common.proto)
7. [Claude Code: Monitoring](https://code.claude.com/docs/en/monitoring-usage)
8. [Claude API: OpenTelemetry span reference](https://platform.claude.com/docs/en/api/opentelemetry/spans)
9. [Claude API: OpenTelemetry tracing](https://platform.claude.com/docs/en/manage-claude/opentelemetry)
10. [OpenTelemetry GenAI Semantic Conventions — README: recording content, aggregating token usage](https://github.com/open-telemetry/semantic-conventions-genai/blob/7b535d4aa23e6d1996b55bf1f40064a6caaace09/docs/README.md)
11. [OpenTelemetry GenAI Semantic Conventions — v0.1.0](https://github.com/open-telemetry/semantic-conventions-genai/tree/v0.1.0) and the [unreleased changelog fragments](https://github.com/open-telemetry/semantic-conventions-genai/tree/7b535d4aa23e6d1996b55bf1f40064a6caaace09/changelog.d)
12. Core v1.46.0 upgrade of the GenAI repository: [#846](https://github.com/open-telemetry/semantic-conventions-genai/pull/846), merged on 18 Dec 2026
