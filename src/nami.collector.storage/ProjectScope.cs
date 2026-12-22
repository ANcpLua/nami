using Nami.Collector.Ingestion.Primitives;

namespace Nami.Collector.Storage;

internal static class ProjectScope
{
    public const string DefaultProjectId = ProjectIdentity.DefaultProjectId;

    /// <summary>What the schema declares for a project id (<c>VARCHAR(128)</c>), which DuckDB does not hold a value to.</summary>
    private const int LongestProjectId = 128;

    public static string ForIngest(string? projectIdHint, string? authenticatedProjectId)
    {
        if (authenticatedProjectId is null)
        {
            return ProjectIdentity.Normalize(projectIdHint) is { Length: <= LongestProjectId } project
                ? project
                : throw new InvalidDataException("An OTLP project id is longer than 128 characters.");
        }

        return ProjectIdentity.Conflicts(projectIdHint, authenticatedProjectId) ? throw new InvalidDataException("OTLP project does not match the authenticated project.") : authenticatedProjectId;
    }
}
