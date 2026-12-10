using AgentFactory.Core.Claude;
using AgentFactory.Core.Images;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Antigravity;
using AgentFactory.Core.Review;

namespace AgentFactory.Core.Tests;

public class ClaudeStreamParserTests
{
    [Fact]
    public void Init_yields_session_and_model()
    {
        var events = ClaudeStreamParser.ParseLine("""{"type":"system","subtype":"init","session_id":"s1","model":"claude-opus-5-5"}""");
        Assert.Equal(new ClaudeInit("s1", "claude-opus-5-5"), Assert.Single(events));
    }

    [Fact]
    public void Assistant_message_yields_text_and_tool_summaries()
    {
        var line = """
            {"type":"assistant","message":{"content":[
              {"type":"text","text":"  Upravím soubor.  "},
              {"type":"tool_use","name":"Edit","input":{"file_path":"src/app.ts","old_string":"a"}},
              {"type":"tool_use","name":"Bash","input":{"command":"pnpm test\n--run"}},
              {"type":"tool_use","name":"TodoWrite","input":{"todos":[]}}
            ]}}
            """.ReplaceLineEndings("");
        var events = ClaudeStreamParser.ParseLine(line);
        Assert.Equal(
            [
                new ClaudeText("Upravím soubor."),
                new ClaudeToolUse("Edit", "Edit: src/app.ts"),
                new ClaudeToolUse("Bash", "Bash: pnpm test --run"),
                new ClaudeToolUse("TodoWrite", "TodoWrite"),
            ],
            events);
    }

    [Fact]
    public void Only_failed_tool_results_are_reported()
    {
        var line = """{"type":"user","message":{"content":[{"type":"tool_result","content":"ok"},{"type":"tool_result","is_error":true,"content":[{"type":"text","text":"Permission denied"}]}]}}""";
        Assert.Equal(new ClaudeToolError("Permission denied"), Assert.Single(ClaudeStreamParser.ParseLine(line)));
    }

    [Fact]
    public void Result_carries_cost_turns_and_error_flag()
    {
        var line = """{"type":"result","subtype":"success","is_error":false,"result":"Hotovo","session_id":"s2","total_cost_usd":0.25,"num_turns":7}""";
        Assert.Equal(new ClaudeResult(false, "Hotovo", "s2", 0.25m, 7, "success") { Usage = new TokenUsage { CostUsd = 0.25m } },
            Assert.Single(ClaudeStreamParser.ParseLine(line)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{broken")]
    [InlineData("""{"type":"stream_event"}""")]
    public void Garbage_and_unknown_lines_are_ignored(string line) => Assert.Empty(ClaudeStreamParser.ParseLine(line));
}

public class AntigravityStreamParserTests
{
    [Fact]
    public void Text_delta_and_done_tool_steps_are_parsed()
    {
        Assert.Equal(
            new AgyTextDelta("Diff vypadá", 2, false),
            AntigravityStreamParser.ParseLine("""{"event":"step_update","step_update":{"step_index":2,"step_type":"agent_response","state":"ACTIVE","text_delta":"Diff vypadá"}}"""));
        Assert.Equal(
            new AgyTextDelta("", -1, true),
            AntigravityStreamParser.ParseLine("""{"event":"step_update","step_update":{"step_type":"agent_response","state":"DONE"}}"""));
        Assert.Equal(
            new AgyToolStep("view_file", "view_file: src/a.cs"),
            AntigravityStreamParser.ParseLine("""{"event":"step_update","step_update":{"step_type":"tool","state":"DONE","tool_name":"view_file","tool_info":{"parameters":{"AbsolutePath":"src/a.cs"}}}}"""));
        Assert.Null(AntigravityStreamParser.ParseLine("""{"event":"step_update","step_update":{"step_type":"tool","state":"ACTIVE","tool_name":"view_file"}}"""));
        Assert.Null(AntigravityStreamParser.ParseLine("""{"event":"init","init":{}}"""));
    }

    [Fact]
    public void Result_keeps_structured_output_as_raw_json()
    {
        var parsed = AntigravityStreamParser.ParseLine(
            """{"event":"result","result":{"conversation_id":"c1","status":"SUCCESS","response":"{}","structured_output":{"verdict":"approve"}}}""");
        var result = Assert.IsType<AgyResult>(parsed);
        Assert.Equal("SUCCESS", result.Status);
        Assert.Equal("c1", result.ConversationId);
        Assert.Equal("""{"verdict":"approve"}""", result.StructuredOutput);
    }

    [Fact]
    public void Envelope_with_error_is_parsed()
    {
        var result = AntigravityStreamParser.ParseEnvelope("""{"status":"ERROR","response":"","error":"bad model"}""");
        Assert.NotNull(result);
        Assert.Equal(("ERROR", "", "bad model", (string?)null), (result.Status, result.Response, result.Error, result.StructuredOutput));
        Assert.Empty(result.Denied);
        Assert.Null(AntigravityStreamParser.ParseEnvelope("nope"));
    }

    [Fact]
    public void Tool_error_step_carries_the_error_message()
    {
        // Real line from agy 1.5.12 (accept-edits mode, headless).
        var parsed = AntigravityStreamParser.ParseLine(
            """{"event":"step_update","step_update":{"conversation_id":"e61a","step_index":4,"state":"ERROR","step_type":"tool","tool_name":"run_command","duration_seconds":1.04,"tool_info":{"name":"run_command","parameters":{"CommandLine":"dotnet --version"},"error":{"type":"TOOL_ERROR","message":"permission check failed for unsandboxed \"dotnet --version\": user denied permission"}}}}""");
        Assert.Equal(new AgyToolError("run_command", "permission check failed for unsandboxed \"dotnet --version\": user denied permission"), parsed);

        Assert.Equal(
            new AgyToolError("write_file", "TOOL_ERROR"),
            AntigravityStreamParser.ParseLine("""{"event":"step_update","step_update":{"state":"ERROR","step_type":"tool","tool_name":"write_file","tool_info":{"error":{"type":"TOOL_ERROR"}}}}"""));
        Assert.Equal(
            new AgyToolError("tool", "nástroj selhal"),
            AntigravityStreamParser.ParseLine("""{"event":"step_update","step_update":{"state":"ERROR","step_type":"tool"}}"""));
    }

    [Fact]
    public void Denied_actions_are_read_from_the_result()
    {
        // Real result from agy 1.5.12: SUCCESS, empty response, denied command.
        var result = Assert.IsType<AgyResult>(AntigravityStreamParser.ParseLine(
            """{"event":"result","result":{"conversation_id":"e61a","status":"SUCCESS","response":"","duration_seconds":10.06,"num_turns":1,"denied_actions":[{"action":"command","display_name":"Bash"},{"action":"write_file"}]}}"""));
        Assert.Equal("SUCCESS", result.Status);
        Assert.Equal("", result.Response);
        Assert.Equal(["Bash (command)", "write_file"], result.Denied);

        var clean = Assert.IsType<AgyResult>(AntigravityStreamParser.ParseLine("""{"event":"result","result":{"status":"SUCCESS","response":"ok"}}"""));
        Assert.Empty(clean.Denied);
    }
}

public class ReviewParserTests
{
    [Fact]
    public void Structured_output_wins()
    {
        var review = ReviewParser.Parse(
            """{"verdict":"changes_requested","summary":"Chybí test","issues":[{"severity":"Major","file":"a.cs","description":"x"}]}""",
            "ignored");
        Assert.NotNull(review);
        Assert.Equal(ReviewVerdict.ChangesRequested, review.Verdict);
        Assert.Equal("major", Assert.Single(review.Issues).Severity);
    }

    [Fact]
    public void Falls_back_to_json_embedded_in_text()
    {
        var review = ReviewParser.Parse(null, """Here you go: ```json {"verdict":"approve","summary":"OK","issues":[]} ```""");
        Assert.NotNull(review);
        Assert.Equal(ReviewVerdict.Approve, review.Verdict);
        Assert.Equal("OK", review.Summary);
        Assert.Empty(review.Issues);
    }

    [Fact]
    public void Approve_with_a_blocker_is_downgraded()
    {
        var review = ReviewParser.Parse("""{"verdict":"approve","summary":"s","issues":[{"severity":"blocker","file":"f","description":"d"}]}""", null);
        Assert.Equal(ReviewVerdict.ChangesRequested, review!.Verdict);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "no json here")]
    [InlineData("""{"summary":"no verdict"}""", null)]
    [InlineData("[1,2]", "{ not json }")]
    public void Unparseable_input_returns_null(string? structured, string? text) => Assert.Null(ReviewParser.Parse(structured, text));
}

public class ImageParsingTests
{
    private static readonly string Png = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47]);

    [Fact]
    public void Gemini_inline_data_is_decoded_in_both_casings()
    {
        var camel = GeminiImageGenerator.ParseResponse(
            """{"candidates":[{"content":{"parts":[{"text":"Here"},{"inlineData":{"mimeType":"image/jpeg","data":"PNG"}}]}}]}""".Replace("PNG", Png));
        Assert.Equal("image/jpeg", camel.MimeType);
        Assert.Equal(4, camel.Bytes.Length);

        var snake = GeminiImageGenerator.ParseResponse(
            """{"candidates":[{"content":{"parts":[{"inline_data":{"mime_type":"image/png","data":"PNG"}}]}}]}""".Replace("PNG", Png));
        Assert.Equal("image/png", snake.MimeType);
    }

    [Fact]
    public void Gemini_without_image_reports_text_or_block_reason()
    {
        var noImage = Assert.Throws<ImageGenerationException>(() =>
            GeminiImageGenerator.ParseResponse("""{"candidates":[{"content":{"parts":[{"text":"I cannot"}]}}]}"""));
        Assert.Contains("I cannot", noImage.Message);

        var blocked = Assert.Throws<ImageGenerationException>(() =>
            GeminiImageGenerator.ParseResponse("""{"promptFeedback":{"blockReason":"SAFETY"}}"""));
        Assert.Contains("SAFETY", blocked.Message);
    }

    [Fact]
    public void OpenAi_b64_is_decoded_and_missing_data_throws()
    {
        Assert.Equal(4, OpenAiImageGenerator.ParseResponse($$"""{"data":[{"b64_json":"{{Png}}"}]}""").Bytes.Length);
        Assert.Throws<ImageGenerationException>(() => OpenAiImageGenerator.ParseResponse("""{"data":[]}"""));
    }

    [Fact]
    public void Api_error_message_is_extracted()
    {
        Assert.Equal("quota", GeminiImageGenerator.ApiErrorMessage("""{"error":{"message":"quota"}}"""));
        Assert.Equal("plain", GeminiImageGenerator.ApiErrorMessage("plain"));
    }

    [Fact]
    public void Image_request_file_accepts_array_and_wrapped_forms()
    {
        Assert.Equal(
            [new ImageRequest("a fox", "assets/fox.png")],
            ImageRequestFile.Parse("""[{"prompt":" a fox ","path":"assets/fox.png"},]"""));
        Assert.Single(ImageRequestFile.Parse("""{"images":[{"prompt":"p","path":"x.png"}]}"""));
        Assert.Throws<FormatException>(() => ImageRequestFile.Parse("""[{"prompt":"p"}]"""));
        Assert.Throws<FormatException>(() => ImageRequestFile.Parse("""{"prompt":"p"}"""));
    }
}

public class PathAndLocatorTests
{
    [Theory]
    [InlineData("../outside.png")]
    [InlineData("assets/../../outside.png")]
    [InlineData("")]
    public void ResolveInside_rejects_escapes(string relative) =>
        Assert.Throws<ArgumentException>(() => RepoPaths.ResolveInside(Path.GetTempPath(), relative));

    [Fact]
    public void ResolveInside_rejects_absolute_and_accepts_nested()
    {
        var root = Path.Combine(Path.GetTempPath(), "repo");
        Assert.Throws<ArgumentException>(() => RepoPaths.ResolveInside(root, Path.Combine(Path.GetTempPath(), "x.png")));
        Assert.Equal(Path.Combine(root, "assets", "fox.png"), RepoPaths.ResolveInside(root, "assets/fox.png"));
        Assert.Equal("assets/fox.png", RepoPaths.ToRepoRelative(root, Path.Combine(root, "assets", "fox.png")));
    }

    [Fact]
    public void Npm_shim_target_is_resolved()
    {
        const string shim = """
            @ECHO off
            SETLOCAL
            CALL :find_dp0
            "%dp0%\node_modules\@anthropic-ai\claude-code\bin\claude.exe"   %*
            """;
        var shimPath = Path.Combine(Path.GetTempPath(), "nodejs", "claude.cmd");
        Assert.Equal(
            Path.Combine(Path.GetTempPath(), "nodejs", "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe"),
            ExecutableLocator.ResolveShimTarget(shimPath, shim));
        Assert.Null(ExecutableLocator.ResolveShimTarget(shimPath, "node \"%dp0%\\cli.js\" %*"));
    }

    [Fact]
    public void Javascript_npm_shim_is_not_mistaken_for_node()
    {
        // The real codex.cmd npm wrote on 2026-11-19: it mentions node.exe but runs a .js file.
        const string shim = """
            @ECHO off
            GOTO start
            :find_dp0
            SET dp0=%~dp0
            EXIT /b
            :start
            SETLOCAL
            CALL :find_dp0

            IF EXIST "%dp0%\node.exe" (
              SET "_prog=%dp0%\node.exe"
            ) ELSE (
              SET "_prog=node"
              SET PATHEXT=%PATHEXT:;.JS;=;%
            )

            endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & "%_prog%"  "%dp0%\node_modules\@openai\codex\bin\codex.js" %*
            """;
        Assert.Null(ExecutableLocator.ResolveShimTarget(Path.Combine(Path.GetTempPath(), "nodejs", "codex.cmd"), shim));
    }

    [Fact]
    public void Find_returns_null_for_missing_tool() =>
        Assert.Null(ExecutableLocator.Find("definitely-not-a-real-tool-" + Guid.NewGuid().ToString("N")));
}
