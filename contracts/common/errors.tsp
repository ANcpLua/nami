// Tool refusals are values; Nami exposes no REST write API.
namespace Nami.Api.Contracts.Common;

@doc("A typed tool refusal. The field and allowed values make invalid arguments repairable.")
model ToolError {
  @doc("As in a result: only about the sample project of a hosted nami.")
  sample?: string;

  code: string;
  message: string;

  @doc("Whether the same call may succeed when it is made again right away. A refusal that lasts says in message for how long.")
  retryable: boolean;

  field?: string;
  allowed?: string[];
  hint?: string;
  @encodedName("application/json", "resource_type") resourceType?: string;
  @encodedName("application/json", "resource_id") resourceId?: string;
}
