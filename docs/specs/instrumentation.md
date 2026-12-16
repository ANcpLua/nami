# Automatische Instrumentierung: zuhören, einschalten, erst zuletzt abfangen

Status: Entwurf, 2026-12-16. Ziele und Antipatterns stammen von Alexander, die Messungen von den
Versuchen unten. Was hier nicht belegt ist, steht unter „Offen".

## Ziel

Ein Agent soll Beobachtungsdaten bekommen, die vollständig, zusammenhängend und mit heute gültigen
Namen versehen sind, ohne dass er oder der Entwickler Instrumentierung schreiben muss. Ohne
CLR-Profiler, ohne IL-Umschreiben zur Laufzeit, lauffähig als NativeAOT.

## Grundregel

1. **Zuhören.** Meldet eine Bibliothek einen Vorgang selbst (`ActivitySource`, `Meter`), gehört er ihr.
2. **Einschalten.** Kann sie es, tut es aber erst auf Wunsch, schaltet ein Interceptor genau diesen
   Wunsch ein, dort, wo der Client gebaut wird. Er baut keinen Aufruf nach.
3. **Abfangen.** Nur Vorgänge, für die es weder 1 noch 2 gibt, und eigener Code der Anwendung.

Jeder Vorgang hat genau einen Besitzer, der seinen Span anlegt.

## Belegt (NativeAOT-Publish, macOS arm64, SDK 11.0.101, Laufzeit 11.0.1, 2026-12-16)

Jede Zeile ist ein eigenes Programm, mit `PublishAot` veröffentlicht und nativ ausgeführt. Es hört mit
einem `ActivityListener` und einem `MeterListener` auf alle Quellen und schreibt jeden Span und jedes
Instrument auf die Konsole. Modell-SDKs antworten über einen lokalen `HttpMessageHandler`, kein
Aufruf ging an ein echtes Modell. „Ohne Zutun" heißt: nur der Zuhörer, kein Schalter. IL-Warnungen sind die von ILC
beim Publish. Die Versionen waren am 2026-12-16 die neuesten stabilen auf nuget.org; A2A hat keine
stabile, dort gilt die neueste Vorschau.

| Bibliothek | Ohne Zutun | Mit ihrem Schalter | IL-Warnungen |
| --- | --- | --- | --- |
| ModelContextProtocol 2.4.1, Quelle `Experimental.ModelContextProtocol` | `tools/call <name>` auf Client- und Serverseite, der Server als Kind des Clients, mit `mcp.method.name`, `gen_ai.tool.name`, `gen_ai.operation.name=execute_tool` | kein Schalter nötig | keine |
| Microsoft.Extensions.AI 11.1.0, Quelle und Meter `Experimental.Microsoft.Extensions.AI` | nichts | `.UseOpenTelemetry()`: `chat <modell>`, `embeddings <modell>`, mit `UseFunctionInvocation` auch `execute_tool <name>` und `orchestrate_tools` als Wurzel; Token-Zahlen am Span | keine |
| Microsoft.Agents.AI 1.29.0, Quelle und Meter `Experimental.Microsoft.Agents.AI` | nichts | `agent.AsBuilder().UseOpenTelemetry()`: `invoke_agent <name>(<id>)` als Wurzel, darunter `chat` und `execute_tool` aus derselben Quelle. Ist am Chat-Client schon `.UseOpenTelemetry()` an, kommt `chat` nur von dort: kein doppelter Span | keine |
| OpenAI 2.15.0 mit Microsoft.Extensions.AI.OpenAI 11.1.0, Quelle und Meter `OpenAI.ChatClient` | nichts | `AppContext`-Schalter `OpenAI.Experimental.EnableOpenTelemetry`: `chat <modell>` mit `gen_ai.system=openai`. Zusammen mit `.UseOpenTelemetry()` entstehen zwei `chat`-Spans für einen Aufruf | keine |
| Anthropic 13.21.0, Quelle `com.anthropic.sdk.csharp` | **läuft nativ nicht**: `Messages.Create` und `AsIChatClient().GetResponseAsync` werfen vor dem ersten Request (`Reflection-based serialization has been disabled`; mit `JsonSerializerIsReflectionEnabledByDefault=true` dann `NotSupportedException … missing native code or metadata`) | wie links | 1931 IL2026 und 1932 IL3050, alle in `Anthropic.dll` |
| A2A 1.0.0-preview4 mit A2A.AspNetCore, Quellen `A2A` und `A2A.AspNetCore`, Meter `A2A` | `A2AClient/SendMessage` (Client), auf dem Server `HandleA2ARequest`, `SingleResponse/SendMessage` und `A2AServer.SendMessage`, alles ein Trace | kein Schalter | keine |
| HttpClient, Laufzeit 11.0.1, Quelle und Meter `System.Net.Http` | `GET` bzw. `POST` (Client), setzt `traceparent`; dazu `Experimental.System.Net.Http.Connections` und `Experimental.System.Net.Sockets` mit Verbindungs-Spans, deren Aufbau ein eigener Trace ist | kein Schalter | keine |
| ASP.NET Core 11.0.1, Quelle `Microsoft.AspNetCore`, Meter `Microsoft.AspNetCore.Hosting`, `…Server.Kestrel`, `…Routing` | `GET /hello/{name}` (Server) als Kind des HttpClient-Spans des Aufrufers | kein Schalter | keine |

Unter dem JIT (nicht als unterstützt gezählt, nur als Auskunft, was die Bibliothek melden würde) meldet
Anthropic 13.21.0 von selbst: `anthropic.messages.create` (Client) mit `gen_ai.*`-Attributen, setzt
`traceparent`, und `OpenTelemetry.Traces.Enabled = false` schaltet es ab. Mit `.UseOpenTelemetry()`
darüber entstehen auch dort zwei Spans für einen Modellaufruf.

Ohne nativen Versuch, nur aus den Metadaten der Pakete gelesen (2026-12-16): Microsoft.Extensions.AI.Evaluation
11.1.0, Microsoft.Extensions.VectorData.Abstractions 11.1.0 und Microsoft.Agents.AI.Workflows 1.29.0
verweisen weder auf `ActivitySource` noch auf `Meter`. Sie melden nichts und haben keinen Schalter.

### Namen, geprüft gegen `conventions.json` (Kern 1.45.0 vom 2026-11-01, GenAI c88deb28 vom 2026-12-15)

Die Datei stammt aus dem Zweig von Pull Request 36, gelesen am 2026-12-16.

- Gültig: `gen_ai.provider.name`, `gen_ai.operation.name`, `gen_ai.request.model`, `gen_ai.tool.*`,
  `gen_ai.agent.id`, `gen_ai.agent.name`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`,
  `mcp.method.name`, `a2a.task.id`, `gen_ai.client.operation.duration`, die `http.*`-, `url.*`- und
  `server.*`-Namen von HttpClient und ASP.NET Core.
- Veraltet: `gen_ai.system` (OpenAI 2.15.0; Nachfolger `gen_ai.provider.name`), `rpc.system` und
  `rpc.jsonrpc.request_id` (A2A; Nachfolger `rpc.system.name`, `jsonrpc.request.id`).
- Entfernt: die Metriken `gen_ai.client.token.usage`, `gen_ai.client.operation.time_to_first_chunk` und
  `gen_ai.client.operation.time_per_output_chunk` und ihr Attribut `gen_ai.token.type`
  (Microsoft.Extensions.AI 11.1.0, Microsoft.Agents.AI 1.29.0, OpenAI 2.15.0).
- Unbekannt: `a2a.context.id`, `a2a.is_continuation`, `a2a.streaming_response`, `request.id`,
  `request.method`, alle `a2a.client.*`- und `a2a.server.*`-Metriken (A2A), `anthropic.message.stop_reason`.

Auch vorhandene Telemetrie braucht also `conventions_check`. Wo zwei Schalter denselben Aufruf melden
können, entscheidet die Tabelle: Microsoft.Extensions.AI trägt den gültigen Namen, der Schalter von
OpenAI den veralteten.

## Antipatterns aus zehn Monaten qyl und nami

1. Alles selbst abfangen, obwohl die Bibliothek schon von selbst meldet.
2. Sich an private .NET-Namen hängen (`UnsafeAccessor`), die sich mit jedem Update ändern dürfen.
3. Zwei Besitzer für denselben Vorgang: doppelte Spans.
4. Wissen ohne Datum weitergeben (Entscheidung 0005).
5. Ohne Plan weiterbauen, nachdem der Plan verloren ging (24. Oktober 2026).
6. AOT erst am Ende prüfen. Es dauerte fünf Monate zu erkennen, wo IL, das der JIT braucht, das
   native Programm zerstört; `ref` zeigte die Stelle. Ein grüner Testlauf unter dem JIT sagt darüber
   nichts: jede Integration wird nativ gebaut und ausgeführt, bevor sie als unterstützt gilt.

## Offen

- Modell-SDKs ohne Microsoft.Extensions.AI, Agenten-Aufruf, Planung, Gedächtnis, Retrieval, Embeddings,
  A2A, Evaluationen: je eine Zeile in der Tabelle oben, erst nach einem eigenen nativen Versuch.
- Die Form, in der eine Anwendung das bekommt (ein Paket mit Modul-Initialisierer und Export an nami?).
