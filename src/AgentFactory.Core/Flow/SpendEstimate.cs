using System.Globalization;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Flow;

/// <summary>What one finished node of a past run spent, as its tools reported it.</summary>
public sealed record SpendSample(string PluginId, StepKind Kind, string? Model, TokenUsage Usage);

/// <summary>A median with the range most past values fell into (20th–80th percentile, or min–max for fewer than 5).</summary>
public sealed record Spread(double Median, double Low, double High)
{
    public static Spread? Of(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0) return null;
        return sorted.Length >= 5
            ? new Spread(Quantile(sorted, 0.5), Quantile(sorted, 0.2), Quantile(sorted, 0.8))
            : new Spread(Quantile(sorted, 0.5), sorted[0], sorted[^1]);
    }

    private static double Quantile(double[] sorted, double q)
    {
        var at = q * (sorted.Length - 1);
        var low = (int)Math.Floor(at);
        var high = Math.Min(low + 1, sorted.Length - 1);
        return sorted[low] + (sorted[high] - sorted[low]) * (at - low);
    }

    public Spread Plus(Spread other) => new(Median + other.Median, Low + other.Low, High + other.High);
}

/// <summary>
/// What a node will probably spend, from nodes of earlier runs with the same tool, kind and model (owner, 2026-11-25:
/// "Šlo by udělat cost estimation? Nebo 5 hour limit estimation pro každý uzel?"). Nothing is computed from the prompt:
/// most of a node's tokens go to what the agent decides to read, so only history says anything, and only as a range.
/// </summary>
public sealed record NodeEstimate(string Basis, int Count, Spread? Tokens, Spread? Window, int WindowCount, Spread? CostUsd)
{
    /// <summary>The inspector's line: "~8 % 5h okna (1–19 %) · ~7,6 M tokenů · ekv. ~$4.17 · podle 12 uzlů (Claude Code · implementace)".</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Window is { } w) parts.Add($"~{Points(w.Median)} 5h okna ({Points(w.Low, unit: false)}–{Points(w.High)})");
        if (Tokens is { } t) parts.Add($"~{TokenUsage.Tokens((long)t.Median)} tokenů ({TokenUsage.Tokens((long)t.Low)}–{TokenUsage.Tokens((long)t.High)})");
        if (CostUsd is { } c) parts.Add($"ekv. ~${c.Median.ToString("0.00", CultureInfo.InvariantCulture)}");
        var basis = WindowCount > 0 && WindowCount < Count ? $"podle {Count} uzlů, okno u {WindowCount}" : $"podle {Count} uzlů";
        return $"{string.Join(" · ", parts)} · {basis} ({Basis})";
    }

    /// <summary>For the graph card before the run: "≈8 % okna", or tokens when no window was ever measured.</summary>
    public string CardText
    {
        get
        {
            if (Window is { } w) return $"≈{Points(w.Median)} okna";
            return Tokens is { } t ? $"≈{TokenUsage.Tokens((long)t.Median)}" : "";
        }
    }

    /// <summary>Percentage points of a window: "8 %", "&lt;1 %".</summary>
    public static string Points(double fraction, bool unit = true)
    {
        var p = fraction * 100;
        var text = p is > 0 and < 0.5 ? "<1" : Math.Round(p).ToString("0", CultureInfo.InvariantCulture);
        return unit ? text + " %" : text;
    }
}

/// <summary>One plan window over the whole flow: where it is now and where the flow's nodes probably take it.</summary>
public sealed record WindowForecast(string Key, string Name, double? Now, Spread Added, int Nodes, string? WaitsAt, double? Threshold)
{
    public string Describe()
    {
        var now = Now is { } n ? $"teď {NodeEstimate.Points(n)}, " : "";
        var end = Now is { } m ? $" → ~{NodeEstimate.Points(m + Added.Median)}" : "";
        var text = $"{Name}: {now}flow odhadem +{NodeEstimate.Points(Added.Median)} ({NodeEstimate.Points(Added.Low, unit: false)}–{NodeEstimate.Points(Added.High)}){end}";
        if (WaitsAt is not null && Threshold is { } t)
            text += t >= 1
                ? $" · u uzlu „{WaitsAt}“ nejspíš narazí na limit"
                : $" · u uzlu „{WaitsAt}“ nejspíš dojde na práh {NodeEstimate.Points(t)} a počká na reset";
        return text;
    }
}

/// <summary>The whole flow's forecast, per plan window, plus what could not be estimated.</summary>
public sealed record FlowForecast(IReadOnlyList<WindowForecast> Windows, double? CostUsd, int WithoutWindow, int WithoutData)
{
    public bool IsEmpty => Windows.Count == 0 && CostUsd is null && WithoutWindow == 0 && WithoutData == 0;
    public bool Waits => Windows.Any(w => w.WaitsAt is not null);

    public string Describe()
    {
        var lines = Windows.Select(w => w.Describe()).ToList();
        if (CostUsd is { } cost) lines.Add($"Ekvivalent ceny API (jen nástroje, které ji hlásí): ~${cost.ToString("0.00", CultureInfo.InvariantCulture)}");
        if (WithoutWindow > 0) lines.Add($"{WithoutWindow} {Nodes(WithoutWindow)} bez změřeného pohybu okna (jen tokeny)");
        if (WithoutData > 0) lines.Add($"{WithoutData} {Nodes(WithoutData)} bez dat z minulých běhů");
        return string.Join("\n", lines);
    }

    private static string Nodes(int n) => n switch { 1 => "uzel", >= 2 and <= 4 => "uzly", _ => "uzlů" };
}

public static class SpendEstimates
{
    /// <summary>Fewer past nodes than this at a level (tool + kind + model, then tool + kind) and a broader level is used.</summary>
    public const int MinSamples = 3;

    /// <summary>
    /// Every node of the given runs that finished and whose tools reported spending. Nodes that failed or were stopped are
    /// left out: they ended early, so they would pull the estimate down.
    /// </summary>
    public static IReadOnlyList<SpendSample> FromRuns(IEnumerable<RunRecord> runs) =>
        [.. runs.SelectMany(r => r.Nodes)
            .Where(n => n.FinalState == StepState.Done && n.Usage is { Total: > 0 } && !string.IsNullOrEmpty(n.PluginId))
            .Select(n => new SpendSample(n.PluginId, n.Kind, n.Model, n.Usage!))];

    /// <summary>The estimate for one node; null for an approval (it spends nothing) or a tool with no history.</summary>
    public static NodeEstimate? For(FlowStep step, IReadOnlyList<SpendSample> samples, Func<string, string> toolName)
    {
        if (step.Kind == StepKind.Approval || string.IsNullOrEmpty(step.PluginId)) return null;
        // agy's model groups are separate quotas, so only nodes that drew from the same one count (Claude, Codex: the plugin).
        var key = LimitPause.KeyFor(step.PluginId, step.Model);
        var tool = samples.Where(s => s.PluginId == step.PluginId && LimitPause.KeyFor(s.PluginId, s.Model) == key).ToList();
        var kind = tool.Where(s => s.Kind == step.Kind).ToList();
        var model = kind.Where(s => string.Equals(s.Model ?? "", step.Model ?? "", StringComparison.Ordinal)).ToList();
        var name = toolName(step.PluginId);
        List<SpendSample> pool;
        string basis;
        if (model.Count >= MinSamples) (pool, basis) = (model, $"{name} · {KindName(step.Kind)} · {step.Model ?? "výchozí model"}");
        else if (kind.Count >= MinSamples) (pool, basis) = (kind, $"{name} · {KindName(step.Kind)}");
        else if (tool.Count > 0) (pool, basis) = (tool, $"{name}, všechny druhy uzlů");
        else return null;
        var windows = pool.Select(s => s.Usage.FiveHourDelta).OfType<double>().ToList();
        return new NodeEstimate(basis, pool.Count,
            Spread.Of(pool.Select(s => (double)s.Usage.Total)),
            Spread.Of(windows), windows.Count,
            Spread.Of(pool.Select(s => s.Usage.CostUsd).OfType<decimal>().Select(c => (double)c)));
    }

    /// <summary>
    /// Adds the nodes' median moves per plan window in plan order (which follows the dependencies) and finds the first
    /// node at which the window would reach the limit pause's threshold. Nodes running at the same time move a window
    /// together, so the order inside a parallel layer is a guess; the sum of the ranges is a rough bound, not a promise.
    /// </summary>
    public static FlowForecast Forecast(
        IEnumerable<(FlowStep Step, NodeEstimate? Estimate)> nodes,
        Func<string, PlanLimits?> current,
        Func<string, string> windowName,
        double? threshold,
        DateTimeOffset now)
    {
        var windows = new Dictionary<string, (Spread Sum, int Nodes, string? WaitsAt)>();
        var order = new List<string>();
        double? cost = null;
        int withoutWindow = 0, withoutData = 0;
        foreach (var (step, estimate) in nodes)
        {
            if (step.Kind == StepKind.Approval || string.IsNullOrEmpty(step.PluginId)) continue;
            if (estimate is null) { withoutData++; continue; }
            if (estimate.CostUsd is { } c) cost = (cost ?? 0) + c.Median;
            if (estimate.Window is not { } move) { withoutWindow++; continue; }
            var key = LimitPause.KeyFor(step.PluginId, step.Model);
            if (!windows.TryGetValue(key, out var w)) { order.Add(key); w = (new Spread(0, 0, 0), 0, null); }
            var sum = w.Sum.Plus(move);
            var waitsAt = w.WaitsAt;
            if (waitsAt is null && threshold is { } t && NowOf(current(key), now) + sum.Median >= t) waitsAt = step.Title;
            windows[key] = (sum, w.Nodes + 1, waitsAt);
        }
        var forecasts = order.Select(key =>
        {
            var (sum, count, waitsAt) = windows[key];
            return new WindowForecast(key, windowName(key), current(key) is null ? null : NowOf(current(key), now), sum, count, waitsAt, threshold);
        }).ToList();
        return new FlowForecast(forecasts, cost, withoutWindow, withoutData);
    }

    /// <summary>A window whose reset has passed starts again from zero.</summary>
    private static double NowOf(PlanLimits? limits, DateTimeOffset now) =>
        limits is { FiveHour: { } used } && (limits.FiveHourResetsAt is not { } reset || reset > now) ? used : 0;

    private static string KindName(StepKind kind) => kind switch
    {
        StepKind.Implement => "implementace",
        StepKind.Review => "review",
        StepKind.Analysis => "analýza",
        StepKind.Images => "obrázky",
        _ => "schválení",
    };
}
