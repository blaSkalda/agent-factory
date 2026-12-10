using System.Text.Json;
using AgentFactory.Core.Claude;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Security;

namespace AgentFactory.Core.Grok;

/// <summary>
/// xAI's Grok Build CLI (<c>grok</c>) headless (owner, 2026-11-23: "Pusť se do implementace groka"). Built from the
/// documentation and the CLI's own <c>--help</c> (grok 1.0.92, measured 2026-11-23): no model call ran, because the owner
/// has no xAI plan yet, so everything below that depends on a signed-in run is unverified and handled defensively.
/// <list type="bullet">
/// <item>The prompt goes through <c>--prompt-file</c>: headless grok does not read stdin as the prompt (its docs say so).
///   The file lives in the factory's private temp folder and is deleted after the run.</item>
/// <item><c>--output-format streaming-messages-json</c> is documented as Messages-API-style lines (<c>system</c>/<c>init</c>
///   with <c>session_id</c>, <c>assistant</c>, <c>user</c>, <c>result</c> with <c>session_id</c>, <c>usage</c>,
///   <c>total_cost_usd</c>, <c>structured_output</c>), the shape of Claude Code's stream, so <see cref="ClaudeStreamParser"/>
///   reads it. A <c>{"type":"error","message":…}</c> line (measured: "Not signed in…") is read here.</item>
/// <item>The executable is <c>~/.grok/bin/grok.exe</c>: the npm shim <c>grok.cmd</c> starts Node, so its arguments would
///   pass through cmd.exe, which the factory refuses for a schema with quotes (see <see cref="GrokPlugin"/>).</item>
/// </list>
/// </summary>
public static class GrokCli
{
    public sealed record Outcome(ClaudeResult? Result, string? SessionId, string Text, string? Error, ProcessResult Process);

    public static IReadOnlyList<string> BaseArguments(string promptFile) =>
        ["--prompt-file", promptFile, "--output-format", "streaming-messages-json"];

    /// <param name="apiKey">An xAI API key the user entered in the app (used only when grok is not signed in itself).</param>
    public static async Task<Outcome> RunAsync(
        IProcessRunner runner, string grokExecutable, IReadOnlyList<string> extraArgs, string workingDirectory, string prompt,
        AgentRole role, bool logText, Action<AgentEvent> log, string? sessionId, string? apiKey, CancellationToken ct)
    {
        ClaudeResult? result = null;
        string? error = null;
        var text = new System.Text.StringBuilder();

        void OnLine(string line)
        {
            if (ErrorMessage(line) is { } message)
            {
                error = message;
                return;
            }
            foreach (var evt in ClaudeStreamParser.ParseLine(line))
            {
                switch (evt)
                {
                    case ClaudeInit init:
                        sessionId = init.SessionId ?? sessionId;
                        if (init.Model is not null) log(AgentEvent.Now(role, AgentEventKind.Info, $"Model: {init.Model}"));
                        break;
                    case ClaudeText t:
                        text.AppendLine(t.Text);
                        if (logText) log(AgentEvent.Now(role, AgentEventKind.Text, t.Text));
                        break;
                    case ClaudeToolUse tool:
                        log(AgentEvent.Now(role, AgentEventKind.Tool, tool.Summary));
                        break;
                    case ClaudeToolError toolError:
                        log(AgentEvent.Now(role, AgentEventKind.Warning, $"Nástroj selhal: {toolError.Preview}"));
                        break;
                    case ClaudeResult r:
                        result = r;
                        sessionId = r.SessionId ?? sessionId;
                        if (r.Usage is { } usage) log(AgentEvent.Spent(role, usage));
                        break;
                }
            }
        }

        var folder = PrivateTemp.Folder("grok-prompts");
        var promptFile = Path.Combine(folder, $"{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(promptFile, prompt, ct);
        try
        {
            List<string> args = [.. BaseArguments(promptFile), .. extraArgs];
            var process = await runner.RunAsync(
                new ProcessSpec(grokExecutable, args, workingDirectory, null, Environment(apiKey)), OnLine, null, ct);
            if (error is null && result is { IsError: true } failed)
                error = string.IsNullOrWhiteSpace(failed.Text) ? failed.Subtype ?? "chyba" : failed.Text;
            if (result is null && error is null)
                error = FirstLine(process.StdErr) ?? $"grok skončil s kódem {process.ExitCode} bez výsledku";
            return new Outcome(result, sessionId, text.ToString().Trim(), error, process);
        }
        finally
        {
            try { File.Delete(promptFile); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the private temp folder is cleaned up next time */ }
        }
    }

    /// <summary>
    /// What grok gets: no other tool's keys (<see cref="AgentEnvironment.ForOtherTool"/>), and the xAI key only when the
    /// user entered one in the app; a key in the user's own environment stays as it is.
    /// </summary>
    public static Dictionary<string, string?> Environment(string? apiKey)
    {
        var overrides = AgentEnvironment.ForOtherTool();
        if (!string.IsNullOrWhiteSpace(apiKey)) overrides[GrokPlugin.ApiKeyName] = apiKey;
        return overrides;
    }

    /// <summary>The message of a <c>{"type":"error","message":…}</c> line (measured 2026-11-23 for a run without sign-in).</summary>
    public static string? ErrorMessage(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] != '{' || !trimmed.Contains("\"error\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "error"
                   && root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                ? message.GetString()
                : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The model names <c>grok models</c> prints ("  * grok-4.6 (default)", "  - grok-4.5"; works without sign-in).</summary>
    public static IReadOnlyList<Plugins.ModelOption> ParseModels(string stdout) =>
        [.. stdout.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("* ", StringComparison.Ordinal) || l.StartsWith("- ", StringComparison.Ordinal))
            .Select(l => l[2..].Trim())
            .Select(l => (Id: l.Split(' ', 2)[0], IsDefault: l.Contains("(default)", StringComparison.Ordinal)))
            .Where(m => CliArgs.IsSafe(m.Id))
            .Select(m => new Plugins.ModelOption(m.Id, m.IsDefault ? $"{m.Id} (výchozí v grok)" : m.Id))];

    private static string? FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
}

/// <summary>Grok as the implementer: edits in the repository, follow-ups resume the same session (<c>--resume</c>).</summary>
public sealed class GrokCodeAgent(IProcessRunner runner, string grokExecutable, string? apiKey) : ICodeAgent
{
    /// <summary>
    /// Measured 2026-11-23 (grok 1.0.92, headless): <c>acceptEdits</c> refuses even writing a file ("permission required:
    /// Write … a headless run cannot ask for approval"), so it is useless here; <c>auto</c> writes and runs commands
    /// without asking (like agy's default: the app warns and asks before such a run); <c>edits-only</c> is the factory's
    /// name for <c>dontAsk</c> with Write and Edit allowed: edits pass, commands are refused.
    /// </summary>
    public const string DefaultMode = "auto";
    public const string EditsOnlyMode = "edits-only";
    public static readonly IReadOnlyList<string> Modes = [DefaultMode, EditsOnlyMode, "bypassPermissions"];

    /// <summary>The modes that run commands without asking (the app warns and confirms before a run with them).</summary>
    public static bool IsApprovalFree(string? mode) => string.IsNullOrWhiteSpace(mode) || mode is DefaultMode or "bypassPermissions";

    public string Name => "Grok (xAI)";

    public async Task<CodeAgentResult> RunAsync(CodeAgentRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        var outcome = await GrokCli.RunAsync(runner, grokExecutable, BuildArguments(request), request.WorkingDirectory, request.Prompt,
            AgentRole.Implementer, logText: true, log, request.ResumeSessionId, apiKey, ct);
        var text = outcome.Result is { Text.Length: > 0 } r ? r.Text : outcome.Text;
        return outcome.Error is null
            ? new CodeAgentResult(true, outcome.SessionId, text, outcome.Result?.CostUsd ?? 0, null)
            : new CodeAgentResult(false, outcome.SessionId, text, outcome.Result?.CostUsd ?? 0, outcome.Error);
    }

    public static List<string> BuildArguments(CodeAgentRequest request)
    {
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? DefaultMode : request.Mode;
        var args = mode == EditsOnlyMode
            ? new List<string> { "--permission-mode", "dontAsk", "--allow", "Write", "--allow", "Edit", "--allow", "SearchReplace" }
            : ["--permission-mode", CliArgs.Value(mode, "režim")];
        if (!string.IsNullOrWhiteSpace(request.Model)) args.AddRange(["--model", CliArgs.Value(request.Model, "model")]);
        if (!string.IsNullOrWhiteSpace(request.ResumeSessionId)) args.AddRange(["--resume", CliArgs.Value(request.ResumeSessionId, "session")]);
        return args;
    }
}

/// <summary>
/// Grok answering read-only: only the reading tools exist in the session (<c>--tools read_file,grep,list_dir</c>, and
/// <c>search_tool</c>/<c>use_tool</c>, which load further tools, removed), no subagents, no web, and the answer is
/// schema-enforced (<c>--json-schema</c>, read back as <c>structured_output</c>). Measured 2026-11-23: the session's
/// tools were exactly read_file, list_dir and grep; asked to create one file and delete another, it did neither.
/// </summary>
public sealed class GrokJsonAgent(IProcessRunner runner, string grokExecutable, string? apiKey) : IJsonAgent
{
    public const string ReadOnlyTools = "read_file,grep,list_dir";

    public string Name => "Grok (xAI)";

    public async Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        var outcome = await GrokCli.RunAsync(runner, grokExecutable, BuildArguments(request.Schema, request.Model, request.Effort), request.WorkingDirectory,
            request.Prompt, AgentRole.Orchestrator, logText: false, log, null, apiKey, ct);
        if (outcome.Error is not null) throw new InvalidOperationException(outcome.Error);
        return outcome.Result?.StructuredOutput ?? (outcome.Result is { Text.Length: > 0 } r ? r.Text : outcome.Text);
    }

    public static List<string> BuildArguments(string schema, string? model, string? effort = null)
    {
        var args = new List<string>
        {
            "--tools", ReadOnlyTools,
            "--disallowed-tools", "search_tool,use_tool",
            "--no-subagents",
            "--disable-web-search",
            "--permission-mode", "dontAsk",
            "--json-schema", JsonSchemaFile.Compact(schema),
        };
        if (!string.IsNullOrWhiteSpace(model)) args.AddRange(["--model", CliArgs.Value(model, "model")]);
        if (!string.IsNullOrWhiteSpace(effort)) args.AddRange(["--reasoning-effort", Plugins.Effort.Value(effort)]);
        return args;
    }
}

/// <summary>Grok as the reviewer: the read-only <see cref="GrokJsonAgent"/> setup with the review schema.</summary>
public sealed class GrokReviewer(IProcessRunner runner, string grokExecutable, string? apiKey) : IReviewer
{
    public string Name => "Grok (xAI)";

    public async Task<ReviewResult> ReviewAsync(ReviewRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        var outcome = await GrokCli.RunAsync(runner, grokExecutable,
            GrokJsonAgent.BuildArguments(Review.ReviewParser.Schema, request.Model), request.WorkingDirectory,
            Orchestration.Prompts.Review(request.Task, request.Diff, request.Round, request.ImplementerName, request.Focus, request.Context),
            AgentRole.Reviewer, logText: false, log, null, apiKey, ct);
        if (outcome.Error is not null) throw new InvalidOperationException(outcome.Error);
        var text = outcome.Result is { Text.Length: > 0 } r ? r.Text : outcome.Text;
        return Review.ReviewParser.Parse(outcome.Result?.StructuredOutput, text)
               ?? throw new Updates.ModelOutputException("Reviewer nevrátil platný JSON verdikt. Odpověď: " + ClaudeStreamParser.Truncate(text, 500));
    }
}
