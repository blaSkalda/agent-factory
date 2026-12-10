using System.Collections.ObjectModel;
using System.Globalization;
using AgentFactory.App.Services;
using AgentFactory.Core;
using AgentFactory.Core.Antigravity;
using AgentFactory.Core.Codex;
using AgentFactory.Core.Flow;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentFactory.App.ViewModels;

/// <summary>One tool's plan windows on the card, as it last reported them.</summary>
public sealed partial class LimitRow(string pluginId, string name, string text) : ObservableObject
{
    public string PluginId { get; } = pluginId;
    public string Name { get; } = name;
    [ObservableProperty] private string _text = text;
    [ObservableProperty] private bool _isOver;
}

/// <summary>
/// Pluginy → "Limity předplatných" (owner, 2026-11-22: "threshold na agenty, aby 10 % před vypršením limitu zastavili a
/// čekali na reset"): the switch and the threshold of <see cref="LimitPause"/>, and what each tool last said about its
/// windows. Claude Code reports them in its stream, Codex in its session file, Antigravity on request (<c>agy -p /usage</c>,
/// per model group, asked at most once a minute).
/// </summary>
public sealed partial class LimitsViewModel : ObservableObject, IDisposable
{
    public const int MinThreshold = 50;
    public const int MaxThreshold = 99;

    /// <summary>The threshold as a fraction, NaN when switched off (a double can be read atomically from the runner's threads).</summary>
    private double _fraction = double.NaN;

    public PlanLimitMonitor Monitor { get; } = new();
    public ObservableCollection<LimitRow> Rows { get; } =
    [
        new("claude-code", "Claude Code", "zatím nehlášeno (hlásí se při prvním volání)"),
        new("codex", "Codex", "zatím nehlášeno"),
        new(AgyUsage.GeminiKey, "Antigravity · Gemini", "zatím nezjištěno"),
        new(AgyUsage.ClaudeGptKey, "Antigravity · Claude a GPT", "zatím nezjištěno"),
        new(AgyUsage.ArgonKey, "Antigravity · Gemini 4 Argon", "zatím nezjištěno"),
        new(Core.Grok.GrokPlugin.Id, "Grok", "limity zatím nehlásí (grok usage je neukazuje), nečeká se"),
    ];

    private static readonly TimeSpan AgyRefreshEvery = TimeSpan.FromMinutes(1);
    private readonly Func<CancellationToken, Task<IReadOnlyDictionary<string, PlanLimits>?>>? _agyUsage;
    private readonly SemaphoreSlim _agyLock = new(1, 1);
    private DateTimeOffset _agyAsked = DateTimeOffset.MinValue;

    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private int _threshold;

    public LimitsViewModel(AppSettings settings, Func<CancellationToken, Task<IReadOnlyDictionary<string, PlanLimits>?>>? agyUsage = null)
    {
        _agyUsage = agyUsage;
        _isEnabled = settings.LimitPauseEnabled;
        _threshold = Math.Clamp(settings.LimitPauseThreshold, MinThreshold, MaxThreshold);
        Refresh();
        Monitor.Changed += (id, limits) => Dispatcher.UIThread.Post(() => Show(id, limits));
        // What the newest Codex session says about the account, so the first Codex node already knows.
        _ = Task.Run(() =>
        {
            try { if (CodexRateLimits.Latest(CodexImageGenerator.DefaultCodexHome()) is { } codex) Monitor.Report("codex", codex); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* no Codex sessions to read */ }
        });
    }

    /// <summary>For the runner: read on its threads, so it is a plain field the UI keeps current.</summary>
    public LimitPause CreatePause() => new(Monitor, () => Volatile.Read(ref _fraction) is var f && !double.IsNaN(f) ? f : null)
    {
        Refresh = (pluginId, ct) => pluginId == Core.Plugins.AntigravityPlugin.Id ? RefreshAgyAsync(force: false, ct) : Task.CompletedTask,
    };

    /// <summary>Asks agy for its windows (at most once a minute unless forced); a failure leaves the last known state.</summary>
    public async Task RefreshAgyAsync(bool force, CancellationToken ct)
    {
        if (_agyUsage is null) return;
        await _agyLock.WaitAsync(ct);
        try
        {
            if (!force && DateTimeOffset.Now - _agyAsked < AgyRefreshEvery) return;
            _agyAsked = DateTimeOffset.Now;
            if (await _agyUsage(ct) is not { } limits) return;
            foreach (var (key, value) in limits) Monitor.Report(key, value);
        }
        finally
        {
            // The window may have closed and disposed it meanwhile (agy code review H-14).
            try { _agyLock.Release(); }
            catch (ObjectDisposedException) { /* closing */ }
        }
    }

    public string Summary => IsEnabled
        ? $"Uzel nezačne (ani další kolo opravy či review), dokud je 5hodinové nebo týdenní okno jeho nástroje na {Threshold} % nebo víc; počká na reset a pokračuje sám."
        : "Vypnuto: uzly běží, dokud nástroj sám neodmítne pokračovat.";

    partial void OnIsEnabledChanged(bool value) => Refresh();
    partial void OnThresholdChanged(int value)
    {
        if (value is < MinThreshold or > MaxThreshold) { Threshold = Math.Clamp(value, MinThreshold, MaxThreshold); return; }
        Refresh();
    }

    private void Refresh()
    {
        Volatile.Write(ref _fraction, IsEnabled ? Threshold / 100.0 : double.NaN);
        OnPropertyChanged(nameof(Summary));
        foreach (var id in Rows.Select(r => r.PluginId).ToList())
            if (Monitor.Latest(id) is { } limits) Show(id, limits);
    }

    private void Show(string pluginId, PlanLimits limits)
    {
        if (Rows.FirstOrDefault(r => r.PluginId == pluginId) is not { } row) return;
        var now = DateTimeOffset.Now;
        string Window(string name, double? used, DateTimeOffset? reset)
        {
            if (used is not { } u) return "";
            var when = reset is { } r && r > now ? $" (reset {r.ToLocalTime():d. M. HH:mm})" : " (už resetováno)";
            return string.Create(CultureInfo.InvariantCulture, $"{name} {Math.Round(u * 100):0} %{when}");
        }
        row.Text = string.Join(" · ", new[] { Window("5h", limits.FiveHour, limits.FiveHourResetsAt), Window("týden", limits.SevenDay, limits.SevenDayResetsAt) }
            .Where(t => t.Length > 0));
        row.IsOver = IsEnabled && Monitor.Blocking(pluginId, Threshold / 100.0, now) is not null;
    }

    public void Dispose() => _agyLock.Dispose();
}
