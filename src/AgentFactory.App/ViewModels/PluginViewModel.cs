using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using AgentFactory.App.Services;
using AgentFactory.Core.Claude;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentFactory.App.ViewModels;

public sealed record ConnectActionViewModel(ConnectAction Action)
{
    public string Label => Action.Label;
    public string? Hint => Action.Hint;
}

/// <summary>
/// One plugin card: what it can do, how it is billed, whether it is connected, and how to connect it. Installers
/// and sign-ins run inside the app in the OS's own shell (no separate window); their output shows on the card.
/// </summary>
public sealed partial class PluginViewModel : ObservableObject, IDisposable
{
    private const int MaxOutputChars = 20_000;
    private readonly IProcessRunner _runner;
    private readonly Action _onStatusChanged;
    private readonly StringBuilder _output = new();
    private CancellationTokenSource? _actionCts;

    public PluginViewModel(IPlugin plugin, IProcessRunner runner, Action onStatusChanged, bool enabled = true)
    {
        Plugin = plugin;
        _isEnabled = enabled;
        _runner = runner;
        _onStatusChanged = onStatusChanged;
        Badge = BrushFor(plugin.Info.Vendor);
    }

    public IPlugin Plugin { get; }
    public PluginInfo Info => Plugin.Info;
    public string Name => Info.Name;
    public string Vendor => Info.Vendor;
    public string Description => Info.Description;
    public string Billing => Info.Billing;
    public bool Experimental => Info.Experimental;
    public IBrush Badge { get; }

    public IEnumerable<string> CapabilityLabels => Info.Capabilities.Select(Label);

    public ObservableCollection<ConnectActionViewModel> Actions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(IsReady), nameof(IsChecking), nameof(NeedsAttention), nameof(DisplayName))]
    private PluginStatus _status = PluginStatus.Checking;

    /// <summary>
    /// Off = the factory leaves the tool alone (owner, 2026-11-23: "všechny pluginy by měly umět odhlášení a disable"):
    /// no probe, no model list, not offered to the planner or a node, not consulted, not updated. The sign-in stays.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(IsReady), nameof(IsChecking), nameof(NeedsAttention), nameof(DisplayName), nameof(IsDisabled))]
    private bool _isEnabled;

    public bool IsDisabled => !IsEnabled;

    /// <summary>Fired when the user flips the switch (MainViewModel saves the setting and re-reads the pickers).</summary>
    public event Action<PluginViewModel>? EnabledChanged;

    /// <summary>The yes/no dialog for an action with <see cref="ConnectAction.Confirm"/>; set by MainViewModel. Null = refuse.</summary>
    public Func<string, string, Task<bool>>? Confirm { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        EnabledChanged?.Invoke(this);
        _ = ProbeAsync();
    }

    [ObservableProperty] private bool _isEnteringSecret;
    [ObservableProperty] private string _secretInput = "";
    [ObservableProperty] private string _secretName = "";
    [ObservableProperty] private string _message = "";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanAct))] private bool _isActionRunning;
    [ObservableProperty] private string _runningLabel = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasOutput))] private string _outputText = "";
    [ObservableProperty] private int _outputCaret;

    public bool HasOutput => OutputText.Length > 0;
    public bool CanAct => !IsActionRunning;
    public bool IsReady => IsEnabled && Status.IsReady;
    public bool IsChecking => IsEnabled && Status.State == ConnectionState.Checking;
    public bool NeedsAttention => IsEnabled && Status.State is ConnectionState.NotInstalled or ConnectionState.NotConnected or ConnectionState.Error;

    public string StatusText => !IsEnabled ? "Vypnuto: továrna tento nástroj nepoužívá, neověřuje ani neaktualizuje. Přihlášení zůstává." : Status.State switch
    {
        ConnectionState.Ready => $"✓ Připojeno: {Status.Detail}",
        ConnectionState.Checking => "… Ověřuji",
        ConnectionState.NotInstalled => $"✗ Nenainstalováno: {Status.Detail}",
        ConnectionState.NotConnected => $"✗ Nepřipojeno: {Status.Detail}",
        _ => $"✗ Chyba: {Status.Detail}",
    };

    /// <summary>Label for role pickers: name plus a readiness mark.</summary>
    public string DisplayName => !IsEnabled ? $"{Name}  ⏻ vypnuto" : Status.State switch
    {
        ConnectionState.Ready => $"{Name}  ✓",
        ConnectionState.Checking => $"{Name}  …",
        _ => $"{Name}  ✗ nepřipojeno",
    };

    [RelayCommand]
    public async Task ProbeAsync()
    {
        if (!IsEnabled)
        {
            Actions.Clear();
            Message = "";
            _onStatusChanged();
            return;
        }

        Status = PluginStatus.Checking;
        PluginStatus status;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            status = await Task.Run(() => Plugin.ProbeAsync(timeout.Token), timeout.Token);
        }
        catch (OperationCanceledException)
        {
            status = new(ConnectionState.Error, "Ověření trvalo příliš dlouho.");
        }
        catch (Exception ex)
        {
            status = new(ConnectionState.Error, ex.Message);
        }

        Status = status;
        Actions.Clear();
        foreach (var action in Plugin.ConnectActions(status))
            Actions.Add(new ConnectActionViewModel(action));
        _onStatusChanged();
    }

    [RelayCommand]
    private async Task RunActionAsync(ConnectActionViewModel? item)
    {
        if (item is null || IsActionRunning) return;
        var action = item.Action;
        Message = "";
        if (action.Confirm is { } question && (Confirm is null || !await Confirm(action.Label, question)))
            return;
        switch (action.Kind)
        {
            case ConnectActionKind.OpenUrl:
                OpenUrl(action.Value);
                return;
            case ConnectActionKind.EnterSecret:
                SecretName = action.Value;
                SecretInput = "";
                IsEnteringSecret = true;
                var source = SecretStore.SourceOf(action.Value);
                Message = source is null ? "" : $"Aktuální klíč: {source}.";
                return;
            case ConnectActionKind.RunCommand:
                await RunInAppAsync(action, ct => RunShellAsync(action.Value, ct));
                return;
            case ConnectActionKind.PluginTask:
                await RunInAppAsync(action, ct => Plugin.RunTaskAsync(action.Value, AppendOutput, ct));
                return;
            case ConnectActionKind.ForgetSecret:
                SecretStore.Remove(action.Value);
                IsEnteringSecret = false;
                await ProbeAsync();
                Message = SecretStore.SourceOf(action.Value) is { } left
                    ? $"Klíč uložený v aplikaci je smazaný; zůstává {left}."
                    : "Klíč je smazaný.";
                return;
        }
    }

    /// <summary>Runs a connect step on a worker thread, streams its output to the card, then re-checks the plugin.</summary>
    private async Task RunInAppAsync(ConnectAction action, Func<CancellationToken, Task<string?>> work)
    {
        // A local source: Dispose (window closed) may clear the field while this still runs (agy code review H-14).
        var cts = new CancellationTokenSource();
        _actionCts = cts;
        IsActionRunning = true;
        RunningLabel = $"{action.Label}…";
        ClearOutput();
        if (action.Hint is not null) AppendOutput(action.Hint);
        if (action.Kind == ConnectActionKind.RunCommand) AppendOutput($"> {action.Value}");

        string? error;
        try
        {
            var token = cts.Token;
            error = await Task.Run(() => work(token), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            error = "Zrušeno.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            IsActionRunning = false;
            if (_actionCts == cts) _actionCts = null;
            cts.Dispose();
        }

        AppendOutput(error is null ? "✓ Hotovo." : $"✗ {error}");
        await ProbeAsync();
    }

    private async Task<string?> RunShellAsync(string command, CancellationToken ct)
    {
        // Same cleaned environment as headless runs: a sign-in must not inherit a parent Claude Code session.
        var environment = ClaudeCli.EnvironmentOverrides(Environment.GetEnvironmentVariables().Keys.Cast<string>());
        var spec = SystemShell.Build(command, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), environment);
        var result = await _runner.RunAsync(spec, AppendOutput, AppendOutput, ct);
        return result.ExitCode == 0 ? null : $"Příkaz skončil s kódem {result.ExitCode}.";
    }

    [RelayCommand]
    private void CancelAction()
    {
        try { _actionCts?.Cancel(); }
        catch (ObjectDisposedException) { /* it just ended */ }
    }

    /// <summary>Cancels a running step; the step's own finally disposes its token source.</summary>
    public void Dispose()
    {
        try { _actionCts?.Cancel(); }
        catch (ObjectDisposedException) { /* it just ended */ }
        _actionCts = null;
    }

    private void ClearOutput()
    {
        lock (_output) _output.Clear();
        Dispatcher.UIThread.Post(() => { OutputText = ""; OutputCaret = 0; });
    }

    private void AppendOutput(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        string text;
        lock (_output)
        {
            _output.AppendLine(line.TrimEnd());
            if (_output.Length > MaxOutputChars) _output.Remove(0, _output.Length - MaxOutputChars);
            text = _output.ToString();
        }
        Dispatcher.UIThread.Post(() => { OutputText = text; OutputCaret = text.Length; });
    }

    [RelayCommand]
    private async Task SaveSecretAsync()
    {
        if (string.IsNullOrWhiteSpace(SecretInput)) return;
        try
        {
            SecretStore.Set(SecretName, SecretInput);
            Message = $"{SecretName} uložen (šifrovaně pro tvůj účet Windows).";
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or IOException or UnauthorizedAccessException
                                       or System.Security.Cryptography.CryptographicException)
        {
            Message = ex.Message;
        }
        SecretInput = "";
        IsEnteringSecret = false;
        await ProbeAsync();
    }

    [RelayCommand]
    private void CancelSecret()
    {
        SecretInput = "";
        IsEnteringSecret = false;
    }

    /// <summary>.NET opens URLs with the platform's handler (shell on Windows, open on macOS, xdg-open on Linux).</summary>
    private void OpenUrl(string url)
    {
        // Only web links: with UseShellExecute a file path or another scheme would start a program (GEM-14).
        if (!Core.Security.LinkGuard.IsWebLink(url))
        {
            Message = $"Odkaz nejde otevřít, není to webová adresa: {url}";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Message = $"Odkaz se nepodařilo otevřít: {url}";
        }
    }

    public static string Label(Capability capability) => capability switch
    {
        Capability.Implement => "Implementace",
        Capability.Review => "Review",
        Capability.Images => "Obrázky",
        Capability.Plan => "Návrh flow",
        _ => capability.ToString(),
    };

    public static IBrush BrushFor(string vendor) => vendor switch
    {
        "Anthropic" => new SolidColorBrush(Color.Parse("#D97757")),
        "Google" => new SolidColorBrush(Color.Parse("#4A86E8")),
        "OpenAI" => new SolidColorBrush(Color.Parse("#10A37F")),
        _ => new SolidColorBrush(Color.Parse("#8A8F98")),
    };
}
