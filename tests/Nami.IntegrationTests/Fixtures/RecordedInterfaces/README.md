# Recorded interfaces

What an ordinary business application sends over OTLP while some of its interfaces fail. `InterfacesStatusTests` reads it back through
`interfaces_status` ([the rules](../../../../docs/specs/agent-tools.md#which-interface-is-broken)). None of the programs knows nami, and the names
are made up.

| Program | What it is | Sent by |
| --- | --- | --- |
| `orders-api` | `office.cs api`: a REST API with controllers and raw SQL, which calls an ERP and a payment provider | .NET 10.0.15, OpenTelemetry 1.22.0, Npgsql 10.0.4 |
| `backoffice-web` | `office.cs web`: Blazor pages that call the API | the same |
| `import-worker` | `office.cs import`: a job of Quartz and a loop with a span of its own | the same, Quartz 4.10.2 |
| `field-app` | `sync.main.kts`: a phone that synchronizes | Kotlin 2.5.0, OkHttp 5.5.1, OpenTelemetry SDK 1.68.0, instrumentation 2.34.0-alpha |

`partners.py` stands for the database, where one table is locked, and for the ERP, which answers 500. Nobody listens at the payment provider.
Recorded 2026-12-30 00:55 UTC. `office.json` holds the traces, and of the logs the records at WARN and above, each as one OTLP/JSON request.
Changed after recording, by `record.py`: the ports, which were free ones of that moment, and the stack traces, cut after three lines.

Four things in here that nobody has to look up again:

- The span of a client has the method for a name, `POST`, whoever is called. Npgsql calls every statement `postgresql`.
- When the phone gives up, the API writes status 499 and no error. OkHttp reports its own timeout as `java.net.SocketException`.
- The payment that was not taken and the stock list that was not there are in log records only: the spans of the request and of the job have no error. The call to the payment provider
  inside that request does.
- Quartz 4 reports on its own source `Quartz` (`OpenTelemetry.Instrumentation.Quartz` 1.22.0-beta.1 hears nothing of it), and every job's span is
  `Quartz.Job.Execute`.

## Recording again

Copy the folder out of the repository, whose build settings would apply to `office.cs`. It needs the .NET 10 SDK, Kotlin, uv and `python3`:

```bash
dotnet build office.cs -c Release -o out
uv run --no-project --with opentelemetry-proto record.py
```
