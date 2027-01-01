using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;

namespace Nami.IntegrationTests;

/// <summary>
///     The call a trace made over and over, found a second time for <see cref="ToolOracle" />: in loops over the stored rows, with
///     <see cref="CallOracle" /> for what a call asked for.
/// </summary>
internal static class RepeatedCallOracle
{
    internal static RepeatedCall? Of(IEnumerable<SpanStorageRow> spans)
    {
        RepeatedCall? most = null;
        var mostCovered = 0UL;
        SpanStorageRow[] calls = [.. spans.Where(static span => span.Kind is 3 or 4)];
        foreach (var alike in calls.Where(span => CallOracle.TargetOf(span) is not { } target || !calls.Any(other => other.SpanId == span.ParentSpanId && CallOracle.TargetOf(other) == target))
                     .GroupBy(static span => (Service: span.ServiceName ?? "unknown", span.Name, Server: ServerOf(span), Target: CallOracle.TargetOf(span)))
                     .Where(static alike => alike.Count() >= 10)
                     .OrderBy(static alike => alike.Key.Service, StringComparer.Ordinal).ThenBy(static alike => alike.Key.Name, StringComparer.Ordinal)
                     .ThenBy(static alike => alike.Key.Server, StringComparer.Ordinal).ThenBy(static alike => alike.Key.Target, StringComparer.Ordinal))
        {
            var (covered, until) = (0UL, 0UL);
            foreach (var span in alike.OrderBy(static span => span.StartTimeUnixNano))
            {
                var from = Math.Max(span.StartTimeUnixNano, until);
                if (span.EndTimeUnixNano > from) covered += span.EndTimeUnixNano - from;
                until = Math.Max(until, span.EndTimeUnixNano);
            }

            if (most is not null && (covered, alike.Count()).CompareTo((mostCovered, (int)most.Count)) <= 0) continue;
            mostCovered = covered;
            most = new RepeatedCall
            {
                Service = alike.Key.Service, Operation = alike.Key.Name, Server = alike.Key.Server,
                Target = alike.Key.Target is { Length: > 512 } text ? text[..512] : alike.Key.Target, Count = alike.Count(),
                Failed = alike.Count(static span => span.StatusCode == 2) is > 0 and var failed ? failed : null, CoveredMs = covered / 1_000_000d
            };
        }

        return most;
    }

    private static string? ServerOf(SpanStorageRow span) => (CallOracle.Sent(span, "server.address", "net.peer.name"), CallOracle.Sent(span, "server.port", "net.peer.port")) switch
    {
        (null, null) => null,
        (var address, null) => address,
        var (address, port) => address + ":" + port
    };
}
