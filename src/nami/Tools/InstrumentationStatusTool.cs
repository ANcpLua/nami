using Nami.Api.Contracts;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;

namespace Nami.Tools;

/// <summary>
///     Builds the <c>instrumentation_status</c> answer for one service: per-signal activity, observed telemetry SDKs,
///     deterministically ordered instrumentation scopes, and Goal-2 machine-readable <c>coverage_limits</c>.
/// </summary>
internal static class InstrumentationStatusTool
{
    private const string BuildDiagnosticsUnavailableMessage =
        "For .NET applications using Nami.Instrumentation, compile-time diagnostics NAMI001-NAMI003 exist in MSBuild output and are not carried over OTLP; run dotnet build in the application repository to inspect them.";

    private static readonly string[] s_allSignals = ["traces", "metrics", "logs"];

    internal static ToolRows RunFromQuery(InstrumentationStatusQueryResult query, ToolWindow window)
    {
        var queriedSignals = query.Signal is { } single ? [single] : s_allSignals;
        var hasRecordFilter = window.Attributes is { Count: > 0 };

        ulong LastSeenFor(string signal)
        {
            ulong max = 0;
            if (query.FilteredSignals is { } filtered)
            {
                foreach (var item in filtered)
                {
                    if (item.ServiceName == query.Service && item.Signal == signal && item.LastSeenUnixNano > max)
                        max = item.LastSeenUnixNano;
                }

                return max;
            }

            foreach (var row in query.Snapshot.Signals)
            {
                if (row.ServiceName == query.Service && row.Signal == signal && row.LastSeenUnixNano > max)
                    max = row.LastSeenUnixNano;
            }

            return max;
        }

        var orderedScopes = OrderScopes(query.Scopes);
        var signalsWithScopes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scope in orderedScopes)
            signalsWithScopes.Add(scope.Signal);

        var signalStatuses = new List<SignalStatus>(queriedSignals.Length);
        var limits = new List<CoverageLimit>(queriedSignals.Length + 1);
        var windowEnd = NamiTimeConversions.ToUnixNanoUnsigned(window.End);

        foreach (var signal in queriedSignals)
        {
            var status = SourcesStatusTool.BuildSignalStatus(signal, LastSeenFor(signal), window);
            signalStatuses.Add(status);

            if (status is SilentSignalStatus silent)
            {
                if (silent.LastSeen is not null)
                {
                    var eventTimeOnly = hasRecordFilter && signal is not "logs";
                    limits.Add(new CoverageLimit
                    {
                        Kind = eventTimeOnly
                            ? CoverageLimitKind.SignalNoMatchingEventsInWindow
                            : CoverageLimitKind.SignalSilentInWindow,
                        Signal = signal,
                        Message = eventTimeOnly
                            ? FilteredSilenceMessage(query, window, signal, silent.LastSeen)
                            : $"No {signal} arrived for {query.Service} in the requested window (last seen at {silent.LastSeen}; silent for {silent.SilentFor}). Nothing arrived in the window does not mean nothing happened."
                    });
                }
                else if (!hasRecordFilter)
                {
                    limits.Add(new CoverageLimit
                    {
                        Kind = CoverageLimitKind.SignalNeverSeen,
                        Signal = signal,
                        Message = $"No {signal} have arrived for {query.Service}. Nothing arrived does not mean the service emits no {signal} (export may not be wired)."
                    });
                }
                else
                {
                    limits.Add(new CoverageLimit
                    {
                        Kind = CoverageLimitKind.SignalFilteredEmpty,
                        Signal = signal,
                        Message = $"No {signal} for {query.Service} matched the active session_id/attributes filter across retained telemetry."
                    });
                }

                continue;
            }

            if (window.Watermarks is { } watermarks &&
                watermarks.TryGetValue(signal, out var watermark) &&
                watermark < windowEnd)
            {
                limits.Add(new CoverageLimit
                {
                    Kind = CoverageLimitKind.SignalWatermarkBehind,
                    Signal = signal,
                    Message = $"Ingest watermark for {signal} on {query.Service} ({ToolDispatcher.Timestamp(watermark)}) is behind the snapshot time; ask again after ingestion catches up."
                });
            }

            if (query.ScopePrefix is null && !signalsWithScopes.Contains(signal))
            {
                limits.Add(new CoverageLimit
                {
                    Kind = CoverageLimitKind.SignalActiveNoWindowRecords,
                    Signal = signal,
                    Message = $"Signal {signal} is active for {query.Service} by receipt time, but zero matching records had event timestamps in the requested window (for example backdated or clock-skewed records)."
                });
            }
        }

        limits.Add(new CoverageLimit
        {
            Kind = CoverageLimitKind.BuildDiagnosticsUnavailable,
            Message = BuildDiagnosticsUnavailableMessage
        });

        var scopes = new List<ObservedScope>(orderedScopes.Count);
        foreach (var scope in orderedScopes)
        {
            scopes.Add(new ObservedScope
            {
                Signal = scope.Signal,
                ScopeName = scope.ScopeName,
                ScopeVersion = scope.ScopeVersion,
                ScopeSchemaUrl = scope.ScopeSchemaUrl,
                RecordCount = scope.RecordCount,
                InstrumentCount = scope.InstrumentCount,
                LastSeen = ToolDispatcher.Timestamp(scope.LastSeenUnixNano),
                SampleNames = scope.SampleNames
            });
        }

        var sdks = new List<ObservedSdk>(query.ResourceSdks.Count);
        foreach (var sdk in query.ResourceSdks)
        {
            sdks.Add(new ObservedSdk
            {
                TelemetrySdkName = sdk.TelemetrySdkName,
                TelemetrySdkVersion = sdk.TelemetrySdkVersion,
                TelemetrySdkLanguage = sdk.TelemetrySdkLanguage,
                ServiceVersion = sdk.ServiceVersion
            });
        }

        var coverage = new ServiceCoverage
        {
            Service = query.Service,
            ScopeCount = scopes.Count,
            Signals = signalStatuses,
            ResourceSdks = sdks,
            ResourceSdksTruncated = query.ResourceSdksTruncated ? true : null,
            Scopes = scopes,
            CoverageLimits = limits
        };

        return new ToolRows(
            "coverage",
            [ToolValues.Json(coverage)],
            query.EvidenceCount,
            queriedSignals,
            ContractFields.For<ProjectedServiceCoverage>(),
            Single: true,
            PagedArrayMember: "scopes");
    }

    // Under a filter the last-seen time of spans and metric series is an event time; only the unfiltered signal has
    // its receipt time. Late or clock-skewed records therefore look silent without having failed to arrive.
    private static string FilteredSilenceMessage(InstrumentationStatusQueryResult query, ToolWindow window,
        string signal, string latestEvent)
    {
        var message = $"No matching {signal} for {query.Service} had event timestamps in the requested window (latest matching event at {latestEvent}).";
        var start = NamiTimeConversions.ToUnixNanoUnsigned(window.Start);
        return query.Snapshot.Signals.Any(row =>
            row.ServiceName == query.Service && row.Signal == signal && row.LastSeenUnixNano >= start)
            ? $"{message} The service did receive {signal} in the window: they can be backdated or clock-skewed, or not match the filter."
            : message;
    }

    private static List<ObservedScopeCandidate> OrderScopes(IReadOnlyList<ObservedScopeCandidate> scopes)
    {
        var list = new List<ObservedScopeCandidate>(scopes);
        list.Sort(static (left, right) =>
        {
            var cmp = SignalOrder(left.Signal).CompareTo(SignalOrder(right.Signal));
            if (cmp != 0) return cmp;
            cmp = right.RecordCount.CompareTo(left.RecordCount);
            if (cmp != 0) return cmp;
            cmp = DuckDbStore.CompareOrdinalNullsLast(left.ScopeName, right.ScopeName);
            if (cmp != 0) return cmp;
            cmp = DuckDbStore.CompareOrdinalNullsLast(left.ScopeVersion, right.ScopeVersion);
            return cmp != 0 ? cmp : DuckDbStore.CompareOrdinalNullsLast(left.ScopeSchemaUrl, right.ScopeSchemaUrl);
        });
        return list;
    }

    private static int SignalOrder(string signal) => signal switch
    {
        "traces" => 0,
        "metrics" => 1,
        "logs" => 2,
        _ => 3
    };
}
