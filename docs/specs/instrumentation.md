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
   Wunsch ein, dort, wo der Client gebaut wird. Einen Aufruf baut er nur nach, wenn derselbe Ablauf aus
   öffentlichen Aufrufen derselben Bibliothek entsteht: gelesen an ihrem Quelltext der gepinnten Version, mit Quelle
   und Datum im Generator, und von einem Test an diese Version gebunden, der beim Anheben fehlschlägt, bis jemand neu
   gelesen hat. Einziger Fall bisher: `WebApplication.Create` (unten, „Logs"). Die Regel war bis 2026-12-17 ein
   Verbot und hätte dort nur eine Warnung übrig gelassen, wo nami die Logs auch senden kann.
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
| ModelContextProtocol 2.5.0 (erstgemessen mit 2.4.1 am 2026-12-16; Pin 2.5.0 nativ im Gate), Quelle `Experimental.ModelContextProtocol` | `tools/call <name>` auf Client- und Serverseite, der Server als Kind des Clients, mit `mcp.method.name`, `gen_ai.tool.name`, `gen_ai.operation.name=execute_tool` | kein Schalter nötig | keine |
| Microsoft.Extensions.AI 11.1.0, Quelle und Meter `Experimental.Microsoft.Extensions.AI` | nichts | `.UseOpenTelemetry()`: `chat <modell>`, `embeddings <modell>`, mit `UseFunctionInvocation` auch `execute_tool <name>` und `orchestrate_tools` als Wurzel; Token-Zahlen am Span | keine |
| Microsoft.Agents.AI 1.29.0, Quelle und Meter `Experimental.Microsoft.Agents.AI` | nichts | `agent.AsBuilder().UseOpenTelemetry()`: `invoke_agent <name>(<id>)` als Wurzel, darunter `chat` und `execute_tool` aus derselben Quelle. Ist am Chat-Client schon `.UseOpenTelemetry()` an, kommt `chat` nur von dort: kein doppelter Span | keine |
| OpenAI 2.15.0 mit Microsoft.Extensions.AI.OpenAI 11.1.0, Quelle und Meter `OpenAI.ChatClient` | nichts | `AppContext`-Schalter `OpenAI.Experimental.EnableOpenTelemetry`: `chat <modell>` mit `gen_ai.system=openai`. Zusammen mit `.UseOpenTelemetry()` entstehen zwei `chat`-Spans für einen Aufruf | keine |
| Anthropic 13.25.0 (nativ gemessen mit 13.21.0 am 2026-12-16; aktueller Pin 13.25.0, unter dem JIT getestet), Quelle `com.anthropic.sdk.csharp` | **läuft nativ nicht** (13.21.0): `Messages.Create` und `AsIChatClient().GetResponseAsync` werfen vor dem ersten Request (`Reflection-based serialization has been disabled`; mit `JsonSerializerIsReflectionEnabledByDefault=true` dann `NotSupportedException … missing native code or metadata`) | wie links | 1931 IL2026 und 1932 IL3050, alle in `Anthropic.dll` (13.21.0) |
| A2A 1.0.0-preview4 mit A2A.AspNetCore, Quellen `A2A` und `A2A.AspNetCore`, Meter `A2A` | `A2AClient/SendMessage` (Client), auf dem Server `HandleA2ARequest`, `SingleResponse/SendMessage` und `A2AServer.SendMessage`, alles ein Trace | kein Schalter | keine |
| HttpClient, Laufzeit 11.0.1, Quelle und Meter `System.Net.Http` | `GET` bzw. `POST` (Client), setzt `traceparent`; dazu `Experimental.System.Net.Http.Connections` und `Experimental.System.Net.Sockets` mit Verbindungs-Spans, deren Aufbau ein eigener Trace ist | kein Schalter | keine |
| ASP.NET Core 11.0.1, Quelle `Microsoft.AspNetCore`, Meter `Microsoft.AspNetCore.Hosting`, `…Server.Kestrel`, `…Routing` | `GET /hello/{name}` (Server) als Kind des HttpClient-Spans des Aufrufers | kein Schalter | keine |

Anthropic 13.25.0 ist unter dem JIT unterstützt und getestet; nativ wurde zuletzt 13.21.0 am 2026-12-16 gemessen, wo das
SDK keinen Aufruf macht (Tabelle; 13.25.0 ist nativ nicht neu gemessen). Unter dem JIT meldet es von selbst: `anthropic.messages.create` (Client) mit `gen_ai.*`-Attributen, setzt
`traceparent`, und `OpenTelemetry.Traces.Enabled = false` schaltet es ab. Mit `.UseOpenTelemetry()`
darüber entstehen auch dort zwei Spans für einen Modellaufruf.

Ohne nativen Versuch, nur aus den Metadaten der Pakete gelesen (2026-12-16): Microsoft.Extensions.AI.Evaluation
11.1.0, Microsoft.Extensions.VectorData.Abstractions 11.1.0 und Microsoft.Agents.AI.Workflows 1.29.0
verweisen weder auf `ActivitySource` noch auf `Meter`. Sie melden nichts und haben keinen Schalter.

### Namen, geprüft gegen `conventions.json` (Kern 1.45.0 vom 2026-11-01, GenAI c88deb28 vom 2026-12-15)

Gelesen am 2026-12-16 aus dem Zweig von Pull Request 36, der seit demselben Tag auf `main` liegt. Seit dem 2026-12-19
steht `internal/nami.semconv/Generated/conventions.json` auf Kern 1.46.0 und GenAI 7b535d4a; am 2026-12-22 dagegen
nachgesehen, gilt das Urteil unten für jeden Namen unverändert.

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

**Was der Entwickler hinzufügt.** Eine Paketreferenz (`Nami.Instrumentation`), keinen Code. Das Paket trägt die
Bibliothek `Nami.Instrumentation`, den Generator `Nami.Instrumentation.Generators` (`analyzers/dotnet/cs/`), die
MSBuild-Ziele `buildTransitive/Nami.Instrumentation.targets` (hängt `Nami.Instrumentation.Generated` vor `CoreCompile`
nur dann an `InterceptorsNamespaces` an, wenn `Nami.Instrumentation.Generators` in `@(Analyzer)` vorliegt, und macht
`NamiExport`, `IsTestProject` und `IsTestingPlatformApplication` sichtbar) sowie
`OpenTelemetry.Exporter.OpenTelemetryProtocol` als einzige NuGet-Abhängigkeit. `samples/Nami.Uninstrumented` baut
gegen das lokal gepackte `.nupkg` (noch nicht auf nuget.org veröffentlicht). Beide Assemblies tragen die gemeinsame
ABI-Version (`AssemblyMetadata("Nami.Instrumentation.AbiVersion", "3")` aus
`src/nami.instrumentation/InstrumentationAbi.cs`): passen Generator und Bibliothek nicht zusammen, hält `NAMI004`
(Fehler, nicht abschaltbar) den Build an und nennt beide mit Version und ABI. Wohin exportiert wird, sagen die
Umgebungsvariablen von OpenTelemetry (`OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_HEADERS`,
`OTEL_SERVICE_NAME`); ohne sie geht OTLP/HTTP an ein lokales nami auf Port 4318, und der Dienst heißt wie die Assembly.

**Start.** Der Generator schreibt einen Modul-Initialisierer in die Assembly der Anwendung, der
`NamiInstrumentation.Start` ruft. In der Bibliothek selbst genügt er nicht: Ein Modul-Initialisierer einer
nur referenzierten Bibliothek lief im nativen Programm nicht (Versuch vom 2026-12-16, SDK 11.0.101).

Der Modul-Initialisierer läuft, sobald irgendein Prozess die Assembly lädt. Bauwerkzeuge wie `GetDocument.Insider`
(OpenAPI-Erzeugung während `dotnet build`, beobachtet an Paperless am 2026-12-16 mit SDK 11.0.101 und Laufzeit 11.0.1)
laden die Anwendungs-Assembly in eine fremde Eintritts-Assembly und rufen ihr `Main` auf, wodurch ein Dienst
exportierte, der nie gestartet war. Der erzeugte `NamiStartup.Start` bricht deshalb ohne Export ab, wenn
`Assembly.GetEntryAssembly()` eine andere Assembly liefert als seine eigene — es sei denn, `NamiExport=true` ist
ausdrücklich gesetzt.

Eine Einstellung, die der Exporter ablehnt, kostet die Telemetrie und nicht die Anwendung: `Start` nennt auf der
Standardfehlerausgabe die gesetzten `OTEL_`-Variablen, nie ihre Werte (Kopfzeilen enthalten Schlüssel), und `Main` läuft. Ohne diesen Schutz beendete `OTEL_EXPORTER_OTLP_HEADERS` ohne `=` den
Prozess vor `Main`. Die Variablen eines einzelnen Signals (`OTEL_EXPORTER_OTLP_TRACES_PROTOCOL`, `…_TRACES_ENDPOINT`)
gehen den allgemeinen vor; dafür exportiert nami über `UseOtlpExporter`, denn `AddOtlpExporter` liest sie in
OpenTelemetry 1.22.0 nicht.

**Ende.** Was noch in der Warteschlange steht, geht hinaus, wie auch immer der Prozess endet: beim normalen Ende,
nach einer unbehandelten Ausnahme und bei SIGTERM, SIGINT und SIGHUP. Für die letzten beiden Fälle ruft .NET 11.0.1
`ProcessExit` nicht auf; ohne eigene Behandlung fehlte gerade der Lauf, der abgestürzt ist oder dessen Container
gestoppt wurde (gemessen am 2026-12-16). Ein Signal, das die Anwendung selbst behandelt, bleibt ihres; schlägt die
Registrierung eines POSIX-Signals mit `PlatformNotSupportedException`, `IOException` oder `TypeInitializationException`
fehl, bleibt das bereits aktive SDK unverändert aktiv. `Flush` und `Stop` synchronisieren sich über `s_gate`: `Flush` startet über `FlushProviders` das Leeren von Logs, Traces und Metriken auf parallelen Threads (Logs zuerst, damit ein hängender Trace- oder Metrik-Export das Absturzprotokoll nicht verdrängt, mit je 5 s `ForceFlush`-Timeout), während `JoinRemaining` ein gemeinsames 5-Sekunden-Zeitbudget ab Start erzwingt. `Stop` leert über `FlushAndDispose` zunächst Logs und Traces parallel (`includeMetrics: false`), damit `sdk.Dispose()` auf einem Hintergrund-Thread innerhalb desselben 5-Sekunden-Zeitbudgets kumulative Metriken genau einmal abschließend exportiert statt doppelt, und entsorgt die POSIX-Signalregistrierungen erst im `finally`-Block danach, sodass ein eintreffendes `SIGTERM`/`SIGINT`/`SIGHUP` während des abschließenden Leerschritts an `s_gate` wartet statt den Prozess abzubrechen. Background-Export-Fehler werden abgefangen, sodass konkurrierendes `Flush`/`Stop` oder Exporter-Fehler keinen unbehandelten Absturz auslösen (wartet ein überlappender `Flush`- oder `Stop`-Aufruf an `s_gate` auf einen laufenden Aufruf, kann die Gesamtdauer entsprechend länger ausfallen).

**Testprojekte.** In Testprojekten startet nami ohne `NamiExport=true` keinen Export (`NamiStartup`) und meldet kein
`NAMI003` (Entscheidung Alexander, 2026-12-16). Gemessen am 2026-12-16 mit .NET SDK 11.0.101 auf
`net11.0`: `xunit.v3.mtp-v2` 4.0.4 mit `Microsoft.Testing.Platform` 2.5.3 setzt `IsTestProject=true` und
`IsTestingPlatformApplication=true`; `MSTest.Sdk` 4.5.2 und `MSTest` 4.5.3 mit `Microsoft.Testing.Platform` 2.5.3
lassen `IsTestProject` leer und setzen `IsTestingPlatformApplication=true`. Der Generator prüft daher beide
Eigenschaften (`IsTestProject` oder `IsTestingPlatformApplication` gleich `true`), sodass klassische Test-SDKs und
natives Microsoft.Testing.Platform gleich behandelt werden. Mit `NamiExport=true` startet der Export auch dort.

**Eine Anwendung mit eigenem Export.** Auch der Export hat einen Besitzer. Richtet die Anwendung OpenTelemetry in
ihrem Quelltext selbst ein (`AddOpenTelemetry`, `Sdk.Create…ProviderBuilder`, `OpenTelemetrySdk.Create`), startet nami
keinen zweiten, und der Build sagt es an der Stelle mit `NAMI003` (Aufrufe innerhalb von Ausdrucksbäumen lösen weder
`NAMI003` aus noch unterdrücken sie namis Export). Ein zweiter schickte jeden Span doppelt und setzte
das Sampling der Anwendung außer Kraft: Von 10 000 Spans bei 10 % Sampling exportierte sie allein 945, mit nami
daneben alle 10 000 (gemessen am 2026-12-16). Die MSBuild-Eigenschaft `NamiExport` entscheidet anders: `true` startet
namis Export trotzdem (auch wenn ein fremdes Werkzeug die Assembly lädt), `false` nie; beide beenden die Meldung.

**Wie Quellen gefunden werden.** Gar nicht einzeln: `AddSource("*")` und `AddMeter("*")` des OpenTelemetry
SDK 1.22.0 abonnieren jede `ActivitySource` und jeden `Meter` des Prozesses. Die Liste der versuchten
Versionen steht im Analyzer und entscheidet nur, was der Build meldet, nicht, was ankommt.

„Alles" schlösse namis eigenen Export ein: Ohne Gegenmaßnahme meldete eine Anwendung ohne jeden Netzverkehr
`http.client.request.duration` (gemessen am 2026-12-16). Der HTTP-Client des Exporters zählt deshalb in eigene
Meter, und eine View verwirft genau diese. Nach der Adresse zu filtern ginge nicht: Dort fehlte dann auch der
Verkehr einer Anwendung, die selbst mit diesem Host spricht. Dieselbe View verwirft die Meter, die die Laufzeit als
privat benennt (`Private.InternalDiagnostics.*`, seit 2026-12-17).

**Logs.** Was die Anwendung mit `ILogger` schreibt, geht mit hinaus: mit formatierter Nachricht, den strukturierten
Werten, ihren Scopes und dem Span, in dem es geschrieben wurde. Einen prozessweiten Haken dafür hat .NET nicht; jede
`LoggerFactory` kennt nur die Provider, die man ihr gibt. Die `EventSource` von Microsoft.Extensions.Logging fiele weg,
weil NativeAOT `EventSourceSupport` standardmäßig abschaltet. Der Generator fängt deshalb die Stellen ab, an denen die
Anwendung baut, woraus ihre Logger kommen: `WebApplicationBuilder.Build`, `WebApplication.Create`,
`HostApplicationBuilder.Build`, `IHostBuilder.Build`, `HostBuilder.Build`, die Abkürzungen des Host-Builders
`RunConsoleAsync`, `Start` und `StartAsync` (sie rufen `Build` in Microsoft.Extensions.Hosting, wo kein Interceptor
hinreicht), `BuildServiceProvider` und `LoggerFactory.Create`. Dort trägt
`NamiInstrumentation.AddLogging` einen einzigen Provider ein (`TryAddEnumerable`, eine Instanz, die kein Container
entsorgt), der jede Kategorie an die `LoggerFactory` von namis eigenem SDK weitergibt (`WithLogging`,
`IncludeFormattedMessage` und `IncludeScopes`). Bei `WebApplicationBuilder.Build` (und `WebApplication.Create`) trägt
der Interceptor die Registrierung über `builder.Host.ConfigureContainer<object>` ein (mit Prüfung `container is
IServiceCollection`), sodass sie in `Build()` erst nach `ConfigureLogging`, `ConfigureServices` und verzögerten
`ConfigureContainer<IServiceCollection>`-Callbacks läuft und fremde DI-Container-Builder ohne `InvalidCastException`
überspringt. Abgefangen wird das Bauen und nicht das Erzeugen des Builders: Ein
`ClearProviders` der Anwendung danach entfernte namis Provider wieder, und erst beim Bauen sind alle Dienste da, auch
die eines anderen Projekts. Die Stufen und Filter der Anwendung entscheiden, was geschrieben wird; die Fabrik des SDK
filtert nicht ein zweites Mal (sie verwürfe sonst alles unter `Information`). Weil der Provider dieselbe
Exporter-Einstellung nutzt, gelten die Variablen eines Signals (`OTEL_EXPORTER_OTLP_LOGS_*`), der Export zählt nicht
als Verkehr der Anwendung, und beim Ende des Prozesses gehen auch die Logs hinaus. `OTEL_LOGS_EXPORTER=none` schaltet
nur die Logs ab. Auch die Logs haben einen Besitzer: Ist beim Bauen schon ein `OpenTelemetryLoggerProvider`
eingetragen (`AddOpenTelemetry` am Logging, auch aus einem anderen Projekt wie `ServiceDefaults`), trägt nami sich
nicht ein, und Spans und Metriken exportiert nami weiter. `WebApplication.Create(args)` gibt eine schon gebaute
Anwendung zurück. Sie ist in ASP.NET Core v11.0.1 `new WebApplicationBuilder(new() { Args = args }).Build()`
(`src/DefaultBuilder/src/WebApplication.cs`, gelesen am 2026-12-17), was `CreateBuilder(new WebApplicationOptions
{ Args = args })` und `Build` öffentlich ebenso tun; nami ruft diese beiden und trägt sich dazwischen ein, sodass
auch die Logs aus dem Bauen ankommen. Der Test bindet das an ASP.NET Core 11.0.1 (Grundregel 2). Eine `LoggerFactory`, die mit `new` entsteht, auch als Unterklasse, erreicht kein Interceptor (sie greifen an
Methodenaufrufen, nicht an Konstruktoren); der Build nennt sie mit `NAMI005`, ebenso eine dieser Stellen, die als
Delegat genommen oder in einem Ausdrucksbaum geschrieben wird, und jede in einem Projekt vor C# 12. Generierter Code ruft damit neue Einstiege der Bibliothek, deshalb war die ABI-Version 2 (seit den Agenten 3).

**Agenten.** Microsoft.Agents.AI 1.29.0 meldet einen Lauf erst mit seinem `OpenTelemetryAgent`. Der Generator fängt
deshalb jeden Lauf eines Agenten im Quelltext der Anwendung ab: die acht `RunAsync`- und `RunStreamingAsync`-Überladungen
von `AIAgent`, die vier für strukturierte Antworten und die zwölf von `ChatClientAgent` mit `ChatClientAgentRunOptions`
(die ihre Läufe mit umgewandelten Optionen an die von `AIAgent` geben, `ChatClient/ChatClientAgentCustomOptions.cs`,
gelesen am 2026-12-17). Das erreicht jeden Agenten, ob mit `AsAIAgent`, mit `new ChatClientAgent` oder einem Builder
gemacht. Den Span legt die Bibliothek an: nami gibt den Lauf an ein `OpenTelemetryAgent`. Eines je Agent ginge nicht:
Jedes öffnet über einen eigenen `OpenTelemetryChatClient` eine `ActivitySource` und einen `Meter`, und 20 000 Agenten
behielten 84 MiB (gemessen am 2026-12-17). nami hält deshalb eines je Anbieter für den ganzen Prozess, über einer Schicht,
die jeden Lauf an den Agenten gibt, nach dem gefragt wurde (`AsyncLocal`); Id, Name und Beschreibung liest die
Bibliothek je Lauf, den Anbieter beim Anlegen. So bleiben 20 000 Agenten unter 1 MiB. Trägt ein Agent schon ein eigenes
`OpenTelemetryAgent` (`UseOpenTelemetry`), tritt nami zur Seite. Ein Lauf im Code der Anwendung innerhalb eines anderen
Laufs, ohne Werkzeug dazwischen (eine Schicht, die an den Agenten unter ihr weitergibt), ist derselbe Lauf; ein Agent,
den ein Werkzeug laufen lässt, bekommt seinen eigenen Span darunter. Das `OpenTelemetryAgent` misst seinen Lauf über
seinen `OpenTelemetryChatClient` noch einmal mit den Metriken des Chat-Aufrufs, auf dem Meter
`Experimental.Microsoft.Agents.AI`, markiert als `chat`, mit denselben Token-Zahlen: Summiert zählte jedes Token doppelt
(gemessen am 2026-12-17). Die Instrumente von namis eigenem `OpenTelemetryAgent` verwirft namis Export deshalb
(`NamiInstrumentation.WithoutMetrics`: Views gelten beim Veröffentlichen eines Instruments, auf dem Thread, der es anlegt,
OpenTelemetry 1.22.0); ein `OpenTelemetryAgent` der Anwendung behält seine. Mit eigenem Export der Anwendung (`NAMI003`)
oder `NamiExport=false` gilt namis View nicht. Die ABI-Version ist 3.

**Wo eingeschaltet wird, und was abgefangen wird.** Ein Interceptor, an `ChatClientBuilder.Build`. Er hängt
den `OpenTelemetryChatClient` von Microsoft.Extensions.AI als innerste Schicht ein und ruft dann das
unveränderte `Build`. Nichts anderes kann das: Microsoft.Extensions.AI 11.1.0 meldet erst mit diesem Client in
der Kette, und einen prozessweiten Schalter hat es nicht (die Assembly verweist auf kein `AppContext`; gelesen
am 2026-12-16). Kein Aufruf wird nachgebaut, kein Span selbst angelegt. MCP, A2A, HttpClient und ASP.NET Core
brauchen nichts davon, für sie genügt das Zuhören.

Der Builder gehört der Anwendung und darf beliebig oft und aus vielen Threads gebaut werden. nami trägt sich genau
einmal ein, vor dem ersten Bau; ein `Build`, das nami nicht abfängt, bleibt unverändert. Schichten, die nach einem
ersten Bau dazukommen, liegen deshalb unter namis Schicht: Fragt eine davon das Modell mehrmals, steht dort ein Span.
Der Build nennt diese Stelle mit `NAMI002`. Sich dann neu einzutragen war der erste Weg und ist verworfen: Ein zweiter
Thread las dabei die Liste des Builders, und die Anwendung stürzte ab (`NullReferenceException`, 2026-12-16). Der `OpenTelemetryChatClient` ist einer je
Anbieter, Endpunkt und Modell für den ganzen Prozess und wird nie geschlossen. Einer je Bau ginge nicht: Jeder öffnet
eine `ActivitySource` und einen `Meter`, die ohne `Dispose` bleiben (20 000 Bauten behielten 47 MiB, jetzt 1 KiB), und
mit `Dispose` enden im SDK 1.22.0 auch die Metriken aller anderen Clients, weil ihre Meter gleich heißen (gemessen am
2026-12-16).

**Wer welchen Span besitzt.** Jeder Span gehört der Bibliothek, die ihn anlegt; nami legt keinen an.

| Vorgang | Besitzer | Wie ein zweiter verhindert wird |
| --- | --- | --- |
| Modellaufruf `chat` | Microsoft.Extensions.AI, von nami eingeschaltet | Meldet der Client darunter selbst, schaltet nami nicht ein: Anthropic (solange `OpenTelemetry.Traces.Enabled` nicht `false` ist) und OpenAI mit Schalter `OpenAI.Experimental.EnableOpenTelemetry` oder, wenn der nicht gesetzt ist, mit der Variable `OPENAI_EXPERIMENTAL_ENABLE_OPEN_TELEMETRY` (`1` oder `true` in beliebiger Schreibung; so liest OpenAI 2.15.0 beide). Hat die Anwendung `.UseOpenTelemetry()` selbst gerufen, am selben Builder oder an einem späteren um den gebauten Client, tritt namis Schicht nach dem Bauen zur Seite, beim späteren nur für die Aufrufe, die durch ihn kommen: Wer den ersten Client weiter direkt ruft, behält seinen Span, auch ein Werkzeug, das ihn während eines solchen Aufrufs fragt. namis Schicht sitzt direkt auf dem Modell und vermerkt für die Dauer des Aufrufs, dass er gemeldet ist, ob von ihr oder von der Anwendung (`ReportedModelCall` in der Bibliothek). Weitere Schichten darunter schweigen dann, auch wenn sie in einem anderen Projekt erzeugt sind oder ein Client der Anwendung sie verdeckt, etwa ein Router. Was ein Werkzeug das Modell fragt, ist ein eigener Aufruf; erkannt wird es am Trace. Beantwortet eine Schicht der Anwendung `GetService` nicht, bleibt namis Schicht an. Gefragt wird über `GetService` und öffentliche Eigenschaften |
| `execute_tool`, `orchestrate_tools` | Microsoft.Extensions.AI (`UseFunctionInvocation` der Anwendung) | – |
| MCP-Aufruf, Clientseite | ModelContextProtocol 2.5.0 schreibt `mcp.*` an den `execute_tool`-Span und öffnet keinen eigenen | von der Bibliothek gelöst |
| MCP-Aufruf, Serverseite `tools/call` | ModelContextProtocol, als Kind von `execute_tool`, auch über die Prozessgrenze | – |
| HTTP | `System.Net.Http`, als Kind von `chat` | – |

**Eine Version, die niemand versucht hat.** Sie läuft, und was sie meldet, kommt über `*` an. Der Build
nennt sie: `NAMI001: A2A 9.9.9 has not been tried with nami (tried: 1.0.0-preview4 on 2026-12-16)`. Die
Besitzerprüfung gegen Anthropic und OpenAI erzeugt der Generator nur, wenn die öffentlichen Member da sind,
gegen die sie geschrieben ist; fehlen sie, schaltet nami ein, und ein doppelter Span wäre dann sichtbar statt
ein fehlender unsichtbar.

Welche Version als versucht gilt, pflegt niemand von Hand, soweit die Tests sie ausführen: Für Microsoft.Extensions.AI,
OpenAI, ModelContextProtocol und Microsoft.Agents.AI (nativ) und Anthropic (JIT) schreibt der Build die Version aus
`Directory.Packages.props` in den Analyzer. Hebt Renovate sie an, führt das Gate desselben Pull Requests die neue
Version aus, und erst wenn es grün ist, gilt sie. Nur A2A, das kein Test ausführt, steht mit dem Datum
seines Versuchs von Hand im Analyzer.

**Eine Aufrufform, die nicht gemeldet wird.** Der Build nennt sie an ihrer Stelle mit `NAMI002`. Ein Analyzer folgt
jedem Chat-Client, der mit `new …` oder aus einer Bibliothek (`AsIChatClient()`) entsteht, durch den Quelltext der
Anwendung: durch Variablen, Felder, Eigenschaften, Parameter, Rückgabewerte, Schnittstellen, überschriebene Methoden
und Schichten. Wird eine Variable im selben Block neu beschrieben (`chat = chat.AsBuilder().Build();`), zählt danach
der neue Client. Geht ein Client überall in einen Builder, bleibt der Build still. Wird er direkt gerufen, heißt es
„Not reported by nami". Kann der Build es nicht sehen, heißt es „Perhaps not reported by nami": Der Client verlässt den
Quelltext (eine Liste, ein Konstruktor einer Bibliothek, ein `out`-Parameter, eine generische Methode), seine Variable wird mehrfach
beschrieben, oder der Container erzeugt ihn (`AddSingleton<IChatClient, …>`, `AddSingleton(typeof(…))` und ihre
Verwandten), oder die Anwendung ruft `CompleteChat*` an OpenAIs `ChatClient` direkt (OpenAI meldet das selbst nur
hinter seinem Schalter; in einem Instanzmember eines eigenen `IChatClient` der Anwendung bleibt der Build still). Sicher genannt werden `AddChatClient` und `AddKeyedChatClient` (dort baut die Bibliothek die Kette selbst),
`Build` als Methodenverweis (baut eine Anwendung denselben Builder im selben Moment darüber und zum ersten Mal direkt, kann der
Bau scheitern, denn nami trägt sich dann ein), ein Projekt mit C# vor Version 12 oder ohne Verweis auf `Nami.Instrumentation`, und für
Microsoft.Agents.AI ein Lauf eines Agenten, den nami nicht abfangen kann: als Delegat genommen, in einem Ausdrucksbaum
oder in einem Projekt vor C# 12. In diesem Repository
sind Warnungen im Release-Build Fehler, eine solche Stelle hält den Build also an; `#pragma warning disable NAMI002` an
der Stelle nimmt sie zurück.

**Was der Build meldet, geht mit dem Export.** Ein Agent, der nami nur über einen entfernten Connector liest, sieht
die Ausgabe des Builds nie. Deshalb trägt namis Export, was der Build der Anwendung über namis Abdeckung gesagt hat
(Fork 4 B in [agent-tools.md](agent-tools.md), seit 2026-12-21). Der Generator kann das nicht schreiben: Die Meldungen
stammen vom Analyzer, und ein Generator sieht dessen Ergebnis nicht; sie im Generator ein zweites Mal zu berechnen
kostete früher 15 s (unten, „Offen"). Stattdessen liest das Paket nach dem Kompilieren, was der Compiler schon
geschrieben hat. Seit 2026-12-22 gilt das auch für die Projekte, die die Anwendung referenziert:

- Jedes Projekt, in dem namis Analyzer läuft, `NamiExport` nicht `false` ist und das kein Testprojekt ohne
  `NamiExport=true` ist, bittet den Compiler um ein Fehlerprotokoll (`ErrorLog`, SARIF
  2.1; nennt das Projekt selbst eines in seinem `obj`-Ordner, gilt dessen, auch im Standardformat SARIF 1.0; mit
  einem außerhalb davon ist das Projekt `unknown`). Es behält
  das Protokoll zweimal in `obj`: eines zur Assembly dort, geschrieben nach jedem gelungenen Kompilieren, und eines zur
  Assembly im Ausgabeordner, geschrieben nach deren Kopie. Ein Kompilieren ohne den Analyzer entfernt beide.
- Der Build der Anwendung fragt die referenzierten Projekte nach dem zweiten, und jedes antwortet auch für die, die es
  selbst referenziert. Die Aufgabe `NamiBuildDiagnostics` (C# aus `src/nami.instrumentation/build/NamiBuildDiagnostics.cs.txt`, im Paket unter `buildTransitive/NamiBuildDiagnostics.cs.txt`, zur Bauzeit von
  `RoslynCodeTaskFactory` übersetzt) nimmt daraus die NAMI-Meldungen ohne die unterdrückten (`#pragma`, `NoWarn`,
  Schweregrad none). Ein Projekt ohne Protokoll, oder mit einem, das nicht zeigt, dass namis Analyzer lief, heißt
  `unknown` und nie `0`: Eine 0 behauptete einen sauberen Build,
  den niemand geprüft hat. Ist kein Projekt geprüft, geht kein Bericht mit.
- Das Ergebnis geht als Laufzeiteinstellungen (`RuntimeHostConfigurationOption`) an die Anwendung: unter dem JIT in die
  `runtimeconfig.json`, unter NativeAOT als Laufzeitknopf in das Programm selbst; beide liest `AppContext.GetData`.
- `NamiInstrumentation.Start` setzt sie auf die Ressource: `nami.build.diagnostic.count` (wie viele Meldungen die
  geprüften Projekte zusammen haben, `0` heißt keine), `nami.build.diagnostics` (höchstens 10 Einträge zu höchstens 512 Zeichen, wie der Build
  sie druckt, am Ende das Projekt in Klammern), `nami.build.project.count` und `nami.build.projects` (höchstens 20
  Einträge wie `Shop.Api: 1` oder `Shop.Legacy: unknown`), dazu `telemetry.distro.name` und `telemetry.distro.version`.
  Die Ressource liegt an jedem gespeicherten Datensatz, daher die Grenzen.

Gelesen wird, wo namis Export starten kann: in einem ausführbaren Projekt mit vorhandenem Generator/Analyzer
(`Nami.Instrumentation.Generators` in `@(Analyzer)`), `NamiExport` nicht `false`, in einem Testprojekt nur mit
`NamiExport=true`; startet der Export dann doch nicht (`NAMI003`, ein Werkzeug lädt die Anwendung), schickt niemand die
Einstellungen. Auch `InterceptorsNamespaces` wird erst vor `CoreCompile` ergänzt, wenn der Analyzer im Projekt vorliegt.
Für transitive `ProjectReference`-Ketten über eine Bibliothek mit `Nami.Instrumentation` gilt damit (gemessen am 2026-12-25 mit .NET SDK 11.0.101):

- **Standard-`PrivateAssets` (nicht gesetzt) und `PrivateAssets="none"`**: Über eine `ProjectReference` reicht NuGet
  beim Restore `buildTransitive/Nami.Instrumentation.targets` (über `.nuget.g.targets`, gesteuert durch
  `PrivateAssets`) an die Anwendung weiter, während `ResolveLockFileAnalyzers` `Nami.Instrumentation.Generators` aus
  `@(ResolvedAnalyzers)` zu `@(Analyzer)` hinzufügt. Die Anwendung erbt daher Export, Interceptors und den
  Build-Bericht über Anwendung und Bibliothek (`PrivateAssets="none"` unter JIT und NativeAOT geprüft,
  Standard-`PrivateAssets` unter JIT). Mit `<NamiExport>false</NamiExport>` schaltet eine konsumierende Anwendung
  Export, `NamiBuildDiagnostics` und die Build-Bericht-Laufzeitknöpfe ab. Entfernt ein Projekt
  `Nami.Instrumentation.Generators` über ein eigenes Ziel mit `AfterTargets="ResolveLockFileAnalyzers"` und
  `BeforeTargets="_NamiFindAnalyzer"` aus `@(Analyzer)` (oder erhält es die Ziele ohne Analyzer aus einer transitiven
  Paketabhängigkeit), erkennt `_NamiFindAnalyzer` das Fehlen (`_NamiHasAnalyzer`) und die nachgelagerten Ziele
  (`_NamiEnableInterceptors`, `_NamiDescribeBuildLog`, `_NamiReadBuildDiagnostics`) überspringen
  `InterceptorsNamespaces`, `NamiBuildDiagnostics` und die Laufzeitknöpfe.
- **`PrivateAssets="all"`**: Vollständige Isolation; weder Bibliothek noch Ziele, Analyzer, Laufzeitknöpfe oder Export
  fließen in die Anwendung.
- **Direkte Referenz mit Zwischenbibliotheken**: Erbt eine Zwischenbibliothek `Nami.Instrumentation` per
  Standard-`PrivateAssets`, wird sie selbst mitgeprüft; entfernt eine Zwischenbibliothek
  `Nami.Instrumentation.Generators` aus `@(Analyzer)`, meldet sie sich selbst als `unknown` (die Weiterleitung der
  Protokolle tieferer Bibliotheken geschieht über `_NamiGetBuildLogs` in `buildTransitive/Nami.Instrumentation.targets`
  unabhängig von `_NamiHasAnalyzer`); eine Bibliothek ganz ohne das Paket erscheint als `unknown`.

Der Pfadvergleich gegen `$(IntermediateOutputPath)` prüft auf Windows mit `StringComparison.OrdinalIgnoreCase` und auf
Unix mit `StringComparison.Ordinal`. `dotnet publish --no-build` kompiliert nicht; der Schritt läuft deshalb auch vor
`PrepareForPublish` und liest die Protokolle des Builds. Die Schnittstelle zwischen Generator und Bibliothek ändert sich
dadurch nicht, die ABI-Version bleibt 3. Wann ein Projekt als geprüft gilt, warum das bei inkrementellen Builds und
geteilten Bibliotheken stimmt, was es kostet und was der Bericht an `ANcpLua/Paperless` zeigte, steht in
[agent-tools.md](agent-tools.md#build-time-diagnostics-over-otlp-fork-4-b).

### Belegt durch Tests (2026-12-16, macOS arm64)

- `./eng/test.sh --suite EndToEnd --filter 'FullyQualifiedName~UninstrumentedApplicationTests'`:
  `samples/Nami.Uninstrumented/Nami.Uninstrumented.csproj` wird gegen das gepackte `Nami.Instrumentation`-Paket
  nativ veröffentlicht (Warnungen sind dort Fehler, also ohne IL-Warnung) und läuft gegen das veröffentlichte nami
  und ein lokales Modell. `traces_get` liefert einen Trace: `orchestrate_tools` als Wurzel, zwei `chat`, darunter
  je ein `POST`, `execute_tool get_forecast` und darunter `tools/call get_forecast` aus dem Serverprozess.
- `./eng/test.sh --suite Integration --filter 'FullyQualifiedName~InstrumentationGeneratorTests'`: die Paket-Fixtures
  konsumieren das gepackte `Nami.Instrumentation`-Paket (nur der ABI-Fehltest referenziert Bibliotheks- und
  Generator-Assembly getrennt). Nativ genau ein `chat`-Span je Modellaufruf, auch gestreamt:
  nichts eingeschaltet, von der Anwendung selbst eingeschaltet, eine Schicht der Anwendung, die `GetService` nicht
  beantwortet, ein zweiter Builder um den gebauten Client, der erste Client neben diesem zweiten, ein Werkzeug, das
  den ersten Client fragt, auch aus einem eigenen Trace, ein Router über zwei gebauten Clients, gemeldet von nami oder
  der Anwendung, und eine Schicht mit eigenem Worker (einschließlich Überschreiben von `InterceptorsNamespaces` in
  der Projektdatei). Vier Threads bauen aus einem erweiterten Builder, ohne dass einer scheitert. 20 000 Bauten eines
  Builders behalten weniger als 1 MiB, 51 Clients teilen sich ein Instrument. Unter dem JIT: Anthropic 13.25.0 (erstmals
  geprüft mit 13.21.0 am 2026-12-16) und
  OpenAI 2.15.0 melden den Aufruf, wenn sie eingeschaltet sind, sonst Microsoft.Extensions.AI, nie beide; ein Client
  aus einem zweiten Projekt hat einen Besitzer. `NAMI001`, `NAMI002` an genau den Zeilen, die nicht gemeldet werden,
  mit der Sicherheit, die der Build hat, und `NAMI004` bei abweichender, fehlender oder umbenannter Bibliotheks-ABI
  (auch bei `TreatWarningsAsErrors=false`, `RunAnalyzers=false` und `OutputType=Library`).
- `./eng/test.sh --suite Integration --filter 'FullyQualifiedName~InstrumentationExportTests'`: nativ kommen Spans und
  Metriken nach normalem Ende, Absturz und SIGTERM an, die Einstellungen eines Signals gelten, und abgelehnte
  Kopfzeilen halten die Anwendung nicht an und stehen in keiner Ausgabe. Der eigene Export kommt weder in den Spans
  noch in den Metriken vor. Unter dem JIT startet neben dem Export der Anwendung keiner von nami,
  außer mit `NamiExport=true`. Lädt ein fremdes Werkzeug die Anwendung und ruft ihr `Main` auf
  (`ApplicationLoadedByATool_SendsNothing_UnlessItAsks`, 2026-12-16), startet nami nicht, außer mit `NamiExport=true`.
  In Testprojekten (`IsTestProject=true` oder `IsTestingPlatformApplication=true`,
  `TestProject_SendsNothing_UnlessItAsks`, 2026-12-16) startet nami ohne `NamiExport=true` nicht und meldet kein
  `NAMI003`, auch bei eigenem `AddOpenTelemetry()`.
- Externer Praxislauf an `ANcpLua/Paperless` (`145b2c8`, 2026-12-16, .NET SDK `11.0.101`, Laufzeit / ASP.NET Core /
  EF Core `11.0.1`, `ANcpLua.NET.Sdk` `6.2.10`, `Nami.Instrumentation` `0.1.0`, `OpenTelemetry` `1.22.0`,
  `Microsoft.Extensions.ApiDescription.Server` `11.0.1`, `Npgsql` `11.0.0`, `RabbitMQ.Client` `7.3.1`,
  `Yarp.ReverseProxy` `2.3.0`, `xunit.v3.mtp-v2` `4.0.4`, `Microsoft.Testing.Platform` `2.5.3`):
  Zero-Code-Release-Build der gesamten Lösung (`Paperless.slnx`, `TreatWarningsAsErrors`) mit 0 Warnungen und
  0 Fehlern; HTTP-200/404-Traces (`PaperlessUI.Vanilla` mit `Yarp.ReverseProxy` `2.3.0`, `PaperlessUI.Blazor` mit
  Razor Components), Startup-Crash-Ausnahmen und Metrik-Flushes (`PaperlessREST` ohne Postgres / `Npgsql` `11.0.0`,
  `PaperlessServices` ohne RabbitMQ / `RabbitMQ.Client` `7.3.1`), periodische Metriken (`OTEL_METRIC_EXPORT_INTERVAL`
  live bei 5 s und bei `SIGTERM`) sowie `conventions_check` mit 0 veralteten/entfernten Namen über 194 geprüfte Namen.
  Der Lauf brachte drei Korrekturen hervor: PR #47 (`dddbbbf`, `GetDocument.Insider`), PR #51 (`f5a6102`,
  Testprojekte) und PR #52 (`d183026`, `Freshness.watermark` nullable und `unobserved_signals`/`lagging_signals`).

- `./eng/test.sh --suite Integration --filter 'FullyQualifiedName~InstrumentationLogsTests'` (2026-12-17, macOS arm64,
  SDK 11.0.101, OpenTelemetry 1.22.0; 2026-12-25 um `WebApplicationBuilder_HostCallbacks_PreserveNamiLogsAndOwnerCheck`
  für `WebApplicationBuilder.Host`-Callbacks — `ConfigureLogging`, `ConfigureServices`,
  `ConfigureContainer<IServiceCollection>`, eigene `IServiceProviderFactory` und Eigentümerprüfung mit `NamiExport=true`
  unter dem JIT — auf 6 Testmethoden erweitert): nativ veröffentlicht kommt ein `LogDebug` mit
  `SetMinimumLevel(Debug)` genau einmal an, aus `LoggerFactory.Create`, `HostApplicationBuilder.Build` nach
  `ClearProviders`, `HostBuilder.Build` (auf einer Variable vom Typ `HostBuilder`), `IHostBuilder.Build`
  (`Host.CreateDefaultBuilder()`) und nach SIGTERM: mit formatierter Nachricht, `OrderId` und `City` als Attributen, dem
  Scope `tenant` und Trace- und Span-ID des offenen Spans; ein `LogTrace` unter der Stufe der Anwendung kommt nicht an,
  die Metriken enthalten keinen HTTP-Verkehr des Exports, und `OTEL_LOGS_EXPORTER=none` schickt keine Logs, aber Spans,
  auch nach SIGTERM. Unter dem JIT kommt der Log genau einmal an aus `WebApplication.CreateBuilder(args).Build()`,
  `WebApplication.Create(args)` und `WebApplication.Create()`, aus `RunConsoleAsync()` und
  `RunConsoleAsync(options)` (bei ersterem auch die Logs des Hosts selbst), `Start` als statischer Aufruf, `StartAsync`,
  `BuildServiceProvider` statisch, mit `bool` und mit `ServiceProviderOptions`, `?.Build()` und `Create(…)` über
  `using static`. `NAMI005` steht an genau diesen Zeilen: `new LoggerFactory()`, eine Unterklasse davon, ein als
  Delegat genommenes `Build` und ein `Build` im Ausdrucksbaum, nicht an `nameof`; mit `LangVersion` 11 an jeder Stelle,
  an der Logger gebaut werden. Schickt die Anwendung ihre Logs selbst, über `Logging.AddOpenTelemetry` oder
  `AddOpenTelemetry().WithLogging` (mit `NamiExport=true`, wie aus einem anderen Projekt), kommt jeder genau einmal an
  (ohne die Prüfung auf den Provider waren es zwei).

- `./eng/test.sh --suite Integration --filter 'FullyQualifiedName~InstrumentationAgentsTests'` (2026-12-17, macOS arm64,
  SDK 11.0.101, Microsoft.Agents.AI 1.29.0, alle 3 grün): nativ veröffentlicht genau ein `invoke_agent planner(<id>)` als
  Wurzel über zwei `chat` und einem `execute_tool get_forecast` je Lauf, aus `AsAIAgent`, gestreamt, mit `new
  ChatClientAgent` über dessen eigene Überladung, mit eigenem `UseOpenTelemetry` der Anwendung und durch eine Schicht der
  Anwendung; ein Werkzeug, das einen zweiten Agenten fragt, ergibt dessen `invoke_agent` unter `execute_tool`; vier Threads
  ergeben 100 Läufe mit 100 `invoke_agent`- und 200 `chat`-Spans. Unter dem JIT behalten 20 000 Agenten unter 1 MiB, ein
  strukturierter Lauf (`RunAsync<T>`) hat einen Span, und `NAMI002` steht genau am Lauf als Delegat, am Lauf im
  Ausdrucksbaum und am `ChatClientBuilder.Build` im Ausdrucksbaum, die alle kein Interceptor erreicht. Exportiert kommen
  die Token eines Laufs einmal an (`gen_ai.client.token.usage` nur aus `Experimental.Microsoft.Extensions.AI`, Summe der
  Eingabe 20 für zwei Aufrufe zu je 10), ein eigenes `OpenTelemetryAgent` der Anwendung behält seine Metriken.

- `./eng/test.sh --suite Integration --filter 'FullyQualifiedName~InstrumentationBuildReportTests'` (2026-12-22,
  macOS arm64, SDK 11.0.101, alle vier grün): Eine Anwendung mit zwei gemeldeten `NAMI005` (in `Program.cs` und in
  `Logging/Factory.cs`) und einem per `#pragma` unterdrückten schickt unter dem JIT und nativ veröffentlicht
  `nami.build.diagnostic.count = 2` und genau die beiden Zeilen des Compilers, die im Ordner mit ihrem Ordner, jede mit dem Projekt dahinter (` [BuildReport]`). Ein
  sauberer Build schickt `0` und keine Liste, ein eigenes Fehlerprotokoll des Projekts im Format SARIF 1.0 wird
  gelesen, mit `RunAnalyzers=false` geht keine Zahl mit, und mit `NamiExport=false` steht nichts in der
  `runtimeconfig.json`. Eine Anwendung mit drei referenzierten Projekten, eines davon ohne das Paket und eines nur über
  ein anderes erreichbar, nennt unter dem JIT und nativ jede Meldung mit ihrem Projekt und das Projekt ohne Paket als
  `unknown`. Wird nur eine Bibliothek neu kompiliert, folgt der Bericht der Anwendung, ohne dass sie neu kompiliert wird.
  Ein sauberes Protokoll im Format SARIF 1.0 und eines außerhalb des `obj`-Ordners beweisen nichts: `unknown`.

- `./eng/test.sh --suite Integration --filter 'FullyQualifiedName~Nami.IntegrationTests.Compilation'` (2026-12-25,
  macOS arm64, SDK 11.0.101, OpenTelemetry 1.22.0, 46/46 grün): `InstrumentationCrashTests` (von 4 auf 6 Tests
  erweitert um `UnhandledException_WhenTraceAndMetricExportsStall_StillDeliversCrashLog_UnderNativeAot` für parallele
  Absturzprotokoll-Zustellung bei hängendem Trace-/Metrik-Export unter NativeAOT sowie
  `ConcurrentFlushAndStop_WithSlowAndFailingExporters_DoesNotThrowUnhandledExceptions` für gleichzeitiges `Flush`/`Stop`
  ohne unbehandelte Ausnahmen gegen langsame und HTTP-500-Exporter; Ausnahmen in `RegisterSignals` und eine einmalige
  Metrik-Exportzählung bei `Stop()` werden dort nicht direkt geprüft), `ReportedModelCallTests` (4 Unit-Tests für
  `ReportedModelCall.Covers`: neue Wurzel ohne äußere Activity, fehlende Activity innen wie außen,
  Abstammung/`execute_tool`-Grenze/abgelöster Trace, Gate-Identität/`End()`/`None`), `InstrumentationTransitiveTests`
  (transitive `ProjectReference`-Ketten mit Standard-`PrivateAssets`, `NamiExport=false`, entferntem Analyzer,
  `PrivateAssets="none"` unter JIT und NativeAOT, `PrivateAssets="all"` und Zwischenbibliotheken) sowie gezielte
  Audit-Regressionen in `InstrumentationExportTests` (u. a.
  `OpenTelemetrySetupInExpressionTree_DoesNotEmitNami003_AndStillStartsNami`), `InstrumentationGeneratorTests`,
  `InstrumentationLogsTests` und `InstrumentationAgentsTests`.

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

- `invoke_agent` von Microsoft.Agents.AI: Agenten, die eine Bibliothek laufen lässt (Workflows, ein Agent als
  Werkzeug über `AsAIFunction`), meldet nami nicht; nur Läufe im Quelltext der Anwendung werden abgefangen. Ein eigener
  Agent der Anwendung, der in seinem `RunCoreAsync` einen anderen Agenten direkt laufen lässt, ohne Werkzeug dazwischen,
  zählt zu dessen Lauf und bekommt keinen eigenen Span: nami kann beim Abfangen nicht unterscheiden, ob das eine Schicht
  derselben Kette ist oder ein zweiter Agent. Beantwortet eine Schicht der Anwendung `GetService` nicht und verdeckt so
  ein eigenes `OpenTelemetryAgent`, entstehen zwei `invoke_agent`-Spans. Ohne namis `chat`-Schicht (ein Chat-Client, der
  nicht über `ChatClientBuilder.Build` entsteht) fehlt unter `invoke_agent` der `chat`-Span: durch namis Weiterleitung
  sieht das `OpenTelemetryAgent` keinen `ChatClientAgent` und schaltet dessen Chat-Telemetrie nicht ein; der Build nennt
  den Chat-Client mit `NAMI002`.
- Unter Anthropic als Besitzer des Modellaufrufs fehlt `execute_tool` für lokale Funktionen: Microsoft.Extensions.AI
  meldet es nur mit seinem eigenen Client in der Kette. MCP-Werkzeuge melden sich weiter selbst.
- Direkte Aufrufe an `OpenAI.Chat.ChatClient` ohne Microsoft.Extensions.AI meldet nur OpenAI selbst, hinter seinem
  Schalter. Seit 2026-12-17 nennt
  der Build jeden solchen Aufruf (`CompleteChat`, `CompleteChatAsync`, `CompleteChatStreaming`,
  `CompleteChatStreamingAsync` in OpenAI 2.15.0, auch als Delegat oder über eine Unterklasse, nicht aber in einem
  Instanzmember eines eigenen `IChatClient` der Anwendung) mit `NAMI002` "Perhaps
  not reported": mit dem Schalter `OpenAI.Experimental.EnableOpenTelemetry` meldet OpenAI ihn selbst, mit dem
  veralteten `gen_ai.system`. Der Rat lautet `AsIChatClient().AsBuilder().Build()`; so gebaute Clients nennt der Build
  nicht (`OpenAiChatClient_CalledDirectly_IsNamed_AndThroughABuilderIsNot`).
- Ohne Meldung entgeht dem Build ein Builder, der in einer fremden Bibliothek gebaut wird: Interceptors und
  Analyzer sehen nur den Quelltext der Anwendung.
- Richtet ein anderes Projekt der Lösung OpenTelemetry ein (bei Aspire das Projekt `ServiceDefaults`), sieht der Build
  der Anwendung das nicht, und beide Exporte laufen. Dort hilft `NamiExport=false`.
- Steht der Empfänger als Hostname und nicht als Adresse in den Einstellungen, auch als `localhost`, meldet die
  Anwendung seine Namensauflösung mit (`dns.lookup.duration`): .NET hat dafür keinen eigenen Meter je Client. Mit
  `OTEL_EXPORTER_OTLP_CERTIFICATE` oder einem Clientzertifikat baut das SDK den HTTP-Client selbst, und der ganze Export
  zählt mit.
- Stürzt synchroner Code ab, fehlt der Span, der in diesem Moment offen ist: .NET meldet die Ausnahme, bevor
  `using` ihn schließt. Beendete Spans und die Metriken kommen an, in asynchronem Code auch der offene. Nach SIGKILL
  und `Environment.FailFast` kommt nichts an.
- Fragt ein Router der Anwendung mehrere Modelle für eine Antwort, und liegt um ihn ein weiterer Builder, steht dafür ein
  Span: Für nami ist der Router dann der Client.
- Ein Werkzeug erkennt nami am Span `execute_tool` von Microsoft.Extensions.AI. Ruft eine eigene Schicht der Anwendung
  Werkzeuge ohne diesen Span, zählt deren Modellaufruf zum Aufruf außen herum. Für `FunctionInvokingChatClient` direkt um
  das Modell gilt das nicht: Dort meldet nami, was die Werkzeuge fragen, aber die wiederholten Fragen an das Modell
  stehen in einem Span. Der Build nennt diese Form.
- Gibt eine Schicht der Anwendung Aufrufe an einen eigenen Worker ab, geht der Ablauf verloren, in dem der Vermerk steht:
  Meldet ein späterer Builder den Aufruf selbst, können zwei Spans entstehen. Bricht die Anwendung zudem einen Stream ab,
  ohne ihn zu schließen, fehlen die späteren Spans, die über diesen Worker gehen.
- Um `FunctionInvokingChatClient`, von Hand direkt um einen Router über gebauten Clients gelegt, entstehen zwei Spans je
  Modellaufruf: nami kann dort die Fragen der Werkzeuge nicht von denen des Routers trennen und lässt beide melden.
- Behält ein Typ seinen Builder in einem Feld, weiß der Build nicht, in welcher Reihenfolge seine Methoden gerufen werden,
  und nennt Schichten nicht, die nach dem ersten Bau dazukommen.
- Den Schalter von OpenAI liest nami beim Bau der Kette, OpenAI beim Erzeugen seines Clients. Stellt die Anwendung ihn
  dazwischen um, stimmen beide nicht überein.
- Der Span über einem Router trägt keinen Anbieter und kein angefragtes Modell, wenn der Router sie nicht nennt.
- Wickelt die Anwendung einen gebauten Client von Hand in `new OpenTelemetryChatClient(…)`, entstehen zwei
  `chat`-Spans.
- Was der Build meldet, reist seit 2026-12-21 mit (oben, „Was der Build meldet"), aber nicht alles: `NAMI003` heißt,
  dass nami gar nicht exportiert, und `NAMI004` hält den Build an. Referenzierte Projekte sind seit 2026-12-22 dabei;
  eines ohne das Paket ist als unbekannt genannt. `NAMI005` sucht der Analyzer nur in ausführbaren Projekten, weil der
  Generator namis Protokollanbieter nur dort einsetzt: Die `0` einer Bibliothek sagt nichts über eine `LoggerFactory` oder
  einen Host, den sie selbst baut. NuGet-Pakete, fertige Assemblies und Projekte der Lösung, die die
  Anwendung nicht referenziert, stehen nicht im Bericht. Ohne ein einziges lesbares Fehlerprotokoll geht keine Zahl mit,
  und `instrumentation_status` sagt dann, dass kein Bericht kam.
- Die PRD-Kriterien I1 bis I18 sind am Durchstich nicht einzeln nachgewiesen (Sampling bei nicht gesampeltem
  Parent, Exportverluste, Streaming).
- Planung, Gedächtnis, Retrieval und Evaluationen: Die gelesenen Pakete melden nichts (oben). Wer hier einen
  Span besitzen soll, ist nicht entschieden.
- Veröffentlichung des Pakets auf nuget.org: `Nami.Instrumentation` wird lokal gepackt und von Beispiel und Tests
  direkt konsumiert, ist aber noch nicht auf nuget.org veröffentlicht (kein Release-Workflow; `NAMI004` prüft die
  ABI-Verträglichkeit zur Bauzeit, nicht für vorab mit einer älteren ABI kompilierte Bibliotheken zur Laufzeit).
- Was der Build kostet, ist an einer erzeugten Anwendung gemessen (1500 Dateien, 15 000 Methoden, 2026-12-16): der
  Generator 0,8 s, der Analyzer 1,5 bis 2,4 s Rechenzeit. Solange der Generator auch die Meldungen schrieb und dafür
  jeden Aufruf befragte, waren es 15 s. An einer echten großen Anwendung ist es nicht gemessen.
- Logs, die nami nicht erreicht und der Build nicht nennt: ein Host oder Container, den eine Bibliothek baut
  (Interceptors sehen nur den Quelltext der Anwendung), ein anderer DI-Container als der von Microsoft.Extensions.DependencyInjection, und eine Anwendung, die ihre
  `ILoggerFactory` ganz ersetzt (etwa Serilogs `UseSerilog`), dazu `dynamic`, Reflection und Aufrufe, die ein anderer
  Generator schreibt. Nativ belegt sind `LoggerFactory.Create`, `HostApplicationBuilder.Build`, `HostBuilder.Build` und
  `IHostBuilder.Build`; `WebApplication`, die Abkürzungen, `BuildServiceProvider` und der Besitzer-Fall nur unter dem
  JIT, der Besitzer aus einem anderen Projekt nur nachgestellt (ein Build mit `NamiExport=true`). Spuren und
  Metriken eines solchen anderen Projekts bleiben doppelt (oben, „Richtet ein anderes Projekt der Lösung OpenTelemetry
  ein").
- Standard-Metrikintervall 60 s: `OTEL_METRIC_EXPORT_INTERVAL` steht in `OpenTelemetry` `1.22.0` standardmäßig auf
  60 s; kurzlebige Läufe (< 60 s) wirken ohne niedrigere Einstellung bis zum Prozessende `silent` (2026-12-16).
- Interne Meter bei `AddMeter("*")`: Seit 2026-12-17 verwirft nami jeden Meter `Private.InternalDiagnostics.*` (.NET
  `11.0.1`; `...System.Net.Quic.MsQuic` mit 32 Metriken, gemessen an Paperless am 2026-12-16); nativ geprüft in
  `Application_SendsWhatItReported_HoweverItEnds_UnderNativeAot`. `otel.sdk.experimental` (`OpenTelemetry` `1.22.0`)
  bleibt: seine Prozessor-Zähler tragen `error.type=queue_full`, wenn Spans oder Logs vor dem Export verworfen werden.
  Andere laute Meter einer Bibliothek bleiben im Export.
- Ungeprüft im Praxislauf: Hangfire, Gemini-GenAI-Worker, interaktiver Blazor-Server-SignalR-Circuit,
  NativeAOT-Publish der Paperless-Apps, Windows, andere Ziel-Frameworks als `net11.0` sowie OTLP/gRPC mit Paperless.
  (Der 7-Service-Paperless-Stack mit PostgreSQL 19, RabbitMQ 4.4.2, MinIO, Elasticsearch 9.6.0, echtem PDF-OCR und
  `ApiKey`-Auth wurde am 2026-12-18 auf Railway geprüft; für transitive `ProjectReference`-Ketten über eine Bibliothek
  belegt `InstrumentationTransitiveTests` seit 2026-12-25 `PrivateAssets="none"` unter JIT und NativeAOT sowie
  Standard-`PrivateAssets` samt `NamiExport=false`-Opt-out, Entfernen des Analyzers aus `@(Analyzer)`,
  `PrivateAssets="all"` und den Zwischenbibliothek-Fall unter JIT.)
