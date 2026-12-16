# Automatische Instrumentierung: zuhören, einschalten, erst zuletzt abfangen

Status: Entwurf mit einem lauffähigen Durchstich, 2026-12-16. Ziele und Antipatterns stammen von Alexander,
die Messungen von den Versuchen unten, der Entwurf aus diesen Messungen. Was hier nicht belegt ist, steht
unter „Offen".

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

Gelesen am 2026-12-16 aus dem Zweig von Pull Request 36. Seit er am selben Tag auf `main` liegt, steht dort
`internal/nami.semconv/Generated/conventions.json` mit denselben Quellen und für alle 1810 Namen demselben
Status; das Urteil unten gilt also unverändert.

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

## Entwurf

Belegt durch den Durchstich: `samples/Nami.Uninstrumented` (kein Wort Instrumentierung in `Program.cs`),
`src/nami.instrumentation` und `src/nami.instrumentation.generators`.

**Was der Entwickler hinzufügt.** Eine Paketreferenz, keinen Code. Das Paket trägt die Bibliothek
`Nami.Instrumentation`, den Generator und `build.props`, das dem Compiler den Namensraum der Interceptors
erlaubt. Solange kein Paket veröffentlicht ist, stehen dafür im Beispiel zwei Projektverweise und ein
`Import`. Wohin exportiert wird, sagen die Umgebungsvariablen von OpenTelemetry
(`OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_HEADERS`, `OTEL_SERVICE_NAME`); ohne sie geht
OTLP/HTTP an ein lokales nami auf Port 4318, und der Dienst heißt wie die Assembly.

**Start.** Der Generator schreibt einen Modul-Initialisierer in die Assembly der Anwendung, der
`NamiInstrumentation.Start` ruft. In der Bibliothek selbst genügt er nicht: Ein Modul-Initialisierer einer
nur referenzierten Bibliothek lief im nativen Programm nicht (Versuch vom 2026-12-16, SDK 11.0.101). Beim
Prozessende leert `Start` die Warteschlange; so kam auch der Span des MCP-Servers an, der als Kindprozess
endet.

**Wie Quellen gefunden werden.** Gar nicht einzeln: `AddSource("*")` und `AddMeter("*")` des OpenTelemetry
SDK 1.22.0 abonnieren jede `ActivitySource` und jeden `Meter` des Prozesses. Die Liste der versuchten
Versionen steht im Generator und entscheidet nur, was der Build meldet, nicht, was ankommt.

**Wo eingeschaltet wird, und was abgefangen wird.** Ein Interceptor, an `ChatClientBuilder.Build`. Er hängt
den `OpenTelemetryChatClient` von Microsoft.Extensions.AI als innerste Schicht ein und ruft dann das
unveränderte `Build`. Nichts anderes kann das: Microsoft.Extensions.AI 11.1.0 meldet erst mit diesem Client in
der Kette, und einen prozessweiten Schalter hat es nicht (die Assembly verweist auf kein `AppContext`; gelesen
am 2026-12-16). Kein Aufruf wird nachgebaut, kein Span selbst angelegt. MCP, A2A, HttpClient und ASP.NET Core
brauchen nichts davon, für sie genügt das Zuhören.

**Wer welchen Span besitzt.** Jeder Span gehört der Bibliothek, die ihn anlegt; nami legt keinen an.

| Vorgang | Besitzer | Wie ein zweiter verhindert wird |
| --- | --- | --- |
| Modellaufruf `chat` | Microsoft.Extensions.AI, von nami eingeschaltet | Meldet der Client darunter selbst, schaltet nami nicht ein: Anthropic (solange `OpenTelemetry.Traces.Enabled` nicht `false` ist) und OpenAI mit gesetztem Schalter `OpenAI.Experimental.EnableOpenTelemetry` oder gesetzter Variable `OPENAI_EXPERIMENTAL_ENABLE_OPEN_TELEMETRY` (`true` und `1` schalteten im nativen Versuch ein). Hat die Anwendung `.UseOpenTelemetry()` selbst gerufen, am selben Builder oder an einem späteren um den gebauten Client, tritt namis Schicht nach dem Bauen zur Seite. Beantwortet eine Schicht der Anwendung `GetService` nicht, bleibt namis Schicht an. Gefragt wird über `GetService` und öffentliche Eigenschaften |
| `execute_tool`, `orchestrate_tools` | Microsoft.Extensions.AI (`UseFunctionInvocation` der Anwendung) | – |
| MCP-Aufruf, Clientseite | ModelContextProtocol 2.4.1 schreibt `mcp.*` an den `execute_tool`-Span und öffnet keinen eigenen | von der Bibliothek gelöst |
| MCP-Aufruf, Serverseite `tools/call` | ModelContextProtocol, als Kind von `execute_tool`, auch über die Prozessgrenze | – |
| HTTP | `System.Net.Http`, als Kind von `chat` | – |

**Eine Version, die niemand versucht hat.** Sie läuft, und was sie meldet, kommt über `*` an. Der Build
nennt sie: `NAMI001: A2A 9.9.9 has not been tried with nami (tried: 1.0.0-preview4 on 2026-12-16)`. Die
Besitzerprüfung gegen Anthropic und OpenAI erzeugt der Generator nur, wenn die öffentlichen Member da sind,
gegen die sie geschrieben ist; fehlen sie, schaltet nami ein, und ein doppelter Span wäre dann sichtbar statt
ein fehlender unsichtbar. Hebt Renovate in diesem Repository Microsoft.Extensions.AI, OpenAI
oder ModelContextProtocol an, die das Beispiel referenziert, hält `NAMI001` dessen Release-Build an, bis jemand die neue Version versucht und die Liste im Generator
nachgezogen hat.

**Eine Aufrufform, die nicht gemeldet wird.** Der Build nennt sie an ihrer Stelle mit `NAMI002`: ein
Chat-Client, der nicht im selben Ausdruck in einen Builder geht (`new …` oder `AsIChatClient()`; auch dann,
wenn er erst in einer Variablen liegt und später gebaut wird: Der Generator folgt keiner Variablen und meldet
lieber zu viel), `AddChatClient` und `AddKeyedChatClient` (dort baut die Bibliothek die Kette selbst) und jede Anwendung, die
Microsoft.Agents.AI referenziert (nami schaltet `invoke_agent` noch nicht ein). In diesem Repository sind
Warnungen im Release-Build Fehler, eine solche Stelle hält den Build also an.

### Belegt durch Tests (2026-12-16, macOS arm64)

- `./eng/test.sh --suite EndToEnd --filter 'FullyQualifiedName~UninstrumentedApplicationTests'`: Das
  Beispiel wird als eigene Anwendung nativ veröffentlicht (Warnungen sind dort Fehler, also ohne IL-Warnung)
  und läuft gegen das veröffentlichte nami und ein lokales Modell. `traces_get` liefert einen Trace:
  `orchestrate_tools` als Wurzel, zwei `chat`, darunter je ein `POST`, `execute_tool get_forecast` und
  darunter `tools/call get_forecast` aus dem Serverprozess.
- `./eng/test.sh --suite Integration --filter 'FullyQualifiedName~InstrumentationGeneratorTests'`: nativ genau
  ein `chat`-Span in vier Formen: nichts eingeschaltet, von der Anwendung selbst eingeschaltet (ohne das
  Zur-Seite-Treten sind es zwei, der Test schlägt dann fehl), eine Schicht der Anwendung, die `GetService` nicht
  beantwortet, und ein zweiter Builder um den gebauten Client; unter dem JIT mit Anthropic 13.21.0 genau ein `anthropic.messages.create` und
  kein `chat` von Microsoft.Extensions.AI; `NAMI001` und `NAMI002` mit Stelle und Wortlaut.

### Widerlegt

- „Ein Modul-Initialisierer mit OTLP-Export genügt." Für MCP, A2A, HttpClient und ASP.NET Core ja. Für
  Microsoft.Extensions.AI, Microsoft.Agents.AI und OpenAI nein: Ohne Schalter melden sie nichts.
- „Der Initialisierer kann in der Bibliothek stehen." Er lief nativ nicht; der Generator muss ihn in die
  Anwendung schreiben.
- „Ein Interceptor am Bau des Chat-Clients genügt, wie er ist." Er muss wissen, wer schon meldet, und nach dem
  Bauen zur Seite treten können, sonst entstehen zwei `chat`-Spans.
- „Das offizielle Anthropic-SDK läuft nativ." 13.21.0 macht unter NativeAOT keinen Aufruf (Tabelle oben). Eine
  Anwendung mit diesem SDK läuft unter dem JIT; dort gilt derselbe Weg, und der Test belegt ihn.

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

- `invoke_agent` von Microsoft.Agents.AI: Der Schalter ist belegt, eingeschaltet wird er noch nicht. Der Ort
  wäre `AIAgentBuilder.Build`; ein Agent, der mit `new ChatClientAgent(…)` entsteht, hat keinen abfangbaren
  Aufruf (Interceptors greifen an Methodenaufrufen, nicht an Konstruktoren).
- Unter Anthropic als Besitzer des Modellaufrufs fehlt `execute_tool` für lokale Funktionen: Microsoft.Extensions.AI
  meldet es nur mit seinem eigenen Client in der Kette. MCP-Werkzeuge melden sich weiter selbst.
- Direkte Aufrufe an `OpenAI.Chat.ChatClient` ohne Microsoft.Extensions.AI melden nichts und werden vom Build
  noch nicht genannt. Der Schalter von OpenAI 2.15.0 schriebe das veraltete `gen_ai.system`.
- Ohne Meldung entgehen dem Generator: ein Builder, der in einer fremden Bibliothek gebaut wird; `Build` als
  Methodengruppe; ein Client, der über `AddSingleton<IChatClient, …>` registriert und aus dem Container geholt
  wird; Methoden, die `Task<IChatClient>` liefern. Gefunden in der Durchsicht vom 2026-12-16, nicht behoben.
- Wickelt die Anwendung einen gebauten Client von Hand in `new OpenTelemetryChatClient(…)`, entstehen zwei
  `chat`-Spans.
- Dass die Exportaufrufe des SDK selbst keine Spans erzeugen, ist einmal beobachtet (ein Lauf vom 2026-12-16:
  `traces_get` meldete acht untersuchte Spans, die acht der Anwendung) und von keinem Test geprüft.
- Die Besitzerprüfung für Anthropic mit abgeschalteten Traces und die für OpenAI mit eigenem Schalter sind
  geschrieben, aber von keinem Test ausgeführt; ebenso `NAMI002` an `AddChatClient` und für Microsoft.Agents.AI.
- `NAMI001` und `NAMI002` stehen im Build, nicht in der Telemetrie: Ein Agent, der nur namis Werkzeuge liest,
  sieht sie nicht.
- Die PRD-Kriterien I1 bis I18 sind am Durchstich nicht einzeln nachgewiesen (Sampling bei nicht gesampeltem
  Parent, Exportverluste, Streaming).
- Planung, Gedächtnis, Retrieval und Evaluationen: Die gelesenen Pakete melden nichts (oben). Wer hier einen
  Span besitzen soll, ist nicht entschieden.
- Das Paket selbst: Der Durchstich benutzt Projektverweise; gepackt und veröffentlicht ist nichts.
- Der Generator fragt den Compiler zu jedem Aufruf und jeder Objekterzeugung; wie teuer das in einer großen
  Anwendung ist, ist nicht gemessen.
