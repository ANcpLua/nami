namespace Nami.Collector.Storage;

/// <summary>
///     The limits of a hosted copy that no setting changes: they keep one project from taking the copy from the others,
///     and no honest sender or investigation comes near them (docs/specs/hosted.md, "Limits").
/// </summary>
internal static class HostedLimits
{
    /// <summary>Different service.name values of one project: each tool call copies the list into its snapshot.</summary>
    internal const int Services = 50;

    /// <summary>Characters of a service.name.</summary>
    internal const int ServiceNameLength = 200;

    /// <summary>Calls of one project that are answered or wait; one is answered at a time.</summary>
    internal const int CallsAtOnce = 8;

    internal const double CallUnits = 200, CallUnitsAnHour = 60;
    internal const double CallUnit = 0.2, CallUnitsASecond = 1, CallUnitsAMegabyte = 4;

    /// <summary>
    ///     The share of its processor time and of a day's answers that the copy keeps from the sample project. Everybody who tries
    ///     nami shares the sample, so it has no allowance like one person's: it may use the copy down to this share, and the
    ///     rest of both is for the projects, however many ask the sample.
    /// </summary>
    internal const double KeptFromTheSample = 0.5;

    /// <summary>
    ///     How long the questions of a project rest once an allowance is used up, beyond the moment something is left again. A question
    ///     takes Claude 2 to 15 calls: let in one by one, they answered nobody and cost 38 refusals (seen 2026-12-22).
    /// </summary>
    internal static readonly TimeSpan Rest = TimeSpan.FromMinutes(10);

    internal const double ExportUnits = 1200, ExportUnitsAnHour = 7200;
    internal const double ExportUnitBytes = 64 * 1024;

    /// <summary>Free bytes on the volume below which nothing is taken: DuckDB needs room to write its checkpoints.</summary>
    internal const long FreeBytes = 256L * 1024 * 1024;

    /// <summary>What all questions together may write to disk while they are answered.</summary>
    internal const string SpillSql = "SET max_temp_directory_size = '256MB'";

    /// <summary>A project nobody ever used is deleted after this many days.</summary>
    internal const int UnusedDays = 7;

    /// <summary>Sending alone keeps a project for this many days after somebody last asked: a forgotten program sends for ever.</summary>
    internal const int SendingDays = 90;

    /// <summary>Downtime shorter than an exporter's retry window (60 seconds) is not recorded as a missing-telemetry gap.</summary>
    internal const ulong DowntimeGraceUnixNano = 60UL * 1_000_000_000;

    /// <summary>Reason recorded in <c>refused_times</c> for a global hosted downtime gap (with empty <c>project_id</c>).</summary>
    internal const string NotRunningReason = "nami was not running";
}
