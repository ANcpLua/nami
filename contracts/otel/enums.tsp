// =============================================================================
// OpenTelemetry JSON projection enumerations
// =============================================================================
// Closed numeric enums from the OpenTelemetry protocol data model. Semantic-convention vocabulary is owned by Nami.SemanticConventions.
// =============================================================================

namespace Nami.Api.Contracts.OTel.Enums;

// =============================================================================
// Span Enumerations
// =============================================================================

@doc("Span kind describing the relationship between spans")
enum SpanKind {
  @doc("Default. Internal operation within the application")
  unspecified: 0,

  @doc("Internal operation within the application")
  internal: 1,

  @doc("Server-side operation handling a request")
  server: 2,

  @doc("Client-side operation making a request")
  client: 3,

  @doc("Producer creating a message for async processing")
  producer: 4,

  @doc("Consumer processing a message")
  consumer: 5,
}

@doc("Span status code")
enum SpanStatusCode {
  @doc("Status not set")
  unset: 0,

  @doc("Operation completed successfully")
  ok: 1,

  @doc("Operation failed with an error")
  error: 2,
}
