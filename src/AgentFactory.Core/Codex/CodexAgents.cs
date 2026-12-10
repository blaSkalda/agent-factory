using AgentFactory.Core.Security;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Review;

namespace AgentFactory.Core.Codex;

/// <summary>
/// Runs OpenAI Codex CLI headless (<c>codex exec --json -</c>, prompt on stdin). Signed in with a ChatGPT account
/// it runs on the ChatGPT plan; the CLI is listed for Plus and Pro (Go/Free get Codex only in the desktop app,
/// per the Codex pricing page read 2026-11-19). Built from the documentation only: no Plus/Pro account was
/// available to run it, so the plugin is marked experimental.
/// </summary>
public static class CodexCli
{
    public sealed record Outcome(bool Success, string? ThreadId, string FinalMessage, string? Error, ProcessResult Process, bool SawThread);

    public static async Task<Outcome> RunAsync(
        IProcessRunner runner,
        string codexExecutable,
        IReadOnlyList<string> args,
        string workingDirectory,
        string prompt,
        AgentRole role,
        bool logMessages,
        Action<AgentEvent> log,
        CancellationToken ct)
    {
        string? threadId = null;
        string finalMessage = "";
        string? error = null;
        var completed = false;
        var sawThread = false;

        void OnLine(string line)
        {
            switch (CodexStreamParser.ParseLine(line))
            {
                case CodexThreadStarted started:
                    threadId = started.ThreadId;
                    sawThread = true;
                    break;
                case CodexAgentMessage message:
                    finalMessage = message.Text;
                    if (logMessages) log(AgentEvent.Now(role, AgentEventKind.Text, message.Text));
                    break;
                case CodexItemDone item:
                    log(AgentEvent.Now(role, AgentEventKind.Tool, item.Summary));
                    break;
                case CodexTurnCompleted turn:
                    completed = true;
                    if (turn.Usage is { } usage) log(AgentEvent.Spent(role, usage));
                    break;
                case CodexFailed failed:
                    error = failed.Message;
                    break;
            }
        }

        var process = await runner.RunAsync(
            new ProcessSpec(codexExecutable, args, workingDirectory, StdIn: prompt, Environment: AgentEnvironment.ForOtherTool()), OnLine, null, ct);

        // The plan's windows are not in the JSONL stream, only in the session's own file (measured 2026-11-22).
        if (threadId is not null && CodexRateLimits.FromSession(CodexImageGenerator.DefaultCodexHome(), threadId) is { } limits)
            log(AgentEvent.Spent(role, new TokenUsage { LimitsFirst = limits, LimitsLast = limits }));

        var success = completed && error is null && process.ExitCode == 0;
        if (!success && error is null)
            error = FirstLine(process.StdErr) ?? $"codex skončil s kódem {process.ExitCode} bez dokončení tahu";
        return new Outcome(success, threadId, finalMessage, success ? null : error, process, sawThread);
    }

    /// <summary>
    /// The account's model catalog from <c>codex debug models</c> (JSON, refreshed from OpenAI with a bundled
    /// fallback). Only entries with <c>visibility: "list"</c> are offered; hidden ones are internal (seen
    /// 2026-11-19, codex-cli 0.170.0: <c>gpt-reserve</c>, <c>codex-auto-review</c>).
    /// </summary>
    public static async Task<IReadOnlyList<Plugins.ModelOption>> ListModelsAsync(IProcessRunner runner, string codexExecutable, CancellationToken ct)
    {
        var result = await runner.RunAsync(
            new ProcessSpec(codexExecutable, ["debug", "models"], AgentFactory.Core.Security.PrivateTemp.Folder("probe"), null, AgentEnvironment.ForOtherTool()), null, null, ct);
        return result.ExitCode == 0 ? ParseModels(result.StdOut) : [];
    }

    public static IReadOnlyList<Plugins.ModelOption> ParseModels(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            var models = root.ValueKind == System.Text.Json.JsonValueKind.Object && root.TryGetProperty("models", out var m) ? m : root;
            if (models.ValueKind != System.Text.Json.JsonValueKind.Array) return [];
            return models.EnumerateArray()
                .Where(e => e.ValueKind == System.Text.Json.JsonValueKind.Object) // skip odd entries, keep the rest
                .Where(e => Str(e, "slug") is { Length: > 0 } && (Str(e, "visibility") ?? "list") == "list")
                .OrderBy(e => e.TryGetProperty("priority", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Number
                              && p.TryGetInt32(out var n) ? n : int.MaxValue)
                .Select(e => new Plugins.ModelOption(Str(e, "slug")!, Str(e, "display_name") ?? Str(e, "slug")!, Str(e, "description")))
                .ToList();
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }

        static string? Str(System.Text.Json.JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary><c>codex login status</c> exits 0 when credentials are present and prints the auth mode.</summary>
    public static async Task<(bool Ready, string Detail)> ProbeAsync(IProcessRunner runner, string codexExecutable, CancellationToken ct)
    {
        var result = await runner.RunAsync(new ProcessSpec(codexExecutable, ["login", "status"], AgentFactory.Core.Security.PrivateTemp.Folder("probe"), null, AgentEnvironment.ForOtherTool()), null, null, ct);
        var text = FirstLine(result.StdOut) ?? FirstLine(result.StdErr);
        return result.ExitCode == 0
            ? (true, text ?? "přihlášeno")
            : (false, text ?? "nepřihlášeno");
    }

    private static string? FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
}

/// <summary>Codex as the implementer: workspace-write sandbox, follow-ups resume the same thread.</summary>
public sealed class CodexCodeAgent(IProcessRunner runner, string codexExecutable) : ICodeAgent
{
    public const string DefaultMode = "workspace-write";

    public string Name => "Codex (ChatGPT)";

    public async Task<CodexCli.Outcome> RunRawAsync(CodeAgentRequest request, Action<AgentEvent> log, CancellationToken ct) =>
        await CodexCli.RunAsync(runner, codexExecutable, BuildArguments(request), request.WorkingDirectory, request.Prompt,
            AgentRole.Implementer, logMessages: true, log, ct);

    public async Task<CodeAgentResult> RunAsync(CodeAgentRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        var outcome = await RunRawAsync(request, log, ct);

        // Whether `exec resume` reads its prompt from stdin is not documented. If the resumed run never even
        // started a thread, run the follow-up as a fresh session instead; the repository holds the earlier work.
        if (!outcome.Success && !outcome.SawThread && !string.IsNullOrWhiteSpace(request.ResumeSessionId))
        {
            log(AgentEvent.Now(AgentRole.Orchestrator, AgentEventKind.Warning,
                $"Codex: navázání session selhalo ({outcome.Error}), pokračuji novou session."));
            var fresh = request with
            {
                ResumeSessionId = null,
                Prompt = "Continue earlier work in this repository (a previous session made the current uncommitted changes).\n\n" + request.Prompt,
            };
            outcome = await RunRawAsync(fresh, log, ct);
        }

        return new CodeAgentResult(outcome.Success, outcome.ThreadId ?? request.ResumeSessionId, outcome.FinalMessage, 0, outcome.Error);
    }

    public static List<string> BuildArguments(CodeAgentRequest request)
    {
        var args = new List<string> { "exec" };
        if (!string.IsNullOrWhiteSpace(request.ResumeSessionId))
            args.AddRange(["resume", CliArgs.Value(request.ResumeSessionId, "session")]);
        args.AddRange(["--json", "--sandbox", CliArgs.Value(string.IsNullOrWhiteSpace(request.Mode) ? DefaultMode : request.Mode, "režim")]);
        if (!string.IsNullOrWhiteSpace(request.Model))
            args.AddRange(["--model", CliArgs.Value(request.Model, "model")]);
        args.Add("-"); // prompt from stdin
        return args;
    }
}

/// <summary>Codex as the reviewer: read-only sandbox, verdict constrained by <c>--output-schema</c>.</summary>
public sealed class CodexReviewer(IProcessRunner runner, string codexExecutable) : IReviewer
{
    public string Name => "Codex (ChatGPT)";

    public async Task<ReviewResult> ReviewAsync(ReviewRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        // Temp folder, by content hash: parallel reviews never write one file in the repository at the same time.
        var schemaPath = JsonSchemaFile.Write(ReviewParser.StrictSchema);

        var outcome = await CodexCli.RunAsync(
            runner, codexExecutable, BuildArguments(schemaPath, request.Model), request.WorkingDirectory,
            Orchestration.Prompts.Review(request.Task, request.Diff, request.Round, request.ImplementerName, request.Focus, request.Context),
            AgentRole.Reviewer, logMessages: false, log, ct);

        if (!outcome.Success) throw new InvalidOperationException(outcome.Error);
        return ReviewParser.Parse(null, outcome.FinalMessage)
               ?? throw new Updates.ModelOutputException("Reviewer nevrátil platný JSON verdikt. Odpověď: " + CodexStreamParser.Truncate(outcome.FinalMessage, 500));
    }

    public static List<string> BuildArguments(string schemaPath, string? model, string? effort = null)
    {
        var args = new List<string> { "exec", "--json", "--sandbox", "read-only", "--output-schema", schemaPath };
        if (!string.IsNullOrWhiteSpace(model))
            args.AddRange(["--model", CliArgs.Value(model, "model")]);
        if (!string.IsNullOrWhiteSpace(effort))
            args.AddRange(["-c", "model_reasoning_effort=" + Plugins.Effort.Value(effort)]);
        args.Add("-");
        return args;
    }
}

/// <summary>Codex answering in the read-only sandbox with output enforced by <c>--output-schema</c> (strict schemas only).</summary>
public sealed class CodexJsonAgent(IProcessRunner runner, string codexExecutable) : IJsonAgent
{
    public string Name => "Codex (ChatGPT)";

    public async Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        var schemaPath = JsonSchemaFile.Write(request.Schema);
        var outcome = await CodexCli.RunAsync(
            runner, codexExecutable, CodexReviewer.BuildArguments(schemaPath, request.Model, request.Effort), request.WorkingDirectory,
            request.Prompt, AgentRole.Orchestrator, logMessages: false, log, ct);
        if (!outcome.Success) throw new InvalidOperationException(outcome.Error);
        return outcome.FinalMessage;
    }
}
