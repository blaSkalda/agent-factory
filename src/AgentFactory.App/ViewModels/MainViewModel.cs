using System.Globalization;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AgentFactory.App.Services;
using AgentFactory.Core;
using AgentFactory.Core.Browser;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Git;
using AgentFactory.Core.Images;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Sessions;
using AgentFactory.Core.Updates;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentFactory.App.ViewModels;

/// <summary>What the view model needs from the window; keeps the view model free of control types.</summary>
public interface IUiServices
{
    Task<string?> PickFolderAsync(string? startFolder);
    /// <summary>Image files chosen by the user (full paths); empty when the dialog is cancelled.</summary>
    Task<IReadOnlyList<string>> PickImagesAsync(string? startFolder);
    /// <summary>A yes/no question before something that cannot be undone or is risky; false when the user declines.</summary>
    Task<bool> ConfirmAsync(string title, string message, string yes = "Ano, smazat");
    /// <summary>Where to save an exported flow; null when cancelled.</summary>
    Task<string?> SaveFlowFileAsync(string suggestedName);
    /// <summary>A flow file to import; null when cancelled.</summary>
    Task<string?> OpenFlowFileAsync();
}

public sealed partial class ImageRowViewModel : ObservableObject
{
    [ObservableProperty] private string _prompt = "";
    [ObservableProperty] private string _outputPath = "assets/image.png";
    /// <summary>Reference images, repository paths separated by commas (see <c>ImageReferences.Split</c>).</summary>
    [ObservableProperty] private string _references = "";
}

public sealed record EventRow(string Time, string Label, IBrush Badge, AgentEventKind Kind, string Text, string? StepId = null)
{
    public bool IsTool => Kind == AgentEventKind.Tool;
    public bool IsError => Kind == AgentEventKind.Error;
    public bool IsWarning => Kind == AgentEventKind.Warning;
    public bool IsSuccess => Kind == AgentEventKind.Success;
}

/// <summary>
/// Thin UI layer over the Core flow: the default tool proposes a graph of plans (<see cref="FlowPlanner"/>), the user
/// inspects and edits nodes, then <see cref="FlowRunner"/> executes it. Approval nodes come back here through
/// <see cref="IFlowGate"/>. No flow logic lives here.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IFlowGate, IHistoryHost, IDisposable
{
    /// <summary>
    /// The client for the image APIs and key probes. No redirects: .NET drops Authorization on a cross-host
    /// redirect but not a custom header like x-goog-api-key (audit GEM-17); no API used here redirects.
    /// </summary>
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(3) };
    private static readonly IBrush OrchestratorBadge = new SolidColorBrush(Color.Parse("#8A8F98"));
    private readonly StringBuilder _runLog = new();
    private readonly ProcessRunner _runner = new();
    /// <summary>Separate runner for CLI self-updates so closing the window does not corrupt a running npm/agy install.</summary>
    private readonly ProcessRunner _updateRunner = new();
    private readonly string? _git = ExecutableLocator.Find("git");
    private readonly Dictionary<string, Task<IReadOnlyList<ModelOption>>> _modelCache = [];
    private TaskCompletionSource<GateDecision>? _gate;
    /// <summary>One approval on screen at a time: parallel approval nodes are asked one after another.</summary>
    private readonly SemaphoreSlim _gateTurn = new(1, 1);
    private string? _preferredDefaultModel;
    private readonly TaskStore _taskStore = new(Path.Combine(AppSettings.Folder, "tasks"));
    private readonly RunStore _runStore = new(Path.Combine(AppSettings.Folder, "runs"));
    private readonly Dictionary<string, StepState> _runStates = [];
    /// <summary>Tool sessions the user opened in a terminal; the factory does not drive them meanwhile.</summary>
    private readonly OpenSessions _openSessions = new();
    private FactoryTask _currentTask = new();
    private bool _switchingTask;
    /// <summary>The past run the next "Spustit flow" continues ("Pokračovat od stavu" in Historie); null = a fresh run.</summary>
    private RunRecord? _resumeRun;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasResume))] private string _resumeText = "";
    public bool HasResume => ResumeText.Length > 0;

    /// <summary>The run in progress, as far as a checkpoint needs it; null while nothing runs.</summary>
    private sealed class ActiveRun(string id, FactoryTask task, FlowPlan plan, DateTimeOffset startedAt)
    {
        public string Id { get; } = id;
        public FactoryTask Task { get; } = task;
        /// <summary>The plan as it runs; a step-by-step run re-plans it after every layer.</summary>
        public FlowPlan Plan { get; set; } = plan;
        public DateTimeOffset StartedAt { get; } = startedAt;
        public string? ResumedFrom { get; set; }
        public RunProgress? Progress { get; set; }
        /// <summary>The diff after the newest finished node; checkpoints save it (an interrupted run keeps its work).</summary>
        public string Diff { get; set; } = "";
        public int DiffTake { get; set; }
    }
    private ActiveRun? _activeRun;

    /// <summary>The task's newest run when it stopped early: Továrna offers to continue it without a trip to Historie.</summary>
    private RunRecord? _resumeOffer;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasResumeOffer))] private string _resumeOfferText = "";
    public bool HasResumeOffer => ResumeOfferText.Length > 0;

    /// <summary>Set by the window once it exists.</summary>
    public IUiServices? Ui { get; set; }

    /// <summary>Průběh by session: log, images and the live browser of one node.</summary>
    public RunSessionsViewModel RunSessions { get; }

    public MainViewModel()
    {
        RunSessions = new RunSessionsViewModel(Events, GeneratedImages);
        _openSessions.Closed += id => Dispatcher.UIThread.Post(() =>
            StatusText = $"Terminál se session {id} je zavřený; továrna s ní zase může pracovat.");
        var context = PluginContext.Create(_runner, Http, SecretStore.Get, _updateRunner);
        var s = AppSettings.Load();
        foreach (var choice in s.ConsultChoices) _consultSaved[choice.PluginId] = choice;
        foreach (var plugin in PluginCatalog.Create(context))
        {
            var card = new PluginViewModel(plugin, _runner, OnPluginStatusChanged, !s.DisabledPlugins.Contains(plugin.Info.Id))
            {
                Confirm = (title, question) => Ui?.ConfirmAsync(title, question, "Ano") ?? Task.FromResult(false),
            };
            card.EnabledChanged += OnPluginEnabledChanged;
            Plugins.Add(card);
        }

        _repoPath = "";
        _taskText = "";
        _flowSummary = "";
        _taskName = "";

        // Tasks: a settings file from before session management becomes the first task.
        var tasks = _taskStore.List().ToList();
        if (tasks.Count == 0)
        {
            var name = string.IsNullOrWhiteSpace(s.RepoPath) ? "Úloha 1" : Path.GetFileName(s.RepoPath.TrimEnd('\\', '/'));
            tasks.Add(TrySave(new FactoryTask
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Úloha 1" : name,
                RepoPath = s.RepoPath, TaskText = s.TaskText, DefaultToolId = s.DefaultToolId, DefaultModel = s.DefaultModel,
                FlowSummary = s.FlowSummary, Flow = s.Flow,
            }));
        }
        foreach (var task in tasks) Tasks.Add(new TaskItem(task));
        _selectedTaskItem = Tasks.FirstOrDefault(t => t.Id == s.CurrentTaskId) ?? Tasks[0];

        DefaultModels.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ModelPickerViewModel.Value)) return;
            _preferredDefaultModel = DefaultModels.Value;
            OnPropertyChanged(nameof(TeamSummary));
        };
        Nodes.CollectionChanged += (_, _) => OnFlowChanged();
        ApplyTask(_selectedTaskItem.Task);

        InspectorWidth = Math.Clamp(s.InspectorWidth, MinInspectorWidth, 1600);
        (InspectorFloatLeft, InspectorFloatTop, InspectorFloatWidth, InspectorFloatHeight) =
            (s.InspectorFloatLeft, s.InspectorFloatTop, s.InspectorFloatWidth, s.InspectorFloatHeight);
        var agy = Plugins.Select(p => p.Plugin).OfType<AntigravityPlugin>().FirstOrDefault();
        Limits = new LimitsViewModel(s, agy is null ? null : agy.UsageAsync);
        Limits.Monitor.Changed += (_, _) => Dispatcher.UIThread.Post(RefreshEstimates);
        Limits.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(LimitsViewModel.IsEnabled) or nameof(LimitsViewModel.Threshold)) RefreshEstimates();
        };
        LoadSpendHistory();
        Updates = new UpdatesViewModel(Plugins.Select(p => p.Plugin).ToList(), _runner, s.AutoUpdate, s.LastToolUpdate, () => IsIdle, OnToolsUpdatedAsync);
        Updates.Tools.IsEnabled = plugin => Plugins.FirstOrDefault(p => p.Plugin == plugin)?.IsEnabled ?? true;
        Remote = new RemoteViewModel(this, s);
    }

    public UpdatesViewModel Updates { get; }

    private HistoryViewModel? _history;
    /// <summary>The Historie tab: past runs, follow-ups on a node's session, tool session cleanup.</summary>
    public HistoryViewModel History => _history ??= new HistoryViewModel(_runStore, this);

    // ---------------------------------------------------------------- tasks (session management)

    /// <summary>The user's tasks; the selected one is what Továrna edits and runs.</summary>
    public ObservableCollection<TaskItem> Tasks { get; } = [];

    [ObservableProperty] private TaskItem _selectedTaskItem;
    [ObservableProperty] private string _taskName;

    private FactoryTask TrySave(FactoryTask task)
    {
        try { return _taskStore.Save(task); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return task; }
    }

    /// <summary>Loads a task into the editor (repository, task text, default tool and model, graph).</summary>
    private void ApplyTask(FactoryTask task)
    {
        _switchingTask = true;
        CancelResume(); // a resume belongs to the task (and repository) it was opened in
        ForgetGraphHistory(); // undo belongs to the graph it was recorded on
        try
        {
            _currentTask = task;
            TaskName = task.Name;
            RepoPath = task.RepoPath;
            TaskText = task.TaskText;
            _preferredDefaultModel = string.IsNullOrWhiteSpace(task.DefaultModel) ? null : task.DefaultModel;
            var tool = Plugins.FirstOrDefault(p => p.Info.Id == task.DefaultToolId && p.Info.Can(Capability.Plan))
                       ?? Plugins.FirstOrDefault(p => p.Info.Id == ClaudeCodePlugin.Id) ?? Plugins.FirstOrDefault(p => p.Info.Can(Capability.Plan));
            if (DefaultTool == tool) _ = LoadDefaultModelsAsync(); else DefaultTool = tool;
            FlowNotes.Clear();
            LoadPlan(new FlowPlan(task.FlowSummary, task.Flow) { Brief = task.Brief });
            LoadRefinements(task);
            Stepwise = task.Stepwise;
            Events.Clear();
            GeneratedImages.Clear();
            _runImages.Clear();
            DiffText = "";
            CostText = "";
        }
        finally
        {
            _switchingTask = false;
        }
        RefreshResumeOffer();
    }

    /// <summary>
    /// Looks at what the current task's last run left (owner, 2026-11-20: "načte co bylo udělané a může se pokračovat
    /// od chyby / přerušení"): when it failed, was stopped, declined or cut short by the app closing, a banner above
    /// "Spustit flow" says what is done and offers to continue.
    /// </summary>
    private void RefreshResumeOffer()
    {
        _resumeOffer = null;
        var text = "";
        if (!HasResume && !IsRunning)
        {
            try { _resumeOffer = RunResume.Offer(_runStore.List(_currentTask.Id), RepoPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* no readable history: simply no offer */ }
            // What continuing would really skip (an analysis whose report was not saved runs again): no empty promise.
            List<string> done = [];
            try { if (_resumeOffer is { } found) done = RunResume.Build(found, found.Plan, _runStore.Handoffs(found.Id)).Done.Order(StringComparer.Ordinal).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* no readable handoffs: nothing to promise, no offer */ }
            if (done.Count == 0) _resumeOffer = null;
            if (_resumeOffer is { } run)
            {
                var error = (run.Error ?? "").Trim();
                if (error.Length > 160) error = error[..160] + "…";
                var how = run.Status switch
                {
                    RunStatus.Canceled => "byl zastaven",
                    RunStatus.NotApproved => "skončil bez schválení",
                    RunStatus.Interrupted => "nedoběhl (aplikace byla zavřena nebo spadla)",
                    _ => "skončil chybou" + (error.Length == 0 ? "" : ": " + error),
                };
                text = $"Poslední běh ({run.StartedAt.LocalDateTime:d. M. HH:mm}) {how}. Hotovo z něj: {string.Join(", ", done)} "
                       + $"({done.Count} z {run.Nodes.Count} uzlů). Pokračování hotové uzly přeskočí; „Spustit flow“ pustí všechno znovu.";
            }
        }
        ResumeOfferText = text;

        // The task's newest run that ended and left handoffs can seed the next flow.
        _followUpSource = null;
        if (!IsRunning)
        {
            try
            {
                _followUpSource = _runStore.List(_currentTask.Id).OrderByDescending(r => r.StartedAt)
                    .FirstOrDefault(r => r.Status != RunStatus.Interrupted && r.Nodes.Any(n => n.FinalState == StepState.Done));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* no readable history: no follow-up button */ }
        }
        FollowUpSourceText = _followUpSource is { } source
            ? $"Navrhne nový flow (nová úloha) podle výsledků běhu z {source.StartedAt.LocalDateTime:d. M. HH:mm}: výchozí nástroj dostane předávky uzlů, tvoje schválení a poznámky a původní zadání. Předávky se uloží do .agent-factory/previous, aby je nové uzly mohly číst."
            : "";
    }

    private RunRecord? _followUpSource;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasFollowUpSource))] private string _followUpSourceText = "";
    public bool HasFollowUpSource => FollowUpSourceText.Length > 0;

    [RelayCommand]
    private Task PlanFollowUpFromLastRun() => _followUpSource is { } run ? PlanFollowUpAsync(run) : Task.CompletedTask;

    void IHistoryHost.PlanFollowUp(RunRecord run) => _ = PlanFollowUpAsync(run);

    /// <summary>
    /// A new task for the next step after <paramref name="run"/> (<see cref="FollowUpFlow"/>): same repository, its task
    /// text built from the run's handoffs, and the default tool asked to plan its flow right away. The old task and its
    /// history stay as they are.
    /// </summary>
    private async Task PlanFollowUpAsync(RunRecord run)
    {
        if (!IsIdle) { StatusText = "Navazující flow jde navrhnout, až doběhne flow nebo návrh."; return; }
        var handoffs = _runStore.Handoffs(run.Id);
        string folder;
        try { folder = FollowUpFlow.WritePrevious(run.RepoPath, run.Id, handoffs); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusText = $"Předávky předchozího běhu nejde uložit do repozitáře: {ex.Message}";
            return;
        }

        SelectedTaskItem.Task = TrySave(CaptureTask());
        var name = FollowUpFlow.NextTaskName(run.TaskName, Tasks.Select(t => t.Name));
        var task = TrySave(new FactoryTask
        {
            Name = name,
            RepoPath = run.RepoPath,
            TaskText = FollowUpFlow.TaskText(run, handoffs, folder, null),
            DefaultToolId = DefaultTool?.Info.Id ?? "",
            DefaultModel = _preferredDefaultModel ?? "",
        });
        var item = new TaskItem(task);
        Tasks.Insert(0, item);
        _switchingTask = true; // no automatic basic flow: the planner is about to propose the real one
        try { SelectedTaskItem = item; }
        finally { _switchingTask = false; }
        ApplyTask(task);
        SelectedTabIndex = 0;
        StatusText = $"Navazující úloha „{name}“: výchozí nástroj navrhuje flow podle výsledků běhu z {run.StartedAt.LocalDateTime:d. M. HH:mm}…";
        if (SuggestFlowCommand.CanExecute(null)) await SuggestFlowCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void AcceptResumeOffer()
    {
        if (_resumeOffer is { } run) ((IHistoryHost)this).ResumeRun(run);
    }

    /// <summary>The editor's state as the current task.</summary>
    private FactoryTask CaptureTask() => _currentTask with
    {
        Name = string.IsNullOrWhiteSpace(TaskName) ? _currentTask.Name : TaskName.Trim(),
        RepoPath = RepoPath,
        TaskText = TaskText,
        DefaultToolId = DefaultTool?.Info.Id ?? "",
        DefaultModel = _preferredDefaultModel ?? "",
        FlowSummary = FlowSummary,
        Brief = Brief,
        BriefTaskText = _briefTaskText,
        Refinements = [.. Refinements.Select(r => r.Turn)],
        Stepwise = Stepwise,
        Flow = CurrentPlan().Steps.ToList(),
    };

    partial void OnSelectedTaskItemChanged(TaskItem? oldValue, TaskItem newValue)
    {
        if (_switchingTask || newValue is null || oldValue == newValue) return;
        if (!IsIdle)
        {
            // Switching mid-run would swap the graph the run is drawing into; come back to the running task.
            Dispatcher.UIThread.Post(() => { _switchingTask = true; SelectedTaskItem = oldValue!; _switchingTask = false; });
            StatusText = "Mezi úlohami jde přepnout, až doběhne flow nebo návrh.";
            return;
        }
        if (oldValue is not null) oldValue.Task = TrySave(CaptureTask());
        ApplyTask(newValue.Task);
        StatusText = $"Úloha „{newValue.Name}“.";
        if (Nodes.Count == 0 && DefaultTool is { IsReady: true }) _ = UseBasicFlowAsync();
    }

    partial void OnTaskNameChanged(string value)
    {
        if (_switchingTask || SelectedTaskItem is null || string.IsNullOrWhiteSpace(value)) return;
        SelectedTaskItem.Task = SelectedTaskItem.Task with { Name = value.Trim() };
        _currentTask = _currentTask with { Name = value.Trim() };
    }

    /// <summary>A new, empty task next to the others; the current one is saved first.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void NewTask()
    {
        SelectedTaskItem.Task = TrySave(CaptureTask());
        var n = Tasks.Count + 1;
        while (Tasks.Any(t => t.Name == $"Úloha {n}")) n++;
        var task = TrySave(new FactoryTask
        {
            Name = $"Úloha {n}",
            RepoPath = RepoPath,
            DefaultToolId = DefaultTool?.Info.Id ?? "",
            DefaultModel = _preferredDefaultModel ?? "",
        });
        var item = new TaskItem(task);
        Tasks.Insert(0, item);
        SelectedTaskItem = item;
    }

    // ---------------------------------------------------------------- IHistoryHost

    string? IHistoryHost.GitExecutable => _git;
    string? IHistoryHost.CodexExecutable => ExecutableLocator.Find("codex");
    IProcessRunner IHistoryHost.Runner => _runner;
    IReadOnlyList<PluginViewModel> IHistoryHost.AllPlugins => Plugins;
    void IHistoryHost.SetFollowUpBusy(bool busy) => IsFollowingUp = busy;
    void IHistoryHost.ShowStatus(string text) => StatusText = text;
    Task<IDisposable> IHistoryHost.UseToolsAsync(CancellationToken ct) => UseToolsAsync(ct);
    Task<bool> IHistoryHost.ConfirmAsync(string title, string message, string yes) => Ui?.ConfirmAsync(title, message, yes) ?? Task.FromResult(false);

    ICodeAgent IHistoryHost.CreateFollowUpAgent(string pluginId) =>
        new AppFlowTools(Plugins.ToList(), Updates.Tools).Implementer(new FlowStep { Id = "follow-up", Kind = StepKind.Implement, PluginId = pluginId });

    /// <summary>Opens a past run in Továrna: its task (recreated if deleted since), its graph and task text.</summary>
    void IHistoryHost.OpenInFactory(RunRecord run)
    {
        if (!IsIdle) { StatusText = "Do Továrny jde běh otevřít, až doběhne flow nebo návrh."; return; }
        var item = Tasks.FirstOrDefault(t => t.Id == run.TaskId);
        if (item is null)
        {
            item = new TaskItem(TrySave(new FactoryTask { Id = run.TaskId.Length > 0 ? run.TaskId : StoreIdFallback(), Name = run.TaskName }));
            Tasks.Insert(0, item);
        }
        SelectedTaskItem = item;
        _switchingTask = true;
        try
        {
            RepoPath = run.RepoPath;
            TaskText = run.TaskText;
            LoadPlan(run.Plan with { Brief = Brief }); // the run record keeps no brief; the task's stays
            foreach (var node in Nodes)
            {
                var record = run.Nodes.FirstOrDefault(n => n.StepId == node.Id);
                node.Usage = record?.Usage;
                node.State = record?.FinalState ?? StepState.Pending;
                node.SessionId = record is { SessionDeleted: false } ? record.SessionId : null;
            }
            RefreshRunUsage();
            DiffText = _runStore.ReadDiff(run.Id);
            _runImages.Clear();
            var sessions = run.Nodes.Where(n => n.SessionId is not null && !n.SessionDeleted).ToDictionary(n => n.StepId, n => n.SessionId!);
            RefreshImages(run.Images, sessions);
            if (RunDiffs.NeedsRecovery(run, DiffText) && _git is { } git) _ = RecoverDiffAsync(run, git, sessions);
        }
        finally
        {
            _switchingTask = false;
        }
        SelectedTabIndex = 0;
        CancelResume();
        RefreshResumeOffer();
        StatusText = $"Otevřen běh z {run.StartedAt.LocalDateTime:d. M. HH:mm}: graf a zadání jsou v Továrně, můžeš ho upravit a spustit znovu.";
    }

    /// <summary>
    /// Opens a past run in Továrna set to continue: "Spustit flow" then skips the nodes that finished (with an unchanged
    /// plan) and restores their handoffs. The user may first switch the failed node to another tool or model.
    /// </summary>
    void IHistoryHost.ResumeRun(RunRecord run)
    {
        if (!IsIdle) { StatusText = "Pokračovat jde, až doběhne flow nebo návrh."; return; }
        ((IHistoryHost)this).OpenInFactory(run);
        var preview = RunResume.Build(run, CurrentPlan(), _runStore.Handoffs(run.Id));
        if (preview.Done.Count == 0)
        {
            StatusText = "Z tohohle běhu nejde nic převzít (žádný uzel nedoběhl), spusť ho znovu celý.";
            return;
        }
        _resumeRun = run;
        _resumeRerun.Clear();
        ResumeOfferText = "";
        foreach (var node in Nodes) (node.CanRerun, node.Rerun) = (preview.Done.Contains(node.Id), false);
        ApplyResumePreview();
        StatusText = $"Běh z {run.StartedAt.LocalDateTime:d. M. HH:mm} je připravený k pokračování od stavu, ve kterém skončil. Spusť flow.";
    }

    /// <summary>Nodes of the continued run the user chose to run again (<see cref="ToggleRerun"/>).</summary>
    private readonly HashSet<string> _resumeRerun = [];

    /// <summary>Shows what continuing will skip and what runs, with the user's rerun choices applied.</summary>
    private void ApplyResumePreview()
    {
        if (_resumeRun is not { } run) return;
        var preview = RunResume.Build(run, CurrentPlan(), _runStore.Handoffs(run.Id), _resumeRerun);
        foreach (var node in Nodes) node.State = preview.Done.Contains(node.Id) ? StepState.Done : StepState.Pending;
        var rest = Nodes.Where(n => !preview.Done.Contains(n.Id)).Select(n => n.Id).ToList();
        ResumeText = $"Pokračování běhu z {run.StartedAt.LocalDateTime:d. M. HH:mm} od stavu, ve kterém skončil: "
                     + (preview.Done.Count > 0 ? $"hotové uzly {string.Join(", ", preview.Done)} se přeskočí, " : "nic se nepřeskočí, ")
                     + (rest.Count > 0 ? $"poběží {string.Join(", ", rest)}." : "nic nepoběží, všechno je hotové. Vyber uzel a dej „Spustit znovu“.")
                     + " Hotový uzel můžeš v panelu uzlu pustit znovu; u padlého můžeš před spuštěním změnit nástroj nebo model.";
        RefreshEstimates();
    }

    /// <summary>Runs a finished node of the continued run again (with everything after it), or takes its result back.</summary>
    [RelayCommand]
    private void ToggleRerun(FlowNodeViewModel? node)
    {
        if (node is not { CanRerun: true } || _resumeRun is null || !IsIdle) return;
        node.Rerun = !node.Rerun;
        if (node.Rerun) _resumeRerun.Add(node.Id); else _resumeRerun.Remove(node.Id);
        ApplyResumePreview();
    }

    [RelayCommand]
    private void CancelResume()
    {
        if (_resumeRun is null && ResumeText.Length == 0) return;
        _resumeRun = null;
        _resumeRerun.Clear();
        ResumeText = "";
        foreach (var node in Nodes) (node.CanRerun, node.Rerun, node.State) = (false, false, node.State == StepState.Done ? StepState.Pending : node.State);
        RefreshResumeOffer();
    }

    private static string StoreIdFallback() => $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";

    void IHistoryHost.DeleteTask(TaskItem task)
    {
        try { _taskStore.Delete(task.Id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StatusText = $"Úlohu nejde smazat: {ex.Message}"; return; }
        var wasCurrent = task == SelectedTaskItem;
        Tasks.Remove(task);
        if (Tasks.Count == 0) Tasks.Add(new TaskItem(TrySave(new FactoryTask { Name = "Úloha 1", DefaultToolId = DefaultTool?.Info.Id ?? "" })));
        if (wasCurrent)
        {
            _switchingTask = true;
            SelectedTaskItem = Tasks[0];
            _switchingTask = false;
            ApplyTask(Tasks[0].Task);
        }
    }

    // ---------------------------------------------------------------- state

    public ObservableCollection<PluginViewModel> Plugins { get; } = [];
    public IEnumerable<PluginViewModel> Planners => Plugins.Where(p => p.Info.Can(Capability.Plan));
    public ModelPickerViewModel DefaultModels { get; } = new();
    /// <summary>Pluginy → Limity předplatných: wait for a plan window's reset before a tool runs it dry.</summary>
    public LimitsViewModel Limits { get; }

    public ObservableCollection<FlowNodeViewModel> Nodes { get; } = [];
    public ObservableCollection<string> FlowNotes { get; } = [];
    public ObservableCollection<EventRow> Events { get; } = [];
    /// <summary>Every image the run produced (<see cref="RunImages"/>): images nodes, files in the diff, Codex and Antigravity sessions.</summary>
    public ObservableCollection<GeneratedImage> GeneratedImages { get; } = [];

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RunCommand))] private string _repoPath;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(SuggestFlowCommand))] private string _taskText;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TeamWarning), nameof(TeamSummary))] private PluginViewModel? _defaultTool;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelection))] private FlowNodeViewModel? _selectedNode;
    [ObservableProperty] private string _flowSummary;
    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private int _rightTabIndex;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsIdle))] [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(SuggestFlowCommand), nameof(UseBasicFlowCommand), nameof(NewTaskCommand))]
    private bool _isRunning;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsIdle))] [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(SuggestFlowCommand), nameof(UseBasicFlowCommand), nameof(NewTaskCommand))]
    private bool _isPlanning;

    partial void OnIsRunningChanged(bool value) => OnIdleChanged();
    partial void OnIsPlanningChanged(bool value) => OnIdleChanged();

    private void OnIdleChanged()
    {
        Updates?.IdleChanged();
        RefreshEstimates(); // the forecast shows only while nothing runs
        RefineFlowCommand.NotifyCanExecuteChanged();
    }
    partial void OnIsFollowingUpChanged(bool value) => Updates?.IdleChanged();
    [ObservableProperty] private string _statusText = "Připraveno.";
    [ObservableProperty] private string _diffText = "";

    private const string DefaultApprovalQuestion =
        "Flow čeká na tebe. Změny najdeš v záložce Diff. Co sem napíšeš, dostanou další kroky v předávce: při schválení jako tvoje odpovědi a poznámky, při vrácení jako co opravit.";

    /// <summary>What the waiting node asks: the approval text, or a review out of rounds asking whether to go on.</summary>
    [ObservableProperty] private string _approvalQuestion = DefaultApprovalQuestion;
    [ObservableProperty] private string _costText = "";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsAwaitingApproval))] private FlowNodeViewModel? _pendingApproval;
    [ObservableProperty] private string _approvalFeedback = "";

    /// <summary>A follow-up on a past node's session is running (Historie): no run, plan or task switch meanwhile.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsIdle))] [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(SuggestFlowCommand), nameof(UseBasicFlowCommand), nameof(NewTaskCommand))]
    private bool _isFollowingUp;

    public bool IsIdle => !IsRunning && !IsPlanning && !IsFollowingUp;
    public bool HasSelection => SelectedNode is not null;
    public bool IsAwaitingApproval => PendingApproval is not null;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Bound from XAML, which needs an instance property.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S2325", Justification = "Bound from XAML, which needs an instance property.")]
    public string AppVersion => MainWindow.AppVersion;
    public bool IsFactoryTab => SelectedTabIndex == 0;
    public bool IsPluginsTab => SelectedTabIndex == 1;
    public bool IsHistoryTab => SelectedTabIndex == 2;

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsFactoryTab));
        OnPropertyChanged(nameof(IsPluginsTab));
        OnPropertyChanged(nameof(IsHistoryTab));
        OnPropertyChanged(nameof(IsTasksTab));
        if (value == 2) History.Refresh();
        if (value == 3) RefreshTaskOverview();
        if (value == 1) _ = Limits.RefreshAgyAsync(force: false, CancellationToken.None); // the card shows agy's windows
    }

    /// <summary>What blocks a run, in one sentence; empty when every node's tool is connected.</summary>
    public string TeamWarning
    {
        get
        {
            var missing = Nodes.Where(n => n.HasTool && n.Plugin is { IsReady: false }).Select(n => n.Plugin!.Name)
                .Concat(DefaultTool is { IsReady: false } d ? [d.Name] : [])
                .Distinct().ToList();
            return missing.Count == 0 ? "" : $"Nepřipojeno: {string.Join(", ", missing)}.";
        }
    }

    public string TeamSummary =>
        $"Flow: {Nodes.Count} {NodeWord(Nodes.Count)}   ·   Výchozí nástroj: {DefaultTool?.Name ?? "—"} ({DefaultModels.Selected?.Label ?? "výchozí model"})";

    /// <summary>Czech plural: 1 uzel, 2–4 uzly, 0 and 5+ uzlů.</summary>
    public static string NodeWord(int count) => Czech.Plural(count, "uzel", "uzly", "uzlů");

    private void OnFlowChanged()
    {
        OnPropertyChanged(nameof(TeamWarning));
        OnPropertyChanged(nameof(TeamSummary));
        RunCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowRefine));
        RefreshEstimates();
    }

    private int _probingCount;

    private void OnPluginEnabledChanged(PluginViewModel plugin)
    {
        lock (_modelCache) _modelCache.Clear();
        StatusText = plugin.IsEnabled
            ? $"{plugin.Name} je zapnutý."
            : $"{plugin.Name} je vypnutý: uzly s ním při spuštění převezme výchozí nástroj.";
        SaveSettings();
    }

    private void OnPluginStatusChanged()
    {
        lock (_modelCache) _modelCache.Clear(); // a fresh sign-in can change the model list (agy lists only when signed in)
        OnPropertyChanged(nameof(TeamWarning));
        SyncConsultChoices(reloadModels: true);
        // One card's "Ověřit" or a finished sign-in: reload the pickers now. A batch probe reloads once at its end instead.
        if (_probingCount == 0) _ = ReloadModelsAsync();
    }

    // ---------------------------------------------------------------- models

    private static Capability PrimaryCapability(PluginViewModel plugin) =>
        plugin.Info.Can(Capability.Implement) ? Capability.Implement : Capability.Images;

    /// <summary>
    /// One model list per plugin and capability, shared by every node and the planner's catalog. A timeout or I/O
    /// error yields an empty list without throwing (never crashes startup or turns into "Zastaveno") and is not
    /// cached, so the next call tries again.
    /// </summary>
    private Task<IReadOnlyList<ModelOption>> ModelsFor(PluginViewModel plugin, Capability capability)
    {
        var key = $"{plugin.Info.Id}:{capability}";
        lock (_modelCache)
        {
            if (_modelCache.TryGetValue(key, out var existing) && !existing.IsFaulted && !existing.IsCanceled)
                return existing;

            Task<IReadOnlyList<ModelOption>>? created = null;
            created = LoadAsync();
            _modelCache[key] = created;
            return created;

            async Task<IReadOnlyList<ModelOption>> LoadAsync()
            {
                try
                {
                    return await Task.Run(async () =>
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                        return await plugin.Plugin.ListModelsAsync(capability, timeout.Token);
                    });
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    lock (_modelCache)
                    {
                        if (_modelCache.TryGetValue(key, out var current) && ReferenceEquals(current, created))
                            _modelCache.Remove(key);
                    }
                    return [];
                }
            }
        }
    }

    private Task LoadNodeModelsAsync(FlowNodeViewModel node, string? preferred)
    {
        if (node.Plugin is not { } plugin || FlowStep.CapabilityFor(node.Kind) is not { } capability)
            return node.Models.LoadAsync(null, null);
        return node.Models.LoadAsync(() => ModelsFor(plugin, capability), preferred);
    }

    private Task LoadDefaultModelsAsync() =>
        DefaultTool is { } tool
            ? DefaultModels.LoadAsync(() => ModelsFor(tool, Capability.Implement), _preferredDefaultModel)
            : DefaultModels.LoadAsync(null, null);

    partial void OnDefaultToolChanged(PluginViewModel? value) => _ = LoadDefaultModelsAsync();

    private async Task<IReadOnlyList<ToolOffer>> OffersAsync()
    {
        var offers = new List<ToolOffer>();
        foreach (var plugin in Plugins.Where(p => p.IsEnabled))
            offers.Add(ToolOffer.From(plugin.Info, plugin.IsReady, await ModelsFor(plugin, PrimaryCapability(plugin))));
        return offers;
    }

    // ---------------------------------------------------------------- startup

    /// <summary>Checks every plugin at startup and sends the user to Pluginy when the flow cannot run.</summary>
    public async Task StartupAsync()
    {
        try
        {
            await ProbeAllAsync();
            if (Nodes.Count == 0 && DefaultTool is { IsReady: true })
                await UseBasicFlowAsync();
            if (TeamWarning.Length > 0)
            {
                SelectedTabIndex = 1;
                StatusText = TeamWarning + " Připoj nástroje v záložce Pluginy.";
            }
            _ = Updates.StartAsync(message => StatusText = message);
        }
        catch (Exception ex)
        {
            StatusText = $"Chyba při startu: {ex.Message}";
        }
    }

    /// <summary>A tool got a new version: re-check it and reload its models once at the end (a new CLI can bring new ones).</summary>
    private async Task OnToolsUpdatedAsync(IReadOnlyList<IPlugin> changed)
    {
        _probingCount++;
        try { await Task.WhenAll(Plugins.Where(p => changed.Contains(p.Plugin)).Select(p => p.ProbeAsync())); }
        finally { _probingCount--; }
        await ReloadModelsAsync();
    }

    /// <summary>
    /// An exe cannot be replaced while it runs: a plan or a run waits for a running update batch, then holds the
    /// tools (the returned handle) so no batch starts until it is disposed.
    /// </summary>
    private async Task<IDisposable> UseToolsAsync(CancellationToken ct)
    {
        if (Updates.Tools.IsBusy) StatusText = "Čekám, než doběhne aktualizace nástrojů…";
        return await Updates.Tools.UseAsync(ct);
    }

    private Task ReloadModelsAsync()
    {
        lock (_modelCache) _modelCache.Clear();
        return Task.WhenAll(Nodes.Select(n => LoadNodeModelsAsync(n, n.Models.Value)).Append(LoadDefaultModelsAsync()));
    }

    [RelayCommand]
    private async Task ProbeAllAsync()
    {
        _probingCount++;
        try { await Task.WhenAll(Plugins.Select(p => p.ProbeAsync())); }
        finally { _probingCount--; }
        await ReloadModelsAsync();
    }

    [RelayCommand] private void ShowPlugins() => SelectedTabIndex = 1;
    [RelayCommand] private void ShowFactory() => SelectedTabIndex = 0;
    [RelayCommand] private void ShowHistory() => SelectedTabIndex = 2;

    [RelayCommand]
    private async Task BrowseRepoAsync()
    {
        if (Ui is null) return;
        var folder = await Ui.PickFolderAsync(Directory.Exists(RepoPath) ? RepoPath : null);
        if (folder is not null) RepoPath = folder;
    }

    [RelayCommand]
    private void OpenRepo()
    {
        if (Directory.Exists(RepoPath)) OpenFolder(RepoPath);
    }

    // ---------------------------------------------------------------- the graph

    /// <summary>Replaces the graph with <paramref name="plan"/> (already validated, or straight from settings).</summary>
    public void LoadPlan(FlowPlan plan)
    {
        SelectedNode = null;
        foreach (var old in Nodes) old.PropertyChanged -= OnNodePropertyChanged; // replaced nodes must not stay wired
        Nodes.Clear();
        var byId = new Dictionary<string, FlowNodeViewModel>();
        foreach (var step in plan.Steps)
        {
            // Ids must be unique (the graph and the run key nodes by id); a damaged settings.json may repeat one.
            var id = step.Id;
            if (string.IsNullOrWhiteSpace(id) || byId.ContainsKey(id))
            {
                var n = byId.Count + 1;
                while (byId.ContainsKey($"s{n}") || plan.Steps.Any(s => s.Id == $"s{n}")) n++;
                id = $"s{n}";
            }
            var node = NodeFrom(step, id, byId);
            byId[id] = node;
            Nodes.Add(node);
        }
        FlowSummary = plan.Summary;
        Brief = plan.Brief;
        SelectedNode = Nodes.FirstOrDefault();
        RunSessions.Load(Nodes);
    }

    /// <summary>A node view model for <paramref name="step"/>; dependencies and the loop resolve against <paramref name="byId"/> (the nodes before it).</summary>
    private FlowNodeViewModel NodeFrom(FlowStep step, string id, Dictionary<string, FlowNodeViewModel> byId)
    {
        var node = CreateNode(id, step.Kind, Plugins.FirstOrDefault(p => p.Info.Id == step.PluginId));
        node.Title = step.Title;
        node.Instruction = step.Instruction;
        node.Reason = step.Reason;
        node.Mode = step.Mode;
        node.Browser = step.Browser;
        node.Expected = step.Expected;
        node.Sketch = step.Sketch;
        node.DependsOn = step.DependsOn.Where(byId.ContainsKey).ToList();
        foreach (var image in step.Images)
            node.ImageRows.Add(new ImageRowViewModel
            {
                Prompt = image.Prompt,
                OutputPath = image.OutputPath,
                References = string.Join(", ", image.References),
            });
        if (step.LoopTo is { } loop && byId.TryGetValue(loop, out var target)) node.LoopTo = target;
        _ = LoadNodeModelsAsync(node, step.Model);
        return node;
    }

    private FlowNodeViewModel CreateNode(string id, StepKind kind, PluginViewModel? plugin)
    {
        var capability = FlowStep.CapabilityFor(kind);
        var options = capability is { } c ? Plugins.Where(p => p.Info.Can(c)).ToList() : [];
        var node = new FlowNodeViewModel(id, kind, options) { Plugin = plugin is not null && options.Contains(plugin) ? plugin : null };
        node.PropertyChanged += OnNodePropertyChanged;
        node.Models.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ModelPickerViewModel.Value)) RefreshEstimates(); };
        return node;
    }

    private void OnNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not FlowNodeViewModel node) return;
        if (e.PropertyName == nameof(FlowNodeViewModel.Plugin))
        {
            node.Models.Reset();
            _ = LoadNodeModelsAsync(node, null);
            OnFlowChanged();
        }
        // A title change needs no inspector refresh: the choices bind to the node view models, so their titles
        // update live, and the node's own context text does not show its own title.
    }

    public FlowPlan CurrentPlan() => new(FlowSummary, Nodes.Select(n => n.ToStep()).ToList()) { Brief = Brief };

    partial void OnSelectedNodeChanged(FlowNodeViewModel? oldValue, FlowNodeViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
        RefreshInspectorChoices();
        RemoveNodeCommand.NotifyCanExecuteChanged();
        CopyNodeCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The inspector's checkboxes (earlier nodes it may wait for) and loop targets (earlier implementers).</summary>
    private void RefreshInspectorChoices()
    {
        if (SelectedNode is not { } node) return;
        RefreshContext(node);
        var earlier = Nodes.TakeWhile(n => n != node).ToList();
        node.DependencyChoices.Clear();
        foreach (var candidate in earlier)
            node.DependencyChoices.Add(new DependencyChoice(candidate, node.DependsOn.Contains(candidate.Id), () =>
            {
                node.DependsOn = node.DependencyChoices.Where(d => d.IsChecked).Select(d => d.Node.Id).ToList();
                RefreshContext(node);
            }));

        var loopTarget = node.LoopTo;
        node.LoopOptions.Clear();
        foreach (var candidate in earlier.Where(n => n.Kind == StepKind.Implement)) node.LoopOptions.Add(candidate);
        node.LoopTo = loopTarget is not null && node.LoopOptions.Contains(loopTarget) ? loopTarget : node.LoopOptions.LastOrDefault();
    }

    [RelayCommand]
    private void AddNode(string kindName)
    {
        if (!Enum.TryParse<StepKind>(kindName, out var kind)) return;
        RememberGraph();
        var n = Nodes.Count + 1;
        while (Nodes.Any(x => x.Id == $"s{n}")) n++;

        PluginViewModel? plugin = null;
        if (FlowStep.CapabilityFor(kind) is { } capability)
            plugin = DefaultTool is { } d && d.Info.Can(capability) ? d
                : Plugins.FirstOrDefault(p => p.Info.Can(capability) && p.IsReady) ?? Plugins.FirstOrDefault(p => p.Info.Can(capability));

        var node = CreateNode($"s{n}", kind, plugin);
        node.Title = FlowValidator.KindLabel(kind);
        var after = SelectedNode ?? Nodes.LastOrDefault();
        if (after is not null && kind != StepKind.Images) node.DependsOn = [after.Id];
        if (kind == StepKind.Images) node.ImageRows.Add(new ImageRowViewModel { OutputPath = $"assets/image-{n}.png" });
        Nodes.Add(node);
        _ = LoadNodeModelsAsync(node, plugin == DefaultTool ? DefaultModels.Value : null);
        SelectedNode = node;
    }

    private bool CanRemoveNode() => SelectedNode is not null;

    [RelayCommand(CanExecute = nameof(CanRemoveNode))]
    private void RemoveNode()
    {
        if (SelectedNode is not { } node) return;
        RememberGraph();
        var index = Nodes.IndexOf(node);
        foreach (var other in Nodes)
        {
            if (other.DependsOn.Contains(node.Id)) other.DependsOn = other.DependsOn.Where(d => d != node.Id).Concat(node.DependsOn).Distinct().ToList();
            if (other.LoopTo == node) other.LoopTo = null;
        }
        node.PropertyChanged -= OnNodePropertyChanged;
        Nodes.Remove(node);
        SelectedNode = Nodes.Count == 0 ? null : Nodes[Math.Clamp(index - 1, 0, Nodes.Count - 1)];
    }

    [RelayCommand]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "[RelayCommand] generates an instance command from it.")]
    private void AddImage(FlowNodeViewModel? node) =>
        node?.ImageRows.Add(new ImageRowViewModel { OutputPath = $"assets/image-{node.ImageRows.Count + 1}.png" });

    /// <summary>"Předlohy…": images picked in the repository become references; files outside it are refused.</summary>
    [RelayCommand]
    private async Task PickReferencesAsync(ImageRowViewModel? row)
    {
        if (row is null || Ui is null) return;
        if (!Directory.Exists(RepoPath))
        {
            StatusText = "Předlohy se vybírají z repozitáře: nejdřív vyber repozitář.";
            return;
        }
        var picked = await Ui.PickImagesAsync(RepoPath);
        if (picked.Count == 0) return;
        var current = AgentFactory.Core.Images.ImageReferences.Split(row.References).ToList();
        var refused = new List<string>();
        foreach (var full in picked)
        {
            var relative = AgentFactory.Core.RepoPaths.ToRepoRelative(RepoPath, full);
            try
            {
                AgentFactory.Core.RepoPaths.ResolveImageInside(RepoPath, relative);
                if (!current.Contains(relative, StringComparer.OrdinalIgnoreCase)) current.Add(relative);
            }
            catch (ArgumentException)
            {
                refused.Add(Path.GetFileName(full));
            }
        }
        var max = AgentFactory.Core.Images.ImageReferences.MaxPerImage;
        if (current.Count > max)
        {
            StatusText = $"Předloh je {current.Count}; jeden obrázek jich unese nejvýš {max}, nechávám prvních {max}.";
            current = current.Take(max).ToList();
        }
        else if (refused.Count > 0)
            StatusText = $"Mimo repozitář (nebo ne obrázek), nepřidáno: {string.Join(", ", refused)}.";
        row.References = string.Join(", ", current);
    }

    [RelayCommand]
    private void RemoveImage(ImageRowViewModel? row)
    {
        if (row is not null) SelectedNode?.ImageRows.Remove(row);
    }

    private void ShowNotes(IReadOnlyList<string> notes)
    {
        FlowNotes.Clear();
        foreach (var note in notes) FlowNotes.Add(note);
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task UseBasicFlowAsync()
    {
        var forTask = SelectedTaskItem;
        var offers = await OffersAsync();
        if (!IsIdle) return; // a run or plan started while the model lists loaded; never replace its graph
        if (SelectedTaskItem != forTask) return; // the user switched tasks meanwhile; this graph belongs to the other one
        var basic = FlowTemplates.Basic(offers, DefaultTool?.Info.Id, DefaultModels.Value) with { Brief = Brief }; // a refined task stays valid
        var (plan, notes) = FlowValidator.Normalize(basic, offers, DefaultTool?.Info.Id);
        RememberGraph();
        LoadPlan(plan);
        ShowNotes(notes);
        RightTabIndex = 0;
    }

    // Planning and running exclude each other: a plan finishing during a run would replace the running graph.
    private bool CanSuggest() => !string.IsNullOrWhiteSpace(TaskText) && IsIdle;

    /// <summary>The default tool reads the repository and the tool catalog and proposes a graph of plans.</summary>
    [RelayCommand(CanExecute = nameof(CanSuggest), IncludeCancelCommand = true)]
    private async Task SuggestFlowAsync(CancellationToken token)
    {
        if (DefaultTool is not { IsReady: true } tool)
        {
            StatusText = "Výchozí nástroj není připojený; připoj ho v záložce Pluginy, nebo použij základní flow.";
            return;
        }
        SaveSettings();
        IsPlanning = true;
        StatusText = $"{tool.Name} navrhuje flow…";
        Events.Clear();
        RightTabIndex = 1;
        try
        {
            using var tools = await UseToolsAsync(token);
            StatusText = $"{tool.Name} navrhuje flow…";
            var offers = await OffersAsync().WaitAsync(token);
            var toolId = tool.Info.Id;
            var planner = new FlowPlanner(UpdateRetry.Wrap(tool.Plugin.CreatePlanner(),
                (output, ct) => Updates.Tools.UpdateForRetryAsync(toolId, output, ct),
                ct => Updates.Tools.UseToolAsync(toolId, ct)));
            var folder = Directory.Exists(RepoPath) ? RepoPath : Path.GetTempPath();
            var model = DefaultModels.Value;
            var task = TaskText;
            var stepwise = Stepwise;
            var labels = new Dictionary<string, (string, IBrush)>();
            var proposed = await Task.Run(() => planner.ProposeAsync(task, folder, model, offers, e => OnEvent(e, labels, ("Návrh", tool.Badge)), token, stepwise), CancellationToken.None);
            var (plan, notes) = FlowValidator.Normalize(proposed, offers, tool.Info.Id);
            RememberGraph();
            LoadPlan(plan);
            ShowNotes(notes);
            StartBrief(task); // a new proposal starts a new refinement
            RightTabIndex = 0;
            StatusText = $"Navrženo {plan.Steps.Count} {NodeWord(plan.Steps.Count)}. Klikni na uzel a uvidíš jeho plán; uprav, co chceš, a spusť.";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Návrh zrušen.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            StatusText = $"Návrh se nepovedl: {ex.Message} Můžeš použít základní flow.";
        }
        finally
        {
            IsPlanning = false;
        }
    }

    // ---------------------------------------------------------------- running

    private bool CanRun() => !string.IsNullOrWhiteSpace(RepoPath) && !string.IsNullOrWhiteSpace(TaskText) && Nodes.Count > 0 && IsIdle;

    private const int MaxEventRows = 5000;

    public const double MinInspectorWidth = 280;
    /// <summary>The node inspector's docked width; the window code keeps it in sync with the splitter.</summary>
    [ObservableProperty] private double _inspectorWidth = 360;
    /// <summary>True while the node inspector lives in its own window (the graph then takes the full width).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(InspectorFloatTip))] private bool _isInspectorFloating;
    public string InspectorFloatTip => IsInspectorFloating
        ? "Vrátit panel uzlu vedle grafu"
        : "Uvolnit panel uzlu nad graf: přesouvá se za hlavičku, velikost se mění za roh (graf pak má celou šířku)";

    /// <summary>Where the floating inspector sits over the graph (0 = not placed yet); kept in settings.</summary>
    public double InspectorFloatLeft { get; set; }
    public double InspectorFloatTop { get; set; }
    public double InspectorFloatWidth { get; set; }
    public double InspectorFloatHeight { get; set; }

    [RelayCommand(CanExecute = nameof(CanRun), IncludeCancelCommand = true)]
    private async Task RunAsync(CancellationToken token)
    {
        var dangerous = Nodes.Where(n => n.IsDangerousMode).ToList();
        if (dangerous.Count > 0 && Ui is not null && !await Ui.ConfirmAsync("Režim bez omezení",
                $"Uzly {string.Join(", ", dangerous.Select(n => $"„{n.Title}“ ({n.Mode})"))} poběží bez jakéhokoli schvalování: "
                + "nástroj smí spouštět libovolné příkazy a měnit soubory i mimo repozitář. Pouštěj to jen nad repozitářem, kterému věříš. Spustit?",
                "Ano, spustit"))
        {
            StatusText = "Nespuštěno.";
            return;
        }
        SaveSettings();
        var startedAt = DateTimeOffset.Now;
        var runTask = CaptureTask();
        RunResult? result = null;
        FlowPlan? ranPlan = null;
        string? runError = null;
        string? resumedFrom = null;
        _runStates.Clear();
        foreach (var node in Nodes) node.SessionId = null;
        Events.Clear();
        GeneratedImages.Clear();
        _runImages.Clear();
        DiffText = "";
        CostText = "";
        lock (_runLog) _runLog.Clear();

        if (_git is null) { StatusText = "Git nebyl nalezen na PATH."; return; }

        // Running from here on: loading the model lists can take a while, and the graph must not be edited,
        // re-planned or updated under it meanwhile.
        IsRunning = true;
        ResumeOfferText = "";
        RightTabIndex = 1;
        try
        {
            // Hold the tools first: listing models runs `agy models` / `codex debug models`, which must not run
            // while an update batch replaces those exes (the same order as in SuggestFlowAsync).
            using var tools = await UseToolsAsync(token);
            var offers = await OffersAsync().WaitAsync(token);
            var (plan, notes) = FlowValidator.Normalize(CurrentPlan(), offers, DefaultTool?.Info.Id);
            if (notes.Count > 0 || !Nodes.Select(n => n.Id).SequenceEqual(plan.Steps.Select(s => s.Id)))
            {
                // Show the graph that will actually run (also when Normalize slugified, renamed or reordered nodes).
                LoadPlan(plan);
                ShowNotes(notes);
            }
            foreach (var node in Nodes) (node.State, node.Usage) = (StepState.Pending, null);
            RunSessions.Reset(Nodes);
            RefreshRunUsage();

            StatusText = "Běží…";
            var labels = _runLabels = Nodes.ToDictionary(n => n.Id, n => (Short(n.Title), n.Badge));
            var git = _git;
            // The factory's own browsers for nodes that need one (muted until the user turns the sound on in Průběh); all
            // of them end with the run.
            using var browsers = new ChromeBrowsers();
            RunSessions.Browsers = browsers;
            var runner = new FlowRunner(new FlowDependencies(
                new AppFlowTools(Plugins.ToList(), Updates.Tools), repo => new GitWorkspace(_runner, git, repo), this, browsers));
            // Resume against the graph that actually runs: a node whose plan the user changed since runs again.
            FlowResume? resume = null;
            if (_resumeRun is { } earlier)
            {
                if (SamePath(earlier.RepoPath, RepoPath))
                    resume = RunResume.Build(earlier, plan, _runStore.Handoffs(earlier.Id), _resumeRerun);
                else
                    notes = [.. notes, $"Repozitář se od běhu z {earlier.StartedAt.LocalDateTime:d. M. HH:mm} změnil, flow poběží celý znovu."];
            }
            resumedFrom = resume?.FromRunId;
            // Kept from the first moment and after every node: a run the app does not live to finish stays in Historie
            // as "přerušeno" and can be continued.
            var active = _activeRun = new ActiveRun(StoreIdFallback(), runTask, plan, startedAt) { ResumedFrom = resumedFrom };
            var options = new FlowRunOptions
            {
                RepoPath = RepoPath.Trim(), Task = FlowPlanner.WithBrief(TaskText, Brief), Plan = plan, Resume = resume,
                Progress = progress => Dispatcher.UIThread.Post(() =>
                {
                    if (_activeRun != active) return;
                    active.Progress = progress;
                    ShowSessions(progress.NodeSessions);
                    SaveCheckpoint(full: true);
                    TakeRunDiff(active, progress); // Diff and Obrázky after every node, not only at a gate or the end
                }),
                BrowserStarted = (stepId, url) => Dispatcher.UIThread.Post(() => RunSessions.BrowserStarted(stepId, url)),
                ImageGenerated = image => Dispatcher.UIThread.Post(() => OnImageGenerated(image)),
                LimitPause = Limits.CreatePause(),
                AfterLayer = Stepwise ? AfterLayerAsync : null,
            };
            ranPlan = plan;
            SaveCheckpoint(full: true);
            foreach (var note in notes) OnEvent(AgentEvent.Now(AgentRole.Orchestrator, AgentEventKind.Warning, note), labels, null);

            // The runner works on worker threads; events and node states are marshalled back to the UI thread.
            result = await Task.Run(
                () => runner.RunAsync(options, evt => OnEvent(evt, _runLabels, null), (id, state) => Dispatcher.UIThread.Post(() => SetState(id, state)), token),
                CancellationToken.None);
            ShowResult(result);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Zastaveno.";
            runError = "zastaveno před startem";
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            // Wider than before: an I/O or process error used to leave the run without its error in the record (agy review H-16).
            StatusText = $"Chyba: {ex.Message}";
            runError = ex.Message;
        }
        finally
        {
            // In every outcome: the browsers end with the run, so the live view must let go of them (agy review H-16).
            RunSessions.BrowsersEnded();
            IsRunning = false;
            PendingApproval = null;
            var runId = _activeRun?.Id;
            if (ranPlan is not null && _activeRun is { } ended) ranPlan = ended.Plan; // a step-by-step run re-planned it
            _activeRun = null;
            SaveRunRecord(runTask, ranPlan, startedAt, result, runError, resumedFrom, runId);
            LoadSpendHistory(); // the run's nodes are history now
            // Used once; a run that never reached the graph (canceled while waiting for tools) keeps it for the next try.
            if (ranPlan is not null)
            {
                _resumeRun = null;
                _resumeRerun.Clear();
                ResumeText = "";
                foreach (var node in Nodes) (node.CanRerun, node.Rerun) = (false, false);
            }
            RefreshResumeOffer();
        }
    }

    /// <summary>An interrupted run saved before 0.0.39 has no diff: take it from its baseline (see <see cref="RunDiffs"/>).</summary>
    private async Task RecoverDiffAsync(RunRecord run, string git, Dictionary<string, string> sessions)
    {
        var diff = await Task.Run(() => RunDiffs.ReadOrRecoverAsync(_runStore, run, b => new GitWorkspace(_runner, git, run.RepoPath).DiffSinceAsync(b, CancellationToken.None)));
        if (diff.Length == 0 || IsRunning || !SamePath(RepoPath, run.RepoPath)) return;
        DiffText = diff;
        RefreshImages(run.Images, sessions, diff);
    }

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a.Trim()).TrimEnd('\\', '/'), Path.GetFullPath(b.Trim()).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>
    /// Keeps the run in Historie: plan, each node's session (to continue it later), baseline, log, diff, and a copy
    /// of the handoffs (the next run empties the repository's context folder). A run that never got to the graph
    /// (canceled while waiting for tools) is not worth a record.
    /// </summary>
    private void SaveRunRecord(FactoryTask task, FlowPlan? plan, DateTimeOffset startedAt, RunResult? result, string? error, string? resumedFrom, string? id)
    {
        if (plan is null) return;
        try
        {
            string log;
            lock (_runLog) log = _runLog.ToString();
            var repo = RepoPath.Trim();
            var record = RunStore.FromResult(task, repo, plan, startedAt, result, StatusText, new Dictionary<string, StepState>(_runStates), error, id)
                with { ResumedFromRunId = resumedFrom };
            _runStore.Save(record, log, result?.Diff ?? "", Directory.Exists(repo) ? FlowContext.FolderIn(repo) : null);
            if (IsHistoryTab) History.Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusText += $" (Záznam běhu se nepodařilo uložit: {ex.Message})";
        }
    }

    /// <summary>
    /// Writes the running flow's record as it stands (see <see cref="RunStore.Checkpoint"/>). <paramref name="full"/>
    /// also saves the log and copies the handoffs (after every node); a mere state change rewrites run.json only.
    /// </summary>
    private void SaveCheckpoint(bool full)
    {
        if (_activeRun is not { } run) return;
        try
        {
            var repo = RepoPath.Trim();
            var record = RunStore.Checkpoint(run.Id, run.Task, repo, run.Plan, run.StartedAt, run.Progress, new Dictionary<string, StepState>(_runStates))
                with { ResumedFromRunId = run.ResumedFrom };
            if (!full) { _runStore.Update(record); return; }
            string log;
            lock (_runLog) log = _runLog.ToString();
            _runStore.Save(record, log, run.Diff, Directory.Exists(repo) ? FlowContext.FolderIn(repo) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The run itself matters more than its checkpoint; the final record reports a failed save.
        }
    }

    /// <summary>
    /// The repository against the run's baseline after a node ended (owner, 2026-11-24: Obrázky showed only the images
    /// one agent's tool kept in its own session folder; the ones every node saved into the repository are found through
    /// the diff, which used to exist only at a gate and at the end). Saved into the checkpoint, shown in Diff unless an
    /// approval shows its own, and handed to Obrázky. Only the newest take of the still-running run counts.
    /// </summary>
    private void TakeRunDiff(ActiveRun run, RunProgress progress)
    {
        if (progress.Baseline is not { } baseline || _git is not { } git)
        {
            RefreshImages([], progress.NodeSessions);
            return;
        }
        var take = ++run.DiffTake;
        var repo = RepoPath.Trim();
        _ = Task.Run(async () =>
        {
            string? diff;
            try { diff = await new GitWorkspace(_runner, git, repo).DiffSinceAsync(baseline, CancellationToken.None); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { diff = null; }
            Dispatcher.UIThread.Post(() =>
            {
                if (_activeRun != run || take != run.DiffTake) return;
                if (diff is not null)
                {
                    run.Diff = diff;
                    try { _runStore.WriteDiff(run.Id, diff); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next node tries again */ }
                    if (PendingApproval is null) DiffText = diff;
                }
                RefreshImages([], progress.NodeSessions, diff);
            });
        });
    }

    private void SetState(string id, StepState state)
    {
        _runStates[id] = state;
        SaveCheckpoint(full: false);
        if (Nodes.FirstOrDefault(n => n.Id == id) is not { } node) return;
        node.State = state;
        // A finished or waiting node has just written its handoff.
        if (state is StepState.Done or StepState.Failed or StepState.Waiting && node == SelectedNode) RefreshContext(node);
    }

    /// <summary>
    /// How context reaches and leaves the node (see <see cref="FlowContext"/>): every node starts cold with flow.md
    /// and the handoffs of all its ancestors, fixes continue warm, and its own handoff goes to everything after it.
    /// </summary>
    private void RefreshContext(FlowNodeViewModel node)
    {
        var plan = CurrentPlan();
        var sources = FlowContext.Sources(plan, node.Id).Select(s => $"{s.Id}.md ({s.Title})").ToList();
        var readers = FlowContext.Readers(plan, node.Id).Select(s => s.Title).ToList();
        var handoffs = sources.Count == 0 ? "" : " + předávky " + string.Join(", ", sources);
        var fixedHere = Nodes.Any(n => n.HasLoop && n.LoopTo == node);
        node.ContextIn = node.Kind switch
        {
            StepKind.Implement => "Nová session (cold) s flow.md" + handoffs + "."
                + (fixedHere ? " Opravy z kontrol pokračují v téže session (warm)." : "")
                + " Subagenty, které si pustí, musí startovat warm: s flow.md, předávkami a svým plánem.",
            StepKind.Review => "Čte diff, flow.md" + handoffs + ".",
            StepKind.Analysis => "Nová session jen pro čtení (cold) s flow.md" + handoffs + ". Nic nemění, jen píše report.",
            StepKind.Approval => "Ty vidíš diff a předávky ve složce kontextu" + (sources.Count == 0 ? "." : ": " + string.Join(", ", sources) + "."),
            _ => "Generuje obrázky; jejich seznam předá dál.",
        };
        node.ContextOut = $"Předávka {node.HandoffFile}"
            + (node.Kind == StepKind.Implement ? " napíše sám" : " zapíše továrna")
            + (readers.Count == 0 ? " (čteš ji ty)." : " → " + string.Join(", ", readers) + ".");
        // One attempt on the UI thread: a handoff locked mid-write shows up on the next state change instead of
        // freezing the window while the reader retries.
        if (!Directory.Exists(RepoPath)) { node.HandoffText = ""; return; }
        // An approval shows what it decides on: the handoffs (reports) of the nodes it waits for, then its own.
        var shown = node.Kind == StepKind.Approval ? [.. node.DependsOn, node.Id] : new List<string> { node.Id };
        // Separate documents: a markdown rule between them, so one report's last list never swallows the next heading.
        node.HandoffText = string.Join("\n\n---\n\n", shown
            .Select(id => FlowContext.Read(RepoPath, id, attempts: 1)?.Trim())
            .Where(t => !string.IsNullOrEmpty(t)));
    }

    partial void OnRepoPathChanged(string value)
    {
        if (SelectedNode is { } node) RefreshContext(node);
    }

    [RelayCommand]
    private void OpenContextFolder()
    {
        if (!Directory.Exists(RepoPath)) return;
        var folder = FlowContext.FolderIn(RepoPath);
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"Složku kontextu nejde vytvořit: {ex.Message}";
            return;
        }
        OpenFolder(folder);
    }

    /// <summary>Opens an image of the Obrázky tab in the OS's own viewer (explorer.exe with a file opens its default app).</summary>
    [RelayCommand]
    private void OpenImage(GeneratedImage? image)
    {
        if (image is null || !File.Exists(image.FullPath)) return;
        OpenFolder(image.FullPath);
    }

    /// <summary>
    /// Refills the Obrázky tab from everything the run produced so far (<see cref="RunImages"/>); called after every
    /// node and at the end, and when a past run is opened.
    /// </summary>
    /// <summary>Images the current (or opened) run's images nodes saved; kept across refreshes, which only add session images.</summary>
    private readonly List<GeneratedImage> _runImages = [];

    /// <summary>An images node just saved an image: show it now, in Obrázky and under its session.</summary>
    private void OnImageGenerated(GeneratedImage image)
    {
        if (_runImages.Exists(i => string.Equals(i.FullPath, image.FullPath, StringComparison.OrdinalIgnoreCase))) return;
        _runImages.Add(image);
        if (!GeneratedImages.Any(i => string.Equals(i.FullPath, image.FullPath, StringComparison.OrdinalIgnoreCase))) GeneratedImages.Add(image);
    }

    private int _imageScan;

    private void RefreshImages(IReadOnlyList<GeneratedImage> fromImagesNodes, IReadOnlyDictionary<string, string> nodeSessions, string? diff = null)
    {
        foreach (var image in fromImagesNodes) OnImageGenerated(image);
        // Only the newest scan may fill the tab, and with the images known when it ends: an older scan finishing after a
        // task switch, or images generated meanwhile, used to be overwritten (agy code review M-32).
        var scan = ++_imageScan;
        var repo = RepoPath;
        var nodes = Nodes.ToDictionary(n => n.Id, n => (Plugin: n.Plugin?.Info.Id ?? "", n.Title));
        var sessions = nodeSessions
            .Where(s => nodes.ContainsKey(s.Key))
            .ToDictionary(s => s.Key, s => (nodes[s.Key].Plugin, s.Value));
        var titles = nodes.ToDictionary(n => n.Key, n => n.Value.Title);
        diff ??= DiffText;
        _ = Task.Run(() =>
        {
            IReadOnlyList<GeneratedImage> found;
            try { found = RunImages.Collect(repo, diff, sessions, titles, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { found = []; }
            Dispatcher.UIThread.Post(() =>
            {
                if (scan != _imageScan) return;
                GeneratedImages.Clear();
                foreach (var image in _runImages.Concat(found).DistinctBy(i => i.FullPath, StringComparer.OrdinalIgnoreCase))
                    GeneratedImages.Add(image);
            });
        });
    }

    /// <summary>Opens a folder in the OS file manager; ArgumentList keeps a path with spaces one argument.</summary>
    private void OpenFolder(string folder)
    {
        // Full path on Windows: an explorer.exe in the current directory or early on PATH is never picked up (GEM-14).
        string opener;
        if (OperatingSystem.IsWindows()) opener = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        else opener = OperatingSystem.IsMacOS() ? "open" : "xdg-open";
        var psi = new ProcessStartInfo(opener) { UseShellExecute = false };
        psi.ArgumentList.Add(folder);
        try
        {
            Process.Start(psi);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StatusText = $"Složku se nepodařilo otevřít: {ex.Message}";
        }
    }

    private static string Short(string title) => title.Length <= 14 ? title : title[..13] + "…";

    private void OnEvent(AgentEvent evt, Dictionary<string, (string, IBrush)> labels, (string, IBrush)? fallback)
    {
        if (evt.Usage is { } usage && evt.StepId is { } spentBy)
            Dispatcher.UIThread.Post(() =>
            {
                if (Nodes.FirstOrDefault(n => n.Id == spentBy) is { } node) node.Usage = node.Usage?.Add(usage) ?? usage;
                RefreshRunUsage();
            });
        if (evt.IsUsageOnly) return; // the runner logs one summary line per node instead
        var (label, badge) = evt.StepId is { } id && labels.TryGetValue(id, out var l) ? l : fallback ?? ("Továrna", OrchestratorBadge);
        lock (_runLog) _runLog.AppendLine(CultureInfo.InvariantCulture, $"{evt.Time:HH:mm:ss} [{label}] {evt.Kind}: {evt.Text}");
        var row = new EventRow(evt.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture), label, badge, evt.Kind, evt.Text, evt.StepId);
        Dispatcher.UIThread.Post(() =>
        {
            Events.Add(row);
            // The screen keeps the latest lines; the full log is in the run record (audit GEM-18: no unbounded growth).
            while (Events.Count > MaxEventRows) Events.RemoveAt(0);
        });
    }

    /// <summary>An approval node: show the diff, select the node, and wait for Schválit / Vrátit.</summary>
    /// <remarks>
    /// Parallel approval nodes take turns (<see cref="_gateTurn"/>): with one shared <see cref="_gate"/> the second
    /// would replace the first, and the first node would wait forever.
    /// </remarks>
    public async Task<GateDecision> WaitAsync(FlowStep step, string diff, int round, string? question, CancellationToken ct)
    {
        await _gateTurn.WaitAsync(ct);
        var gate = new TaskCompletionSource<GateDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            FlowNodeViewModel? target = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                target = Nodes.FirstOrDefault(n => n.Id == step.Id);
                if (target is null) return;
                _gate = gate;
                DiffText = diff;
                ApprovalFeedback = "";
                ResetConsultation();
                PendingApproval = target;
                SelectedNode = target;
                RightTabIndex = 0;
                ApprovalQuestion = question ?? DefaultApprovalQuestion;
                StatusText = question is null
                    ? $"Čeká na tvoje schválení: {step.Title} (kolo {round}). Změny jsou v záložce Diff."
                    : $"Čeká na tvoje rozhodnutí: review {step.Title} požaduje změny (nálezy jsou v panelu uzlu).";
            });
            if (target is null)
                throw new InvalidOperationException($"Uzel schválení „{step.Title}“ ({step.Id}) není v grafu; nejde zobrazit panel schválení.");
            await using var registration = ct.Register(() => gate.TrySetCanceled(ct));
            return await gate.Task;
        }
        finally
        {
            // Canceled or decided: this gate is no longer on screen. Posted, so it runs before the next one shows.
            Dispatcher.UIThread.Post(() =>
            {
                if (_gate != gate) return;
                _gate = null;
                PendingApproval = null;
                ResetConsultation();
            });
            // The window may have closed and disposed it meanwhile (agy code review H-14).
            try { _gateTurn.Release(); }
            catch (ObjectDisposedException) { /* closing */ }
        }
    }

    /// <summary>
    /// The window is closing: stop the run and the planning, every running install or sign-in, and the background
    /// updates, and kill what is still running, so no tool keeps editing the repository after the app is gone.
    /// </summary>
    /// <summary>Releases what the window owned; called once the window has closed and <see cref="Shutdown"/> ran.</summary>
    public void Dispose()
    {
        foreach (var plugin in Plugins) plugin.Dispose();
        Updates.Dispose();
        RunSessions.Dispose();
        _openSessions.Dispose();
        Remote.Dispose();
        Limits.Dispose();
        _gateTurn.Dispose();
    }

    public void Shutdown()
    {
        // The process may be gone before the canceled run gets to write its record: keep what is known right now.
        SaveCheckpoint(full: true);
        if (RunCommand.IsRunning) RunCancelCommand.Execute(null);
        if (SuggestFlowCommand.IsRunning) SuggestFlowCancelCommand.Execute(null);
        foreach (var plugin in Plugins.Where(p => p.CancelActionCommand.CanExecute(null)))
            plugin.CancelActionCommand.Execute(null);
        Updates.Stop();
        _runner.KillAll();
    }

    [RelayCommand]
    private void Approve() => Decide(new GateDecision(true, ApprovalFeedback)); // the note goes into the handoff: answers, conditions

    [RelayCommand]
    private void SendBack() => Decide(new GateDecision(false, ApprovalFeedback));

    private void Decide(GateDecision decision)
    {
        // A fix goes into the implementer's session; with that session open in the user's terminal the two would
        // interleave turns.
        if (!decision.Approved && PendingApproval?.LoopTo is { } fixer && _openSessions.IsOpen(fixer.SessionId))
        {
            StatusText = $"Session uzlu „{fixer.Title}“ máš otevřenou v terminálu. Ukonči ji tam (/exit), pak vrať k opravě.";
            return;
        }
        var gate = _gate;
        _gate = null;
        PendingApproval = null;
        // What the user discussed with the advisers goes with the decision into the handoff (and to a fixer).
        decision = decision with { Consultation = ConsultationMarkdown() };
        ResetConsultation();
        StatusText = decision.Approved ? "Schváleno, flow pokračuje…" : "Vráceno k opravě…";
        gate?.TrySetResult(decision);
    }

    private void ShowSessions(IReadOnlyDictionary<string, string> sessions)
    {
        foreach (var node in Nodes)
            if (sessions.TryGetValue(node.Id, out var id)) node.SessionId = id;
    }

    /// <summary>
    /// Opens the node's tool session in the tool's own interactive UI, in a terminal window (see
    /// <see cref="InteractiveSessions"/>). Not while the node runs: the factory's process is in that session.
    /// </summary>
    [RelayCommand]
    private void EnterSession(FlowNodeViewModel? node)
    {
        if (node is not { HasSession: true }) return;
        if (node.State is StepState.Running)
        {
            StatusText = $"„{node.Title}“ právě běží; do session půjde vstoupit, až doběhne.";
            return;
        }
        StatusText = OpenSession(node.Plugin?.Plugin, node.SessionId!, node.Models.Value, RepoPath.Trim())
                     ?? $"Session „{node.Title}“ je otevřená v terminálu. Až skončíš (/exit), továrna v ní může pokračovat.";
    }

    private string? OpenSession(IPlugin? plugin, string sessionId, string? model, string repo)
    {
        if (plugin is null) return "Nástroj uzlu není v katalogu.";
        try
        {
            var command = plugin.InteractiveSession(sessionId, model);
            return command is null
                ? $"{plugin.Info.Name} není nainstalovaný nebo session neumí otevřít."
                : _openSessions.Open(sessionId, command, repo);
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    bool IHistoryHost.IsSessionOpen(string sessionId) => _openSessions.IsOpen(sessionId);

    string? IHistoryHost.EnterSession(string pluginId, string sessionId, string? model, string repo) =>
        OpenSession(Plugins.FirstOrDefault(p => p.Info.Id == pluginId)?.Plugin, sessionId, model, repo);

    /// <summary>The run's total over its nodes, under Průběh and Diff ("" while nothing was reported).</summary>
    private void RefreshRunUsage()
    {
        var total = TokenUsage.Sum(Nodes.Select(n => n.Usage));
        if (total.IsEmpty) { CostText = ""; return; }
        var priceNote = total.CostUsd is > 0 ? " (ekvivalent ceny API; předplatné čerpá z limitů, neplatí se)" : "";
        CostText = $"Celkem za běh: {total.Describe()}{priceNote}";
    }

    private void ShowResult(RunResult result)
    {
        DiffText = result.Diff;
        ShowSessions(result.NodeSessions);
        RefreshImages(result.Images, result.NodeSessions);
        RefreshRunUsage();
        if (CostText.Length == 0 && result.CostUsd > 0) CostText = $"Ekvivalent ${result.CostUsd:0.00} (čerpá z limitů předplatného)";

        StatusText = result.Status switch
        {
            RunStatus.Approved => "Hotovo: kontroly ve flow změny schválily. Zkontroluj diff a commitni.",
            RunStatus.NotApproved => "Hotovo bez schválení. Zkontroluj review a uzly označené červeně.",
            RunStatus.Completed => "Hotovo (flow bez kontroly). Zkontroluj diff a commitni.",
            RunStatus.NoChanges => "Flow nic nezměnil.",
            RunStatus.Canceled => "Zastaveno.",
            _ => $"Chyba: {result.Error}",
        };
    }

    /// <summary>Saves the current task (tasks/) and the app-wide settings (settings.json).</summary>
    public void SaveSettings()
    {
        SelectedTaskItem.Task = TrySave(CaptureTask());
        _currentTask = SelectedTaskItem.Task;
        new AppSettings
        {
            CurrentTaskId = _currentTask.Id,
            AutoUpdate = Updates.AutoUpdate,
            LastToolUpdate = Updates.LastToolUpdate,
            InspectorWidth = InspectorWidth,
            InspectorFloatLeft = InspectorFloatLeft,
            InspectorFloatTop = InspectorFloatTop,
            InspectorFloatWidth = InspectorFloatWidth,
            InspectorFloatHeight = InspectorFloatHeight,
            RemoteEnabled = Remote.IsEnabled,
            RemoteAllowLan = Remote.AllowLan,
            RemotePort = Remote.Port,
            LimitPauseEnabled = Limits.IsEnabled,
            LimitPauseThreshold = Limits.Threshold,
            DisabledPlugins = [.. Plugins.Where(p => !p.IsEnabled).Select(p => p.Info.Id)],
            ConsultChoices = SavedConsultChoices(),
        }.Save();
    }
}
