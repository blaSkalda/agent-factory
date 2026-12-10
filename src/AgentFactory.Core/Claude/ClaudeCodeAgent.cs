using AgentFactory.Core.Security;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Claude;

/// <summary>
/// Runs Claude Code headless (<c>claude -p --output-format stream-json</c>) with the prompt on stdin and an
/// environment cleaned so the run uses the signed-in Claude plan. Shared by the implementer and the reviewer.
/// </summary>
public static class ClaudeCli
{
    public sealed record Outcome(ClaudeResult? Result, string? SessionId, ProcessResult Process);

    public static async Task<Outcome> RunAsync(
        IProcessRunner runner,
        string claudeExecutable,
        IReadOnlyList<string> args,
        string workingDirectory,
        string prompt,
        AgentRole role,
        Action<AgentEvent> log,
        string? sessionId,
        CancellationToken ct)
    {
        ClaudeResult? result = null;

        void OnLine(string line)
        {
            foreach (var evt in ClaudeStreamParser.ParseLine(line))
            {
                switch (evt)
                {
                    case ClaudeInit init:
                        sessionId = init.SessionId ?? sessionId;
                        if (init.Model is not null)
                            log(AgentEvent.Now(role, AgentEventKind.Info, $"Model: {init.Model}"));
                        break;
                    case ClaudeText text:
                        log(AgentEvent.Now(role, AgentEventKind.Text, text.Text));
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
                    case ClaudeRateLimit limit:
                        log(AgentEvent.Spent(role, new TokenUsage { LimitsFirst = limit.Limits, LimitsLast = limit.Limits }));
                        break;
                }
            }
        }

        var spec = new ProcessSpec(
            claudeExecutable,
            args,
            workingDirectory,
            StdIn: prompt,
            Environment: AgentEnvironment.Merge(EnvironmentOverrides(Environment.GetEnvironmentVariables().Keys.Cast<string>())));
        var process = await runner.RunAsync(spec, OnLine, null, ct);
        return new Outcome(result, sessionId, process);
    }

    /// <summary>The reason a run produced no usable result, from the result line or stderr.</summary>
    public static string FailureReason(Outcome outcome)
    {
        var reason = outcome.Result switch
        {
            { IsError: true, Text: var text } when !string.IsNullOrWhiteSpace(text) => text,
            { IsError: true } r => r.Subtype ?? "chyba",
            _ => FirstLine(outcome.Process.StdErr) ?? $"claude skončil s kódem {outcome.Process.ExitCode} bez výsledku",
        };
        // A model newer than the CLI: "… does not support this model; version X or newer is required. Run 'claude update'".
        return reason.Contains("claude update", StringComparison.OrdinalIgnoreCase)
            ? reason + " (Aplikace CLI aktualizuje sama; ručně: Pluginy → Aktualizovat nástroje.)"
            : reason;
    }

    /// <summary>
    /// Asks <c>claude auth status</c> whether the CLI itself is signed in, with the same cleaned environment a run
    /// uses. Returns null when the answer cannot be read. A Claude desktop app being signed in does not mean the
    /// standalone CLI is.
    /// </summary>
    public static async Task<bool?> IsSignedInAsync(IProcessRunner runner, string claudeExecutable, CancellationToken ct)
    {
        var result = await runner.RunAsync(
            new ProcessSpec(
                claudeExecutable,
                ["auth", "status"],
                AgentFactory.Core.Security.PrivateTemp.Folder("probe"),
                Environment: AgentEnvironment.Merge(EnvironmentOverrides(Environment.GetEnvironmentVariables().Keys.Cast<string>()))),
            null, null, ct);
        return ParseSignedIn(result.StdOut);
    }

    public static bool? ParseSignedIn(string authStatusJson)
    {
        // The JSON object wherever it sits: a warning with a brace before it or text after it no longer hides it
        // (agy code review L-14).
        foreach (var candidate in Orchestration.JsonText.Candidates(authStatusJson))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(candidate);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("loggedIn", out var value)
                    && value.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                    return value.GetBoolean();
            }
            catch (System.Text.Json.JsonException) { /* not this candidate */ }
        }
        return null;
    }

    /// <summary>Claude variables that are legitimately the user's own sign-in setup and must survive.</summary>
    private static readonly HashSet<string> KeptClaudeVariables =
        new(["CLAUDE_CONFIG_DIR", "CLAUDE_CODE_OAUTH_TOKEN"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Removes everything that would steer the child away from the signed-in Claude plan: API keys and base URLs,
    /// and the markers a parent Claude Code session leaves behind when the app is started from one (CLAUDECODE,
    /// CLAUDE_CODE_*, host auth/proxy settings). Inheriting those made the child authenticate against the parent's
    /// host proxy and fail with "OAuth session expired".
    /// </summary>
    public static Dictionary<string, string?> EnvironmentOverrides(IEnumerable<string> currentVariableNames)
    {
        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANTHROPIC_API_KEY"] = null,
            ["ANTHROPIC_AUTH_TOKEN"] = null,
            ["ANTHROPIC_BASE_URL"] = null,
        };
        foreach (var name in currentVariableNames.Where(n => n.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) && !KeptClaudeVariables.Contains(n)))
            overrides[name] = null;
        return overrides;
    }

    private static string? FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
}

/// <summary>Claude Code as the implementer: edits files, keeps context across rounds via <c>--resume</c>.</summary>
public sealed class ClaudeCodeAgent(IProcessRunner runner, string claudeExecutable) : ICodeAgent
{
    public const string DefaultMode = "acceptEdits";

    public string Name => "Claude Code";

    public async Task<CodeAgentResult> RunAsync(CodeAgentRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        var outcome = await ClaudeCli.RunAsync(
            runner, claudeExecutable, BuildArguments(request), request.WorkingDirectory, request.Prompt,
            AgentRole.Implementer, log, request.ResumeSessionId, ct);

        return outcome.Result is { IsError: false } result
            ? new CodeAgentResult(true, outcome.SessionId, result.Text, result.CostUsd ?? 0, null)
            : new CodeAgentResult(false, outcome.SessionId, outcome.Result?.Text ?? "", outcome.Result?.CostUsd ?? 0, ClaudeCli.FailureReason(outcome));
    }

    public static List<string> BuildArguments(CodeAgentRequest request)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--permission-mode", CliArgs.Value(string.IsNullOrWhiteSpace(request.Mode) ? DefaultMode : request.Mode, "režim"),
        };
        if (!string.IsNullOrWhiteSpace(request.Model))
            args.AddRange(["--model", CliArgs.Value(request.Model, "model")]);
        if (!string.IsNullOrWhiteSpace(request.ResumeSessionId))
            args.AddRange(["--resume", CliArgs.Value(request.ResumeSessionId, "session")]);
        return args;
    }
}

/// <summary>
/// Claude Code as the reviewer. Read-only by construction: only the Read/Grep/Glob tools exist in the session,
/// and the verdict is schema-enforced through <c>--json-schema</c>.
/// </summary>
public sealed class ClaudeCodeReviewer(IProcessRunner runner, string claudeExecutable) : IReviewer
{
    public string Name => "Claude Code";

    public async Task<ReviewResult> ReviewAsync(ReviewRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        var outcome = await ClaudeCli.RunAsync(
            runner, claudeExecutable, BuildArguments(request.Model), request.WorkingDirectory,
            Orchestration.Prompts.Review(request.Task, request.Diff, request.Round, request.ImplementerName, request.Focus, request.Context),
            AgentRole.Reviewer, log, null, ct);

        if (outcome.Result is not { IsError: false } result)
            throw new InvalidOperationException(ClaudeCli.FailureReason(outcome));
        return Review.ReviewParser.Parse(result.StructuredOutput, result.Text)
               ?? throw new Updates.ModelOutputException("Reviewer nevrátil platný JSON verdikt. Odpověď: " + ClaudeStreamParser.Truncate(result.Text, 500));
    }

    public static List<string> BuildArguments(string? model)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--tools", "Read,Grep,Glob",
            "--json-schema", Review.ReviewParser.SchemaCompact,
        };
        if (!string.IsNullOrWhiteSpace(model))
            args.AddRange(["--model", CliArgs.Value(model, "model")]);
        return args;
    }
}

/// <summary>Claude Code answering read-only (Read/Grep/Glob) with output enforced by <c>--json-schema</c>.</summary>
public sealed class ClaudeJsonAgent(IProcessRunner runner, string claudeExecutable) : IJsonAgent
{
    public string Name => "Claude Code";

    public async Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        var outcome = await ClaudeCli.RunAsync(
            runner, claudeExecutable, BuildArguments(request.Schema, request.Model, request.Effort), request.WorkingDirectory,
            request.Prompt, AgentRole.Orchestrator, log, null, ct);
        if (outcome.Result is not { IsError: false } result)
            throw new InvalidOperationException(ClaudeCli.FailureReason(outcome));
        return result.StructuredOutput ?? result.Text;
    }

    public static List<string> BuildArguments(string schema, string? model, string? effort = null)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--tools", "Read,Grep,Glob",
            "--json-schema", JsonSchemaFile.Compact(schema),
        };
        if (!string.IsNullOrWhiteSpace(model))
            args.AddRange(["--model", CliArgs.Value(model, "model")]);
        if (!string.IsNullOrWhiteSpace(effort))
            args.AddRange(["--effort", Plugins.Effort.Value(effort)]);
        return args;
    }
}
