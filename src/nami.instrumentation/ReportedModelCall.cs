using System.ComponentModel;

namespace Nami.Instrumentation;

/// <summary>
///     nami's layer in one chat pipeline. The layer itself is generated into each application and library, where no
///     other assembly knows its type; this is what they know of each other's.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IModelCallGate
{
    /// <summary>The telemetry client of Microsoft.Extensions.AI that reports the calls through this layer.</summary>
    object Telemetry { get; }
}

/// <summary>
///     A model call that has its owner: whoever reports it further out marks the flow, and nami's layers beneath
///     stay silent, so that one call has one span. What a tool asks of a model is a call of its own. Used by the
///     code nami generates.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ReportedModelCall
{
    private static readonly AsyncLocal<ReportedModelCall?> s_current = new();
    private readonly Activity? _around = Activity.Current;
    private readonly IModelCallGate? _gate;

    /// <summary>Begins at the caller's current activity.</summary>
    /// <param name="gate">The layer that stays silent, or null for every one beneath.</param>
    public ReportedModelCall(IModelCallGate? gate) => _gate = gate;

    /// <summary>Marks the current flow. An iterator says it before every step: it resumes in its caller's flow.</summary>
    public void Enter() => s_current.Value = this;

    /// <summary>True when the call that reaches this layer is reported further out.</summary>
    /// <param name="gate">The layer the call reaches.</param>
    public static bool Covers(IModelCallGate gate)
    {
        if (s_current.Value is not { } call || (call._gate is not null && !ReferenceEquals(call._gate, gate))) return false;
        // FunctionInvokingChatClient runs each tool in an activity of this name (Microsoft.Extensions.AI 11.1.0).
        for (var activity = Activity.Current; activity is not null && activity != call._around; activity = activity.Parent)
            if (activity.OperationName.StartsWith("execute_tool", StringComparison.Ordinal))
                return false;
        return true;
    }
}
