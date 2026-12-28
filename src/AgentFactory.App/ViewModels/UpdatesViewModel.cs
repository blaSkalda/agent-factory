using System.Diagnostics;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Updates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentFactory.App.ViewModels;

/// <summary>
/// Keeps the CLI tools and the app itself current behind the scenes. Tools: every <see cref="ToolUpdater.Interval"/>,
/// only while no flow runs or plans (an exe cannot be replaced while it runs). App: checks GitHub Releases at start
/// and every <see cref="AppUpdater.Interval"/>, downloads a newer MSI and installs it when the app closes.
/// </summary>
public sealed partial class UpdatesViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(20);

    private readonly Func<bool> _isIdle;
    private readonly Func<IReadOnlyList<IPlugin>, Task> _onToolsChanged;
    private readonly AppUpdater? _app;
    private readonly string _updatesFolder;
    private DateTimeOffset? _lastAppCheck;
    private bool _relaunchAfterInstall;

    public UpdatesViewModel(
        IReadOnlyList<IPlugin> plugins,
        IProcessRunner runner,
        bool autoUpdate,
        DateTimeOffset? lastToolUpdate,
        Func<bool> isIdle,
        Func<IReadOnlyList<IPlugin>, Task> onToolsChanged)
    {
        Tools = new ToolUpdater(plugins) { AutoUpdateAllowed = () => AutoUpdate };
        _autoUpdate = autoUpdate;
        LastToolUpdate = lastToolUpdate;
        _isIdle = isIdle;
        _onToolsChanged = onToolsChanged;
        _updatesFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentFactory", "updates");

        var current = Version.TryParse(MainWindow.AppVersion, out var v) ? v : new Version(0, 0, 0);
        if (AppInstall.IsInstalledCopy(Environment.ProcessPath, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)))
        {
            var gh = ExecutableLocator.Find("gh", OperatingSystem.IsWindows()
                ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI")]
                : null);
            _app = new AppUpdater(runner, gh, current, _updatesFolder);
            _appStatus = "ověřím při startu";
        }
        else
        {
            _appStatus = NotUpdatingReason();
        }
        _toolsStatus = lastToolUpdate is { } last ? $"naposledy {last.LocalDateTime:d. M. HH:mm}" : "zatím neproběhla";
    }

    /// <summary>Why this copy does not update itself: only the Windows MSI install does.</summary>
    private static string NotUpdatingReason()
    {
        if (OperatingSystem.IsMacOS())
            return "na macOS sama neaktualizuje: novou verzi stáhni z vydání na GitHubu (AgentFactory-…-macos-….dmg)";
        if (OperatingSystem.IsLinux())
            return "na Linuxu sama neaktualizuje: novou verzi stáhni z vydání na GitHubu (AgentFactory-…-linux-….AppImage)";
        return "jen u nainstalované verze (tahle běží ze zdrojáků)";
    }

    public ToolUpdater Tools { get; }
    public bool CanCheckApp => _app is not null;
    public DateTimeOffset? LastToolUpdate { get; private set; }

    [ObservableProperty] private bool _autoUpdate;
    [ObservableProperty] private string _toolsStatus;
    [ObservableProperty] private string _appStatus;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(UpdateToolsNowCommand))] private bool _isUpdatingTools;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAppUpdateReady), nameof(AppUpdateBanner))]
    [NotifyCanExecuteChangedFor(nameof(RestartToUpdateCommand))]
    private AppUpdateCheck? _appCheck;

    public bool IsAppUpdateReady => AppCheck is { State: AppUpdateState.Ready, InstallerPath: not null };
    public string AppUpdateBanner => AppCheck?.Release is { } r ? $"Nová verze {r.Version}" : "";

    private readonly CancellationTokenSource _stop = new();

    /// <summary>Reports the last automatic install, then checks now and every <see cref="Tick"/> until <see cref="Stop"/>.</summary>
    public async Task StartAsync(Action<string> status)
    {
        if (_app is not null && AppInstall.ReadOutcome(_updatesFolder, CurrentVersion) is { } outcome)
            status(outcome);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await TickAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One failed tick must not end the background updates for the rest of the session.
                status($"Aktualizace na pozadí selhala: {ex.Message}");
            }
            try
            {
                await Task.Delay(Tick, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Ends the background loop (the app is closing).</summary>
    public void Stop() => _stop.Cancel();

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        Tools.Dispose();
    }

    /// <summary>The factory became idle or busy: the manual update button follows it.</summary>
    public void IdleChanged() => UpdateToolsNowCommand.NotifyCanExecuteChanged();

    private static Version CurrentVersion => Version.TryParse(MainWindow.AppVersion, out var v) ? v : new Version(0, 0, 0);

    private async Task TickAsync()
    {
        if (!AutoUpdate) return;
        var now = DateTimeOffset.Now;
        if (_app is not null && (_lastAppCheck is null || now - _lastAppCheck >= AppUpdater.Interval))
            await CheckAppNowAsync();
        if (ToolUpdater.IsDue(LastToolUpdate, now) && CanUpdateTools())
            await UpdateToolsNowAsync();
    }

    /// <summary>Never while a flow runs or plans: an exe cannot be replaced while it runs.</summary>
    private bool CanUpdateTools() => !IsUpdatingTools && _isIdle();

    [RelayCommand(CanExecute = nameof(CanUpdateTools))]
    private async Task UpdateToolsNowAsync()
    {
        IsUpdatingTools = true;
        ToolsStatus = "aktualizuji…";
        try
        {
            // UpdateAllAsync itself refuses to start while a plan or run holds the tools (ToolUpdater.UseAsync),
            // which closes the window between the idle check above and the batch starting.
            var results = await Task.Run(() => Tools.UpdateAllAsync(null, CancellationToken.None), CancellationToken.None);
            if (results is null)
            {
                ToolsStatus = "odloženo, nástroje právě používá flow";
                return;
            }
            // A batch where everything failed (no network, a locked file) is retried at the next tick, not in 12 h.
            if (results.Count == 0 || results.Any(r => r.Result.Succeeded))
                LastToolUpdate = DateTimeOffset.Now;
            ToolsStatus = results.Count == 0
                ? "žádný nainstalovaný nástroj"
                : string.Join("   ·   ", results.Select(r => $"{r.Plugin.Info.Name}: {r.Result.Detail}"));
            var changed = results.Where(r => r.Result.Changed).Select(r => r.Plugin).ToList();
            if (changed.Count > 0) await _onToolsChanged(changed);
        }
        finally
        {
            IsUpdatingTools = false;
        }
    }

    private bool _isCheckingApp;

    [RelayCommand]
    private async Task CheckAppNowAsync()
    {
        // The periodic tick and the button would otherwise download into the same .msi at the same time.
        if (_app is not { } app || _isCheckingApp) return;
        _isCheckingApp = true;
        AppStatus = "hledám novou verzi…";
        try
        {
            var check = await Task.Run(() => app.CheckAsync(CancellationToken.None), CancellationToken.None);
            _lastAppCheck = DateTimeOffset.Now;
            AppCheck = check;
            AppStatus = check.Detail;
        }
        finally
        {
            _isCheckingApp = false;
        }
    }

    private bool CanRestart() => IsAppUpdateReady;

    /// <summary>Closes the app; <see cref="InstallOnExit"/> installs the new version and starts it again.</summary>
    [RelayCommand(CanExecute = nameof(CanRestart))]
    private void RestartToUpdate()
    {
        _relaunchAfterInstall = true;
        RestartRequested?.Invoke();
    }

    /// <summary>Raised when the user wants to restart into the new version; the window closes itself.</summary>
    public event Action? RestartRequested;

    /// <summary>
    /// Called while the window closes: starts <c>msiexec</c> on a ready MSI (silent, per-user). Restart Manager
    /// closes this process if it is still around when the exe is replaced; after "Restartovat" the MSI itself
    /// starts the new version (<c>RELAUNCH=1</c>).
    /// </summary>
    public void InstallOnExit()
    {
        if (!AutoUpdate && !_relaunchAfterInstall) return;
        if (AppCheck is not { State: AppUpdateState.Ready, InstallerPath: { } msi, Release: { } release } || !File.Exists(msi)) return;
        // Checked again right before msiexec: the MSI waited (maybe hours) in a folder any process of this user
        // can write to, and it installs silently (audit C-14, GEM-03).
        if (!AppUpdater.StillMatches(msi, release)) return;
        try
        {
            AppInstall.RecordAttempt(_updatesFolder, release.Version);
            var msiexec = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
            var psi = new ProcessStartInfo(msiexec) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in AppInstall.MsiexecArguments(msi, _updatesFolder, _relaunchAfterInstall)) psi.ArgumentList.Add(arg);
            Process.Start(psi);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // The MSI stays downloaded; the next close tries again.
        }
    }
}
