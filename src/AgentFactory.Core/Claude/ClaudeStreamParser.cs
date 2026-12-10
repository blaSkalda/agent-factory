using System.Text.Json;

namespace AgentFactory.Core.Claude;

public abstract record ClaudeStreamEvent;
public sealed record ClaudeInit(string? SessionId, string? Model) : ClaudeStreamEvent;
public sealed record ClaudeText(string Text) : ClaudeStreamEvent;
public sealed record ClaudeToolUse(string Name, string Summary) : ClaudeStreamEvent;
public sealed record ClaudeToolError(string Preview) : ClaudeStreamEvent;
/// <param name="StructuredOutput">Raw JSON of <c>structured_output</c> (present with --json-schema).</param>
public sealed record ClaudeResult(
    bool IsError,
    string Text,
    string? SessionId,
    decimal? CostUsd,
    int? NumTurns,
    string? Subtype,
    string? StructuredOutput = null) : ClaudeStreamEvent
{
    /// <summary>The session's tokens and <c>total_cost_usd</c> from the result line; null when it had none.</summary>
    public TokenUsage? Usage { get; init; }
}

/// <summary>A <c>rate_limit_event</c>: how full the plan's 5-hour and weekly windows are after a call.</summary>
public sealed record ClaudeRateLimit(PlanLimits Limits) : ClaudeStreamEvent;

/// <summary>Parses one line of <c>claude -p --output-format stream-json --verbose</c> output.</summary>
public static class ClaudeStreamParser
{
    public static IReadOnlyList<ClaudeStreamEvent> ParseLine(string line)
    {
        // Leading whitespace is still a JSON line (agy code review L-13).
        line = line?.TrimStart() ?? "";
        if (line.Length == 0 || line[0] != '{') return [];
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException) { return []; }

        // A field of an unexpected kind ("item": null) makes TryGetProperty throw: that line is skipped, the stream
        // goes on (agy code review H-8).
        try
        {
            using (doc)
            {
                var root = doc.RootElement;
                var type = Str(root, "type");
                return type switch
                {
                    "system" when Str(root, "subtype") == "init" =>
                        [new ClaudeInit(Str(root, "session_id"), Str(root, "model"))],
                    "assistant" => ParseAssistant(root),
                    "user" => ParseToolErrors(root),
                    "result" => [ParseResult(root)],
                    "rate_limit_event" when ParseRateLimit(root) is { } limits => [limits],
                    _ => [],
                };
            }
        }
        catch (InvalidOperationException) { return []; }
    }

    private static List<ClaudeStreamEvent> ParseAssistant(JsonElement root)
    {
        var events = new List<ClaudeStreamEvent>();
        foreach (var block in ContentBlocks(root))
        {
            switch (Str(block, "type"))
            {
                case "text" when Str(block, "text") is { Length: > 0 } text:
                    events.Add(new ClaudeText(text.Trim()));
                    break;
                case "tool_use":
                    var name = Str(block, "name") ?? "tool";
                    events.Add(new ClaudeToolUse(name, SummarizeToolInput(name, block)));
                    break;
            }
        }
        return events;
    }

    private static List<ClaudeStreamEvent> ParseToolErrors(JsonElement root)
    {
        var events = new List<ClaudeStreamEvent>();
        foreach (var block in ContentBlocks(root))
        {
            if (Str(block, "type") != "tool_result") continue;
            if (!block.TryGetProperty("is_error", out var isError) || isError.ValueKind != JsonValueKind.True) continue;
            events.Add(new ClaudeToolError(Truncate(ToolResultText(block), 300)));
        }
        return events;
    }

    private static ClaudeResult ParseResult(JsonElement root)
    {
        var isError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
        // TryGet: a number out of range must not throw out of the line callback (audit GEM-18).
        decimal? cost = root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDecimal(out var costValue)
            ? costValue
            : null;
        int? turns = root.TryGetProperty("num_turns", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var turnValue)
            ? turnValue
            : null;
        string? structured = root.TryGetProperty("structured_output", out var so)
                             && so.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? so.GetRawText()
            : null;
        TokenUsage? usage = null;
        if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            usage = new TokenUsage
            {
                Input = TokenUsage.Long(u, "input_tokens"),
                CacheRead = TokenUsage.Long(u, "cache_read_input_tokens"),
                CacheWrite = TokenUsage.Long(u, "cache_creation_input_tokens"),
                Output = TokenUsage.Long(u, "output_tokens"), // thinking included (output_tokens_details.thinking_tokens)
                CostUsd = cost,
            };
        else if (cost is not null) usage = new TokenUsage { CostUsd = cost };
        return new ClaudeResult(isError, Str(root, "result") ?? "", Str(root, "session_id"), cost, turns, Str(root, "subtype"), structured)
        {
            Usage = usage,
        };
    }

    /// <summary>
    /// <c>{"type":"rate_limit_event","rate_limit_info":{…,"unifiedWindows":{"five_hour":{"utilization":0.22,…},
    /// "seven_day":{"utilization":0.11,…}}}}</c>, measured 2026-11-20 (Claude Code 2.1.329, Max plan).
    /// </summary>
    private static ClaudeRateLimit? ParseRateLimit(JsonElement root)
    {
        if (!root.TryGetProperty("rate_limit_info", out var info) || info.ValueKind != JsonValueKind.Object) return null;
        if (!info.TryGetProperty("unifiedWindows", out var windows) || windows.ValueKind != JsonValueKind.Object) return null;
        double? Window(string name) => windows.TryGetProperty(name, out var w) ? TokenUsage.Fraction(w, "utilization") : null;
        DateTimeOffset? Reset(string name) => windows.TryGetProperty(name, out var w) ? UnixTime(w, "resetsAt") : null;
        var limits = new PlanLimits(Window("five_hour"), Window("seven_day"), Reset("five_hour"), Reset("seven_day"));
        return limits.FiveHour is null && limits.SevenDay is null ? null : new ClaudeRateLimit(limits);
    }

    /// <summary>A unix time in seconds, or null for anything that is not a plausible one.</summary>
    internal static DateTimeOffset? UnixTime(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
        && v.TryGetInt64(out var seconds) && seconds is > 1_000_000_000 and < 10_000_000_000
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    internal static string SummarizeToolInput(string toolName, JsonElement toolUse)
    {
        if (!toolUse.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object)
            return toolName;
        foreach (var key in new[] { "file_path", "notebook_path", "command", "pattern", "path", "url", "description" })
        {
            if (Str(input, key) is { Length: > 0 } value)
                return $"{toolName}: {Truncate(value.ReplaceLineEndings(" "), 160)}";
        }
        return toolName;
    }

    private static IEnumerable<JsonElement> ContentBlocks(JsonElement root)
    {
        if (root.TryGetProperty("message", out var message)
            && message.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
                yield return block;
        }
    }

    private static string ToolResultText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var content)) return "";
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind != JsonValueKind.Array) return "";
        return string.Join(" ", content.EnumerateArray().Select(b => Str(b, "text")).Where(s => s is not null));
    }

    private static string? Str(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
