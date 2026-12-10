using AgentFactory.Core;
using AgentFactory.Core.Antigravity;
using AgentFactory.Core.Claude;
using AgentFactory.Core.Codex;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Tests;

/// <summary>What each tool reports spending, parsed from lines measured on 2026-11-20, and how it adds up per node.</summary>
public class UsageTests
{
    [Fact]
    public void Claude_reports_tokens_price_and_the_plans_windows()
    {
        var result = ClaudeStreamParser.ParseLine("""
            {"type":"result","subtype":"success","is_error":false,"result":"ok","session_id":"s","total_cost_usd":0.00843501,"usage":{"input_tokens":2,"cache_creation_input_tokens":40913,"cache_read_input_tokens":17421,"output_tokens":156,"output_tokens_details":{"thinking_tokens":152}}}
            """).OfType<ClaudeResult>().Single();
        Assert.Equal(new TokenUsage { Input = 2, CacheWrite = 40913, CacheRead = 17421, Output = 156, CostUsd = 0.00843501m }, result.Usage);

        var limit = ClaudeStreamParser.ParseLine("""
            {"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1795222800,"rateLimitType":"five_hour","unifiedWindows":{"five_hour":{"utilization":0.22,"resetsAt":1795222800,"status":"allowed"},"seven_day":{"utilization":0.11,"resetsAt":1795327200,"status":"allowed"}}},"session_id":"s"}
            """).OfType<ClaudeRateLimit>().Single();
        Assert.Equal(new PlanLimits(0.22, 0.11, DateTimeOffset.FromUnixTimeSeconds(1795222800), DateTimeOffset.FromUnixTimeSeconds(1795327200)), limit.Limits);
        Assert.Empty(ClaudeStreamParser.ParseLine("""{"type":"rate_limit_event","rate_limit_info":{"status":"allowed"}}"""));
    }

    [Fact]
    public void Codex_and_Antigravity_report_tokens_only()
    {
        var codex = Assert.IsType<CodexTurnCompleted>(CodexStreamParser.ParseLine("""
            {"type":"turn.completed","usage":{"input_tokens":21691,"cached_input_tokens":15232,"cache_write_input_tokens":0,"output_tokens":5,"reasoning_output_tokens":0}}
            """));
        Assert.Equal(new TokenUsage { Input = 6459, CacheRead = 15232, Output = 5 }, codex.Usage);
        Assert.Null(codex.Usage!.CostUsd);

        var agy = Assert.IsType<AgyResult>(AntigravityStreamParser.ParseLine("""
            {"event":"result","result":{"conversation_id":"c","status":"SUCCESS","response":"ok\n","num_turns":1,"usage":{"input_tokens":15322,"output_tokens":60,"thinking_tokens":58,"cache_read_tokens":0,"total_tokens":15382}}}
            """));
        Assert.Equal(new TokenUsage { Input = 15322, Output = 60 }, agy.Usage);
        Assert.Equal(15382, agy.Usage!.Total);
    }

    [Fact]
    public void Sums_keep_the_first_and_last_window_and_describe_only_what_was_reported()
    {
        var first = new TokenUsage { LimitsFirst = new(0.20, 0.10), LimitsLast = new(0.20, 0.10) };
        var spent = new TokenUsage { Input = 1000, CacheRead = 1_200_000, Output = 3000, CostUsd = 0.84m };
        var last = new TokenUsage { LimitsFirst = new(0.24, 0.11), LimitsLast = new(0.24, 0.11) };

        var sum = first.Add(spent).Add(last);

        Assert.Equal(new PlanLimits(0.20, 0.10), sum.LimitsFirst);
        Assert.Equal(new PlanLimits(0.24, 0.11), sum.LimitsLast);
        Assert.Equal("1,2 M tokenů (nové 1,0 k, z cache 1,2 M, výstup 3,0 k) · ekvivalent $0.84 · 5h limit 24 % (+4 %), týden 11 %", sum.Describe());
        // Codex: tokens only, no price and no plan percentage are made up.
        Assert.Equal("22 k tokenů (nové 6,5 k, z cache 15 k, výstup 5)", new TokenUsage { Input = 6459, CacheRead = 15232, Output = 5 }.Describe());
        Assert.Equal("", new TokenUsage().Describe());
    }

    [Fact]
    public async Task The_runner_sums_usage_per_node_logs_it_once_and_records_it()
    {
        using var dir = new TempDir();
        var claude = new FakeCodeAgent { SpendPerTurn = new TokenUsage { Input = 10, Output = 5, CostUsd = 0.25m } };
        var codex = new FakeCodeAgent { SpendPerTurn = new TokenUsage { Input = 100, Output = 50 } };
        var tools = new FakeTools();
        tools.Implementers["claude"] = claude;
        tools.Implementers["codex"] = codex;
        var git = new FakeGit();
        git.Diffs.Enqueue("d");
        // Two nodes run at the same time and log from their own threads: a plain List loses entries.
        var log = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>();
        var plan = new FlowPlan("", [
            new FlowStep { Id = "a", Kind = StepKind.Implement, PluginId = "claude", Title = "A" },
            new FlowStep { Id = "b", Kind = StepKind.Implement, PluginId = "codex", Title = "B" }]);
        RunProgress? lastProgress = null;

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = plan, Progress = p => lastProgress = p }, log.Enqueue, null, default);

        Assert.Equal(new TokenUsage { Input = 10, Output = 5, CostUsd = 0.25m }, result.NodeUsage["a"]);
        Assert.Equal(150, result.NodeUsage["b"].Total);
        Assert.Equal(0.25m, result.CostUsd); // the reported price, not the fake's own result cost twice
        Assert.Contains(log, e => e.StepId == "a" && e.Text.StartsWith("Spotřeba uzlu: 15 tokenů", StringComparison.Ordinal));
        Assert.Equal(150, lastProgress!.NodeUsage["b"].Total);

        var record = RunStore.FromResult(new FactoryTask { Name = "t" }, dir.Path, plan, DateTimeOffset.Now, result, "",
            new Dictionary<string, StepState>());
        Assert.Equal(15, record.Nodes.Single(n => n.StepId == "a").Usage!.Total);
        var checkpoint = RunStore.Checkpoint("20261120-210000-abcdef", new FactoryTask { Name = "t" }, dir.Path, plan, DateTimeOffset.Now,
            lastProgress, new Dictionary<string, StepState>());
        Assert.Equal(150, checkpoint.Nodes.Single(n => n.StepId == "b").Usage!.Total);
        Assert.Equal(0.25m, checkpoint.CostUsd);
    }
}
