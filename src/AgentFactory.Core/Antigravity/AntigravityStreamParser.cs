using System.Text.Json;

namespace AgentFactory.Core.Antigravity;

public abstract record AgyStreamEvent;

/// <param name="Done">True on the step's final event; text arrives in ACTIVE fragments before it.</param>
public sealed record AgyTextDelta(string Text, int StepIndex, bool Done) : AgyStreamEvent;
public sealed record AgyToolStep(string ToolName, string Summary) : AgyStreamEvent;

/// <summary>A tool step that ended in <c>state: "ERROR"</c>; the reason is in <c>tool_info.error.message</c>.</summary>
public sealed record AgyToolError(string ToolName, string Message) : AgyStreamEvent;

/// <param name="StructuredOutput">Raw JSON of <c>structured_output</c> (present with --json-schema).</param>
/// <param name="DeniedActions">
/// <c>result.denied_actions</c>: tools headless mode auto-denied because it cannot prompt. A run with denials can
/// still report <c>SUCCESS</c> with an empty response (measured 2026-11-19, agy 1.5.12), so callers must look here.
/// </param>
public sealed record AgyResult(
    string Status,
    string Response,
    string? Error,
    string? StructuredOutput,
    string? ConversationId = null,
    IReadOnlyList<string>? DeniedActions = null) : AgyStreamEvent
{
    public IReadOnlyList<string> Denied => DeniedActions ?? [];

    /// <summary>
    /// <c>result.usage</c>, measured 2026-11-20 (agy 1.5.13): <c>input_tokens</c>, <c>output_tokens</c> (thinking
    /// included: total = input + output), <c>thinking_tokens</c>, <c>cache_read_tokens</c>, <c>total_tokens</c>. Whether
    /// input includes the cache reads is unmeasured (they were 0); taken as in the Gemini API, where it does.
    /// </summary>
    public TokenUsage? Usage { get; init; }
}

/// <summary>Parses one NDJSON line of <c>agy --output-format stream-json</c> (Antigravity CLI headless mode).</summary>
public static class AntigravityStreamParser
{
    public static AgyStreamEvent? ParseLine(string line)
    {
        // Leading whitespace is still a JSON line (agy code review L-13).
        line = line?.TrimStart() ?? "";
        if (line.Length == 0 || line[0] != '{') return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException) { return null; }

        // A field of an unexpected kind ("item": null) makes TryGetProperty throw: that line is skipped, the stream
        // goes on (agy code review H-8).
        try
        {
            using (doc)
            {
                var root = doc.RootElement;
                switch (Str(root, "event"))
                {
                    case "step_update" when root.TryGetProperty("step_update", out var step):
                        return ParseStep(step);
                    case "result" when root.TryGetProperty("result", out var result):
                        return ParseResult(result);
                    default:
                        return null;
                }
            }
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Parses the single envelope printed by <c>--output-format json</c>.</summary>
    public static AgyResult? ParseEnvelope(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ParseResult(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AgyStreamEvent? ParseStep(JsonElement step)
    {
        var stepType = Str(step, "step_type");
        var done = Str(step, "state") == "DONE";
        var index = step.TryGetProperty("step_index", out var i) && i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out var stepIndex) ? stepIndex : -1;

        if (stepType == "agent_response")
            return new AgyTextDelta(Str(step, "text_delta") ?? "", index, done);

        if (stepType == "tool" && Str(step, "state") == "ERROR")
        {
            var name = Str(step, "tool_name") ?? "tool";
            var message = step.TryGetProperty("tool_info", out var errInfo)
                          && errInfo.TryGetProperty("error", out var error)
                ? Str(error, "message") ?? Str(error, "type")
                : null;
            return new AgyToolError(name, message ?? "nástroj selhal");
        }

        if (stepType == "tool" && done)
        {
            var name = Str(step, "tool_name") ?? "tool";
            var summary = name;
            if (step.TryGetProperty("tool_info", out var info)
                && info.TryGetProperty("parameters", out var parameters)
                && parameters.ValueKind == JsonValueKind.Object)
            {
                var firstValue = parameters.EnumerateObject()
                    .Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null)
                    .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
                if (firstValue is not null)
                    summary = $"{name}: {Truncate(firstValue.ReplaceLineEndings(" "), 160)}";
            }
            return new AgyToolStep(name, summary);
        }
        return null;
    }

    private static AgyResult ParseResult(JsonElement result)
    {
        string? structured = result.TryGetProperty("structured_output", out var so)
                             && so.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? so.GetRawText()
            : null;
        var denied = new List<string>();
        if (result.TryGetProperty("denied_actions", out var actions) && actions.ValueKind == JsonValueKind.Array)
        {
            foreach (var action in actions.EnumerateArray())
            {
                var kind = Str(action, "action");
                var display = Str(action, "display_name");
                denied.Add(display is not null && kind is not null ? $"{display} ({kind})" : display ?? kind ?? "?");
            }
        }
        return new AgyResult(
            Str(result, "status") ?? "UNKNOWN",
            Str(result, "response") ?? "",
            Str(result, "error"),
            structured,
            Str(result, "conversation_id"),
            denied)
        {
            Usage = result.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
                ? new TokenUsage
                {
                    Input = Math.Max(0, TokenUsage.Long(u, "input_tokens") - TokenUsage.Long(u, "cache_read_tokens")),
                    CacheRead = TokenUsage.Long(u, "cache_read_tokens"),
                    Output = TokenUsage.Long(u, "output_tokens"),
                }
                : null,
        };
    }

    private static string? Str(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
