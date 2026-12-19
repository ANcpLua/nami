# `rabbitmq` semantic conventions

Generated from Nami's pinned Weaver registry. Do not edit.

## Attributes

| Key | Type | Stability | Deprecated | Brief | Examples | Annotations |
| --- | --- | --- | --- | --- | --- | --- |
| `rabbitmq.cluster.name` | `string` | development |  | The RabbitMQ cluster name, obtained from the broker metadata exposed through the RabbitMQ client API. | `"my-rabbitmq-cluster"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rabbitmq.destination.routing_key` | `string` | development |  | RabbitMQ message routing key. | `"myKey"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rabbitmq.message.delivery_tag` | `int` | development |  | RabbitMQ message delivery tag | `123` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `rabbitmq.vhost.name` | `string` | development |  | The name of the RabbitMQ virtual host that the messaging operation is scoped to. | `"/"`, `"my-vhost"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |

## Metrics

| Name | Instrument | Unit | Stability | Deprecated | Brief |
| --- | --- | --- | --- | --- | --- |
