namespace Nami.Samples.Common;

internal sealed record NamiSampleOptions(
    Uri OtlpBaseUri,
    string? OtlpApiKey,
    Uri? McpEndpoint,
    string? McpApiKey,
    string? ExplicitProjectId,
    string ResourceProjectId,
    string Model)
{
    internal const string OtlpApiKeyHeader = "x-otlp-api-key";
    internal const string ProjectHeader = "x-nami-project";
    internal const string AnthropicSdkSource = "com.anthropic.sdk.csharp*";
    internal const string AgentFrameworkSource = "Experimental.Microsoft.Agents.AI";

    // Matches nami's 256 KiB per-attribute value bound (IngestLimits.DefaultMaxValueUtf8Bytes) as a per-span
    // Anthropic content cap so no single gen_ai.input.messages attribute exceeds nami's cap.
    internal const long DefaultMaxSpanContentBytes = 256 * 1024;

    private const string DefaultModel = "claude-sonnet-5-5";

    public static NamiSampleOptions FromEnvironment(string defaultResourceProjectId)
    {
        var otlpEndpoint = NormalizeOptional(Environment.GetEnvironmentVariable("NAMI_OTLP_ENDPOINT"))
                           ?? "http://127.0.0.1:4318";
        var otlpBaseUri = new Uri(otlpEndpoint);
        var otlpApiKey = NormalizeOptional(Environment.GetEnvironmentVariable("NAMI_OTLP_API_KEY"));

        var mcpEndpointText = NormalizeOptional(Environment.GetEnvironmentVariable("NAMI_MCP_ENDPOINT"));
        var mcpEndpoint = mcpEndpointText is null ? null : new Uri(mcpEndpointText);

        // Do not fall back to NAMI_OTLP_API_KEY: an ingest-only key returns 403 Forbidden on /mcp.
        var mcpApiKey = NormalizeOptional(Environment.GetEnvironmentVariable("NAMI_MCP_API_KEY"));

        // Only send x-nami-project (HTTP header) and nami.project_id (OTel resource) when explicitly configured;
        // otherwise CollectorApiKeyMiddleware / ProjectScope.ForIngest reject a hardcoded fallback that disagrees
        // with the API key's bound project.
        var explicitProjectId = NormalizeOptional(Environment.GetEnvironmentVariable("NAMI_PROJECT_ID"));
        var resourceProjectId = explicitProjectId ?? defaultResourceProjectId;

        var model = NormalizeOptional(Environment.GetEnvironmentVariable("ANTHROPIC_MODEL")) ?? DefaultModel;

        return new NamiSampleOptions(
            otlpBaseUri,
            otlpApiKey,
            mcpEndpoint,
            mcpApiKey,
            explicitProjectId,
            resourceProjectId,
            model);
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
