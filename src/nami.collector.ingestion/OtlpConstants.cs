namespace Nami.Collector.Ingestion;

internal static class OtlpConstants
{
    public const string ApiKeyHeaderName = "x-otlp-api-key";

    private static readonly string[] s_paths = ["/v1/traces", "/v1/logs", "/v1/metrics"];

    private static readonly string[] s_grpcPaths =
    [
        "/opentelemetry.proto.collector.trace.v1.TraceService/Export",
        "/opentelemetry.proto.collector.logs.v1.LogsService/Export",
        "/opentelemetry.proto.collector.metrics.v1.MetricsService/Export"
    ];

    public static bool IsOtlpPath(string path)
    {
        foreach (var candidate in s_paths)
        {
            if (IsExactPathOrTrailingSlash(path, candidate)) return true;
        }

        return false;
    }

    public static bool IsGrpcOtlpPath(string path)
    {
        foreach (var candidate in s_grpcPaths)
        {
            if (path.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static bool IsExactPathOrTrailingSlash(string path, string candidate) =>
        path.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
        (path.Length == candidate.Length + 1 &&
         path[^1] is '/' &&
         path.AsSpan(0, candidate.Length).Equals(candidate, StringComparison.OrdinalIgnoreCase));
}
