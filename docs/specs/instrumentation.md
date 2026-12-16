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

## Belegt (NativeAOT-Publish, macOS arm64, .NET 11.0.101, ohne IL-Warnung, 2026-12-16)

| Bibliothek | Ohne Zutun | Nach dem Einschalten |
| --- | --- | --- |
| ModelContextProtocol 2.4.1, Quelle `Experimental.ModelContextProtocol` | `tools/call <name>` auf Client- und Serverseite, der Server als Kind des Clients, mit `mcp.method.name`, `gen_ai.tool.name`, `gen_ai.operation.name=execute_tool` | nicht nötig |
| Microsoft.Extensions.AI 11.1.0, Quelle `Experimental.Microsoft.Extensions.AI` | kein Span | `.UseOpenTelemetry()`: `chat <modell>`, `execute_tool <name>`, Token-Zahlen |

Microsoft.Extensions.AI 11.1.0 meldet dabei drei Metriken, die GenAI am Stand c88deb28 (2026-12-15)
nicht mehr definiert: `gen_ai.client.token.usage`, `gen_ai.client.operation.time_to_first_chunk` und
`gen_ai.client.operation.time_per_output_chunk`. Auch vorhandene Telemetrie braucht also
`conventions_check`.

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
