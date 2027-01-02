using System.Collections.ObjectModel;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Sessions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentFactory.App.ViewModels;

/// <summary>One task on the Úlohy page: what it is, where it runs, how its flow looks, how it last ran.</summary>
public sealed partial class TaskOverviewRow(TaskItem item, RunRecord? lastRun, bool isCurrent) : ObservableObject
{
    public TaskItem Item { get; } = item;
    public string Name => Item.Name;
    public string Repo => string.IsNullOrWhiteSpace(Item.Task.RepoPath) ? "bez repozitáře" : Item.Task.RepoPath;
    public bool IsCurrent { get; } = isCurrent;

    public string FlowText
    {
        get
        {
            var flow = Item.Task.Flow;
            if (flow.Count == 0) return "prázdné flow";
            var kinds = flow.GroupBy(s => s.Kind).Select(g => $"{g.Count()}× {FlowValidator.KindLabel(g.Key).ToLowerInvariant()}");
            return $"{flow.Count} {MainViewModel.NodeWord(flow.Count)}: {string.Join(", ", kinds)}";
        }
    }

    public string LastRunText => lastRun is null
        ? "zatím neběželo"
        : $"poslední běh {lastRun.StartedAt.LocalDateTime:d. M. HH:mm} · {RunItem.StatusLabel(lastRun.Status)}";

    public string UpdatedText => $"upraveno {Item.Task.UpdatedAt.LocalDateTime:d. M. yyyy HH:mm}";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotRenaming))] private bool _isRenaming;
    [ObservableProperty] private string _renameText = "";
    public bool IsNotRenaming => !IsRenaming;
}

/// <summary>
/// Managing flows (owner, 2026-11-22: "chybí mi tam management flows… mazání, edit atd.", then all four parts): the
/// Úlohy page with every task, open / rename / copy / export / delete per task and import; the same copy, export and
/// delete in Továrna's task switcher; and graph edits with an undo (<see cref="GraphEdits"/>).
/// </summary>
public sealed partial class MainViewModel
{
    private const int MaxUndo = 50;
    private readonly Stack<FlowPlan> _undo = new();

    public ObservableCollection<TaskOverviewRow> TaskOverview { get; } = [];
    [ObservableProperty] private string _taskFilter = "";
    public bool IsTasksTab => SelectedTabIndex == 3;

    [RelayCommand] private void ShowTasks() => SelectedTabIndex = 3;

    /// <summary>Each task's newest run, read when the page opens; typing in the filter only filters (agy code review M-36).</summary>
    private Dictionary<string, RunRecord> _lastRuns = [];

    partial void OnTaskFilterChanged(string value) => ShowTaskOverview();

    /// <summary>The Úlohy page's rows, the current task saved first so its row is up to date.</summary>
    public void RefreshTaskOverview()
    {
        if (IsIdle) SelectedTaskItem.Task = TrySave(CaptureTask());
        _lastRuns = _runStore.List().GroupBy(r => r.TaskId).ToDictionary(g => g.Key, g => g.First());
        ShowTaskOverview();
    }

    private void ShowTaskOverview()
    {
        var runs = _lastRuns;
        var filter = TaskFilter.Trim();
        TaskOverview.Clear();
        foreach (var item in Tasks.OrderByDescending(t => t.Task.UpdatedAt))
        {
            if (filter.Length > 0
                && !item.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
                && !item.Task.RepoPath.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
                && !item.Task.TaskText.Contains(filter, StringComparison.CurrentCultureIgnoreCase))
                continue;
            TaskOverview.Add(new TaskOverviewRow(item, runs.GetValueOrDefault(item.Id), item == SelectedTaskItem));
        }
    }

    [RelayCommand]
    private void OpenTask(TaskOverviewRow? row)
    {
        if (row is null) return;
        SelectedTabIndex = 0; // before the switch: the page goes with the user into the task's workspace
        SelectedTaskItem = row.Item;
    }

    [RelayCommand]
    private static void StartRename(TaskOverviewRow? row)
    {
        if (row is null) return;
        row.RenameText = row.Name;
        row.IsRenaming = true;
    }

    [RelayCommand]
    private void FinishRename(TaskOverviewRow? row)
    {
        if (row is null) return;
        row.IsRenaming = false;
        var name = row.RenameText.Trim();
        if (name.Length == 0 || name == row.Name) return;
        if (row.Item == SelectedTaskItem) TaskName = name; // the switcher's name field does the rest
        else row.Item.Task = TrySave(row.Item.Task with { Name = name });
        RefreshTaskOverview();
    }

    /// <summary>A copy of the task (its flow, task text, repository and default tool); its runs stay with the original.</summary>
    [RelayCommand]
    private void DuplicateTask(TaskOverviewRow? row) => Duplicate(row?.Item ?? SelectedTaskItem);

    private void Duplicate(TaskItem item)
    {
        if (!IsIdle) { StatusText = "Kopii jde udělat, až doběhne flow nebo návrh."; return; }
        var source = item == SelectedTaskItem ? TrySave(CaptureTask()) : item.Task;
        item.Task = source;
        var copy = new TaskItem(TrySave(FlowFiles.Duplicate(source, Tasks.Select(t => t.Name))));
        Tasks.Insert(0, copy);
        StatusText = $"Vytvořena kopie „{copy.Name}“.";
        if (IsTasksTab) RefreshTaskOverview();
        else SelectedTaskItem = copy;
    }

    [RelayCommand]
    private Task DeleteTaskHereAsync(TaskOverviewRow? row) => DeleteAsync(row?.Item ?? SelectedTaskItem);

    private async Task DeleteAsync(TaskItem item)
    {
        if (!IsIdle) { StatusText = "Úlohu jde smazat, až doběhne flow nebo návrh."; return; }
        if (_shell.WorkspaceFor(item) is { } holder && holder != this)
        {
            StatusText = $"Úloha „{item.Name}“ je otevřená vedle ({(item.Activity.Length > 0 ? item.Activity : "má výsledek běhu")}); smazat ji jde, až tam skončí.";
            return;
        }
        var runs = _runStore.List(item.Id);
        var message = $"Smazat úlohu „{item.Name}“"
                      + (runs.Count > 0 ? $" a {runs.Count} záznamů jejích běhů" : "")
                      + "? Repozitář ani sessions nástrojů se tím nemění. Nejde vrátit; flow si můžeš nejdřív exportovat.";
        if (Ui is null || !await Ui.ConfirmAsync("Smazat úlohu", message)) return;
        foreach (var run in runs) _runStore.Delete(run.Id);
        ((IHistoryHost)this).DeleteTask(item);
        StatusText = $"Úloha „{item.Name}“ smazána.";
        RefreshTaskOverview();
    }

    [RelayCommand]
    private Task ExportTaskAsync(TaskOverviewRow? row) => ExportAsync(row?.Item ?? SelectedTaskItem);

    private async Task ExportAsync(TaskItem item)
    {
        if (Ui is null) return;
        var task = item == SelectedTaskItem && IsIdle ? TrySave(CaptureTask()) : item.Task;
        var path = await Ui.SaveFlowFileAsync(FlowFiles.FileName(task.Name));
        if (path is null) return;
        try
        {
            await File.WriteAllTextAsync(path, FlowFiles.Export(task));
            StatusText = $"Flow „{task.Name}“ uloženo do {path}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"Flow nejde uložit: {ex.Message}";
        }
    }

    /// <summary>A flow file becomes a new task in the current repository (the file carries no repository).</summary>
    [RelayCommand]
    private async Task ImportFlowAsync()
    {
        if (Ui is null) return;
        if (!IsIdle) { StatusText = "Importovat jde, až doběhne flow nebo návrh."; return; }
        var path = await Ui.OpenFlowFileAsync();
        if (path is null) return;
        FactoryTask task;
        try
        {
            if (new FileInfo(path).Length > FlowFiles.MaxBytes) throw new InvalidDataException("Soubor je na flow příliš velký.");
            task = FlowFiles.Import(await File.ReadAllTextAsync(path), RepoPath, Tasks.Select(t => t.Name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            StatusText = $"Flow nejde načíst: {ex.Message}";
            return;
        }
        SelectedTaskItem.Task = TrySave(CaptureTask());
        var item = new TaskItem(TrySave(task));
        Tasks.Insert(0, item);
        SelectedTaskItem = item;
        SelectedTabIndex = 0;
        StatusText = $"Importováno „{item.Name}“ ({task.Flow.Count} {NodeWord(task.Flow.Count)}) do repozitáře {(string.IsNullOrWhiteSpace(RepoPath) ? "(žádný; vyber ho)" : RepoPath)}. Nástroje a modely se ověří před spuštěním.";
    }

    [RelayCommand] private void DuplicateCurrentTask() => Duplicate(SelectedTaskItem);
    [RelayCommand] private Task ExportCurrentTaskAsync() => ExportAsync(SelectedTaskItem);
    [RelayCommand] private Task DeleteCurrentTaskAsync() => DeleteAsync(SelectedTaskItem);

    // ---------------------------------------------------------------- graph edits

    public bool CanUndo => _undo.Count > 0;

    /// <summary>Called before every structural change of the graph (add, delete, copy, link, clear, a new plan).</summary>
    private void RememberGraph()
    {
        _undo.Push(CurrentPlan());
        if (_undo.Count > MaxUndo)
        {
            var keep = _undo.Take(MaxUndo).Reverse().ToList();
            _undo.Clear();
            foreach (var plan in keep) _undo.Push(plan);
        }
        OnPropertyChanged(nameof(CanUndo));
        UndoGraphCommand.NotifyCanExecuteChanged();
    }

    private void ForgetGraphHistory()
    {
        _undo.Clear();
        OnPropertyChanged(nameof(CanUndo));
        UndoGraphCommand.NotifyCanExecuteChanged();
    }

    private bool CanUndoGraph() => CanUndo && IsIdle;

    [RelayCommand(CanExecute = nameof(CanUndoGraph))]
    private void UndoGraph()
    {
        if (!IsIdle || _undo.Count == 0) return;
        var selected = SelectedNode?.Id;
        LoadPlan(_undo.Pop());
        SelectedNode = Nodes.FirstOrDefault(n => n.Id == selected) ?? Nodes.LastOrDefault();
        OnPropertyChanged(nameof(CanUndo));
        UndoGraphCommand.NotifyCanExecuteChanged();
        StatusText = "Vráceno o krok zpět.";
    }

    /// <summary>A copy of the selected node right after it: same kind, tool, model, plan and dependencies.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveNode))]
    private void CopyNode()
    {
        if (!IsIdle || SelectedNode is not { } source) return;
        RememberGraph();
        var step = source.ToStep();
        var n = Nodes.Count + 1;
        while (Nodes.Any(x => x.Id == $"s{n}")) n++;
        var plan = CurrentPlan();
        var steps = plan.Steps.ToList();
        steps.Insert(steps.FindIndex(s => s.Id == source.Id) + 1, step with { Id = $"s{n}", Title = $"{step.Title} (kopie)" });
        LoadPlan(plan with { Steps = steps });
        SelectedNode = Nodes.FirstOrDefault(x => x.Id == $"s{n}");
    }

    [RelayCommand]
    private async Task ClearGraphAsync()
    {
        if (!IsIdle || Nodes.Count == 0 || Ui is null) return;
        if (!await Ui.ConfirmAsync("Vyčistit graf", $"Odebrat všech {Nodes.Count} {NodeWord(Nodes.Count)} z grafu? Jde to vrátit tlačítkem Zpět.", "Ano, vyčistit")) return;
        RememberGraph();
        LoadPlan(new FlowPlan(FlowSummary, []) { Brief = Brief }); // the refined task is about the task, not the graph
        StatusText = "Graf je prázdný. Přidej uzly, nech flow navrhnout, nebo vrať krok zpět.";
    }

    /// <summary>
    /// An arrow dragged in the graph from <paramref name="from"/> to <paramref name="to"/>: <paramref name="to"/> now
    /// waits for it (or no longer does, when it already did); nodes are reordered only as far as the new arrow needs.
    /// </summary>
    public void LinkNodes(FlowNodeViewModel from, FlowNodeViewModel to)
    {
        if (!IsIdle) { StatusText = "Graf jde upravovat, až doběhne flow nebo návrh."; return; }
        var deps = Nodes.ToDictionary(n => n.Id, n => (IReadOnlyList<string>)n.DependsOn.ToList());
        if (GraphEdits.ToggleDependency(deps, from.Id, to.Id) is not { } updated)
        {
            StatusText = from == to ? "" : $"„{from.Title}“ už na „{to.Title}“ čeká; šipka opačně by udělala kruh.";
            return;
        }
        RememberGraph();
        var removed = updated.Count < to.DependsOn.Count;
        deps[to.Id] = updated;
        var order = GraphEdits.Order([.. Nodes.Select(n => n.Id)], deps);
        var plan = CurrentPlan();
        var steps = order.Select(id => plan.Steps.First(s => s.Id == id))
            .Select(s => s.Id == to.Id ? s with { DependsOn = [.. updated] } : s).ToList();
        LoadPlan(plan with { Steps = steps });
        SelectedNode = Nodes.FirstOrDefault(n => n.Id == to.Id);
        StatusText = removed ? $"„{to.Title}“ už nečeká na „{from.Title}“." : $"„{to.Title}“ teď čeká na „{from.Title}“.";
    }
}
