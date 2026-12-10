using System.Globalization;

namespace AgentFactory.Core.Flow;

/// <summary>A window that is over the threshold, and when it resets.</summary>
public sealed record LimitWait(string Window, double Used, DateTimeOffset ResetsAt)
{
    public string Describe(double threshold) => string.Create(CultureInfo.InvariantCulture,
        $"{Window} limit {Math.Round(Used * 100):0} % (práh {Math.Round(threshold * 100):0} %), reset {ResetsAt.ToLocalTime():d. M. HH:mm}");
}

/// <summary>
/// The latest plan windows each tool reported (Claude Code's <c>rate_limit_event</c>, Codex's session file), per plugin.
/// One instance lives as long as the app, so a run starts with what the previous one learned; a window whose reset has
/// passed no longer counts.
/// </summary>
public sealed class PlanLimitMonitor
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, PlanLimits> _latest = [];

    /// <summary>A plugin's windows changed (for the UI).</summary>
    public event Action<string, PlanLimits>? Changed;

    public void Report(string pluginId, PlanLimits limits)
    {
        if (string.IsNullOrEmpty(pluginId)) return;
        PlanLimits merged;
        lock (_lock)
        {
            // A report may carry only one window; keep the other from before.
            merged = _latest.TryGetValue(pluginId, out var old) ? Merge(old, limits) : limits;
            _latest[pluginId] = merged;
        }
        Changed?.Invoke(pluginId, merged);
    }

    private static PlanLimits Merge(PlanLimits old, PlanLimits limits)
    {
        // A report without a reset time keeps the known one (agy code review M-20).
        var fiveHourReset = limits.FiveHourResetsAt ?? old.FiveHourResetsAt;
        var sevenDayReset = limits.SevenDayResetsAt ?? old.SevenDayResetsAt;
        return new PlanLimits(limits.FiveHour ?? old.FiveHour, limits.SevenDay ?? old.SevenDay, fiveHourReset, sevenDayReset);
    }

    public PlanLimits? Latest(string pluginId)
    {
        lock (_lock) return _latest.GetValueOrDefault(pluginId);
    }

    /// <summary>
    /// The window that holds the tool back: used at or over <paramref name="threshold"/> and its reset still ahead. When
    /// both are over, the one that resets later (waiting for the earlier one alone would not be enough).
    /// </summary>
    public LimitWait? Blocking(string pluginId, double threshold, DateTimeOffset now)
    {
        var limits = Latest(pluginId);
        if (limits is null) return null;
        LimitWait? Window(string name, double? used, DateTimeOffset? resets) =>
            used is { } u && u >= threshold && resets is { } r && r > now ? new LimitWait(name, u, r) : null;
        return new[] { Window("5h", limits.FiveHour, limits.FiveHourResetsAt), Window("týdenní", limits.SevenDay, limits.SevenDayResetsAt) }
            .OfType<LimitWait>()
            .OrderByDescending(w => w.ResetsAt)
            .FirstOrDefault();
    }
}

/// <summary>
/// "Wait for the reset before a limit runs out" (owner, 2026-11-22: "threshold na agenty, aby 10 % před vypršením
/// limitu zastavili a čekali na reset"). Before a node starts, and before every further turn of a tool (a fix, another
/// review round), the runner asks <see cref="Threshold"/> (read live, so switching it off in the app lets waiting nodes
/// go on within a minute) and waits while the node's tool has a window at or over it. A turn already running is not
/// interrupted. Tools that report no windows (Antigravity) are never held.
/// </summary>
public sealed class LimitPause(PlanLimitMonitor monitor, Func<double?> threshold)
{
    public PlanLimitMonitor Monitor { get; } = monitor;
    /// <summary>The fraction (0.9 = stop at 90 % used), or null when the pause is switched off.</summary>
    public Func<double?> Threshold { get; } = threshold;
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.Now;
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    /// <summary>How often a waiting node looks again (the setting may change, a report may arrive).</summary>
    public TimeSpan CheckEvery { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>Waited past the reset, so the window has really turned over.</summary>
    public TimeSpan AfterReset { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Asks a tool that only reports on request (Antigravity's <c>/usage</c>) for its windows; called before every check,
    /// the app throttles it. Null: nothing to ask.
    /// </summary>
    public Func<string, CancellationToken, Task>? Refresh { get; init; }

    /// <summary>
    /// The monitor key a node's windows are kept under: the plugin, except Antigravity, whose model groups (Gemini,
    /// Claude and GPT, Gemini 4 Argon) are separate quotas (<see cref="Antigravity.AgyUsage"/>).
    /// </summary>
    public static string KeyFor(string pluginId, string? model) =>
        pluginId == Plugins.AntigravityPlugin.Id ? Antigravity.AgyUsage.LimitKey(model) : pluginId;

    /// <summary>A window counts until <see cref="AfterReset"/> past its reset, so the node starts on a fresh window.</summary>
    public LimitWait? Blocking(string pluginId) =>
        Threshold() is { } t ? Monitor.Blocking(pluginId, t, Now() - AfterReset) : null;
}
