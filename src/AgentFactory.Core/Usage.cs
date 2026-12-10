using System.Globalization;
using System.Text.Json;

namespace AgentFactory.Core;

/// <summary>
/// How full the Claude plan's usage windows are, as Claude Code reports it after each call (<c>rate_limit_event</c>,
/// <c>unifiedWindows.five_hour</c> / <c>seven_day</c> <c>.utilization</c>, 0–1; measured 2026-11-20, CLI 2.1.329).
/// It is the whole account's state, so nodes running at the same time move it together. Each window also says when it
/// resets (<c>resetsAt</c>, unix seconds; Codex: <c>resets_at</c>), which the limit pause waits for
/// (<see cref="Flow.LimitPause"/>, 2026-11-22).
/// </summary>
public sealed record PlanLimits(double? FiveHour, double? SevenDay, DateTimeOffset? FiveHourResetsAt = null, DateTimeOffset? SevenDayResetsAt = null)
{
    /// <summary>
    /// Both describe the same 5-hour window: their resets are known and within a few minutes of each other (Claude rounds
    /// its reset time, agy and Codex report it per call).
    /// </summary>
    public bool SameFiveHourWindow(PlanLimits other) =>
        FiveHourResetsAt is { } a && other.FiveHourResetsAt is { } b && (a - b).Duration() < TimeSpan.FromMinutes(10);
}

/// <summary>
/// What a tool session spent (owner, 2026-11-20: "každý session by měl mít kolik utratil tokenů, procent nebo peněz").
/// Each tool reports something else, measured 2026-11-20:
/// <list type="bullet">
/// <item>Claude Code: tokens split by cache, <c>total_cost_usd</c> (list-price equivalent, the Max plan pays none of it)
///   and the plan's window utilisation;</item>
/// <item>Codex: tokens only (<c>turn.completed.usage</c>), no price and no plan percentage;</item>
/// <item>Antigravity: tokens only (<c>result.usage</c>).</item>
/// </list>
/// Nothing is estimated: a value the tool did not report stays null and is not shown.
/// </summary>
public sealed record TokenUsage
{
    /// <summary>Input tokens read fresh (not from the prompt cache).</summary>
    public long Input { get; init; }
    public long CacheRead { get; init; }
    public long CacheWrite { get; init; }
    /// <summary>Output tokens, thinking/reasoning included.</summary>
    public long Output { get; init; }
    public decimal? CostUsd { get; init; }
    /// <summary>The plan's windows the first time this session saw them.</summary>
    public PlanLimits? LimitsFirst { get; init; }
    /// <summary>The plan's windows the last time this session saw them.</summary>
    public PlanLimits? LimitsLast { get; init; }

    public long Total => Input + CacheRead + CacheWrite + Output;

    /// <summary>
    /// How far the plan's 5-hour window moved while this session ran (0.08 = 8 points), when both ends are known and in
    /// the same window; null otherwise (a reset in between, or a tool that reports no window). Nodes running at the same
    /// time, and the user's own use of the account meanwhile, move it too.
    /// </summary>
    public double? FiveHourDelta =>
        LimitsFirst is { FiveHour: { } first } f && LimitsLast is { FiveHour: { } last } l && last >= first
        && (f.FiveHourResetsAt is null || l.FiveHourResetsAt is null || f.SameFiveHourWindow(l))
            ? last - first : null;

    /// <summary>
    /// The node's window measured around it (2026-11-25): <paramref name="before"/> is what the limit monitor knew when the
    /// node started, <paramref name="after"/> what it knows once the node ended. Codex writes its windows only after a
    /// turn and agy reports them only when asked, so without this a Codex node always moved "0 %" and an agy node had no
    /// window at all. A <paramref name="before"/> from another window (stale, or a reset meanwhile) is not used.
    /// </summary>
    public TokenUsage WithWindow(PlanLimits? before, PlanLimits? after)
    {
        var last = after ?? LimitsLast;
        var first = LimitsFirst ?? last;
        if (before is not null && first is not null && before.SameFiveHourWindow(first)
            && (before.FiveHour ?? double.MaxValue) <= (first.FiveHour ?? double.MinValue))
            first = before;
        return this with { LimitsFirst = first, LimitsLast = last };
    }
    public bool IsEmpty => Total == 0 && CostUsd is null && LimitsLast is null;

    /// <summary>Sums two reports; plan windows keep the earliest first and the latest last.</summary>
    public TokenUsage Add(TokenUsage? other) => other is null ? this : new TokenUsage
    {
        Input = Input + other.Input,
        CacheRead = CacheRead + other.CacheRead,
        CacheWrite = CacheWrite + other.CacheWrite,
        Output = Output + other.Output,
        CostUsd = SumCost(CostUsd, other.CostUsd),
        LimitsFirst = LimitsFirst ?? other.LimitsFirst,
        LimitsLast = other.LimitsLast ?? LimitsLast,
    };

    /// <summary>Null only when neither side reported a price: "no price" must not become $0.</summary>
    private static decimal? SumCost(decimal? a, decimal? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);

    public static TokenUsage Sum(IEnumerable<TokenUsage?> parts) => parts.Aggregate(new TokenUsage(), (a, b) => a.Add(b));

    /// <summary>One line in Czech: tokens, the price equivalent and the plan's 5-hour window, whatever was reported.</summary>
    public string Describe()
    {
        if (IsEmpty) return "";
        var parts = new List<string>();
        if (Total > 0)
        {
            var split = new List<string>();
            if (Input > 0) split.Add($"nové {Tokens(Input)}");
            if (CacheRead + CacheWrite > 0) split.Add($"z cache {Tokens(CacheRead + CacheWrite)}");
            split.Add($"výstup {Tokens(Output)}");
            parts.Add($"{Tokens(Total)} tokenů ({string.Join(", ", split)})");
        }
        if (CostUsd is { } cost) parts.Add($"ekvivalent ${cost.ToString("0.00", CultureInfo.InvariantCulture)}");
        if (FiveHourText() is { } window) parts.Add(window);
        return string.Join(" · ", parts);
    }

    /// <summary>"5h limit 22 % (+3 %)": the window at the end, and how much it moved while this session ran.</summary>
    public string? FiveHourText()
    {
        // A plan with a weekly window only (Gemini 4 Argon) still shows it (agy code review L-10).
        if (LimitsLast?.FiveHour is not { } last)
            return LimitsLast?.SevenDay is { } weekOnly ? $"týdenní limit {Percent(weekOnly)}" : null;
        var text = $"5h limit {Percent(last)}";
        if (LimitsFirst?.FiveHour is { } first && last - first >= 0.005) text += $" (+{Percent(last - first)})";
        if (LimitsLast.SevenDay is { } week) text += $", týden {Percent(week)}";
        return text;
    }

    public static string Tokens(long n) => n switch
    {
        >= 1_000_000 => (n / 1_000_000d).ToString("0.0#", CultureInfo.GetCultureInfo("cs-CZ")) + " M",
        >= 10_000 => (n / 1000d).ToString("0", CultureInfo.GetCultureInfo("cs-CZ")) + " k",
        >= 1000 => (n / 1000d).ToString("0.0", CultureInfo.GetCultureInfo("cs-CZ")) + " k",
        _ => n.ToString(CultureInfo.InvariantCulture),
    };

    private static string Percent(double fraction) => $"{Math.Round(fraction * 100):0} %";

    // ---- parsing the tools' own reports (TryGet: a strange number must never throw out of a line callback) ----

    internal static long Long(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n > 0 ? n : 0;

    internal static double? Fraction(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
        && d is >= 0 and <= 10 ? d : null;
}
