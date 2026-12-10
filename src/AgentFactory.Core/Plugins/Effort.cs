namespace AgentFactory.Core.Plugins;

/// <summary>
/// Reasoning effort for a read-only answer (owner, 2026-11-24: the consultation should let the user pick the tool, the
/// model and the effort). Flags measured with each CLI's <c>--help</c> 2026-11-24: Claude Code <c>--effort</c> and agy
/// <c>--effort</c> (low, medium, high, xhigh, max), Codex <c>-c model_reasoning_effort=…</c> (its model catalog lists
/// low…max for every listed model, <c>ultra</c> only for some, so ultra is not offered), Grok <c>--reasoning-effort</c>
/// (the CLI lists no values; low, medium, high offered). Null = the tool's own default.
/// </summary>
public static class Effort
{
    public static readonly IReadOnlyList<string> Full = ["low", "medium", "high", "xhigh", "max"];
    public static readonly IReadOnlyList<string> Basic = ["low", "medium", "high"];

    /// <summary>The levels a plugin offers; empty = it has no effort setting.</summary>
    public static IReadOnlyList<string> Levels(string pluginId) => pluginId switch
    {
        ClaudeCodePlugin.Id or AntigravityPlugin.Id or CodexPlugin.Id => Full,
        Grok.GrokPlugin.Id => Basic,
        _ => [],
    };

    /// <summary>The value itself when it is a plain lowercase word; anything else fails before a process starts.</summary>
    public static string Value(string effort) =>
        effort.Length is > 0 and <= 16 && effort.All(c => c is >= 'a' and <= 'z')
            ? effort
            : throw new InvalidOperationException($"Neplatná hodnota pro effort: „{effort}“.");
}
