using System.Globalization;
using System.Text.Json;

namespace AgentFactory.Core.Codex;

/// <summary>
/// The ChatGPT plan's windows as Codex records them. <c>codex exec --json</c> does not stream them, but the session file
/// <c>$CODEX_HOME/sessions/yyyy/MM/dd/rollout-…-&lt;thread id&gt;.jsonl</c> gets a <c>rate_limits</c> object after each
/// turn (measured 2026-11-22, codex-cli 0.171: <c>primary</c> = 300-minute window, <c>secondary</c> = 10080 minutes, each
/// with <c>used_percent</c> 0–100 and <c>resets_at</c> in unix seconds).
/// </summary>
public static class CodexRateLimits
{
    /// <summary>The newest windows in the thread's session file; null when the file or the object is not found.</summary>
    public static PlanLimits? FromSession(string codexHome, string threadId, DateTime? today = null)
    {
        if (!Sessions.ToolSessions.IsSafeId(threadId)) return null;
        var day = today ?? DateTime.Now;
        // Only the last few day folders: the tree holds every session ever run.
        foreach (var date in new[] { day, day.AddDays(-1), day.AddDays(1) })
        {
            var folder = Path.Combine(codexHome, "sessions", date.ToString("yyyy", CultureInfo.InvariantCulture),
                date.ToString("MM", CultureInfo.InvariantCulture), date.ToString("dd", CultureInfo.InvariantCulture));
            if (!Directory.Exists(folder)) continue;
            try
            {
                var file = Directory.EnumerateFiles(folder, $"rollout-*-{threadId}.jsonl").FirstOrDefault();
                if (file is null) continue;
                return Parse(File.ReadLines(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } // the next turn reads it (agy review L-11)
        }
        return null;
    }

    /// <summary>
    /// The account's windows as the newest Codex session of the last two days left them (any session, also one the
    /// user ran outside the factory): what the factory knows before its own first Codex call.
    /// </summary>
    public static PlanLimits? Latest(string codexHome, DateTime? today = null)
    {
        var day = today ?? DateTime.Now;
        // Tomorrow too: Codex may file a session under a date of another time zone (agy code review L-11).
        var files = new[] { day.AddDays(1), day, day.AddDays(-1) }
            .Select(d => Path.Combine(codexHome, "sessions", d.ToString("yyyy", CultureInfo.InvariantCulture),
                d.ToString("MM", CultureInfo.InvariantCulture), d.ToString("dd", CultureInfo.InvariantCulture)))
            .Where(Directory.Exists)
            .SelectMany(f => Directory.EnumerateFiles(f, "rollout-*.jsonl"))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(5);
        foreach (var file in files)
        {
            try
            {
                if (Parse(File.ReadLines(file)) is { } limits) return limits;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // being written or not readable; try the next one
            }
        }
        return null;
    }

    /// <summary>The last line's <c>rate_limits</c> wins.</summary>
    public static PlanLimits? Parse(IEnumerable<string> lines)
    {
        PlanLimits? last = null;
        foreach (var line in lines)
        {
            if (!line.Contains("\"rate_limits\"", StringComparison.Ordinal)) continue;
            try
            {
                using var json = JsonDocument.Parse(line);
                if (Find(json.RootElement) is { } limits) last = limits;
            }
            catch (JsonException)
            {
                // a damaged line: keep the previous one
            }
        }
        return last;
    }

    private static PlanLimits? Find(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("rate_limits", out var limits) && limits.ValueKind == JsonValueKind.Object) return FromObject(limits);
            foreach (var property in element.EnumerateObject())
                if (Find(property.Value) is { } found) return found;
        }
        return null;
    }

    private static PlanLimits? FromObject(JsonElement limits)
    {
        (double? Used, DateTimeOffset? Reset, long Minutes) Window(string name)
        {
            if (!limits.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) return (null, null, 0);
            double? used = w.TryGetProperty("used_percent", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var d) && d is >= 0 and <= 1000
                ? d / 100 : null;
            var minutes = w.TryGetProperty("window_minutes", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt64(out var n) ? n : 0;
            return (used, Claude.ClaudeStreamParser.UnixTime(w, "resets_at"), minutes);
        }
        var primary = Window("primary");
        var secondary = Window("secondary");
        // By length when Codex says it; otherwise primary is the short window.
        var (shortW, longW) = primary.Minutes > 0 && secondary.Minutes > 0 && primary.Minutes > secondary.Minutes ? (secondary, primary) : (primary, secondary);
        if (shortW.Used is null && longW.Used is null) return null;
        return new PlanLimits(shortW.Used, longW.Used, shortW.Reset, longW.Reset);
    }
}
