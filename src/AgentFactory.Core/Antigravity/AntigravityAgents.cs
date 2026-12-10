using AgentFactory.Core.Security;
using System.Text;
using System.Text.Json;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Review;

namespace AgentFactory.Core.Antigravity;

/// <summary>
/// Runs the Antigravity CLI (<c>agy</c>) headless. Antigravity replaced Gemini CLI for personal Google accounts
/// and runs on the Google AI Pro subscription. The prompt goes in as one stream-json user message on stdin, which
/// has no command-line length or quoting limits; closing stdin ends the session after the turn.
/// </summary>
public static class AgyCli
{
    public sealed record Outcome(AgyResult? Result, string ResponseText, ProcessResult Process);

    /// <summary>
    /// Always passed: a prompt starting with "/" would otherwise be taken as a slash command, which in
    /// stream-json mode ends the session with exit code 2.
    /// </summary>
    public static readonly IReadOnlyList<string> BaseArguments =
        ["--input-format", "stream-json", "--output-format", "stream-json", "--disable-slash-commands"];

    /// <param name="denialsExpected">
    /// True for the read-only reviewer, whose deny rules are deliberate: denials are then logged as info, not as a
    /// problem to fix.
    /// </param>
    public static async Task<Outcome> RunAsync(
        IProcessRunner runner,
        string agyExecutable,
        IReadOnlyList<string> extraArgs,
        string workingDirectory,
        string prompt,
        AgentRole role,
        bool logResponseText,
        Action<AgentEvent> log,
        CancellationToken ct,
        bool denialsExpected = false)
    {
        AgyResult? result = null;
        var response = new StringBuilder();
        var step = new StringBuilder();

        void OnLine(string line)
        {
            switch (AntigravityStreamParser.ParseLine(line))
            {
                case AgyTextDelta delta:
                    response.Append(delta.Text);
                    step.Append(delta.Text);
                    if (delta.Done)
                    {
                        if (logResponseText && step.ToString().Trim() is { Length: > 0 } text)
                            log(AgentEvent.Now(role, AgentEventKind.Text, text));
                        step.Clear();
                    }
                    break;
                case AgyToolStep tool:
                    log(AgentEvent.Now(role, AgentEventKind.Tool, tool.Summary));
                    break;
                case AgyToolError error:
                    log(AgentEvent.Now(role, denialsExpected ? AgentEventKind.Info : AgentEventKind.Warning,
                        $"Nástroj {error.ToolName} selhal: {AntigravityStreamParser.Truncate(FirstLine(error.Message), 240)}"));
                    break;
                case AgyResult r:
                    result = r;
                    if (r.Usage is { IsEmpty: false } usage) log(AgentEvent.Spent(role, usage));
                    break;
            }
        }

        void OnStdErr(string line)
        {
            // agy reports mode fallbacks ("warning: --mode auto is not available…") and headless auto-denials
            // ("jetski: no output produced — …") only on stderr.
            var trimmed = line.Trim();
            if (trimmed.StartsWith("warning:", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("jetski:", StringComparison.OrdinalIgnoreCase))
                log(AgentEvent.Now(role, denialsExpected ? AgentEventKind.Info : AgentEventKind.Warning, $"agy: {trimmed}"));
        }

        List<string> args = [.. BaseArguments, .. extraArgs];
        var process = await runner.RunAsync(
            new ProcessSpec(agyExecutable, args, workingDirectory, StdIn: BuildStdIn(prompt), Environment: AgentEnvironment.ForOtherTool()), OnLine, OnStdErr, ct);

        // Text whose step never reported DONE (the stream ended first) still reaches the log (agy code review L-14).
        if (logResponseText && step.ToString().Trim() is { Length: > 0 } rest)
            log(AgentEvent.Now(role, AgentEventKind.Text, rest));

        if (result is { Denied.Count: > 0 } withDenials)
        {
            var list = string.Join(", ", withDenials.Denied);
            log(denialsExpected
                ? AgentEvent.Now(role, AgentEventKind.Info, $"Zamítnuto pravidly jen pro čtení (očekávané): {list}")
                : AgentEvent.Now(role, AgentEventKind.Warning, DenialAdvice(list)));
        }
        return new Outcome(result, response.ToString(), process);
    }

    public static string DenialAdvice(string deniedList) =>
        $"agy v headless režimu zamítl akce, které nemůže schválit: {deniedList}. Přepni režim implementace na "
        + $"„{AntigravityCodeAgent.SkipPermissionsMode}“, nebo akci povol v ~/.gemini/antigravity-cli/settings.json (permissions.allow).";

    public static string FailureReason(Outcome outcome)
    {
        if (outcome.Result is { } r && r.Status != "SUCCESS")
            return $"stav {r.Status}: {r.Error ?? outcome.Process.StdErr.Trim()}";
        var stderr = outcome.Process.StdErr.Trim();
        return stderr.Length > 0 ? stderr : $"agy skončil s kódem {outcome.Process.ExitCode} bez výsledku.";
    }

    public static string BuildStdIn(string prompt) =>
        JsonSerializer.Serialize(new { @event = "user", message = new { content = prompt } }) + "\n";

    /// <summary>
    /// agy has no auth-status command; listing models needs a signed-in session (or a configured API key),
    /// so a model list on stdout means the CLI is ready.
    /// </summary>
    public static async Task<(bool Ready, string Detail)> ProbeAsync(IProcessRunner runner, string agyExecutable, CancellationToken ct)
    {
        var result = await runner.RunAsync(new ProcessSpec(agyExecutable, ["models"], AgentFactory.Core.Security.PrivateTemp.Folder("probe"), null, AgentEnvironment.ForOtherTool()), null, null, ct);
        return ParseModelsProbe(result);
    }

    /// <summary>
    /// <c>agy models</c> prints one <c>slug&lt;TAB&gt;Display name</c> line per model (after a "Fetching…" line).
    /// </summary>
    public static IReadOnlyList<(string Slug, string Name)> ParseModels(string stdout) =>
        stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Contains('\t'))
            .Select(l => l.Split('\t', 2))
            .Select(p => (p[0].Trim(), p[1].Trim()))
            .Where(p => p.Item1.Length > 0)
            .ToList();

    public static async Task<IReadOnlyList<(string Slug, string Name)>> ListModelsAsync(IProcessRunner runner, string agyExecutable, CancellationToken ct)
    {
        var result = await runner.RunAsync(new ProcessSpec(agyExecutable, ["models"], AgentFactory.Core.Security.PrivateTemp.Folder("probe"), null, AgentEnvironment.ForOtherTool()), null, null, ct);
        return result.ExitCode == 0 ? ParseModels(result.StdOut) : [];
    }

    public static (bool Ready, string Detail) ParseModelsProbe(ProcessResult result)
    {
        var models = ParseModels(result.StdOut).Count;
        if (result.ExitCode == 0 && models > 0) return (true, $"k dispozici {Czech.Count(models, "model", "modely", "modelů")}");
        var reason = (result.StdErr + "\n" + result.StdOut)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => !l.StartsWith("Fetching", StringComparison.OrdinalIgnoreCase));
        return (false, reason ?? "nepřihlášeno");
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? text;
}

/// <summary>
/// Gemini through Antigravity as the reviewer, read-only by construction. agy's default mode lets write_file
/// through and runs commands (measured 2026-11-19, agy 1.5.12: a file appeared on disk), and <c>--mode plan</c>
/// writes an implementation plan instead of answering. So every review run gets one-off deny rules through
/// <c>--settings</c> (applies to this session only, never saved): writes, edits and commands are refused while
/// reading files still works. The verdict is schema-enforced (<c>--json-schema</c>).
/// </summary>
public sealed class AntigravityReviewer(IProcessRunner runner, string agyExecutable) : IReviewer
{
    /// <summary>Session-only permission rules; verified to block write_file and run_command on 2026-11-19.</summary>
    public const string ReadOnlySettings = """{"permissions":{"deny":["write_file(*)","edit_file(*)","command(*)"]}}""";

    public string Name => "Antigravity (Gemini)";

    public async Task<ReviewResult> ReviewAsync(ReviewRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        // Temp folder, by content hash: parallel reviews never write one file in the repository at the same time.
        var schemaPath = JsonSchemaFile.Write(ReviewParser.Schema);

        var outcome = await AgyCli.RunAsync(
            runner, agyExecutable, BuildArguments(schemaPath, request.Model), request.WorkingDirectory,
            Orchestration.Prompts.Review(request.Task, request.Diff, request.Round, request.ImplementerName, request.Focus, request.Context),
            AgentRole.Reviewer, logResponseText: false, log, ct, denialsExpected: true);

        if (outcome.Result is not { Status: "SUCCESS" } result)
            throw new InvalidOperationException(AgyCli.FailureReason(outcome));

        var review = ReviewParser.Parse(result.StructuredOutput, result.Response.Length > 0 ? result.Response : outcome.ResponseText);
        return review ?? throw new Updates.ModelOutputException(
            "Reviewer nevrátil platný JSON verdikt. Odpověď: " + AntigravityStreamParser.Truncate(result.Response, 500));
    }

    public static List<string> BuildArguments(string schemaPath, string? model, string? effort = null)
    {
        var args = new List<string>
        {
            "--settings", ReadOnlySettings,
            "--json-schema", schemaPath,
            "--print-timeout", "20m",
        };
        if (!string.IsNullOrWhiteSpace(model))
            args.AddRange(["--model", CliArgs.Value(model, "model")]);
        if (!string.IsNullOrWhiteSpace(effort))
            args.AddRange(["--effort", Plugins.Effort.Value(effort)]);
        return args;
    }
}

/// <summary>Gemini through Antigravity as the implementer; follow-ups continue the conversation by ID.</summary>
public sealed class AntigravityCodeAgent(IProcessRunner runner, string agyExecutable) : ICodeAgent
{
    /// <summary>
    /// No mode flag. Measured 2026-11-19 on a Google AI Pro account: edits and commands such as
    /// <c>dotnet new</c> / <c>dotnet build</c> ran without approval, so unattended build-and-test works.
    /// </summary>
    public const string DefaultMode = "default";

    /// <summary>Maps to <c>--dangerously-skip-permissions</c>: every tool call is approved. For repos you trust.</summary>
    public const string SkipPermissionsMode = "skip-permissions";

    /// <summary>
    /// Offered modes, in the order the UI lists them.
    /// <c>accept-edits</c>: file edits only; headless mode auto-denies every <c>run_command</c>, so no build or tests.
    /// <c>auto</c>: not available on Google AI Pro; agy warns and falls back to the default mode (kept for accounts
    /// that have it).
    /// </summary>
    public static readonly IReadOnlyList<string> Modes = [DefaultMode, SkipPermissionsMode, "accept-edits", "auto"];

    public string Name => "Antigravity (Gemini)";

    public async Task<CodeAgentResult> RunAsync(CodeAgentRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        var outcome = await AgyCli.RunAsync(
            runner, agyExecutable, BuildArguments(request), request.WorkingDirectory, request.Prompt,
            AgentRole.Implementer, logResponseText: true, log, ct);

        var conversation = outcome.Result?.ConversationId ?? request.ResumeSessionId;
        if (outcome.Result is not { Status: "SUCCESS" } result)
            return new CodeAgentResult(false, conversation, outcome.Result?.Response ?? "", 0, AgyCli.FailureReason(outcome));

        // The answer may only have come as streamed text deltas (agy code review M-28, as the reviewer already does).
        var answer = string.IsNullOrWhiteSpace(result.Response) ? outcome.ResponseText : result.Response;
        // "SUCCESS" with no answer and denied tools means the agent was stopped, not that it finished.
        if (string.IsNullOrWhiteSpace(answer) && result.Denied.Count > 0)
            return new CodeAgentResult(false, conversation, "", 0, AgyCli.DenialAdvice(string.Join(", ", result.Denied)));

        return new CodeAgentResult(true, conversation, answer, 0, null);
    }

    public static List<string> BuildArguments(CodeAgentRequest request)
    {
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? DefaultMode : request.Mode;
        var args = new List<string>();
        switch (mode)
        {
            case DefaultMode:
                break;
            case SkipPermissionsMode:
                args.Add("--dangerously-skip-permissions");
                break;
            default:
                args.AddRange(["--mode", CliArgs.Value(mode, "režim")]);
                break;
        }
        args.AddRange(["--print-timeout", "60m"]);
        if (!string.IsNullOrWhiteSpace(request.Model))
            args.AddRange(["--model", CliArgs.Value(request.Model, "model")]);
        if (!string.IsNullOrWhiteSpace(request.ResumeSessionId))
            args.AddRange(["--conversation", CliArgs.Value(request.ResumeSessionId, "konverzaci")]);
        return args;
    }
}

/// <summary>Gemini through agy answering read-only (the reviewer's deny rules) with output enforced by <c>--json-schema</c>.</summary>
public sealed class AntigravityJsonAgent(IProcessRunner runner, string agyExecutable) : IJsonAgent
{
    public string Name => "Antigravity (Gemini)";

    public async Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        var schemaPath = JsonSchemaFile.Write(request.Schema);
        var outcome = await AgyCli.RunAsync(
            runner, agyExecutable, AntigravityReviewer.BuildArguments(schemaPath, request.Model, request.Effort), request.WorkingDirectory,
            request.Prompt, AgentRole.Orchestrator, logResponseText: false, log, ct, denialsExpected: true);
        if (outcome.Result is not { Status: "SUCCESS" } result)
            throw new InvalidOperationException(AgyCli.FailureReason(outcome));
        return result.StructuredOutput ?? (result.Response.Length > 0 ? result.Response : outcome.ResponseText);
    }
}
