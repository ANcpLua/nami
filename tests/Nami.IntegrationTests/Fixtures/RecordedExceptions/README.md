# Recorded exceptions

What two programs sent over OTLP while they recorded exceptions in every way a program does. `RecordedExceptionsTests` reads
it back through nami's tools and holds what counts as an error ([the rule](../../../../docs/specs/agent-tools.md#what-counts-as-an-error)).

| File | Program | Sent by | Recorded |
| --- | --- | --- | --- |
| `dotnet.json` | `shop.cs`, an ASP.NET Core service with the setup of .NET's service defaults and `RecordException` on | OpenTelemetry 1.22.0, instrumentation for ASP.NET Core 1.21.0, .NET 11.0.1 | 2026-12-22 23:58 UTC |
| `python.json` | `shop.py` with `warehouse.py`, a job with standard `logging` and spans | opentelemetry-sdk 1.46.2, opentelemetry-instrumentation-logging 0.67b2, Python 3.13 | 2026-12-22 23:57 UTC |

Each file holds what went to `/v1/traces` and to `/v1/logs`, each as one OTLP/JSON request (`traces` and `logs`), with trace and
span IDs in hex. Changed after recording: the paths in the stack traces (`/src`, `/site-packages`) and the layout. Metrics are left out.

## What each span holds

| Span | On the span | In the logs | Errors |
| --- | --- | --- | --- |
| `caught` (.NET: one request an order) | nothing, status unset | one exception for each of two orders | 2 |
| `unhandled` | exception event, status error | the same exception once | 1 |
| `rethrown` | exception event, status error | the same exception by two loggers | 1 |
| `parcels` | nothing | three exceptions with the same class and message, by one logger | 3 |
| `lines` | nothing | a line at ERROR without an exception, an exception at WARN, one at DEBUG | 1, the warning |
| none (Python only) | | one exception | 1 |

Three things in here that nobody has to look up again:

- Both SDKs name the class without its namespace in the log and with it on the span: `StockMissingException` and
  `Shop.StockMissingException`, `StockMissing` and `warehouse.StockMissing`.
- The .NET record that the shop writes before it throws the exception on has a stack trace up to the web server, the same text
  as the web server's own record and the span's event. In Python the three differ.
- Kestrel's record has the event name `ApplicationError`. The others have none.

## Recording again

Copy the folder out of the repository, whose build settings would apply to `shop.cs`. Start `eng/capture/sink.py` with `SINK_PORT`
and `SINK_OUT`, and run each program with `OTEL_EXPORTER_OTLP_ENDPOINT` at the sink, `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf` and
`OTEL_SERVICE_NAME` (`shop-api`, `shop-job`):

```bash
dotnet run shop.cs    # then POST /caught/11, /caught/12, /unhandled/21, /rethrown/31, /parcels, /lines, and stop it with Ctrl+C
uv run shop.py
```

The sink stores protobuf; `google.protobuf.json_format` turns it into JSON with the IDs in base64, which the files here have in hex.
