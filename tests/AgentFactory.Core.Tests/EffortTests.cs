using AgentFactory.Core.Antigravity;
using AgentFactory.Core.Claude;
using AgentFactory.Core.Codex;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Grok;
using AgentFactory.Core.Plugins;

namespace AgentFactory.Core.Tests;

/// <summary>Reasoning effort in read-only answers (the consultation's per-member choice, 2026-11-24).</summary>
public class EffortTests
{
    [Fact]
    public void Each_tool_gets_its_own_effort_flag_and_none_without_a_choice()
    {
        Assert.Equal(["--effort", "high"], Tail(ClaudeJsonAgent.BuildArguments("{}", "opus", "high"), 2));
        Assert.Equal(["--effort", "max"], Tail(AntigravityReviewer.BuildArguments("s.json", null, "max"), 2));
        var codex = CodexReviewer.BuildArguments("s.json", "gpt-6-sol", "xhigh");
        Assert.Equal(["-c", "model_reasoning_effort=xhigh", "-"], Tail(codex, 3));
        Assert.Equal(["--reasoning-effort", "low"], Tail(GrokJsonAgent.BuildArguments("{}", null, "low"), 2));

        Assert.DoesNotContain("--effort", ClaudeJsonAgent.BuildArguments("{}", null));
        Assert.DoesNotContain("--effort", AntigravityReviewer.BuildArguments("s.json", null));
        Assert.DoesNotContain("-c", CodexReviewer.BuildArguments("s.json", null));
        Assert.DoesNotContain("--reasoning-effort", GrokJsonAgent.BuildArguments("{}", null));
    }

    [Theory]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("high\"")]
    [InlineData("HIGH")]
    [InlineData("high max")]
    public void An_unsafe_effort_never_reaches_a_command_line(string effort) =>
        Assert.Throws<InvalidOperationException>(() => CodexReviewer.BuildArguments("s.json", null, effort));

    [Fact]
    public void Levels_are_offered_only_for_tools_that_have_them()
    {
        Assert.Contains("xhigh", Effort.Levels(ClaudeCodePlugin.Id));
        Assert.Contains("max", Effort.Levels(CodexPlugin.Id));
        Assert.Equal(["low", "medium", "high"], Effort.Levels(GrokPlugin.Id));
        Assert.Empty(Effort.Levels(GeminiImagesPlugin.Id));
    }

    [Fact]
    public async Task The_consultation_passes_each_members_model_and_effort()
    {
        var requests = new List<JsonRequest>();
        var agent = new RecordingAgent(requests);
        ConsultMember[] members = [new("Claude · opus · high", agent, "opus", "high"), new("Codex", agent, null)];

        await Consultation.AskAsync(members, "C:\\repo", _ => "p", "Q?", (_, _) => { }, default);

        Assert.Contains(requests, r => r is { Model: "opus", Effort: "high" });
        Assert.Contains(requests, r => r is { Model: null, Effort: null });
    }

    private sealed class RecordingAgent(List<JsonRequest> requests) : IJsonAgent
    {
        public string Name => "rec";
        public Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct)
        {
            lock (requests) requests.Add(request);
            return Task.FromResult("""{"answer":"ok"}""");
        }
    }

    private static List<string> Tail(List<string> args, int n) => args.GetRange(args.Count - n, n);
}
