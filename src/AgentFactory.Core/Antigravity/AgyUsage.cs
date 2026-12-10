using System.Globalization;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Security;

namespace AgentFactory.Core.Antigravity;

/// <summary>One line of <c>agy -p /usage</c>: a model group's window, how much is left, when it resets.</summary>
public sealed record AgyUsageRow(string Group, string Window, double Remaining, DateTimeOffset? ResetsAt);

/// <summary>
/// Antigravity's plan windows (owner, 2026-11-22, with a screenshot of the Antigravity app's "Models &amp; Usage": "agy by to
/// mělo nějak umět"). agy streams nothing about them, but its <c>/usage</c> slash command, run as
/// <c>agy -p /usage</c> (slash commands on: with <c>--disable-slash-commands</c> the text goes to the model instead), prints
/// one tab-separated line per window without calling a model, in ~2.4 s (measured 2026-11-22):
/// <code>Gemini Models	Five Hour Limit Remaining	97%	2026-11-22T23:07:53Z</code>
/// The groups are separate quotas: "Gemini Models", "Claude and GPT models" (agy also offers those) and "Gemini 4 Argon"
/// (weekly only), so a node waits on the group its model draws from (<see cref="LimitKey"/>).
/// </summary>
public static class AgyUsage
{
    public const string GeminiKey = "antigravity/gemini";
    public const string ClaudeGptKey = "antigravity/claude-gpt";
    public const string ArgonKey = "antigravity/argon";

    public static IReadOnlyList<string> Arguments => ["-p", "/usage"];

    /// <summary>The monitor key of the quota a node's model draws from; the default model is a Gemini one.</summary>
    public static string LimitKey(string? model)
    {
        var m = (model ?? "").ToLowerInvariant();
        if (m.Contains("argon", StringComparison.Ordinal)) return ArgonKey;
        if (m.Contains("claude", StringComparison.Ordinal) || m.Contains("gpt", StringComparison.Ordinal)) return ClaudeGptKey;
        return GeminiKey;
    }

    public static IReadOnlyList<AgyUsageRow> Parse(string stdout)
    {
        var rows = new List<AgyUsageRow>();
        foreach (var line in stdout.Split('\n'))
        {
            var parts = line.Trim().Split('\t');
            if (parts.Length < 3) continue;
            var percent = parts[2].Trim().TrimEnd('%');
            if (!double.TryParse(percent, NumberStyles.Float, CultureInfo.InvariantCulture, out var remaining) || remaining is < 0 or > 100) continue;
            DateTimeOffset? reset = parts.Length > 3 && DateTimeOffset.TryParse(parts[3].Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var r) ? r : null;
            rows.Add(new AgyUsageRow(parts[0].Trim(), parts[1].Trim(), remaining / 100, reset));
        }
        return rows;
    }

    /// <summary>The rows as plan windows per monitor key (used = 1 − remaining).</summary>
    public static IReadOnlyDictionary<string, PlanLimits> ToLimits(IEnumerable<AgyUsageRow> rows)
    {
        var result = new Dictionary<string, PlanLimits>();
        foreach (var row in rows)
        {
            var key = GroupKey(row.Group);
            if (key is null) continue;
            var old = result.GetValueOrDefault(key) ?? new PlanLimits(null, null);
            var used = Math.Round(1 - row.Remaining, 4);
            result[key] = row.Window.Contains("five hour", StringComparison.OrdinalIgnoreCase)
                ? old with { FiveHour = used, FiveHourResetsAt = row.ResetsAt }
                : old with { SevenDay = used, SevenDayResetsAt = row.ResetsAt };
        }
        return result;
    }

    private static string? GroupKey(string group)
    {
        var g = group.ToLowerInvariant();
        if (g.Contains("argon", StringComparison.Ordinal)) return ArgonKey;
        if (g.Contains("claude", StringComparison.Ordinal) || g.Contains("gpt", StringComparison.Ordinal)) return ClaudeGptKey;
        if (g.Contains("gemini", StringComparison.Ordinal)) return GeminiKey;
        return null;
    }

    /// <summary>Runs <c>agy -p /usage</c>; null when agy fails or prints nothing usable.</summary>
    public static async Task<IReadOnlyDictionary<string, PlanLimits>?> FetchAsync(IProcessRunner runner, string agyExecutable, CancellationToken ct)
    {
        var folder = PrivateTemp.Folder("agy-usage");
        Directory.CreateDirectory(folder);
        var result = await runner.RunAsync(
            new ProcessSpec(agyExecutable, Arguments, folder, Environment: AgentEnvironment.ForOtherTool()), null, null, ct);
        if (result.ExitCode != 0) return null;
        var limits = ToLimits(Parse(result.StdOut));
        return limits.Count == 0 ? null : limits;
    }
}
