# `rpc` semantic conventions

Generated from Nami's pinned Weaver registry. Do not edit.

## Attributes

| Key | Type | Stability | Deprecated | Brief | Examples | Annotations |
| --- | --- | --- | --- | --- | --- | --- |
| `rpc.connect_rpc.error_code` | `enum` | development | Replaced by `rpc.status_code`. | Deprecated, use `rpc.status_code` attribute instead. |  | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.connect_rpc.request.metadata` | `template[string[]]` | development | Replaced by `rpc.request.header`. | Deprecated, use `rpc.request.header` instead. | `["1.2.3.4","1.2.3.5"]` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.connect_rpc.response.metadata` | `template[string[]]` | development | Split to `rpc.response.header` for metadata sent before the response payload and `rpc.response.trailer` for metadata sent after it. | Deprecated, use `rpc.response.header` and `rpc.response.trailer`. | `["attribute_value"]` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.grpc.request.metadata` | `template[string[]]` | development | Replaced by `rpc.request.header`. | Deprecated, use `rpc.request.header` instead. | `["1.2.3.4","1.2.3.5"]` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.grpc.response.metadata` | `template[string[]]` | development | Split to `rpc.response.header` for metadata sent before the response payload and `rpc.response.trailer` for metadata sent after it. | Deprecated, use `rpc.response.header` and `rpc.response.trailer`. | `["attribute_value"]` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.grpc.status_code` | `enum` | development | Use string representation of the gRPC status code on the `rpc.status_code` attribute. | Deprecated, use string representation on the `rpc.status_code` attribute instead. |  | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.jsonrpc.error_code` | `int` | development | Use string representation of the error code on the `rpc.status_code` attribute. | Deprecated, use string representation on the `rpc.status_code` attribute instead. | `-32700`, `100` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.jsonrpc.error_message` | `string` | development | Use the span status description when reporting JSON-RPC spans. | Deprecated, use the span status description when reporting JSON-RPC spans. | `"Parse error"`, `"User already exists"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.jsonrpc.request_id` | `string` | development | Replaced by `jsonrpc.request.id`. | Deprecated, use `jsonrpc.request.id` instead. | `"10"`, `"request-7"`, `""` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.jsonrpc.version` | `string` | development | Replaced by `jsonrpc.protocol.version`. | Deprecated, use `jsonrpc.protocol.version` instead. | `"2.0"`, `"1.0"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.message.compressed_size` | `int` | development | Deprecated, no replacement at this time. | Compressed size of the message in bytes. |  | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.message.id` | `int` | development | Deprecated, no replacement at this time. | MUST be calculated as two different counters starting from `1` one for sent messages and one for received message. |  | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.message.type` | `enum` | development | Deprecated, no replacement at this time. | Whether this is a received or sent message. |  | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.message.uncompressed_size` | `int` | development | Deprecated, no replacement at this time. | Uncompressed size of the message in bytes. |  | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.method` | `string` | stable |  | The fully-qualified logical name of the method from the RPC interface perspective. | `"com.example.ExampleService/exampleMethod"`, `"EchoService/Echo"`, `"_OTHER"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.method_original` | `string` | stable |  | The original name of the method used by the client. | `"com.myservice.EchoService/catchAll"`, `"com.myservice.EchoService/unknownMethod"`, `"InvalidMethod"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.request.header` | `template[string[]]` | release_candidate |  | RPC request headers or metadata, `<key>` being the normalized header name (lowercase), the value being the header values. | `["1.2.3.4","1.2.3.5"]` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.request.metadata` | `template[string[]]` | development | Replaced by `rpc.request.header`. | Deprecated, use `rpc.request.header` instead. | `["1.2.3.4","1.2.3.5"]` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.response.header` | `template[string[]]` | release_candidate |  | RPC response headers or metadata sent before the response payload, `<key>` being the normalized header name (lowercase), the value being the header values. | `["attribute_value"]` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.response.metadata` | `template[string[]]` | development | Split to `rpc.response.header` for metadata sent before the response payload and `rpc.response.trailer` for metadata sent after it. | Deprecated, use `rpc.response.header` and `rpc.response.trailer`. | `["attribute_value"]` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.response.status_code` | `string` | release_candidate | Replaced by `rpc.status_code`. | Deprecated, use `rpc.status_code` instead. | `"OK"`, `"DEADLINE_EXCEEDED"`, `"-32602"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.response.trailer` | `template[string[]]` | release_candidate |  | RPC response trailers or metadata sent after the response payload, `<key>` being the normalized trailer name (lowercase), the value being the trailer values. | `["attribute_value"]` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.service` | `string` | development | Value should be included in `rpc.method` which is expected to be a fully-qualified name. | Deprecated, use fully-qualified `rpc.method` instead. | `"myservice.EchoService"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.status_code` | `string` | stable |  | Status code of the RPC returned by the RPC server or generated by the client | `"OK"`, `"DEADLINE_EXCEEDED"`, `"-32602"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.system` | `enum` | development | Replaced by `rpc.system.name`. | Deprecated, use `rpc.system.name` attribute instead. |  | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rpc.system.name` | `enum` | stable |  | The Remote Procedure Call (RPC) system. |  | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |

### `rpc.connect_rpc.error_code` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `aborted` | development |  | `aborted`. |
| `already_exists` | development |  | `already_exists`. |
| `cancelled` | development |  | `cancelled`. |
| `data_loss` | development |  | `data_loss`. |
| `deadline_exceeded` | development |  | `deadline_exceeded`. |
| `failed_precondition` | development |  | `failed_precondition`. |
| `internal` | development |  | `internal`. |
| `invalid_argument` | development |  | `invalid_argument`. |
| `not_found` | development |  | `not_found`. |
| `out_of_range` | development |  | `out_of_range`. |
| `permission_denied` | development |  | `permission_denied`. |
| `resource_exhausted` | development |  | `resource_exhausted`. |
| `unauthenticated` | development |  | `unauthenticated`. |
| `unavailable` | development |  | `unavailable`. |
| `unimplemented` | development |  | `unimplemented`. |
| `unknown` | development |  | `unknown`. |

### `rpc.grpc.status_code` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `10` | development |  | ABORTED |
| `6` | development |  | ALREADY_EXISTS |
| `1` | development |  | CANCELLED |
| `15` | development |  | DATA_LOSS |
| `4` | development |  | DEADLINE_EXCEEDED |
| `9` | development |  | FAILED_PRECONDITION |
| `13` | development |  | INTERNAL |
| `3` | development |  | INVALID_ARGUMENT |
| `5` | development |  | NOT_FOUND |
| `0` | development |  | OK |
| `11` | development |  | OUT_OF_RANGE |
| `7` | development |  | PERMISSION_DENIED |
| `8` | development |  | RESOURCE_EXHAUSTED |
| `16` | development |  | UNAUTHENTICATED |
| `14` | development |  | UNAVAILABLE |
| `12` | development |  | UNIMPLEMENTED |
| `2` | development |  | UNKNOWN |

### `rpc.message.type` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `RECEIVED` | development |  | `RECEIVED`. |
| `SENT` | development |  | `SENT`. |

### `rpc.system` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `apache_dubbo` | development |  | Apache Dubbo |
| `connect_rpc` | development |  | Connect RPC |
| `dotnet_wcf` | development |  | .NET WCF |
| `grpc` | development |  | gRPC |
| `java_rmi` | development |  | Java RMI |
| `jsonrpc` | development |  | JSON-RPC |
| `onc_rpc` | development |  | [ONC RPC (Sun RPC)](https://datatracker.ietf.org/doc/html/rfc5531) |

### `rpc.system.name` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `connectrpc` | development |  | [Connect RPC](https://connectrpc.com/) |
| `dubbo` | stable |  | [Apache Dubbo](https://dubbo.apache.org/) |
| `grpc` | stable |  | [gRPC](https://grpc.io/) |
| `jsonrpc` | development |  | [JSON-RPC](https://www.jsonrpc.org/) |

## Metrics

| Name | Instrument | Unit | Stability | Deprecated | Brief |
| --- | --- | --- | --- | --- | --- |
| `rpc.client.call.duration` | histogram | `s` | stable |  | Measures the duration of an outgoing Remote Procedure Call (RPC). |
| `rpc.client.duration` | histogram | `ms` | development | Replaced by `rpc.client.call.duration` with unit `s`. | Deprecated, use `rpc.client.call.duration` instead. Note: the unit also changed from `ms` to `s`. |
| `rpc.client.request.size` | histogram | `By` | development | Removed, no replacement at this time. | Measures the size of RPC request messages (uncompressed). |
| `rpc.client.requests_per_rpc` | histogram | `{count}` | development | Removed, no replacement at this time. | Measures the number of messages received per RPC. |
| `rpc.client.response.size` | histogram | `By` | development | Removed, no replacement at this time. | Measures the size of RPC response messages (uncompressed). |
| `rpc.client.responses_per_rpc` | histogram | `{count}` | development | Removed, no replacement at this time. | Measures the number of messages sent per RPC. |
| `rpc.server.call.duration` | histogram | `s` | stable |  | Measures the duration of an incoming Remote Procedure Call (RPC). |
| `rpc.server.duration` | histogram | `ms` | development | Replaced by `rpc.server.call.duration` with unit `s`. | Deprecated, use `rpc.server.call.duration` instead. Note: the unit also changed from `ms` to `s`. |
| `rpc.server.request.size` | histogram | `By` | development | Removed, no replacement at this time. | Measures the size of RPC request messages (uncompressed). |
| `rpc.server.requests_per_rpc` | histogram | `{count}` | development | Removed, no replacement at this time. | Measures the number of messages received per RPC. |
| `rpc.server.response.size` | histogram | `By` | development | Removed, no replacement at this time. | Measures the size of RPC response messages (uncompressed). |
| `rpc.server.responses_per_rpc` | histogram | `{count}` | development | Removed, no replacement at this time. | Measures the number of messages sent per RPC. |

## Events

| Name | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `rpc.client.call.exception` | development |  | This event represents an exception that occurred during an outgoing RPC call, such as network failures, timeouts, serialization errors, or other errors that prevent the call from completing successfully. |
| `rpc.message` | development | Deprecated, no replacement at this time. | Describes a message sent or received within the context of an RPC call. |
| `rpc.server.call.exception` | development |  | This event represents an exception that occurred during incoming RPC call processing, such as application errors, internal failures, or other exceptions that prevent the server from successfully handling the call. |

## Spans

| Type | Kind | Stability | Deprecated | Brief |
| --- | --- | --- | --- | --- |
| `rpc.client.call` | client | stable |  | This span represents an outgoing Remote Procedure Call (RPC). |
| `rpc.server.call` | server | stable |  | This span represents an incoming Remote Procedure Call (RPC). |
