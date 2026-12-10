using AgentFactory.Core;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Updates;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentFactory.App.ViewModels;

/// <summary>
/// Step-by-step runs, "mlha války" (owner, 2026-12-10: "návrh flow → ideální flow path → no retry → fog of war →
/// recreate next steps → když vše jde jak má → ideal flow execution → pokud ne, interaktivní tvorba dalších kroků →
/// repeat"; of the options offered: a second mode beside the whole-graph run, the planner judges each layer, the whole
/// path is visible as a sketch). After every layer the default tool compares what the nodes did with their expected
/// result (<see cref="FlowPlanner.CheckAsync"/>): on track, it plans the next nodes in detail and the run goes on by
/// itself; a deviation stops it here, the user shapes the next steps with the planner in the refinement chat, then
/// continues or ends the run.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>The task runs step by step (saved with the task).</summary>
    [ObservableProperty] private bool _stepwise;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanTypeRefine))]
    [NotifyCanExecuteChangedFor(nameof(ContinueStepwiseCommand), nameof(StopStepwiseCommand), nameof(RefineFlowCommand))]
    private bool _isDeviationPending;

    [ObservableProperty] private string _deviationText = "";
    [ObservableProperty] private string _deviationChanges = "";

    /// <summary>The run's paused layer: the nodes that have ended, which no refinement may change.</summary>
    private IReadOnlySet<string> _deviationDone = new HashSet<string>();
    private TaskCompletionSource<bool>? _deviation;

    /// <summary>Labels of the running flow's nodes for the log; a re-planned layer adds its new nodes.</summary>
    private volatile Dictionary<string, (string, IBrush)> _runLabels = [];

    public bool CanTypeRefine => IsIdle || IsDeviationPending;

    partial void OnStepwiseChanged(bool value)
    {
        if (IsIdle && !_switchingTask) SelectedTaskItem.Task = TrySave(CaptureTask());
    }

    private FlowPlanner PlannerFor(PluginViewModel tool)
    {
        var toolId = tool.Info.Id;
        return new FlowPlanner(UpdateRetry.Wrap(tool.Plugin.CreatePlanner(),
            (output, ct) => Updates.Tools.UpdateForRetryAsync(toolId, output, ct),
            ct => Updates.Tools.UseToolAsync(toolId, ct)));
    }

    /// <summary><see cref="FlowRunOptions.AfterLayer"/>: called on a worker thread, runs the check on the UI thread.</summary>
    private Task<FlowPlan?> AfterLayerAsync(StepwiseLayer layer, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(() => CheckLayerAsync(layer, ct));

    private async Task<FlowPlan?> CheckLayerAsync(StepwiseLayer layer, CancellationToken ct)
    {
        var finished = string.Join(", ", layer.Finished.Select(s => $"„{s.Title}“"));
        var problems = StepwiseFlow.Describe(layer);
        StepCheck? check = null;
        string? failure = null;
        IReadOnlyList<string> notes = [];
        if (DefaultTool is not { IsReady: true } tool)
        {
            failure = "Výchozí nástroj není připojený, kontrolu nemá kdo udělat.";
        }
        else
        {
            StatusText = $"{tool.Name} kontroluje {finished} a odkrývá další kroky…";
            Log(AgentEventKind.Info, $"Kontrola po vrstvě ({finished}): {tool.Name} porovnává výsledek s očekáváním.");
            try
            {
                var offers = await OffersAsync().WaitAsync(ct);
                var planner = PlannerFor(tool);
                var (task, repo, model) = (FlowPlanner.WithBrief(TaskText, Brief), RepoPath.Trim(), DefaultModels.Value);
                var badge = tool.Badge;
                var raw = await Task.Run(() => planner.CheckAsync(task, layer, repo, model, offers,
                    e => OnEvent(e, _runLabels, ("Kontrola", badge)), ct), CancellationToken.None);
                // The validator may only touch what has not run (Merge puts back the nodes that have).
                var (normalized, found) = FlowValidator.Normalize(raw.Plan, offers, tool.Info.Id);
                check = raw with { Plan = StepwiseFlow.Merge(layer.Plan, normalized, layer.Done) };
                notes = found;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                failure = $"Kontrola se nepovedla: {ex.Message}";
            }
        }

        var plan = check?.Plan ?? layer.Plan;
        ApplyRunningPlan(plan, layer.Done);
        ShowNotes(notes);
        var onTrack = check is { OnTrack: true } && problems.Length == 0;
        if (onTrack)
        {
            var left = plan.Steps.Count(s => !layer.Done.Contains(s.Id));
            var revealed = check!.Changes.Length > 0 ? ":\n" + check.Changes : ".";
            Log(AgentEventKind.Success, left == 0 ? "Kontrola: podle plánu, nic dalšího nezbývá." : $"Kontrola: podle plánu. Další kroky odkryty{revealed}");
            StatusText = left == 0 ? "Podle plánu; poslední krok doběhl." : "Podle plánu, pokračuje se dalšími kroky.";
            return plan;
        }

        // A deviation: the run waits here until the user continues (with the graph as it then is) or ends it.
        DeviationText = string.Join("\n", new[] { failure, check?.Deviation, problems }.Where(t => !string.IsNullOrWhiteSpace(t)));
        if (DeviationText.Length == 0) DeviationText = "Plánovač nehlásí, co se liší; podívej se na předávky hotových uzlů.";
        DeviationChanges = check is { Changes.Length: > 0 } ? "Návrh plánovače:\n" + check.Changes : "";
        Log(AgentEventKind.Warning, "Odchylka od plánu, čeká se na tebe:\n" + DeviationText);
        _deviationDone = layer.Done;
        var decision = _deviation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        IsDeviationPending = true;
        SelectedTabIndex = 0;
        SelectedNode = Nodes.FirstOrDefault(n => !layer.Done.Contains(n.Id)) ?? SelectedNode;
        StatusText = "Odchylka od plánu: uprav další kroky s plánovačem (chat vlevo) a pokračuj, nebo běh ukonči.";
        try
        {
            await using var _ = ct.Register(() => decision.TrySetCanceled(ct));
            if (!await decision.Task) return null;
            var offers = await OffersAsync().WaitAsync(ct);
            var (final, finalNotes) = FlowValidator.Normalize(CurrentPlan(), offers, DefaultTool?.Info.Id);
            final = StepwiseFlow.Merge(layer.Plan, final, layer.Done);
            ApplyRunningPlan(final, layer.Done);
            ShowNotes(finalNotes);
            Log(AgentEventKind.Info, "Pokračuje se podle upraveného grafu.");
            StatusText = "Běží…";
            return final;
        }
        finally
        {
            IsDeviationPending = false;
            _deviation = null;
        }
    }

    private bool CanDecideDeviation() => IsDeviationPending;

    [RelayCommand(CanExecute = nameof(CanDecideDeviation))]
    private void ContinueStepwise() => _deviation?.TrySetResult(true);

    [RelayCommand(CanExecute = nameof(CanDecideDeviation))]
    private void StopStepwise() => _deviation?.TrySetResult(false);

    /// <summary>
    /// Shows a plan that changed mid-run: the nodes that have ended keep their view models (state, spending, session,
    /// handoff); the rest are rebuilt from <paramref name="plan"/>. The run's record follows the new plan.
    /// </summary>
    private void ApplyRunningPlan(FlowPlan plan, IReadOnlySet<string> done)
    {
        var selected = SelectedNode?.Id;
        var kept = Nodes.Where(n => done.Contains(n.Id)).ToDictionary(n => n.Id);
        foreach (var old in Nodes.Where(n => !done.Contains(n.Id))) old.PropertyChanged -= OnNodePropertyChanged;
        SelectedNode = null;
        Nodes.Clear();
        var byId = new Dictionary<string, FlowNodeViewModel>();
        // Copied, never changed in place: the runner's log reads the labels from worker threads.
        var labels = new Dictionary<string, (string, IBrush)>(_runLabels);
        foreach (var step in plan.Steps)
        {
            if (kept.TryGetValue(step.Id, out var existing))
            {
                byId[step.Id] = existing;
                Nodes.Add(existing);
                continue;
            }
            var node = NodeFrom(step, step.Id, byId);
            byId[step.Id] = node;
            Nodes.Add(node);
            labels[node.Id] = (Short(node.Title), node.Badge);
        }
        _runLabels = labels;
        FlowSummary = plan.Summary;
        if (plan.Brief.Length > 0) Brief = plan.Brief;
        SelectedNode = Nodes.FirstOrDefault(n => n.Id == selected) ?? Nodes.FirstOrDefault();
        RunSessions.Sync(Nodes);
        if (_activeRun is { } run)
        {
            run.Plan = plan;
            SaveCheckpoint(full: false);
        }
    }

    private void Log(AgentEventKind kind, string text) =>
        OnEvent(AgentEvent.Now(AgentRole.Orchestrator, kind, text), _runLabels, null);
}
