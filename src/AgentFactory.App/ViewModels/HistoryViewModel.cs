using System.Globalization;
using System.Collections.ObjectModel;
using AgentFactory.Core;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Git;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Sessions;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentFactory.App.ViewModels;

/// <summary>What the history needs from the main view model; keeps the two from reaching into each other.</summary>
public interface IHistoryHost
{
    bool IsIdle { get; }
    string? GitExecutable { get; }
    string? CodexExecutable { get; }
    IProcessRunner Runner { get; }
    IReadOnlyList<PluginViewModel> AllPlugins { get; }
    ObservableCollection<TaskItem> Tasks { get; }
    void SetFollowUpBusy(bool busy);
    void ShowStatus(string text);
    ICodeAgent CreateFollowUpAgent(string pluginId);
    Task<IDisposable> UseToolsAsync(CancellationToken ct);
    Task<bool> ConfirmAsync(string title, string message, string yes = "Ano, smazat");
    void OpenInFactory(RunRecord run);
    void ResumeRun(RunRecord run);
    void PlanFollowUp(RunRecord run);
    void DeleteTask(TaskItem task);
    /// <summary>Opens a tool session in its own terminal; null on success, otherwise the reason.</summary>
    string? EnterSession(string pluginId, string sessionId, string? model, string repo);
    bool IsSessionOpen(string sessionId);
}

/// <summary>A task in the switcher and in the history list.</summary>
public sealed partial class TaskItem(FactoryTask task) : ObservableObject
{
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Name), nameof(Subtitle))] private FactoryTask _task = task;
    public string Id => Task.Id;
    public string Name => string.IsNullOrWhiteSpace(Task.Name) ? "Bez názvu" : Task.Name;
    public string Subtitle => string.IsNullOrWhiteSpace(Task.RepoPath) ? "bez repozitáře" : Path.GetFileName(Task.RepoPath.TrimEnd('\\', '/'));

    /// <summary>What the task is doing right now ("běží", "čeká na tebe", "doběhlo"); empty while nothing happens.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasActivity), nameof(NeedsUser))] private string _activity = "";
    public bool HasActivity => Activity.Length > 0;
    public bool NeedsUser => Activity == "čeká na tebe";
}

public sealed class RunItem(RunRecord record)
{
    public RunRecord Record { get; } = record;
    public string Title => $"{Record.StartedAt.LocalDateTime:d. M. HH:mm}  ·  {Record.TaskName}";
    public FluentIcons.Common.Symbol Icon => Record.Status switch
    {
        RunStatus.Approved or RunStatus.Completed => FluentIcons.Common.Symbol.CheckmarkCircle,
        RunStatus.NoChanges => FluentIcons.Common.Symbol.Circle,
        RunStatus.NotApproved => FluentIcons.Common.Symbol.DismissCircle,
        RunStatus.Canceled => FluentIcons.Common.Symbol.RecordStop,
        RunStatus.Interrupted => FluentIcons.Common.Symbol.PlugDisconnected,
        _ => FluentIcons.Common.Symbol.ErrorCircle,
    };

    private static readonly IBrush Good = new SolidColorBrush(Color.Parse("#2E9E6B"));
    private static readonly IBrush Bad = new SolidColorBrush(Color.Parse("#E5534B"));
    private static readonly IBrush Neutral = new SolidColorBrush(Color.Parse("#8A8F98"));
    public IBrush IconBrush => Record.Status switch
    {
        RunStatus.Approved or RunStatus.Completed => Good,
        RunStatus.NotApproved or RunStatus.Failed => Bad,
        _ => Neutral,
    };
    public string Subtitle
    {
        get
        {
            var minutes = Math.Max(0, (Record.EndedAt - Record.StartedAt).TotalMinutes);
            var sessions = Record.Nodes.Count(NodeFollowUp.CanContinue);
            return $"{StatusLabel(Record.Status)} · {minutes:0} min · {Record.Nodes.Count} uzlů"
                   + (sessions > 0 ? $" · {sessions} session k navázání" : "")
                   + (Record.FollowUps.Count > 0 ? $" · {Record.FollowUps.Count}× navázáno" : "");
        }
    }

    public static string StatusLabel(RunStatus status) => status switch
    {
        RunStatus.Approved => "schváleno",
        RunStatus.Completed => "hotovo",
        RunStatus.NoChanges => "beze změn",
        RunStatus.NotApproved => "neschváleno",
        RunStatus.Canceled => "zastaveno",
        RunStatus.Interrupted => "přerušeno",
        _ => "chyba",
    };
}

/// <summary>One node of a finished run, with what it takes to continue its session.</summary>
public sealed partial class RunNodeViewModel(NodeSessionRecord record, string toolName, IBrush badge) : ObservableObject
{
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanContinue), nameof(SessionText), nameof(UsageText), nameof(HasUsage))] private NodeSessionRecord _record = record;
    /// <summary>What the node's session spent in the run and its follow-ups ("" when the tool reported nothing).</summary>
    public string UsageText => Record.Usage?.Describe() ?? "";
    public bool HasUsage => UsageText.Length > 0;
    [ObservableProperty] private string _followUpText = "";
    public string ToolName { get; } = toolName;
    public IBrush Badge { get; } = badge;
    public string Title => Record.Title;
    public string Header => $"{FlowValidator.KindLabel(Record.Kind)} · {ToolName}{(string.IsNullOrWhiteSpace(Record.Model) ? "" : " · " + Record.Model)}";
    public bool IsImplement => Record.Kind == StepKind.Implement;
    public bool CanContinue => NodeFollowUp.CanContinue(Record);
    public string SessionText => Record switch
    {
        { Kind: not StepKind.Implement } => "Bez vlastní session (kontrolu nebo obrázky dělá továrna).",
        { SessionDeleted: true } => $"Session {Record.SessionId} byla smazána.",
        { SessionId: { } id } => $"Session {id}",
        _ => "Session nezačala (uzel neběžel nebo skončil hned chybou).",
    };
}

/// <summary>A tool session the factory started, found (or not) on disk.</summary>
public sealed class ToolSessionRow(RunRecord run, NodeSessionRecord node, string toolName, ToolSessionInfo info)
{
    public RunRecord Run { get; } = run;
    public NodeSessionRecord Node { get; } = node;
    public ToolSessionInfo Info { get; } = info;
    public string ToolName { get; } = toolName;
    public string Title => $"{ToolName} · {Node.Title}";
    public string Subtitle => $"{Run.StartedAt.LocalDateTime:d. M. HH:mm} · {Run.TaskName} · {Node.SessionId}";
    public string SizeText => Info.Exists ? FormatSize(Info.Bytes) : "na disku není";
    public bool Exists => Info.Exists;

    public static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1024d / 1024d:0.0} MB" : $"{Math.Max(1, bytes / 1024)} kB";
}

/// <summary>
/// The Historie tab: past runs per task (plan, log, diff, handoffs), a message to one node that continues its own
/// session (warm), and cleanup of the tool sessions the factory started.
/// </summary>
public sealed partial class HistoryViewModel(RunStore runs, IHistoryHost host) : ObservableObject
{
    public RunStore Store { get; } = runs;

    public ObservableCollection<RunItem> Runs { get; } = [];
    public ObservableCollection<RunNodeViewModel> Nodes { get; } = [];
    public ObservableCollection<HandoffFile> Handoffs { get; } = [];
    public ObservableCollection<string> FollowUpLog { get; } = [];
    public ObservableCollection<ToolSessionRow> ToolSessions { get; } = [];
    public ObservableCollection<TaskItem> Tasks => host.Tasks;

    [ObservableProperty] private TaskItem? _selectedTask;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRun))]
    [NotifyCanExecuteChangedFor(nameof(DeleteRunCommand), nameof(OpenInFactoryCommand), nameof(ResumeRunCommand), nameof(PlanFollowUpCommand))]
    [NotifyPropertyChangedFor(nameof(CanResumeRun))]
    private RunItem? _selectedRun;
    [ObservableProperty] private string _logText = "";
    [ObservableProperty] private string _diffText = "";
    [ObservableProperty] private string _runSummary = "";
    [ObservableProperty] private string _toolSessionsSummary = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendFollowUpCommand))] private bool _isFollowingUp;

    public bool HasRun => SelectedRun is not null;

    partial void OnSelectedTaskChanged(TaskItem? value) => Refresh();

    partial void OnSelectedRunChanged(RunItem? value) => LoadDetail(value?.Record);

    /// <summary>Reloads the run list (after a run, a delete or a task switch); keeps the selection when it still exists.</summary>
    [RelayCommand]
    public void Refresh()
    {
        var keep = SelectedRun?.Record.Id;
        Runs.Clear();
        foreach (var run in Store.List(SelectedTask?.Id)) Runs.Add(new RunItem(run));
        SelectedRun = Runs.FirstOrDefault(r => r.Record.Id == keep) ?? Runs.FirstOrDefault();
    }

    private void LoadDetail(RunRecord? run)
    {
        Nodes.Clear();
        Handoffs.Clear();
        FollowUpLog.Clear();
        if (run is null)
        {
            LogText = DiffText = RunSummary = "";
            return;
        }
        foreach (var node in run.Nodes)
        {
            var plugin = host.AllPlugins.FirstOrDefault(p => p.Info.Id == node.PluginId);
            Nodes.Add(new RunNodeViewModel(node, plugin?.Name ?? (node.Kind == StepKind.Approval ? "ty" : node.PluginId),
                plugin?.Badge ?? Brushes.Gray));
        }
        foreach (var handoff in Store.Handoffs(run.Id)) Handoffs.Add(handoff);
        foreach (var f in run.FollowUps)
            FollowUpLog.Add($"{f.At.LocalDateTime:d. M. HH:mm} → {f.StepId}: {f.Message}  [{(f.Success ? "hotovo" : "chyba")}] {f.Summary}");
        LogText = Store.ReadLog(run.Id);
        DiffText = Store.ReadDiff(run.Id);
        if (RunDiffs.NeedsRecovery(run, DiffText)) _ = RecoverDiffAsync(run);
        var total = TokenUsage.Sum(run.Nodes.Select(n => n.Usage));
        RunSummary = $"{RunItem.StatusLabel(run.Status)} · {run.RepoPath}"
                     + (total.Total > 0 ? $" · {TokenUsage.Tokens(total.Total)} tokenů" : "")
                     + (run.CostUsd > 0 ? $" · ekvivalent ${run.CostUsd:0.00}" : "")
                     + (total.FiveHourText() is { } window ? $" · {window}" : "")
                     + (string.IsNullOrWhiteSpace(run.Error) ? "" : $"\nChyba: {run.Error}")
                     + (string.IsNullOrWhiteSpace(run.ReviewSummary) ? "" : $"\nReview: {run.ReviewSummary}");
    }

    private bool CanUseRun() => SelectedRun is not null;

    [RelayCommand(CanExecute = nameof(CanUseRun))]
    private void OpenInFactory()
    {
        if (SelectedRun is { } run) host.OpenInFactory(run.Record);
    }

    /// <summary>Something in the selected run finished: it can continue from the state it ended in, whatever its status.</summary>
    public bool CanResumeRun => SelectedRun is { } run && RunResume.CanContinue(run.Record);

    [RelayCommand(CanExecute = nameof(CanResumeRun))]
    private void ResumeRun()
    {
        if (SelectedRun is { } run) host.ResumeRun(run.Record);
    }

    /// <summary>A new task whose flow the default tool plans from this run's results (<see cref="FollowUpFlow"/>).</summary>
    [RelayCommand(CanExecute = nameof(CanUseRun))]
    private void PlanFollowUp()
    {
        if (SelectedRun is { } run) host.PlanFollowUp(run.Record);
    }

    [RelayCommand(CanExecute = nameof(CanUseRun))]
    private async Task DeleteRunAsync()
    {
        if (SelectedRun is not { } run) return;
        if (!await host.ConfirmAsync("Smazat běh", $"Smazat záznam běhu z {run.Record.StartedAt.LocalDateTime:d. M. HH:mm} (log, diff, předávky)? "
                                                   + "Kód v repozitáři ani sessions nástrojů se tím nemění. Nejde vrátit.")) return;
        Store.Delete(run.Record.Id);
        Refresh();
    }

    [RelayCommand]
    private async Task DeleteTaskAsync()
    {
        if (SelectedTask is not { } task) return;
        var count = Store.List(task.Id).Count;
        if (!await host.ConfirmAsync("Smazat úlohu", $"Smazat úlohu „{task.Name}“ a {count} záznamů jejích běhů? Repozitář ani sessions nástrojů se tím nemění. Nejde vrátit.")) return;
        foreach (var run in Store.List(task.Id)) Store.Delete(run.Id);
        host.DeleteTask(task);
        SelectedTask = null;
        Refresh();
    }

    /// <summary>Opens the node's own tool session interactively in a terminal window, in the run's repository.</summary>
    [RelayCommand]
    private void EnterSession(RunNodeViewModel? node)
    {
        if (node is not { CanContinue: true } || SelectedRun is not { } item) return;
        var record = node.Record;
        host.ShowStatus(host.EnterSession(record.PluginId, record.SessionId!, record.Model, item.Record.WorkPath)
                        ?? $"Session „{record.Title}“ je otevřená v terminálu.");
    }

    private bool CanSendFollowUp(RunNodeViewModel? node) => !IsFollowingUp && node is { CanContinue: true };

    /// <summary>Continues one implement node's own session with the user's message, then refreshes the run's diff.</summary>
    [RelayCommand(CanExecute = nameof(CanSendFollowUp))]
    private async Task SendFollowUpAsync(RunNodeViewModel? node)
    {
        if (node is null || SelectedRun is not { } item || string.IsNullOrWhiteSpace(node.FollowUpText)) return;
        if (!host.IsIdle)
        {
            host.ShowStatus("Navázat jde, až doběhne flow nebo návrh.");
            return;
        }
        if (host.IsSessionOpen(node.Record.SessionId!))
        {
            host.ShowStatus($"Session uzlu „{node.Title}“ máš otevřenou v terminálu. Ukonči ji tam (/exit), pak navazuj tady.");
            return;
        }
        var run = item.Record;
        var message = node.FollowUpText.Trim();
        IsFollowingUp = true;
        host.SetFollowUpBusy(true);
        host.ShowStatus($"{node.ToolName} pokračuje v session uzlu „{node.Title}“…");
        FollowUpLog.Add($"{DateTime.Now:HH:mm} → {node.Record.StepId}: {message}");
        var lines = new System.Text.StringBuilder($"\n--- Navázání {DateTime.Now:yyyy-MM-dd HH:mm:ss} na {node.Record.StepId} ({node.ToolName}) ---\n{message}\n");
        TokenUsage? spent = null;
        void Log(AgentEvent evt)
        {
            if (evt.Usage is { } usage) lock (lines) spent = spent?.Add(usage) ?? usage;
            if (evt.IsUsageOnly) return;
            var line = $"{evt.Time:HH:mm:ss} {evt.Kind}: {evt.Text}";
            lock (lines) lines.AppendLine(line);
            // Only into the log of the run it belongs to: the user may have opened another run meanwhile (agy review M-33).
            if (evt.Kind is AgentEventKind.Text or AgentEventKind.Error or AgentEventKind.Warning or AgentEventKind.Success)
                Dispatcher.UIThread.Post(() => { if (SelectedRun?.Record.Id == run.Id) FollowUpLog.Add("   " + evt.Text); });
        }
        var success = false;
        var summary = "";
        try
        {
            using var tools = await host.UseToolsAsync(CancellationToken.None);
            var agent = host.CreateFollowUpAgent(node.Record.PluginId);
            var result = await Task.Run(() => NodeFollowUp.RunAsync(agent, node.Record, run.WorkPath, message, Log, CancellationToken.None));
            success = result.Success;
            summary = result.Success ? Short(result.FinalText) : result.Error ?? "neznámá chyba";
            if (result.SessionId is { } id && id != node.Record.SessionId) node.Record = node.Record with { SessionId = id };
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception
                                       or IOException or UnauthorizedAccessException or TimeoutException)
        {
            summary = ex.Message;
        }
        finally
        {
            IsFollowingUp = false;
            host.SetFollowUpBusy(false);
        }

        // The follow-up's spending adds to the node's: the record says what the whole session cost.
        if (spent is { IsEmpty: false })
        {
            node.Record = node.Record with { Usage = node.Record.Usage?.Add(spent) ?? spent };
            lock (lines) lines.AppendLine(CultureInfo.InvariantCulture, $"Spotřeba navázání: {spent.Describe()}");
            if (SelectedRun?.Record.Id == run.Id) FollowUpLog.Add($"   Spotřeba navázání: {spent.Describe()}");
        }
        var diff = await DiffAsync(run);
        var updated = run with
        {
            Nodes = run.Nodes.Select(n => n.StepId == node.Record.StepId ? node.Record : n).ToList(),
            CostUsd = run.CostUsd + (spent?.CostUsd ?? 0),
            FollowUps = [.. run.FollowUps, new FollowUpRecord(DateTimeOffset.Now, node.Record.StepId, message, success, summary)],
        };
        try
        {
            string text;
            lock (lines) text = lines.ToString();
            Store.AppendLog(run.Id, text + $"Výsledek: {(success ? "hotovo" : "chyba")} {summary}\n");
            if (diff is not null) Store.WriteDiff(run.Id, diff);
            Store.Update(updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            host.ShowStatus($"Navázání proběhlo, ale záznam se nepodařilo uložit: {ex.Message}");
        }
        node.FollowUpText = success ? "" : node.FollowUpText;
        host.ShowStatus(success ? $"„{node.Title}“: hotovo. Změny jsou v diffu běhu." : $"„{node.Title}“: {summary}");
        var index = Runs.IndexOf(item);
        if (index >= 0) Runs[index] = new RunItem(updated);
        SelectedRun = index >= 0 ? Runs[index] : SelectedRun;
    }

    /// <summary>An interrupted run saved before 0.0.39 has no diff: take it from its baseline (see <see cref="RunDiffs"/>).</summary>
    private async Task RecoverDiffAsync(RunRecord run)
    {
        if (host.GitExecutable is not { } git) return;
        var diff = await Task.Run(() => RunDiffs.ReadOrRecoverAsync(Store, run, b => new GitWorkspace(host.Runner, git, run.WorkPath).DiffSinceAsync(b, CancellationToken.None)));
        if (SelectedRun?.Record.Id == run.Id) DiffText = diff;
    }

    /// <summary>The repository against the run's own baseline, so the diff shows the run and its follow-ups together.</summary>
    private async Task<string?> DiffAsync(RunRecord run)
    {
        if (run.Baseline is not { } baseline || host.GitExecutable is not { } git || !Directory.Exists(run.WorkPath)) return null;
        try { return await new GitWorkspace(host.Runner, git, run.WorkPath).DiffSinceAsync(baseline, CancellationToken.None); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return null; }
    }

    // ---------------------------------------------------------------- tool sessions

    /// <summary>Finds every tool session the factory started (from all run records) and where it lies on disk.</summary>
    [RelayCommand]
    private async Task ScanToolSessionsAsync()
    {
        ToolSessionsSummary = "Hledám…";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var rows = await Task.Run(() => Store.List()
            .SelectMany(run => run.Nodes.Where(n => n.SessionId is not null && !n.SessionDeleted).Select(n => (run, n)))
            .Select(x => (x.run, x.n, info: Core.Sessions.ToolSessions.Locate(x.n.PluginId, x.n.SessionId!, home)))
            .ToList());
        ToolSessions.Clear();
        foreach (var (run, node, info) in rows)
            ToolSessions.Add(new ToolSessionRow(run, node, host.AllPlugins.FirstOrDefault(p => p.Info.Id == node.PluginId)?.Name ?? node.PluginId, info));
        var found = rows.Where(r => r.info.Exists).ToList();
        ToolSessionsSummary = rows.Count == 0
            ? "Továrna zatím nezaložila žádnou session, kterou by šlo uklidit."
            : $"{rows.Count} sessions z běhů, na disku {found.Count} ({ToolSessionRow.FormatSize(found.Sum(r => r.info.Bytes))}).";
    }

    [RelayCommand]
    private async Task DeleteToolSessionAsync(ToolSessionRow? row)
    {
        if (row is null) return;
        if (!await host.ConfirmAsync("Smazat session nástroje",
                $"Trvale smazat session {row.Node.SessionId} ({row.ToolName}, uzel „{row.Node.Title}“, {row.SizeText})? "
                + "Na tenhle uzel pak už nepůjde navázat. Nejde vrátit.")) return;
        await DeleteSessionsAsync([row]);
    }

    [RelayCommand]
    private async Task DeleteAllToolSessionsAsync()
    {
        var rows = ToolSessions.Where(r => r.Exists).ToList();
        if (rows.Count == 0) return;
        if (!await host.ConfirmAsync("Smazat sessions nástrojů",
                $"Trvale smazat všech {rows.Count} sessions, které založila továrna ({ToolSessionRow.FormatSize(rows.Sum(r => r.Info.Bytes))})? "
                + "Tvoje vlastní sessions v Claude, agy a Codexu zůstanou. Na tyhle uzly pak už nepůjde navázat. Nejde vrátit.")) return;
        await DeleteSessionsAsync(rows);
    }

    private async Task DeleteSessionsAsync(List<ToolSessionRow> rows)
    {
        var errors = new List<string>();
        foreach (var row in rows)
        {
            var error = await Core.Sessions.ToolSessions.DeleteAsync(row.Info, host.Runner, host.CodexExecutable, CancellationToken.None, Core.Grok.GrokPlugin.NativeExecutable());
            if (error is not null) { errors.Add(error); continue; }
            // Remember it in the run, so the node no longer offers a follow-up.
            if (Store.Get(row.Run.Id) is { } run)
                Store.Update(run with { Nodes = run.Nodes.Select(n => n.StepId == row.Node.StepId ? n with { SessionDeleted = true } : n).ToList() });
        }
        host.ShowStatus(errors.Count == 0 ? $"Smazáno sessions: {rows.Count}." : string.Join(" ", errors));
        await ScanToolSessionsAsync();
        Refresh();
    }

    private static string Short(string text)
    {
        var line = text.Trim().Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        return line.Length <= 200 ? line : line[..197] + "…";
    }
}
