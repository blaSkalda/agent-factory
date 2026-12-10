using System.Collections.ObjectModel;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Sessions;
using AgentFactory.Core.Updates;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentFactory.App.ViewModels;

/// <summary>One message of the refinement chat and the planner's answer (what it changed).</summary>
public sealed class RefineTurnViewModel(RefineTurn turn)
{
    public RefineTurn Turn { get; } = turn;
    public string Message => Turn.Message;
    public string Changes => Turn.Changes.Length > 0 ? Turn.Changes : "Beze změn.";
    public string Time => Turn.At.LocalDateTime.ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture);
}

/// <summary>
/// The refined task and the refinement chat (owner, 2026-11-26: "po tom co je flow vygenerovaná bych chtěl vidět
/// originální prompt, vygenerovaný prompt a pak drive mode na upřesnění vygenerovaného promptu"). The planner writes a
/// refined task (<see cref="FlowPlan.Brief"/>) with every proposal; the user's messages each send the default tool the
/// task, the current brief and graph and the conversation so far, and it answers with the whole updated plan and what it
/// changed. Runs get the original and the brief (<see cref="FlowPlanner.WithBrief"/>).
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>The task text the current brief was made from (empty when there is no brief).</summary>
    private string _briefTaskText = "";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasBrief), nameof(BriefStale), nameof(ShowRefine))] private string _brief = "";
    public bool HasBrief => Brief.Length > 0;

    /// <summary>The refinement panel shows once there is something to refine: a brief or a graph.</summary>
    public bool ShowRefine => HasBrief || Nodes.Count > 0;

    /// <summary>The user changed the task after the brief was written: it may describe the old one.</summary>
    public bool BriefStale => HasBrief && _briefTaskText.Length > 0 && _briefTaskText.Trim() != (TaskText ?? "").Trim();

    public ObservableCollection<RefineTurnViewModel> Refinements { get; } = [];

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RefineFlowCommand))] private string _refineMessage = "";
    [ObservableProperty] private bool _isRefining;

    partial void OnTaskTextChanged(string value)
    {
        OnPropertyChanged(nameof(BriefStale));
        RefineFlowCommand.NotifyCanExecuteChanged();
    }

    /// <summary>A new proposal: its brief belongs to this task text, and the chat starts over.</summary>
    private void StartBrief(string task)
    {
        _briefTaskText = HasBrief ? task : "";
        Refinements.Clear();
        OnPropertyChanged(nameof(BriefStale));
    }

    private void LoadRefinements(FactoryTask task)
    {
        _briefTaskText = task.BriefTaskText ?? "";
        Refinements.Clear();
        foreach (var turn in task.Refinements ?? []) Refinements.Add(new RefineTurnViewModel(turn));
        OnPropertyChanged(nameof(BriefStale));
    }

    // While a step-by-step run waits on a deviation, the chat shapes the steps that have not run yet.
    private bool CanRefine() => (IsIdle || IsDeviationPending) && !IsRefining && !string.IsNullOrWhiteSpace(RefineMessage) && !string.IsNullOrWhiteSpace(TaskText);

    /// <summary>Sends the user's note to the default tool, which updates the refined task and the graph.</summary>
    [RelayCommand(CanExecute = nameof(CanRefine), IncludeCancelCommand = true)]
    private async Task RefineFlowAsync(CancellationToken token)
    {
        if (DefaultTool is not { IsReady: true } tool)
        {
            StatusText = "Výchozí nástroj není připojený; připoj ho v záložce Pluginy.";
            return;
        }
        var message = RefineMessage.Trim();
        var forTask = SelectedTaskItem;
        var paused = IsDeviationPending; // a step-by-step run waits for the user: refine what has not run
        var done = _deviationDone;
        if (!paused) IsPlanning = true;
        IsRefining = true;
        RefineFlowCommand.NotifyCanExecuteChanged();
        StatusText = $"{tool.Name} upřesňuje zadání a flow…";
        try
        {
            // A paused run already holds the tools.
            using var tools = paused ? null : await UseToolsAsync(token);
            var offers = await OffersAsync().WaitAsync(token);
            var toolId = tool.Info.Id;
            var planner = PlannerFor(tool);
            var stepwise = Stepwise;
            var folder = Directory.Exists(RepoPath) ? RepoPath : Path.GetTempPath();
            var (task, model, current) = (TaskText, DefaultModels.Value, CurrentPlan());
            var history = Refinements.Select(r => r.Turn).ToList();
            var labels = new Dictionary<string, (string, IBrush)>();
            var (proposed, changes) = await Task.Run(() => planner.RefineAsync(task, current, history, message, folder, model, offers,
                e => OnEvent(e, labels, ("Upřesnění", tool.Badge)), token, stepwise, paused ? done : null), CancellationToken.None);
            if (SelectedTaskItem != forTask) return; // switching tasks is blocked while planning; belt and braces
            var (plan, notes) = FlowValidator.Normalize(proposed, offers, toolId);
            if (paused && !IsDeviationPending) return; // the run went on or ended meanwhile; its graph is not ours to replace
            if (paused)
            {
                ApplyRunningPlan(StepwiseFlow.Merge(current, plan, done), done);
            }
            else
            {
                RememberGraph();
                LoadPlan(plan);
            }
            ShowNotes(notes);
            if (_briefTaskText.Length == 0) _briefTaskText = task; // the first brief of a flow planned without one
            Refinements.Add(new RefineTurnViewModel(new RefineTurn(message, changes)));
            RefineMessage = "";
            OnPropertyChanged(nameof(BriefStale));
            if (!paused) SelectedTaskItem.Task = TrySave(CaptureTask());
            StatusText = changes.Length > 0 ? "Upřesněno. Co se změnilo, je pod zprávou; graf jde vrátit tlačítkem Zpět." : "Plánovač nic neměnil.";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Upřesnění zrušeno.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            StatusText = $"Upřesnění se nepovedlo: {ex.Message}";
        }
        finally
        {
            IsRefining = false;
            if (!paused) IsPlanning = false;
            RefineFlowCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>Drops the refined task and the chat; runs then get only what the user wrote.</summary>
    [RelayCommand]
    private void DiscardBrief()
    {
        if (!IsIdle) return;
        Brief = "";
        _briefTaskText = "";
        Refinements.Clear();
        SelectedTaskItem.Task = TrySave(CaptureTask());
        StatusText = "Upřesněné zadání zahozeno; flow dostane jen tvoje zadání.";
    }
}
