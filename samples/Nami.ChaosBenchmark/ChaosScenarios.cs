using System.Diagnostics;
using Nami.SemanticConventions;

namespace Nami.ChaosBenchmark;

internal sealed record ChaosScenario(
    string Id,
    string Description,
    string ExpectedRootCauseKeyword,
    Func<ActivitySource, CancellationToken, Task> InjectAsync);

internal static class ChaosScenarios
{
    public static IReadOnlyList<ChaosScenario> All { get; } =
    [
        new(
            Id: "n-plus-one-queries",
            Description: "Order listing endpoint issues 1 parent query + 25 sequential per-item DB spans.",
            ExpectedRootCauseKeyword: "N+1",
            InjectAsync: InjectNPlusOneAsync),
        new(
            Id: "hanging-lock",
            Description: "Checkout handler blocks on a contended lock for 1800ms before timing out.",
            ExpectedRootCauseKeyword: "lock",
            InjectAsync: InjectHangingLockAsync),
        new(
            Id: "tool-loop",
            Description: "Agent repeatedly invokes the same failing tool 6 times without backoff.",
            ExpectedRootCauseKeyword: "loop",
            InjectAsync: InjectToolLoopAsync),
        new(
            Id: "pii-leak",
            Description: "Payment span emits an unredacted email/token attribute to test nami scrubbing.",
            ExpectedRootCauseKeyword: "PII",
            InjectAsync: InjectPiiLeakAsync),
    ];

    private static async Task InjectNPlusOneAsync(ActivitySource source, CancellationToken ct)
    {
        using var root = source.StartActivity("GET /api/orders", ActivityKind.Server);
        root?.SetTag("chaos.scenario", "n-plus-one-queries");

        using (var listSpan = source.StartActivity("db.query SELECT * FROM orders", ActivityKind.Client))
        {
            listSpan?.SetTag(DbAttributes.SystemName, "duckdb");
            await Task.Delay(15, ct);
        }

        for (var i = 1; i <= 25; i++)
        {
            using var itemSpan = source.StartActivity("db.query SELECT * FROM order_items WHERE order_id = ?", ActivityKind.Client);
            itemSpan?.SetTag(DbAttributes.SystemName, "duckdb");
            itemSpan?.SetTag("chaos.n_plus_one.iteration", i);
            await Task.Delay(5, ct);
        }
    }

    private static async Task InjectHangingLockAsync(ActivitySource source, CancellationToken ct)
    {
        using var root = source.StartActivity("POST /api/checkout", ActivityKind.Server);
        root?.SetTag("chaos.scenario", "hanging-lock");

        using var lockSpan = source.StartActivity("inventory.acquire_lock", ActivityKind.Internal);
        lockSpan?.SetTag("lock.resource", "sku:42");
        await Task.Delay(250, ct);
        lockSpan?.SetStatus(ActivityStatusCode.Error, "TimeoutException: lock contention on sku:42");
        lockSpan?.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection
        {
            [ExceptionAttributes.Type] = typeof(TimeoutException).FullName,
            [ExceptionAttributes.Message] = "Contended lock held by background reconciliation worker",
        }));
    }

    private static async Task InjectToolLoopAsync(ActivitySource source, CancellationToken ct)
    {
        using var root = source.StartActivity("agent.run", ActivityKind.Internal);
        root?.SetTag("chaos.scenario", "tool-loop");
        root?.SetTag(GenAiAttributes.OperationName, "invoke_agent");

        for (var attempt = 1; attempt <= 6; attempt++)
        {
            using var toolSpan = source.StartActivity("execute_tool search_docs", ActivityKind.Internal);
            toolSpan?.SetTag(GenAiAttributes.ToolName, "search_docs");
            toolSpan?.SetTag("chaos.loop.attempt", attempt);
            toolSpan?.SetStatus(ActivityStatusCode.Error, "empty result");
            await Task.Delay(10, ct);
        }
    }

    private static Task InjectPiiLeakAsync(ActivitySource source, CancellationToken ct)
    {
        using var root = source.StartActivity("POST /api/billing/invoice", ActivityKind.Server);
        root?.SetTag("chaos.scenario", "pii-leak");
        root?.SetTag(UserAttributes.Email, "customer@example.invalid");
        root?.SetTag($"{HttpAttributes.RequestHeader}.authorization", "Bearer sk-ant-fake-chaos-sentinel-0000");
        return Task.CompletedTask;
    }
}
