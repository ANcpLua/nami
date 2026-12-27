using System.Text;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Engine;
using Nami.Collector.Storage;
using Nami.Tools;

namespace Nami.Hosting;

/// <summary>
///     The turn of one tool call of a hosted project: its calls run one after the other, each up to a deadline, and what
///     each took is counted against what the project and the whole copy may use (<see cref="HostedProjects" />).
/// </summary>
internal sealed class HostedTurn : IDisposable
{
    private readonly HostedProject _project;
    private readonly HostedProjects _projects;
    private long _answerBytes;
    private bool _entered;
    private bool _started;
    private TimeSpan _took;

    private HostedTurn(HostedProjects projects, HostedProject project)
    {
        _projects = projects;
        _project = project;
    }

    internal Refusal? Refusal { get; private set; }

    internal TimeSpan Deadline => TimeSpan.FromSeconds(_projects.Options.CallSeconds);

    internal string TooSlowMessage => string.Create(CultureInfo.InvariantCulture,
        $"The answer took longer than {_projects.Options.CallSeconds} seconds, and nami ended it.");

    /// <summary>Null when the call is not one of a hosted project, which has no turn to wait for.</summary>
    internal static async Task<HostedTurn?> WaitAsync(HostedProjects? projects, string? projectId, CancellationToken cancellationToken)
    {
        if (projects is null || projectId is null || projects.Find(projectId) is not { } project) return null;
        var turn = new HostedTurn(projects, project) { Refusal = projects.RefusesCall(project) };
        if (turn.Refusal is not null) return turn;
        if (!await project.Turns.EnterAsync(cancellationToken).ConfigureAwait(false))
        {
            turn.Refusal = new Refusal("This project asks more at once than nami answers. Wait for the earlier answers.", 1);
            return turn;
        }

        var enteredAnswering = false;
        try
        {
            if (!await projects.Answering.EnterAsync(cancellationToken).ConfigureAwait(false))
            {
                project.Turns.Leave();
                turn.Refusal = new Refusal("This nami answers more at once than it takes. Wait for the earlier answers.", 1);
                return turn;
            }

            enteredAnswering = true;

            // Re-check after waiting in Turns/Answering: an earlier call may have placed the project into Rest or
            // exhausted copy quotas while this call waited.
            if (projects.RefusesCall(project) is { } refusedAfterWait)
            {
                projects.Answering.Leave();
                project.Turns.Leave();
                turn.Refusal = refusedAfterWait;
                return turn;
            }

            turn._entered = true;
            return turn;
        }
        catch
        {
            if (enteredAnswering) projects.Answering.Leave();
            project.Turns.Leave();
            throw;
        }
    }

    internal void MarkStarted() => _started = true;

    internal void Answered(JsonElement content) => _answerBytes = Encoding.UTF8.GetByteCount(content.GetRawText());

    internal void Took(TimeSpan took)
    {
        _started = true;
        _took = took;
    }

    public void Dispose()
    {
        if (!_entered) return;
        _entered = false;
        try
        {
            if (_started) _projects.CountCall(_project, _took, _answerBytes);
        }
        finally
        {
            _projects.Answering.Leave();
            _project.Turns.Leave();
        }
    }
}

/// <summary>What the supervising host asks about projects over the private pipe. It sends hashes of keys, never a key.</summary>
internal static class HostedCommands
{
    internal static async Task<(JsonElement Answer, bool IsError)> RunAsync(INamiStore store, EngineCommand command,
        CancellationToken cancellationToken)
    {
        if (store.Projects is not { } projects) return Refused("not_found", "This copy is not hosted.");
        switch (command)
        {
            case EngineCreateProject create:
                var (created, refusal) = await store.CreateProjectAsync(create.ReadKeyHash, create.IngestKeyHash, create.Sample, cancellationToken)
                    .ConfigureAwait(false);
                return created is null
                    ? Refused("limit_reached", refusal?.Message ?? "nami takes no more projects.")
                    : Answer(created, true, null);
            case EngineFindProject find:
                return await store.OpenProjectAsync(find.KeyHash).ConfigureAwait(false) is { } opened
                    ? Answer(opened.Project, opened.Reads, opened.Reads ? null : await store.RefuseExportAsync(opened.Project).ConfigureAwait(false))
                    : Refused("not_found", "No project has this key.");
            case EngineDeleteProject delete:
                if (projects.FindByReadKey(delete.ReadKeyHash) is not { } owned) return Refused("not_found", "No project has this read key.");
                // Not the caller's to stop once it has begun: a browser that goes away does not keep half a project.
                await store.DeleteProjectAsync(owned, CancellationToken.None).ConfigureAwait(false);
                return Answer(owned, true, null);
            case EngineCall or EngineHealth or EngineCancel or null:
                throw new UnreachableException();
        }
    }

    private static (JsonElement, bool) Answer(HostedProject project, bool reads, Refusal? refusal) => (ContractJson.Serialize(
        new EngineProject
        {
            ProjectId = project.Id,
            Role = reads ? "read" : "ingest",
            Refusal = refusal?.Message,
            RetryAfter = refusal?.RetryAfterSeconds
        }), false);

    private static (JsonElement, bool) Refused(string code, string message) => (ToolDispatcher.Error(code, message).Content, true);
}
