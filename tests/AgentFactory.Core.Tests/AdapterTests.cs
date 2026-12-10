using System.Text.Json;
using AgentFactory.Core.Antigravity;
using AgentFactory.Core.Claude;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Review;

namespace AgentFactory.Core.Tests;

public class ClaudeCodeAgentTests
{
    [Fact]
    public void Arguments_include_resume_and_model_only_when_set_and_default_the_mode()
    {
        Assert.Equal(
            ["-p", "--output-format", "stream-json", "--verbose", "--permission-mode", "acceptEdits"],
            ClaudeCodeAgent.BuildArguments(new CodeAgentRequest("/r", "x", null, null, null)));
        Assert.Equal(
            ["-p", "--output-format", "stream-json", "--verbose", "--permission-mode", "auto", "--model", "opus", "--resume", "s1"],
            ClaudeCodeAgent.BuildArguments(new CodeAgentRequest("/r", "x", "s1", "opus", "auto")));
    }

    [Fact]
    public async Task Run_sends_prompt_on_stdin_strips_api_key_and_reports_result()
    {
        var runner = new FakeProcessRunner(
            """{"type":"system","subtype":"init","session_id":"s9","model":"m"}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"Pracuji"}]}}""",
            """{"type":"result","subtype":"success","is_error":false,"result":"Hotovo","session_id":"s9","total_cost_usd":1.5}""");
        var log = new List<AgentEvent>();

        var result = await new ClaudeCodeAgent(runner, "claude.exe")
            .RunAsync(new CodeAgentRequest("C:/repo", "UDELEJ TO", null, null, null), log.Add, default);

        Assert.Equal(new CodeAgentResult(true, "s9", "Hotovo", 1.5m, null), result);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("UDELEJ TO", call.StdIn);
        Assert.Equal("C:/repo", call.WorkingDirectory);
        Assert.True(call.Environment!.ContainsKey("ANTHROPIC_API_KEY"));
        Assert.Null(call.Environment["ANTHROPIC_API_KEY"]);
        Assert.Contains(log, e => e.Role == AgentRole.Implementer && e.Kind == AgentEventKind.Text && e.Text == "Pracuji");
    }

    [Fact]
    public void Environment_strips_parent_session_and_api_settings_but_keeps_sign_in()
    {
        var overrides = ClaudeCli.EnvironmentOverrides(
            ["PATH", "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_PID", "CLAUDE_CONFIG_DIR", "CLAUDE_CODE_OAUTH_TOKEN", "HOME"]);

        Assert.All(overrides.Values, Assert.Null);
        Assert.Equal(
            ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_PID"],
            overrides.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("""{ "loggedIn": true, "authMethod": "claude.ai" }""", true)]
    [InlineData("""{ "loggedIn": false, "authMethod": "none" }""", false)]
    [InlineData("warning: something\n{ \"loggedIn\": true }", true)]
    [InlineData("not json", null)]
    [InlineData("""{ "other": 1 }""", null)]
    public void Auth_status_is_parsed(string output, bool? expected) =>
        Assert.Equal(expected, ClaudeCli.ParseSignedIn(output));

    [Fact]
    public async Task Sign_in_check_runs_auth_status()
    {
        var runner = new FakeProcessRunner("""{"loggedIn": false}""");
        Assert.False(await ClaudeCli.IsSignedInAsync(runner, "claude.exe", default));
        Assert.Equal(["auth", "status"], Assert.Single(runner.Calls).Arguments);
    }

    [Fact]
    public async Task Missing_result_line_is_a_failure_with_stderr()
    {
        var runner = new FakeProcessRunner("garbage") { ExitCode = 1, StdErr = "Not logged in\nmore" };
        var result = await new ClaudeCodeAgent(runner, "claude.exe")
            .RunAsync(new CodeAgentRequest("/r", "p", null, null, null), _ => { }, default);
        Assert.False(result.Success);
        Assert.Equal("Not logged in", result.Error);
    }

    [Fact]
    public async Task Error_result_is_a_failure()
    {
        var runner = new FakeProcessRunner("""{"type":"result","subtype":"error_max_turns","is_error":true,"result":"","session_id":"s"}""");
        var result = await new ClaudeCodeAgent(runner, "claude.exe")
            .RunAsync(new CodeAgentRequest("/r", "p", null, null, null), _ => { }, default);
        Assert.False(result.Success);
        Assert.Equal("error_max_turns", result.Error);
    }
}

public class ClaudeCodeReviewerTests
{
    [Fact]
    public void Reviewer_is_read_only_and_schema_bound()
    {
        var args = ClaudeCodeReviewer.BuildArguments("sonnet");
        Assert.Equal("Read,Grep,Glob", args[args.IndexOf("--tools") + 1]);
        var schema = args[args.IndexOf("--json-schema") + 1];
        Assert.DoesNotContain("\n", schema);
        Assert.Equal("object", JsonDocument.Parse(schema).RootElement.GetProperty("type").GetString());
        Assert.Equal("sonnet", args[args.IndexOf("--model") + 1]);
        Assert.DoesNotContain("--permission-mode", args);
    }

    [Fact]
    public async Task Structured_output_becomes_the_verdict_and_names_the_implementer()
    {
        var runner = new FakeProcessRunner(
            """{"type":"assistant","message":{"content":[{"type":"tool_use","name":"Read","input":{"file_path":"a.py"}}]}}""",
            """{"type":"result","subtype":"success","is_error":false,"result":"","session_id":"r1","structured_output":{"verdict":"changes_requested","summary":"Chyba","issues":[{"severity":"major","file":"a.py","description":"d"}]}}""");
        var log = new List<AgentEvent>();

        var review = await new ClaudeCodeReviewer(runner, "claude.exe").ReviewAsync(
            new ReviewRequest("/r", "Task", "diff", 2, null, "Antigravity (Gemini)"), log.Add, default);

        Assert.Equal(ReviewVerdict.ChangesRequested, review.Verdict);
        Assert.Contains("Antigravity (Gemini)", runner.Calls[0].StdIn);
        Assert.Contains(log, e => e.Role == AgentRole.Reviewer && e.Kind == AgentEventKind.Tool);
    }

    [Fact]
    public async Task Failure_throws_with_reason()
    {
        var runner = new FakeProcessRunner() { ExitCode = 1, StdErr = "Not logged in" };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ClaudeCodeReviewer(runner, "claude.exe").ReviewAsync(new ReviewRequest("/r", "t", "d", 1, null), _ => { }, default));
        Assert.Equal("Not logged in", ex.Message);
    }
}

public class AntigravityReviewerTests
{
    [Fact]
    public void Stdin_is_one_stream_json_user_message()
    {
        var line = AgyCli.BuildStdIn("Zkontroluj \"diff\"\nřádek 2");
        Assert.EndsWith("\n", line);
        using var doc = JsonDocument.Parse(line);
        Assert.Equal("user", doc.RootElement.GetProperty("event").GetString());
        Assert.Equal("Zkontroluj \"diff\"\nřádek 2", doc.RootElement.GetProperty("message").GetProperty("content").GetString());
    }

    [Fact]
    public async Task Review_writes_schema_and_parses_structured_verdict()
    {
        using var dir = new TempDir();
        var runner = new FakeProcessRunner(
            """{"event":"init","init":{}}""",
            """{"event":"step_update","step_update":{"step_type":"tool","state":"DONE","tool_name":"view_file","tool_info":{"parameters":{"Path":"a.cs"}}}}""",
            """{"event":"result","result":{"status":"SUCCESS","response":"","structured_output":{"verdict":"approve","summary":"V pořádku","issues":[]}}}""");
        var log = new List<AgentEvent>();

        var review = await new AntigravityReviewer(runner, "agy.exe")
            .ReviewAsync(new ReviewRequest(dir.Path, "Task", "diff --git a b", 1, "gemini-x"), log.Add, default);

        Assert.Equal(ReviewVerdict.Approve, review.Verdict);
        Assert.Equal("V pořádku", review.Summary);
        var call = Assert.Single(runner.Calls);
        var args = call.Arguments.ToList();
        Assert.Equal(["--input-format", "stream-json", "--output-format", "stream-json", "--disable-slash-commands"], args.Take(5));
        // The schema goes to the temp folder (JsonSchemaFile), never into the repository.
        var schemaPath = args[args.IndexOf("--json-schema") + 1];
        Assert.Equal(JsonSchemaFile.Compact(ReviewParser.Schema), await File.ReadAllTextAsync(schemaPath));
        Assert.StartsWith(Security.PrivateTemp.Folder("schemas"), schemaPath); // private, not the shared temp (GEM-12)
        Assert.Contains("gemini-x", args);
        Assert.DoesNotContain("--mode", args); // plan mode writes a plan instead of answering
        Assert.Contains("diff --git a b", call.StdIn);
        Assert.Contains(log, e => e.Role == AgentRole.Reviewer && e.Text.Contains("view_file"));
    }

    [Fact]
    public void Reviewer_denies_writes_edits_and_commands_for_the_session_only()
    {
        var args = AntigravityReviewer.BuildArguments("schema.json", null);
        var settings = JsonDocument.Parse(args[args.IndexOf("--settings") + 1]).RootElement;
        Assert.Equal(
            ["write_file(*)", "edit_file(*)", "command(*)"],
            settings.GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(e => e.GetString()));
        Assert.False(settings.GetProperty("permissions").TryGetProperty("allow", out _));
        Assert.DoesNotContain("--dangerously-skip-permissions", args);
    }

    [Fact]
    public async Task Reviewer_denials_are_expected_and_logged_as_info()
    {
        using var dir = new TempDir();
        var runner = new FakeProcessRunner(
            """{"event":"step_update","step_update":{"step_type":"tool","state":"ERROR","tool_name":"write_file","tool_info":{"error":{"type":"TOOL_ERROR","message":"permission check failed for write_file: Matches user-configured deny rule."}}}}""",
            """{"event":"result","result":{"status":"SUCCESS","response":"","structured_output":{"verdict":"approve","summary":"OK","issues":[]},"denied_actions":[{"action":"write_file","display_name":"Write"}]}}""");
        var log = new List<AgentEvent>();

        var review = await new AntigravityReviewer(runner, "agy.exe").ReviewAsync(new ReviewRequest(dir.Path, "t", "d", 1, null), log.Add, default);

        Assert.Equal(ReviewVerdict.Approve, review.Verdict);
        Assert.DoesNotContain(log, e => e.Kind is AgentEventKind.Warning or AgentEventKind.Error);
        Assert.Contains(log, e => e.Kind == AgentEventKind.Info && e.Text.Contains("Write (write_file)"));
        Assert.Contains(log, e => e.Kind == AgentEventKind.Info && e.Text.Contains("Nástroj write_file selhal"));
    }

    [Fact]
    public async Task Error_status_throws_with_reason()
    {
        using var dir = new TempDir();
        var runner = new FakeProcessRunner("""{"event":"result","result":{"status":"ERROR","response":"","error":"authentication required"}}""");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AntigravityReviewer(runner, "agy.exe").ReviewAsync(new ReviewRequest(dir.Path, "t", "d", 1, null), _ => { }, default));
        Assert.Contains("authentication required", ex.Message);
    }

    [Fact]
    public async Task No_result_throws_with_stderr()
    {
        using var dir = new TempDir();
        var runner = new FakeProcessRunner() { ExitCode = 1, StdErr = "agy: not signed in" };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AntigravityReviewer(runner, "agy.exe").ReviewAsync(new ReviewRequest(dir.Path, "t", "d", 1, null), _ => { }, default));
        Assert.Equal("agy: not signed in", ex.Message);
    }

    [Fact]
    public async Task Unparseable_verdict_throws()
    {
        using var dir = new TempDir();
        var runner = new FakeProcessRunner("""{"event":"result","result":{"status":"SUCCESS","response":"Looks fine to me"}}""");
        var ex = await Assert.ThrowsAsync<AgentFactory.Core.Updates.ModelOutputException>(() =>
            new AntigravityReviewer(runner, "agy.exe").ReviewAsync(new ReviewRequest(dir.Path, "t", "d", 1, null), _ => { }, default));
        Assert.Contains("Looks fine to me", ex.Message);
    }
}

public class AntigravityCodeAgentTests
{
    [Fact]
    public void Default_mode_passes_no_mode_flag_and_resumes_by_conversation()
    {
        Assert.Equal(
            ["--print-timeout", "60m"],
            AntigravityCodeAgent.BuildArguments(new CodeAgentRequest("/r", "p", null, null, null)));
        Assert.Equal(
            ["--print-timeout", "60m"],
            AntigravityCodeAgent.BuildArguments(new CodeAgentRequest("/r", "p", null, null, "default")));
        Assert.Equal(
            ["--mode", "accept-edits", "--print-timeout", "60m", "--model", "gemini-4-neon-high", "--conversation", "c1"],
            AntigravityCodeAgent.BuildArguments(new CodeAgentRequest("/r", "p", "c1", "gemini-4-neon-high", "accept-edits")));
    }

    [Fact]
    public void Skip_permissions_maps_to_the_dangerous_flag_not_a_mode()
    {
        var args = AntigravityCodeAgent.BuildArguments(new CodeAgentRequest("/r", "p", null, null, "skip-permissions"));
        Assert.Equal(["--dangerously-skip-permissions", "--print-timeout", "60m"], args);
        Assert.DoesNotContain("--mode", args);
    }

    [Fact]
    public void Modes_lead_with_the_measured_default()
    {
        Assert.Equal(["default", "skip-permissions", "accept-edits", "auto"], AntigravityCodeAgent.Modes);
        Assert.Equal(AntigravityCodeAgent.DefaultMode, AntigravityCodeAgent.Modes[0]);
    }

    [Fact]
    public async Task Every_run_disables_slash_commands()
    {
        var runner = new FakeProcessRunner("""{"event":"result","result":{"status":"SUCCESS","response":"ok"}}""");
        await new AntigravityCodeAgent(runner, "agy.exe").RunAsync(new CodeAgentRequest("/r", "/help", null, null, null), _ => { }, default);
        Assert.Contains("--disable-slash-commands", runner.Calls[0].Arguments);
    }

    [Fact]
    public async Task Denied_actions_with_empty_response_fail_with_advice()
    {
        // Shape measured with agy 1.5.12 in accept-edits mode: run_command errors, the result still says SUCCESS.
        var runner = new FakeProcessRunner(
            """{"event":"step_update","step_update":{"step_index":4,"state":"ERROR","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","parameters":{"CommandLine":"dotnet --version"},"error":{"type":"TOOL_ERROR","message":"permission check failed for unsandboxed \"dotnet --version\": user denied permission to run command:\ndotnet --version\nDo not attempt to circumvent this denial."}}}}""",
            """{"event":"result","result":{"conversation_id":"c-9","status":"SUCCESS","response":"","denied_actions":[{"action":"command","display_name":"Bash"}]}}""")
        {
            StdErr = "jetski: no output produced — a tool required the \"command\" permission that headless mode cannot prompt for, so it was auto-denied.",
        };
        var log = new List<AgentEvent>();

        var result = await new AntigravityCodeAgent(runner, "agy.exe").RunAsync(new CodeAgentRequest("/r", "p", null, null, "accept-edits"), log.Add, default);

        Assert.False(result.Success);
        Assert.Equal("c-9", result.SessionId);
        Assert.Contains("Bash (command)", result.Error);
        Assert.Contains("skip-permissions", result.Error);
        var warnings = log.Where(e => e.Kind == AgentEventKind.Warning).Select(e => e.Text).ToList();
        Assert.Contains(warnings, w => w.StartsWith("Nástroj run_command selhal: permission check failed", StringComparison.Ordinal) && !w.Contains('\n'));
        Assert.Contains(warnings, w => w.StartsWith("agy: jetski: no output produced", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("Bash (command)"));
    }

    [Fact]
    public async Task Denials_with_a_real_answer_still_succeed_but_warn()
    {
        var runner = new FakeProcessRunner(
            """{"event":"result","result":{"conversation_id":"c","status":"SUCCESS","response":"Hotovo, ale testy jsem nespustil.","denied_actions":[{"action":"command","display_name":"Bash"}]}}""")
        {
            StdErr = "warning: --mode auto is not available for this account; continuing in the default mode.\nsome other noise",
        };
        var log = new List<AgentEvent>();

        var result = await new AntigravityCodeAgent(runner, "agy.exe").RunAsync(new CodeAgentRequest("/r", "p", null, null, "auto"), log.Add, default);

        Assert.True(result.Success);
        Assert.Contains(log, e => e.Kind == AgentEventKind.Warning && e.Text == "agy: warning: --mode auto is not available for this account; continuing in the default mode.");
        Assert.DoesNotContain(log, e => e.Text.Contains("some other noise"));
        Assert.Contains(log, e => e.Kind == AgentEventKind.Warning && e.Text.Contains("Bash (command)"));
    }

    [Fact]
    public async Task Text_is_logged_per_finished_step_and_conversation_id_is_kept()
    {
        var runner = new FakeProcessRunner(
            """{"event":"step_update","step_update":{"step_index":2,"step_type":"agent_response","state":"ACTIVE","text_delta":"Upravím "}}""",
            """{"event":"step_update","step_update":{"step_index":2,"step_type":"agent_response","state":"DONE","text_delta":"soubor.\n"}}""",
            """{"event":"step_update","step_update":{"step_index":3,"step_type":"tool","state":"DONE","tool_name":"write_to_file","tool_info":{"parameters":{"TargetFile":"calc.py"}}}}""",
            """{"event":"result","result":{"conversation_id":"conv-7","status":"SUCCESS","response":"Hotovo"}}""");
        var log = new List<AgentEvent>();

        var result = await new AntigravityCodeAgent(runner, "agy.exe")
            .RunAsync(new CodeAgentRequest("/r", "Udělej to", null, null, null), log.Add, default);

        Assert.Equal(new CodeAgentResult(true, "conv-7", "Hotovo", 0, null), result);
        Assert.Equal(
            ["Upravím soubor.", "write_to_file: calc.py"],
            log.Where(e => e.Role == AgentRole.Implementer).Select(e => e.Text));
        Assert.Equal("Udělej to", JsonDocument.Parse(runner.Calls[0].StdIn!).RootElement.GetProperty("message").GetProperty("content").GetString());
    }

    [Fact]
    public async Task Failure_keeps_previous_conversation_and_reports_status()
    {
        var runner = new FakeProcessRunner("""{"event":"result","result":{"status":"CANCELED","response":"","error":"user abort"}}""");
        var result = await new AntigravityCodeAgent(runner, "agy.exe")
            .RunAsync(new CodeAgentRequest("/r", "p", "conv-1", null, null), _ => { }, default);
        Assert.False(result.Success);
        Assert.Equal("conv-1", result.SessionId);
        Assert.Contains("CANCELED", result.Error);
    }

    [Theory]
    [InlineData(0, "Fetching available models...\ngemini-4-neon-high\tGemini 4 Neon (High)\ngemini-3.8-flash-high\tFlash", "", true)]
    [InlineData(1, "Fetching available models...", "authentication required", false)]
    [InlineData(0, "Fetching available models...", "", false)]
    public void Models_probe_decides_sign_in(int exit, string stdout, string stderr, bool ready)
    {
        var (isReady, detail) = AgyCli.ParseModelsProbe(new ProcessResult(exit, stdout, stderr));
        Assert.Equal(ready, isReady);
        if (!ready && stderr.Length > 0) Assert.Equal(stderr, detail);
    }
}
