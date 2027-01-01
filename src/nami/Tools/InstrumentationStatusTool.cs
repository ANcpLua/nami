using System.Globalization;
using System.Text.RegularExpressions;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;

namespace Nami.Tools;

/// <summary>
///     Builds the <c>instrumentation_status</c> answer for one service: per-signal activity, observed telemetry SDKs,
///     deterministically ordered instrumentation scopes, and Goal-2 machine-readable <c>coverage_limits</c>.
/// </summary>
internal static partial class InstrumentationStatusTool
{
    /// <summary>The most build diagnostics one answer lists (the contract's maxItems); the count gives the total.</summary>
    private const int MaxBuildDiagnostics = 10;

    /// <summary>The longest entry the package writes; a longer one from another sender is cut to it.</summary>
    private const int MaxBuildDiagnosticLength = 512;

    /// <summary>The most projects one answer lists (the contract's maxItems); the project count gives the total.</summary>
    private const int MaxBuildProjects = 20;

    /// <summary>The longest project name the package writes; a longer one from another sender is cut to it.</summary>
    private const int MaxBuildProjectNameLength = 128;

    private static readonly string[] s_allSignals = ["traces", "metrics", "logs"];

    internal static ToolRows RunFromQuery(InstrumentationStatusQueryResult query, ToolWindow window)
    {
        var queriedSignals = query.Signal is { } single ? [single] : s_allSignals;
        var hasRecordFilter = window.HasRecordFilters;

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

            var silent = status switch
            {
                SilentSignalStatus value => value,
                ActiveSignalStatus or null => null
            };
            if (silent is not null)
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

        var buildDiagnostics = BuildDiagnosticsOf(query.BuildReport);
        if (buildDiagnostics is null)
            limits.Add(new CoverageLimit
            {
                Kind = CoverageLimitKind.BuildDiagnosticsUnavailable,
                Message = BuildDiagnosticsUnavailableMessage(query.Service, query.BuildReport)
            });
        else if (UncheckedProjectsMessage(query.Service, buildDiagnostics) is { } gaps)
            limits.Add(new CoverageLimit { Kind = CoverageLimitKind.BuildProjectsUnchecked, Message = gaps });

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
            BuildDiagnostics = buildDiagnostics,
            CoverageLimits = limits
        };

        return new ToolRows(
            "coverage",
            [ToolValues.Json(coverage)],
            query.EvidenceCount,
            queriedSignals,
            ContractFields.For<ProjectedServiceCoverage>(),
            Single: true,
            PagedLists: ["scopes"]);
    }

    /// <summary>
    ///     The build report of the service's latest resource, or null when it carries none. An entry that does not read
    ///     <c>file(line,column): level id: message [project]</c>, location and project being optional, is left out, and so is
    ///     a project that does not read <c>name: count</c> or <c>name: unknown</c>; the counts, which are the sender's, still
    ///     say how many there were.
    /// </summary>
    private static BuildDiagnostics? BuildDiagnosticsOf(BuildReportCandidate? report)
    {
        if (report?.Count is not { } count) return null;
        var diagnostics = new List<BuildDiagnostic>(Math.Min(report.Entries.Count, MaxBuildDiagnostics));
        foreach (var entry in report.Entries)
        {
            if (diagnostics.Count == MaxBuildDiagnostics) break;
            if (BuildDiagnosticEntry().Match(Cut(entry, MaxBuildDiagnosticLength)) is not { Success: true } match) continue;
            diagnostics.Add(new BuildDiagnostic
            {
                Id = match.Groups["id"].Value,
                Project = match.Groups["project"].Success ? match.Groups["project"].Value : null,
                Location = match.Groups["location"].Success ? match.Groups["location"].Value : null,
                Level = match.Groups["level"].Value,
                Message = match.Groups["message"].Value
            });
        }

        var projects = new List<BuildProject>(Math.Min(report.Projects.Count, MaxBuildProjects));
        foreach (var entry in report.Projects)
        {
            if (projects.Count == MaxBuildProjects) break;
            if (BuildProjectEntry().Match(entry) is not { Success: true } match) continue;
            long? found = long.TryParse(match.Groups["count"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
                          parsed <= BuildProject.CountMaximum
                ? parsed
                : null;
            projects.Add(new BuildProject
            {
                Name = Cut(match.Groups["name"].Value, MaxBuildProjectNameLength),
                Checked = found is not null,
                Count = found
            });
        }

        return new BuildDiagnostics
        {
            ObservedAt = ToolDispatcher.Timestamp(report.ObservedUnixNano),
            InstrumentationVersion = report.DistroName == "Nami.Instrumentation" ? report.DistroVersion : null,
            Count = Math.Max(count, diagnostics.Count),
            Diagnostics = diagnostics,
            ProjectCount = projects.Count == 0 ? null : Math.Max(report.ProjectCount ?? 0, projects.Count),
            Projects = projects.Count == 0 ? null : projects
        };
    }

    private static string Cut(string text, int length)
    {
        text = ToolAnswerRedactor.Redact(text);
        return text.Length <= length
            ? text
            : text[..(char.IsHighSurrogate(text[length - 2]) ? length - 2 : length - 1)] + "\u2026";
    }

    // Goal 2: a count that leaves projects out is half an answer, and says so where an agent looks for what is missing.
    private static string? UncheckedProjectsMessage(string service, BuildDiagnostics build)
    {
        if (build.Projects is not { } projects)
            return $"The build report of {service} does not say which projects it covers: take its count as the application's own project only, and the other projects of the solution as unknown.";
        var names = projects.Where(static project => !project.Checked).Select(static project => project.Name).ToArray();
        // The package lists unknown projects before the checked ones: only a list full of them can leave more out.
        var more = build.ProjectCount > projects.Count && names.Length > 0 && !projects[^1].Checked;
        return names.Length == 0
            ? null
            : $"The build of {service} left nothing about {(more ? "at least " : "")}{names.Length} of {build.ProjectCount} projects: {string.Join(", ", names)}. " +
              "Nothing shows that nami's analyzer ran when they were compiled, so their instrumentation gaps are unknown, not none, and projects only they reference may be missing here. " +
              "Usually a PackageReference to Nami.Instrumentation in each of them closes the gap; the package's README lists the other causes (analyzers off, NamiExport=false, an ErrorLog of the project's own).";
    }

    // Goal 2: say which it is. A resource that names Nami.Instrumentation (telemetry.distro.name, set by every version
    // that reports builds) came from a build that left no report; one that does not is another exporter, an older
    // version of the package, or an application with its own OpenTelemetry setup (NAMI003).
    private static string BuildDiagnosticsUnavailableMessage(string service, BuildReportCandidate? report) =>
        "For .NET applications using Nami.Instrumentation, the build reports NAMI001, NAMI002 and NAMI005 on the resource " +
        "(nami.build.diagnostic.count, nami.build.diagnostics), and the latest resource of " + service + " carries no such report: " +
        (report?.DistroName == "Nami.Instrumentation"
            ? $"it runs Nami.Instrumentation{(report.DistroVersion is { } version ? " " + version : "")}, but its build left no report (it ran without analyzers, its compiler error log could not be read, or it did not run the package's MSBuild targets)."
            : "it is not exported by Nami.Instrumentation, or by a version from before build reports (which names no telemetry.distro), or the application exports through its own OpenTelemetry setup (NAMI003).") +
        " When the application is built with Nami.Instrumentation, the output of its dotnet build lists every NAMI diagnostic.";

    /// <summary>One entry of <c>nami.build.diagnostics</c>, as the build prints a diagnostic.</summary>
    [GeneratedRegex(@"^(?:(?<location>.+?\(\d+,\d+\)): )?(?<level>warning|error|info) (?<id>NAMI\d+): (?<message>.*?)(?: \[(?<project>[^\[\]]+)\])?$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex BuildDiagnosticEntry();

    /// <summary>One entry of <c>nami.build.projects</c>.</summary>
    [GeneratedRegex(@"^(?<name>.+): (?:(?<count>\d+)|unknown)$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex BuildProjectEntry();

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
