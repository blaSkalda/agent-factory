using System.Collections.ObjectModel;
using AgentFactory.App.Services;
using AgentFactory.Core;
using AgentFactory.Core.Antigravity;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Remote;
using AgentFactory.Core.Security;
using AgentFactory.Core.Sessions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentFactory.App.ViewModels;

/// <summary>
/// What the whole app shares, and the tasks open at the same time (owner, 2027-01-01: "potřeboval bych aby to umělo
/// worktree a více sessions zároveň"). Until then one <see cref="MainViewModel"/> was the app, and it could hold one
/// task: switching was refused while a flow ran. Now a <see cref="MainViewModel"/> is the workspace of one task (its
/// graph, run, log, approval, consultation) and the shell owns what exists once: the plugin cards, the model lists, the
/// limit monitor, updates, remote control, the stores and the task list. The window shows <see cref="Current"/>;
/// switching to another task while the shown one is busy opens that task in a workspace of its own and the busy one
/// goes on in the background. An idle workspace is reused for the next task, so there is one workspace per busy task
/// plus the one on screen.
/// </summary>
public sealed partial class FactoryShell : ObservableObject, IRemoteHost, IDisposable
{
    /// <summary>
    /// The client for the image APIs and key probes. No redirects: .NET drops Authorization on a cross-host
    /// redirect but not a custom header like x-goog-api-key (audit GEM-17); no API used here redirects.
    /// </summary>
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(3) };

    private readonly List<MainViewModel> _workspaces = [];

    internal ProcessRunner Runner { get; } = new();
    /// <summary>Separate runner for CLI self-updates so closing the window does not corrupt a running npm/agy install.</summary>
    private readonly ProcessRunner _updateRunner = new();
    internal string? Git { get; } = ExecutableLocator.Find("git");
    internal Dictionary<string, Task<IReadOnlyList<ModelOption>>> ModelCache { get; } = [];
    internal TaskStore TaskStore { get; } = new(Path.Combine(AppSettings.Folder, "tasks"));
    internal RunStore RunStore { get; } = new(Path.Combine(AppSettings.Folder, "runs"));
    /// <summary>Tool sessions the user opened in a terminal; the factory does not drive them meanwhile.</summary>
    internal OpenSessions OpenSessions { get; } = new();
    internal Dictionary<string, ConsultChoiceSetting> ConsultSaved { get; } = [];
    /// <summary>More than zero while a batch probe runs: the model pickers reload once at its end.</summary>
    internal int ProbingCount { get; private set; }

    public ObservableCollection<PluginViewModel> Plugins { get; } = [];
    public ObservableCollection<TaskItem> Tasks { get; } = [];
    public LimitsViewModel Limits { get; }
    public UpdatesViewModel Updates { get; }
    public RemoteViewModel Remote { get; }

    /// <summary>Set by the window once it exists.</summary>
    public IUiServices? Ui { get; set; }

    /// <summary>The workspace on screen.</summary>
    [ObservableProperty] private MainViewModel _current;

    public IReadOnlyList<MainViewModel> Workspaces => _workspaces;

    internal event Action? PluginStatusChanged;

    public FactoryShell()
    {
        OpenSessions.Closed += id => Dispatcher.UIThread.Post(() =>
            Current.StatusText = $"Terminál se session {id} je zavřený; továrna s ní zase může pracovat.");
        var context = PluginContext.Create(Runner, Http, SecretStore.Get, _updateRunner);
        var s = AppSettings.Load();
        foreach (var choice in s.ConsultChoices) ConsultSaved[choice.PluginId] = choice;
        foreach (var plugin in PluginCatalog.Create(context))
        {
            var card = new PluginViewModel(plugin, Runner, OnPluginStatusChanged, !s.DisabledPlugins.Contains(plugin.Info.Id))
            {
                Confirm = (title, question) => Ui?.ConfirmAsync(title, question, "Ano") ?? Task.FromResult(false),
            };
            card.EnabledChanged += OnPluginEnabledChanged;
            Plugins.Add(card);
        }

        // Tasks: a settings file from before session management becomes the first task.
        var tasks = TaskStore.List().ToList();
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

        var agy = Plugins.Select(p => p.Plugin).OfType<AntigravityPlugin>().FirstOrDefault();
        Limits = new LimitsViewModel(s, agy is null ? null : agy.UsageAsync);
        Updates = new UpdatesViewModel(Plugins.Select(p => p.Plugin).ToList(), Runner, s.AutoUpdate, s.LastToolUpdate,
            () => _workspaces.TrueForAll(w => w.IsIdle), OnToolsUpdatedAsync);
        Updates.Tools.IsEnabled = plugin => Plugins.FirstOrDefault(p => p.Plugin == plugin)?.IsEnabled ?? true;
        Remote = new RemoteViewModel(this, s);

        _current = new MainViewModel(this, Tasks.FirstOrDefault(t => t.Id == s.CurrentTaskId) ?? Tasks[0])
        {
            InspectorWidth = Math.Clamp(s.InspectorWidth, MainViewModel.MinInspectorWidth, 1600),
            InspectorFloatLeft = s.InspectorFloatLeft, InspectorFloatTop = s.InspectorFloatTop,
            InspectorFloatWidth = s.InspectorFloatWidth, InspectorFloatHeight = s.InspectorFloatHeight,
        };
        _workspaces.Add(_current);
    }

    internal FactoryTask TrySave(FactoryTask task)
    {
        try { return TaskStore.Save(task); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return task; }
    }

    // ---------------------------------------------------------------- workspaces

    /// <summary>The workspace that holds <paramref name="item"/> (it runs, plans or shows its result), if any.</summary>
    internal MainViewModel? WorkspaceFor(TaskItem item) => _workspaces.Find(w => w.SelectedTaskItem == item);

    /// <summary>Another workspace whose run is editing <paramref name="folder"/> right now; two runs never share a folder.</summary>
    internal MainViewModel? RunningIn(string folder, MainViewModel asking) =>
        _workspaces.Find(w => w != asking && w.RunFolder is { } busy && MainViewModel.SamePath(busy, folder));

    /// <summary>
    /// The user picked <paramref name="item"/> in <paramref name="from"/>'s task switcher. True: <paramref name="from"/>
    /// is idle and nobody else holds the task, so it loads the task itself, as before. False: the task is shown in
    /// another workspace (the one that already holds it, or a new one because <paramref name="from"/> is busy) and
    /// <paramref name="from"/> keeps its own task.
    /// </summary>
    internal bool SwitchInPlace(MainViewModel from, TaskItem item)
    {
        // Not WorkspaceFor: the switcher has already put the item into "from" when this is asked.
        var holder = _workspaces.Find(w => w != from && w.SelectedTaskItem == item);
        if (holder is null && from.IsIdle) return true;
        // Posted: this runs inside the switcher's own selection change, and the window is about to get another workspace.
        Dispatcher.UIThread.Post(() =>
        {
            var target = _workspaces.Find(w => w != from && w.SelectedTaskItem == item);
            if (target is null)
            {
                target = new MainViewModel(this, item);
                _workspaces.Add(target);
                target.OpenedBeside();
            }
            Show(target);
            if (from != target && from.IsIdle && !from.HoldsResult) Retire(from);
        });
        return false;
    }

    /// <summary>Puts <paramref name="target"/> on screen; the window's layout (page, inspector) goes with it.</summary>
    internal void Show(MainViewModel target)
    {
        var old = Current;
        if (old == target) return;
        target.TakeLayoutFrom(old);
        Current = target;
        target.Seen();
        foreach (var idle in _workspaces.Where(w => w != target && w.IsIdle && !w.HoldsResult).ToList()) Retire(idle);
    }

    private void Retire(MainViewModel workspace)
    {
        if (workspace == Current || !_workspaces.Remove(workspace)) return;
        workspace.SaveTask();
        workspace.Close();
    }

    /// <summary>A workspace in the background wants the user: say so where they are looking.</summary>
    internal void Notify(MainViewModel from, string text)
    {
        if (from != Current) Current.StatusText = text;
    }

    internal void IdleChanged() => Updates.IdleChanged();

    // ---------------------------------------------------------------- plugins

    private void OnPluginEnabledChanged(PluginViewModel plugin)
    {
        lock (ModelCache) ModelCache.Clear();
        Current.StatusText = plugin.IsEnabled
            ? $"{plugin.Name} je zapnutý."
            : $"{plugin.Name} je vypnutý: uzly s ním při spuštění převezme výchozí nástroj.";
        SaveSettings();
    }

    private void OnPluginStatusChanged()
    {
        lock (ModelCache) ModelCache.Clear(); // a fresh sign-in can change the model list (agy lists only when signed in)
        PluginStatusChanged?.Invoke();
    }

    internal async Task ProbeAllAsync()
    {
        ProbingCount++;
        try { await Task.WhenAll(Plugins.Select(p => p.ProbeAsync())); }
        finally { ProbingCount--; }
        await ReloadModelsAsync();
    }

    /// <summary>A tool got a new version: re-check it and reload its models once at the end (a new CLI can bring new ones).</summary>
    private async Task OnToolsUpdatedAsync(IReadOnlyList<IPlugin> changed)
    {
        ProbingCount++;
        try { await Task.WhenAll(Plugins.Where(p => changed.Contains(p.Plugin)).Select(p => p.ProbeAsync())); }
        finally { ProbingCount--; }
        await ReloadModelsAsync();
    }

    internal Task ReloadModelsAsync()
    {
        lock (ModelCache) ModelCache.Clear();
        return Task.WhenAll(_workspaces.Select(w => w.ReloadOwnModelsAsync()));
    }

    /// <summary>Checks every plugin at startup and sends the user to Pluginy when the flow cannot run.</summary>
    public async Task StartupAsync()
    {
        try
        {
            await ProbeAllAsync();
            await Current.AfterProbeAsync();
            _ = Updates.StartAsync(message => Current.StatusText = message);
        }
        catch (Exception ex)
        {
            Current.StatusText = $"Chyba při startu: {ex.Message}";
        }
    }

    // ---------------------------------------------------------------- settings, closing

    /// <summary>Saves every open task (tasks/) and the app-wide settings (settings.json).</summary>
    public void SaveSettings()
    {
        foreach (var workspace in _workspaces) workspace.SaveTask();
        var shown = Current;
        new AppSettings
        {
            CurrentTaskId = shown.SelectedTaskItem.Id,
            AutoUpdate = Updates.AutoUpdate,
            LastToolUpdate = Updates.LastToolUpdate,
            InspectorWidth = shown.InspectorWidth,
            InspectorFloatLeft = shown.InspectorFloatLeft,
            InspectorFloatTop = shown.InspectorFloatTop,
            InspectorFloatWidth = shown.InspectorFloatWidth,
            InspectorFloatHeight = shown.InspectorFloatHeight,
            RemoteEnabled = Remote.IsEnabled,
            RemoteAllowLan = Remote.AllowLan,
            RemotePort = Remote.Port,
            LimitPauseEnabled = Limits.IsEnabled,
            LimitPauseThreshold = Limits.Threshold,
            DisabledPlugins = [.. Plugins.Where(p => !p.IsEnabled).Select(p => p.Info.Id)],
            ConsultChoices = shown.SavedConsultChoices(),
        }.Save();
    }

    /// <summary>
    /// The window is closing: stop every run and planning, every running install or sign-in, and the background
    /// updates, and kill what is still running, so no tool keeps editing a repository after the app is gone.
    /// </summary>
    public void Shutdown()
    {
        foreach (var workspace in _workspaces) workspace.StopWork();
        foreach (var plugin in Plugins.Where(p => p.CancelActionCommand.CanExecute(null)))
            plugin.CancelActionCommand.Execute(null);
        Updates.Stop();
        Runner.KillAll();
    }

    /// <summary>Releases what the window owned; called once the window has closed and <see cref="Shutdown"/> ran.</summary>
    public void Dispose()
    {
        foreach (var workspace in _workspaces) workspace.Close();
        foreach (var plugin in Plugins) plugin.Dispose();
        Updates.Dispose();
        OpenSessions.Dispose();
        Remote.Dispose();
        Limits.Dispose();
    }

    // ---------------------------------------------------------------- remote control

    /// <summary>
    /// The phone sees one task: the one that waits for a decision (the shown one first), otherwise the shown one when it
    /// runs, otherwise any running one, otherwise what is on screen.
    /// </summary>
    private Task<IRemoteHost> RemoteTargetAsync() => Dispatcher.UIThread.InvokeAsync<IRemoteHost>(() =>
    {
        if (Current.IsAwaitingApproval) return Current;
        return _workspaces.Find(w => w.IsAwaitingApproval)
               ?? (Current.IsRunning ? Current : _workspaces.Find(w => w.IsRunning) ?? Current);
    }).GetTask();

    async Task<RemoteState> IRemoteHost.SnapshotAsync() => await (await RemoteTargetAsync()).SnapshotAsync();
    async Task<string?> IRemoteHost.HandoffAsync(string nodeId) => await (await RemoteTargetAsync()).HandoffAsync(nodeId);
    async Task<string?> IRemoteHost.DecideAsync(string nodeId, bool approve, string note) => await (await RemoteTargetAsync()).DecideAsync(nodeId, approve, note);
    async Task<string?> IRemoteHost.StopAsync() => await (await RemoteTargetAsync()).StopAsync();
}
