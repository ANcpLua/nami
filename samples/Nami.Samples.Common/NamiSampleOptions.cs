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
    public const string OtlpApiKeyHeader = "x-otlp-api-key";
    public const string ProjectHeader = "x-nami-project";
    public const string AnthropicSdkSource = "com.anthropic.sdk.csharp*";
    public const string DefaultModel = "claude-sonnet-5-5";
    public const long DefaultMaxAttributeBytes = 256 * 1024;

    public static NamiSampleOptions FromEnvironment(string defaultResourceProjectId)
    {
        var otlpEndpoint = Environment.GetEnvironmentVariable("NAMI_OTLP_ENDPOINT");
        var otlpBaseUri = new Uri(string.IsNullOrWhiteSpace(otlpEndpoint) ? "http://127.0.0.1:4318" : otlpEndpoint);
        var otlpApiKey = NormalizeOptional(Environment.GetEnvironmentVariable("NAMI_OTLP_API_KEY"));

        var mcpEndpointText = NormalizeOptional(Environment.GetEnvironmentVariable("NAMI_MCP_ENDPOINT"));
        var mcpEndpoint = mcpEndpointText is null ? null : new Uri(mcpEndpointText);

        // Do not fall back to NAMI_OTLP_API_KEY: an ingest-only key returns 403 Forbidden on /mcp.
        var mcpApiKey = NormalizeOptional(Environment.GetEnvironmentVariable("NAMI_MCP_API_KEY"));

        // Only send x-nami-project as an HTTP header when explicitly configured; otherwise CollectorApiKeyMiddleware
        // returns 400 if a hardcoded fallback disagrees with the API key's bound project.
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
