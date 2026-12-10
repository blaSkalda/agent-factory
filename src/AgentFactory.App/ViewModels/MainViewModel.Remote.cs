using AgentFactory.Core.Flow;
using AgentFactory.Core.Remote;
using Avalonia.Threading;

namespace AgentFactory.App.ViewModels;

/// <summary>
/// What the phone sees and does (<see cref="IRemoteHost"/>): a snapshot of Továrna, a node's handoff, deciding the
/// approval that waits, stopping the run. Everything runs on the UI thread, through the same paths as the buttons.
/// </summary>
public sealed partial class MainViewModel : IRemoteHost
{
    private const int RemoteLogLines = 150;
    private const int RemoteLineLength = 2000;

    /// <summary>Pluginy → Vzdálené ovládání: the server, the pairing QR code.</summary>
    public RemoteViewModel Remote { get; }

    Task<RemoteState> IRemoteHost.SnapshotAsync() => Dispatcher.UIThread.InvokeAsync(() =>
    {
        var approval = PendingApproval is { } waiting
            ? new RemoteApproval(waiting.Id, waiting.Title, ApprovalQuestion, waiting.ApproveLabel, waiting.RejectLabel)
            : null;
        var nodes = Nodes.Select(n => new RemoteNode(n.Id, n.Title, n.KindLabel, n.Subtitle,
            n.State.ToString().ToLowerInvariant(), n.StateText, n.UsageShort, [.. n.DependsOn])).ToList();
        var log = Events.Skip(Math.Max(0, Events.Count - RemoteLogLines))
            .Select(e => new RemoteLogLine(e.Time, e.Label, e.Kind.ToString().ToLowerInvariant(),
                e.Text.Length > RemoteLineLength ? e.Text[..RemoteLineLength] + "…" : e.Text))
            .ToList();
        var repo = string.IsNullOrWhiteSpace(RepoPath) ? "" : Path.GetFileName(RepoPath.TrimEnd('\\', '/'));
        return new RemoteState(AppVersion, TaskName, repo, IsRunning, IsPlanning, StatusText, CostText, nodes, approval, log);
    }).GetTask();

    async Task<string?> IRemoteHost.HandoffAsync(string nodeId)
    {
        var (repo, ids) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var node = Nodes.FirstOrDefault(n => n.Id == nodeId);
            // An approval decides on the reports of the nodes it waits for, then its own (as in the inspector).
            if (node is null) return (RepoPath, (List<string>?)null);
            List<string> shown = node.Kind == StepKind.Approval ? [.. node.DependsOn, node.Id] : [node.Id];
            return (RepoPath, shown);
        });
        if (ids is null) return null;
        if (!Directory.Exists(repo)) return "";
        return await Task.Run(() => string.Join("\n\n---\n\n", ids
            .Select(id => FlowContext.Read(repo, id, attempts: 2)?.Trim())
            .Where(t => !string.IsNullOrEmpty(t))));
    }

    Task<string?> IRemoteHost.DecideAsync(string nodeId, bool approve, string note) => Dispatcher.UIThread.InvokeAsync<string?>(() =>
    {
        if (PendingApproval is not { } waiting) return "Na rozhodnutí teď nic nečeká.";
        if (waiting.Id != nodeId) return $"Teď čeká jiný uzel: „{waiting.Title}“.";
        ApprovalFeedback = note;
        Decide(new GateDecision(approve, note));
        // Decide refuses a send-back while the fixer's session is open in a terminal; it says why in the status.
        if (PendingApproval is not null) return StatusText;
        StatusText += " (rozhodnuto z telefonu)";
        return null;
    }).GetTask();

    Task<string?> IRemoteHost.StopAsync() => Dispatcher.UIThread.InvokeAsync<string?>(() =>
    {
        if (!RunCommand.IsRunning) return "Teď neběží žádný flow.";
        RunCancelCommand.Execute(null);
        StatusText = "Zastavuji flow (z telefonu)…";
        return null;
    }).GetTask();
}
