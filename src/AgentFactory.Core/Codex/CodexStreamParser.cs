using System.Text.Json;

namespace AgentFactory.Core.Codex;

public abstract record CodexEvent;
public sealed record CodexThreadStarted(string ThreadId) : CodexEvent;
public sealed record CodexAgentMessage(string Text) : CodexEvent;
public sealed record CodexItemDone(string ItemType, string Summary) : CodexEvent;
/// <param name="Usage">
/// <c>turn.completed.usage</c>, measured 2026-11-20 (codex-cli 0.171.0): <c>input_tokens</c> (cached ones included, as
/// in the OpenAI API), <c>cached_input_tokens</c>, <c>cache_write_input_tokens</c>, <c>output_tokens</c> (reasoning
/// included), <c>reasoning_output_tokens</c>. No price and no plan percentage.
/// </param>
public sealed record CodexTurnCompleted(TokenUsage? Usage = null) : CodexEvent;
public sealed record CodexFailed(string Message) : CodexEvent;

/// <summary>
/// Parses one JSONL line of <c>codex exec --json</c>. Documented event names: thread.started (thread_id),
/// turn.started, turn.completed, turn.failed, item.started, item.completed, error; documented item types:
/// agent_message (text) and command_execution (command, status). Other item types (file edits, MCP calls, web
/// searches) are only described in prose, so they are summarised generically rather than by guessed field names.
/// </summary>
public static class CodexStreamParser
{
    public static CodexEvent? ParseLine(string line)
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
                switch (Str(root, "type"))
                {
                    case "thread.started" when Str(root, "thread_id") is { } id:
                        return new CodexThreadStarted(id);
                    case "turn.completed":
                        return new CodexTurnCompleted(root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
                            ? new TokenUsage
                            {
                                // cache_write_input_tokens was 0 when measured, so whether input_tokens includes it is
                                // unknown; it stays inside Input rather than being counted twice.
                                Input = Math.Max(0, TokenUsage.Long(u, "input_tokens") - TokenUsage.Long(u, "cached_input_tokens")),
                                CacheRead = TokenUsage.Long(u, "cached_input_tokens"),
                                Output = TokenUsage.Long(u, "output_tokens"),
                            }
                            : null);
                    case "turn.failed":
                        return new CodexFailed(ErrorMessage(root) ?? "turn.failed");
                    case "error":
                        return new CodexFailed(ErrorMessage(root) ?? "error");
                    case "item.completed" when root.TryGetProperty("item", out var item):
                        return ParseItem(item);
                    default:
                        return null;
                }
            }
        }
        catch (InvalidOperationException) { return null; }
    }

    private static CodexEvent? ParseItem(JsonElement item)
    {
        var type = Str(item, "type") ?? "item";
        if (type == "agent_message")
            return Str(item, "text") is { Length: > 0 } text ? new CodexAgentMessage(text.Trim()) : null;
        if (type == "reasoning")
            return null; // internal thinking, not worth a log line

        if (type == "command_execution" && Str(item, "command") is { } command)
            return new CodexItemDone(type, $"{type}: {Truncate(command.ReplaceLineEndings(" "), 160)}");

        // File changes list their paths in an array; anything else: first meaningful string field.
        if (item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
        {
            var paths = changes.EnumerateArray().Select(c => Str(c, "path")).Where(p => p is not null).ToList();
            if (paths.Count > 0) return new CodexItemDone(type, $"{type}: {Truncate(string.Join(", ", paths), 160)}");
        }
        foreach (var key in new[] { "path", "query", "tool", "name", "text" })
        {
            if (Str(item, key) is { Length: > 0 } value)
                return new CodexItemDone(type, $"{type}: {Truncate(value.ReplaceLineEndings(" "), 160)}");
        }
        return new CodexItemDone(type, type);
    }

    private static string? ErrorMessage(JsonElement root)
    {
        if (Str(root, "message") is { } message) return message;
        if (root.TryGetProperty("error", out var error))
        {
            if (error.ValueKind == JsonValueKind.String) return error.GetString();
            if (Str(error, "message") is { } nested) return nested;
        }
        return null;
    }

    private static string? Str(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
