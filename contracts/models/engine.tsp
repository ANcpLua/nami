import "../common/types.tsp";

namespace Nami.Api.Contracts.Engine;

@doc("One complete private response. A tool refusal is an explicit error value, never a lost reply.")
model EngineResponse {
  id: string;
  revision: string;
  result: unknown;
  @encodedName("application/json", "is_error") isError: boolean;
}

@doc("Fixed bounds for the private protocol, shared by both implementations.")
model EngineLimits {
  @encodedName("application/json", "max_frame_bytes")
  maxFrameBytes: int32 = 1048576;

  @encodedName("application/json", "max_pending") maxPending: int32 = 32;
  workers: int32 = 4;
}

// A property list spread into each command, not a type of its own: as an alias of a model
// expression it has no name, so no emitter generates a class, an interface or a schema for it.
alias EngineEnvelope = {
  id: string;
  revision: string;
};
model EngineCall {
  ...EngineEnvelope;
  method: "call";
  name: string;
  input: unknown;
  credential: string | null;
  traceparent: string | null;
  tracestate: string | null;

  /**
   * SHA-256 in hex of the read key of a hosted project, for a caller who signed in or whose key the host looked up.
   * Only the host can say it: a caller's own words travel in credential.
   */
  @encodedName("application/json", "signed_in") signedIn?: string;
}
model EngineHealth {
  ...EngineEnvelope;
  method: "health";
}
model EngineCancel {
  ...EngineEnvelope;
  method: "cancel";
}

/** Creates a hosted project. The host makes both keys and sends their SHA-256 only. */
model EngineCreateProject {
  ...EngineEnvelope;
  method: "create_project";
  @encodedName("application/json", "read_key_hash") readKeyHash: string;
  @encodedName("application/json", "ingest_key_hash") ingestKeyHash: string;

  /** Whether it is the sample project, which everybody who tries this copy shares (HostedRules.Call). */
  sample: boolean;
}

/** Names the hosted project a key opens, and what stands in the way of an export to it. */
model EngineFindProject {
  ...EngineEnvelope;
  method: "find_project";
  @encodedName("application/json", "key_hash") keyHash: string;
}

/** Deletes a hosted project with everything in it. */
model EngineDeleteProject {
  ...EngineEnvelope;
  method: "delete_project";
  @encodedName("application/json", "read_key_hash") readKeyHash: string;
}

@doc("A hosted project as its keys open it.")
model EngineProject {
  @encodedName("application/json", "project_id") projectId: string;
  role: "read" | "ingest";

  @doc("Why nami takes no export of this project now, or null.")
  refusal: string | null;

  @doc("Seconds after which the refused export may be sent again; null when sending it again does not help.")
  @encodedName("application/json", "retry_after")
  retryAfter: int32 | null;
}
@discriminated(#{ envelope: "none", discriminatorPropertyName: "method" })
union EngineCommand {
  call: EngineCall,
  health: EngineHealth,
  cancel: EngineCancel,
  create_project: EngineCreateProject,
  find_project: EngineFindProject,
  delete_project: EngineDeleteProject,
}
