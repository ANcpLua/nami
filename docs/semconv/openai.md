# `openai` semantic conventions

Generated from Nami's pinned Weaver registry. Do not edit.

## Attributes

| Key | Type | Stability | Deprecated | Brief | Examples | Annotations |
| --- | --- | --- | --- | --- | --- | --- |
| `openai.api.type` | `enum` | development |  | The type of OpenAI API being used. |  | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-genai-dev/0.2.0-unreleased"` |
| `openai.response.system_fingerprint` | `string` | development |  | A fingerprint to track any eventual change in the Generative AI environment. | `"fp_44709d6fcb"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-genai-dev/0.2.0-unreleased"` |

### `openai.api.type` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `chat_completions` | development |  | The OpenAI [Chat Completions API](https://developers.openai.com/api/reference/chat-completions/overview). |
| `responses` | development |  | The OpenAI [Responses API](https://developers.openai.com/api/reference/responses/overview). |

## Metrics

| Name | Instrument | Unit | Stability | Deprecated | Brief |
| --- | --- | --- | --- | --- | --- |
