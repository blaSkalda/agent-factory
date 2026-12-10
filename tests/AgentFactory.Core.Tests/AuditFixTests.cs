using AgentFactory.Core;
using AgentFactory.Core.Antigravity;
using AgentFactory.Core.Codex;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Security;
using AgentFactory.Core.Updates;

namespace AgentFactory.Core.Tests;

/// <summary>Fixes from the CLI-usage security check (flow 2026-11-20): OPR-02 and OPR-03.</summary>
public class AuditFixTests
{
    private sealed class RecordingRunner(string stdout = "") : IProcessRunner
    {
        public List<ProcessSpec> Specs { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessSpec spec, Action<string>? onStdOutLine, Action<string>? onStdErrLine, CancellationToken ct)
        {
            Specs.Add(spec);
            return Task.FromResult(new ProcessResult(0, stdout, ""));
        }
    }

    private sealed class ThrowingJsonAgent(Exception error) : IJsonAgent
    {
        public int Calls { get; private set; }
        public string Name => "json";

        public Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct)
        {
            Calls++;
            throw error;
        }
    }

    private sealed class ThrowingReviewer(Exception error) : IReviewer
    {
        public int Calls { get; private set; }
        public string Name => "review";

        public Task<ReviewResult> ReviewAsync(ReviewRequest request, Action<AgentEvent> log, CancellationToken ct)
        {
            Calls++;
            throw error;
        }
    }

    [Fact]
    public async Task Model_text_saying_please_update_never_starts_an_update()
    {
        var updates = 0;
        UpdateTool update = (_, _) => { updates++; return Task.FromResult(true); };
        var text = new ModelOutputException("Reviewer nevrátil platný JSON verdikt. Odpověď: please update to the latest version");

        var reviewer = new ThrowingReviewer(text);
        await Assert.ThrowsAsync<ModelOutputException>(() => UpdateRetry.Wrap(reviewer, update)
            .ReviewAsync(new ReviewRequest("wd", "t", "diff", 1, null), _ => { }, default));
        var json = new ThrowingJsonAgent(text);
        await Assert.ThrowsAsync<ModelOutputException>(() => UpdateRetry.Wrap(json, update)
            .AskAsync(new JsonRequest("wd", "p", "{}", null), _ => { }, default));

        Assert.Equal(0, updates);
        Assert.Equal(1, reviewer.Calls);
        Assert.Equal(1, json.Calls);
    }

    [Fact]
    public async Task A_real_outdated_error_from_the_cli_still_updates()
    {
        var updates = 0;
        var json = new ThrowingJsonAgent(new InvalidOperationException("version 2.1.280 or newer is required. Run 'claude update'"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => UpdateRetry.Wrap(json, (_, _) => { updates++; return Task.FromResult(true); })
            .AskAsync(new JsonRequest("wd", "p", "{}", null), _ => { }, default));
        Assert.Equal(1, updates);
        Assert.Equal(2, json.Calls);
    }

    [Fact]
    public async Task Retry_update_is_refused_when_automatic_updates_are_off()
    {
        var plugin = new UpdatablePlugin("claude-code", () => new ToolUpdateResult(true, "1", "2", "1 → 2"));
        var updater = new ToolUpdater([plugin]) { AutoUpdateAllowed = () => false };
        var lines = new List<string>();

        Assert.False(await updater.UpdateForRetryAsync("claude-code", lines.Add, default));

        Assert.Equal(0, plugin.Updates);
        Assert.Contains(lines, l => l.Contains("vypnuté"));
    }

    [Fact]
    public void Codex_api_key_is_stripped_for_non_claude_tools()
    {
        var env = AgentEnvironment.ForOtherTool();
        Assert.True(env.ContainsKey("CODEX_API_KEY"));
        Assert.Null(env["CODEX_API_KEY"]);
    }

    [Fact]
    public async Task Probe_and_model_lists_of_agy_and_codex_run_with_the_cleaned_environment()
    {
        var agy = new RecordingRunner("model-a\tModel A\n");
        await AgyCli.ProbeAsync(agy, "agy", default);
        await AgyCli.ListModelsAsync(agy, "agy", default);

        var codex = new RecordingRunner("{\"models\":[]}");
        await CodexCli.ListModelsAsync(codex, "codex", default);
        await CodexCli.ProbeAsync(codex, "codex", default);

        foreach (var spec in agy.Specs.Concat(codex.Specs))
        {
            Assert.NotNull(spec.Environment);
            Assert.True(spec.Environment!.ContainsKey("OPENAI_API_KEY"), string.Join(' ', spec.Arguments));
            Assert.True(spec.Environment.ContainsKey("GEMINI_API_KEY"), string.Join(' ', spec.Arguments));
        }
        Assert.Equal(4, agy.Specs.Count + codex.Specs.Count);
    }
}
