using AgentFactory.Core.Claude;
using AgentFactory.Core.Grok;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Tests;

/// <summary>The Grok Build CLI plugin (2026-11-23), against output measured from grok 1.0.92.</summary>
public class GrokTests
{
    [Fact]
    public void Modes_map_to_what_grok_really_allows_headless()
    {
        // acceptEdits refused even a write when measured, so it is not offered; auto runs edits and commands.
        Assert.Equal(["auto", "edits-only", "bypassPermissions"], GrokCodeAgent.Modes);
        var auto = GrokCodeAgent.BuildArguments(new CodeAgentRequest("C:\\r", "p", null, null, null));
        Assert.Equal(["--permission-mode", "auto"], auto);
        var edits = GrokCodeAgent.BuildArguments(new CodeAgentRequest("C:\\r", "p", "00000000-0000-4000-8000-000000000001", "grok-4.7", "edits-only"));
        Assert.Equal(["--permission-mode", "dontAsk", "--allow", "Write", "--allow", "Edit", "--allow", "SearchReplace",
            "--model", "grok-4.7", "--resume", "00000000-0000-4000-8000-000000000001"], edits);
        Assert.True(GrokCodeAgent.IsApprovalFree(null));
        Assert.True(GrokCodeAgent.IsApprovalFree("auto"));
        Assert.False(GrokCodeAgent.IsApprovalFree("edits-only"));
        Assert.Throws<InvalidOperationException>(() => GrokCodeAgent.BuildArguments(new CodeAgentRequest("C:\\r", "p", null, "--evil", null)));
    }

    [Fact]
    public void The_read_only_roles_keep_only_the_reading_tools_and_a_schema()
    {
        var args = GrokJsonAgent.BuildArguments("""{"type": "object"}""", null);
        Assert.Equal("read_file,grep,list_dir", args[args.IndexOf("--tools") + 1]);
        Assert.Equal("search_tool,use_tool", args[args.IndexOf("--disallowed-tools") + 1]);
        Assert.Contains("--no-subagents", args);
        Assert.Contains("--disable-web-search", args);
        Assert.Equal("dontAsk", args[args.IndexOf("--permission-mode") + 1]);
        Assert.Equal("""{"type":"object"}""", args[args.IndexOf("--json-schema") + 1]);
        Assert.Equal(["--prompt-file", "C:\\p.md", "--output-format", "streaming-messages-json"], GrokCli.BaseArguments("C:\\p.md"));
    }

    [Fact]
    public void Its_stream_reads_like_claude_codes()
    {
        // Grok 1.0.92 format with synthetic session ids, timing, token counts and cost.
        var init = Assert.IsType<ClaudeInit>(Assert.Single(ClaudeStreamParser.ParseLine(
            """{"type":"system","subtype":"init","session_id":"00000000-0000-4000-8000-000000000002","apiKeySource":"oauth","model":"grok-4.7","permissionMode":"acceptEdits"}""")));
        Assert.Equal("00000000-0000-4000-8000-000000000002", init.SessionId);
        var result = Assert.IsType<ClaudeResult>(Assert.Single(ClaudeStreamParser.ParseLine(
            """{"type":"result","subtype":"error_during_execution","is_error":true,"duration_ms":5000,"num_turns":1,"stop_reason":"cancelled","total_cost_usd":0.012345,"usage":{"input_tokens":1000,"output_tokens":200,"cache_read_input_tokens":500,"cache_creation_input_tokens":0},"session_id":"00000000-0000-4000-8000-000000000002","structured_output":{"done":false}}""")));
        Assert.True(result.IsError);
        Assert.Equal("error_during_execution", result.Subtype);
        Assert.Equal(0.012345m, result.CostUsd);
        Assert.Equal("""{"done":false}""", result.StructuredOutput);
        Assert.Equal(1000 + 200 + 500, result.Usage!.Total);
    }

    [Fact]
    public void An_error_line_and_the_model_list_are_read()
    {
        Assert.StartsWith("Not signed in.", GrokCli.ErrorMessage(
            """{"type":"error","message":"Not signed in. To authenticate without a browser, run:\n  grok login --device-code"}"""));
        Assert.Null(GrokCli.ErrorMessage("""{"type":"result","is_error":false}"""));
        Assert.Null(GrokCli.ErrorMessage("plain text"));

        var models = GrokCli.ParseModels("You are not authenticated.\n\nDefault model: grok-4.6\n\nAvailable models:\n  * grok-4.6 (default)\n  - grok-4.5\n  - bad;name\n");
        Assert.Equal(["grok-4.6", "grok-4.5"], models.Select(m => m.Id));
        Assert.Contains("výchozí", models[0].Label);
    }

    [Fact]
    public void Grok_gets_no_other_tools_keys_and_its_own_only_when_given()
    {
        var without = GrokCli.Environment(null);
        Assert.Null(without["OPENAI_API_KEY"]);
        Assert.Null(without["XAI_API_KEY"]); // removed from the inherited environment like every other key
        Assert.Equal("xai-123", GrokCli.Environment("xai-123")["XAI_API_KEY"]);
        Assert.Null(Security.AgentEnvironment.ForOtherTool()["XAI_API_KEY"]); // and never reaches agy or Codex
    }

    [Fact]
    public void A_grok_session_opens_and_is_found_by_its_id()
    {
        Assert.Equal(["--model", "grok-4.7", "--resume", "00000000-0000-4000-8000-000000000001"],
            InteractiveSessions.GrokArguments("00000000-0000-4000-8000-000000000001", "grok-4.7"));
        using var home = new TempDir();
        var folder = Directory.CreateDirectory(Path.Combine(home.Path, ".grok", "sessions", "C--repo")).FullName;
        File.WriteAllText(Path.Combine(folder, "00000000-0000-4000-8000-000000000001.jsonl"), "{}");
        var info = ToolSessions.Locate(ToolSessions.Grok, "00000000-0000-4000-8000-000000000001", home.Path);
        Assert.Single(info.Paths);
    }
}
