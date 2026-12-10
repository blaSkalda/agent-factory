using System.Text.Json;
using AgentFactory.Core.Codex;
using AgentFactory.Core.Review;

namespace AgentFactory.Core.Tests;

public class CodexStreamParserTests
{
    [Fact]
    public void Documented_events_are_parsed()
    {
        Assert.Equal(new CodexThreadStarted("t-1"), CodexStreamParser.ParseLine("""{"type":"thread.started","thread_id":"t-1"}"""));
        Assert.Equal(new CodexAgentMessage("Hotovo."), CodexStreamParser.ParseLine("""{"type":"item.completed","item":{"id":"i3","type":"agent_message","text":" Hotovo. "}}"""));
        Assert.Equal(
            new CodexItemDone("command_execution", "command_execution: bash -lc ls"),
            CodexStreamParser.ParseLine("""{"type":"item.completed","item":{"id":"i1","type":"command_execution","command":"bash -lc ls","status":"completed"}}"""));
        Assert.IsType<CodexTurnCompleted>(CodexStreamParser.ParseLine("""{"type":"turn.completed","usage":{"input_tokens":1}}"""));
        Assert.Null(CodexStreamParser.ParseLine("""{"type":"turn.started"}"""));
        Assert.Null(CodexStreamParser.ParseLine("""{"type":"item.started","item":{"type":"command_execution","command":"x"}}"""));
        Assert.Null(CodexStreamParser.ParseLine("""{"type":"item.completed","item":{"type":"reasoning","text":"hmm"}}"""));
    }

    [Fact]
    public void Undocumented_item_types_are_summarised_generically()
    {
        Assert.Equal(
            new CodexItemDone("file_change", "file_change: src/a.py, src/b.py"),
            CodexStreamParser.ParseLine("""{"type":"item.completed","item":{"type":"file_change","changes":[{"path":"src/a.py","kind":"update"},{"path":"src/b.py","kind":"add"}]}}"""));
        Assert.Equal(
            new CodexItemDone("web_search", "web_search: dotnet 10"),
            CodexStreamParser.ParseLine("""{"type":"item.completed","item":{"type":"web_search","query":"dotnet 10"}}"""));
        Assert.Equal(
            new CodexItemDone("todo_list", "todo_list"),
            CodexStreamParser.ParseLine("""{"type":"item.completed","item":{"type":"todo_list","items":[]}}"""));
    }

    [Theory]
    [InlineData("""{"type":"turn.failed","error":{"message":"usage limit reached"}}""", "usage limit reached")]
    [InlineData("""{"type":"error","message":"stream disconnected"}""", "stream disconnected")]
    [InlineData("""{"type":"turn.failed"}""", "turn.failed")]
    public void Failures_carry_their_message(string line, string message) =>
        Assert.Equal(new CodexFailed(message), CodexStreamParser.ParseLine(line));
}

public class CodexAgentTests
{
    [Fact]
    public void Arguments_read_prompt_from_stdin_and_resume_by_thread()
    {
        Assert.Equal(
            ["exec", "--json", "--sandbox", "workspace-write", "-"],
            CodexCodeAgent.BuildArguments(new CodeAgentRequest("/r", "p", null, null, null)));
        Assert.Equal(
            ["exec", "resume", "t-1", "--json", "--sandbox", "danger-full-access", "--model", "gpt-6.2-sol", "-"],
            CodexCodeAgent.BuildArguments(new CodeAgentRequest("/r", "p", "t-1", "gpt-6.2-sol", "danger-full-access")));
        Assert.Equal(
            ["exec", "--json", "--sandbox", "read-only", "--output-schema", "s.json", "-"],
            CodexReviewer.BuildArguments("s.json", null));
    }

    [Fact]
    public async Task Implementation_reports_thread_and_last_message()
    {
        var runner = new FakeProcessRunner(
            """{"type":"thread.started","thread_id":"t-9"}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":"Začínám."}}""",
            """{"type":"item.completed","item":{"type":"command_execution","command":"pytest","status":"completed"}}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":"Hotovo, testy prošly."}}""",
            """{"type":"turn.completed"}""");
        var log = new List<AgentEvent>();

        var result = await new CodexCodeAgent(runner, "codex").RunAsync(new CodeAgentRequest("/r", "Úkol", null, null, null), log.Add, default);

        Assert.Equal(new CodeAgentResult(true, "t-9", "Hotovo, testy prošly.", 0, null), result);
        Assert.Equal("Úkol", runner.Calls[0].StdIn);
        Assert.Contains(log, e => e.Kind == AgentEventKind.Tool && e.Text == "command_execution: pytest");
    }

    [Fact]
    public async Task Failed_turn_is_a_failure()
    {
        var runner = new FakeProcessRunner(
            """{"type":"thread.started","thread_id":"t-1"}""",
            """{"type":"turn.failed","error":{"message":"usage limit reached"}}""") { ExitCode = 1 };
        var result = await new CodexCodeAgent(runner, "codex").RunAsync(new CodeAgentRequest("/r", "p", null, null, null), _ => { }, default);
        Assert.False(result.Success);
        Assert.Equal("usage limit reached", result.Error);
        Assert.Single(runner.Calls); // no fallback: a thread had started
    }

    [Fact]
    public async Task Resume_that_never_starts_falls_back_to_a_fresh_session()
    {
        var runner = new ScriptedRunner(
            new(2, "", "error: unexpected argument '-' found"),
            new(0, """
                {"type":"thread.started","thread_id":"t-new"}
                {"type":"item.completed","item":{"type":"agent_message","text":"Opraveno."}}
                {"type":"turn.completed"}
                """, ""));
        var log = new List<AgentEvent>();

        var result = await new CodexCodeAgent(runner, "codex").RunAsync(new CodeAgentRequest("/r", "Oprav chyby", "t-old", null, null), log.Add, default);

        Assert.True(result.Success);
        Assert.Equal("t-new", result.SessionId);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Contains("resume", runner.Calls[0].Arguments);
        Assert.DoesNotContain("resume", runner.Calls[1].Arguments);
        Assert.StartsWith("Continue earlier work", runner.Calls[1].StdIn);
        Assert.Contains(log, e => e.Kind == AgentEventKind.Warning && e.Text.Contains("novou session"));
    }

    [Fact]
    public async Task Reviewer_writes_strict_schema_and_parses_final_message()
    {
        using var dir = new TempDir();
        var runner = new FakeProcessRunner(
            """{"type":"thread.started","thread_id":"t"}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":"{\"verdict\":\"approve\",\"summary\":\"OK\",\"issues\":[]}"}}""",
            """{"type":"turn.completed"}""");

        var review = await new CodexReviewer(runner, "codex").ReviewAsync(new ReviewRequest(dir.Path, "t", "d", 1, null), _ => { }, default);

        Assert.Equal(ReviewVerdict.Approve, review.Verdict);
        var args = runner.Calls[0].Arguments.ToList();
        var schema = JsonDocument.Parse(await File.ReadAllTextAsync(args[args.IndexOf("--output-schema") + 1])).RootElement;
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.False(schema.GetProperty("properties").GetProperty("issues").GetProperty("items").GetProperty("additionalProperties").GetBoolean());
    }

    [Theory]
    [InlineData(0, "Logged in using ChatGPT\n", true)]
    [InlineData(1, "Not logged in\n", false)]
    public async Task Login_status_decides_readiness(int exit, string stdout, bool ready)
    {
        var runner = new FakeProcessRunner(stdout.TrimEnd('\n')) { ExitCode = exit };
        var (isReady, detail) = await CodexCli.ProbeAsync(runner, "codex", default);
        Assert.Equal(ready, isReady);
        Assert.Equal(stdout.Trim(), detail);
        Assert.Equal(["login", "status"], runner.Calls[0].Arguments);
    }
}
