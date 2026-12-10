namespace AgentFactory.Core.Remote;

/// <summary>
/// What the phone page may see and do, implemented by the app over its view models. Every call is made from a
/// request thread; the app marshals onto its UI thread. Nothing here starts a run or edits a flow (v1: watch, decide,
/// stop; starting a flow from the phone is a later step).
/// </summary>
public interface IRemoteHost
{
    Task<RemoteState> SnapshotAsync();

    /// <summary>The handoff text a node left (for an approval: the reports it decides on), or null for an unknown node.</summary>
    Task<string?> HandoffAsync(string nodeId);

    /// <summary>
    /// Decides the approval that is waiting on <paramref name="nodeId"/>. Returns null when done, otherwise why not
    /// (nothing waits, another node waits now, the fixer's session is open in a terminal…).
    /// </summary>
    Task<string?> DecideAsync(string nodeId, bool approve, string note);

    /// <summary>Stops the running flow. Returns null when a stop was requested, otherwise why not.</summary>
    Task<string?> StopAsync();
}

public sealed record RemoteState(
    string AppVersion,
    string TaskName,
    string Repository,
    bool IsRunning,
    bool IsPlanning,
    string Status,
    string Cost,
    IReadOnlyList<RemoteNode> Nodes,
    RemoteApproval? Approval,
    IReadOnlyList<RemoteLogLine> Log);

/// <summary>One node of the graph. <see cref="State"/> is the <c>StepState</c> name in lower case (pending, running…).</summary>
public sealed record RemoteNode(string Id, string Title, string Kind, string Tool, string State, string StateText, string Usage, string[] DependsOn);

public sealed record RemoteApproval(string NodeId, string Title, string Question, string ApproveLabel, string RejectLabel);

public sealed record RemoteLogLine(string Time, string Label, string Kind, string Text);

/// <summary>Body of <c>POST /api/decision</c>.</summary>
public sealed record RemoteDecision(string NodeId, bool Approve, string? Note);
