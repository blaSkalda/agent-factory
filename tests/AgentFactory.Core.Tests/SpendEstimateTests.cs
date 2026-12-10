using AgentFactory.Core.Flow;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Tests;

/// <summary>Spending estimate per node and for the whole flow, from earlier runs (2026-11-25).</summary>
public class SpendEstimateTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = Now.AddHours(3);

    private static TokenUsage Spent(long tokens, double? from = null, double? to = null, decimal? cost = null) => new()
    {
        CacheRead = tokens,
        CostUsd = cost,
        LimitsFirst = from is null ? null : new PlanLimits(from, 0.1, Reset),
        LimitsLast = to is null ? null : new PlanLimits(to, 0.1, Reset),
    };

    private static SpendSample Sample(string plugin, StepKind kind, string? model, TokenUsage usage) => new(plugin, kind, model, usage);

    private static FlowStep Step(string id, string plugin, StepKind kind = StepKind.Implement, string? model = null) =>
        new() { Id = id, Kind = kind, PluginId = plugin, Model = model, Title = id };

    [Fact]
    public void The_window_delta_needs_both_ends_in_the_same_window()
    {
        Assert.Equal(0.08, Spent(1, 0.5, 0.58).FiveHourDelta!.Value, 6);
        Assert.Null(Spent(1, null, 0.58).FiveHourDelta);
        var acrossReset = Spent(1) with { LimitsFirst = new PlanLimits(0.9, null, Now), LimitsLast = new PlanLimits(0.1, null, Reset) };
        Assert.Null(acrossReset.FiveHourDelta);
    }

    [Fact]
    public void The_window_around_a_node_replaces_a_codex_report_taken_only_after_the_turn()
    {
        // Codex: one report after the turn, first == last, so the node seemed to move nothing.
        var codex = Spent(1000, 0.40, 0.40);
        var measured = codex.WithWindow(before: new PlanLimits(0.31, 0.1, Reset), after: new PlanLimits(0.40, 0.1, Reset));
        Assert.Equal(0.09, measured.FiveHourDelta!.Value, 6);

        // agy reports no window at all; the monitor's /usage before and after gives it one.
        var agy = Spent(1000).WithWindow(new PlanLimits(0.2, null, Reset), new PlanLimits(0.25, null, Reset));
        Assert.Equal(0.05, agy.FiveHourDelta!.Value, 6);

        // A stale "before" from an older window is not used.
        var stale = codex.WithWindow(new PlanLimits(0.9, 0.1, Now.AddHours(-2)), new PlanLimits(0.40, 0.1, Reset));
        Assert.Equal(0, stale.FiveHourDelta!.Value, 6);
    }

    [Fact]
    public async Task The_runner_records_the_window_a_node_moved()
    {
        using var dir = new TempDir();
        var monitor = new PlanLimitMonitor();
        monitor.Report("codex", new PlanLimits(0.30, 0.1, Reset));
        var agent = new FakeCodeAgent { SpendPerTurn = new TokenUsage { Output = 10 } };
        agent.Script.Enqueue(_ =>
        {
            monitor.Report("codex", new PlanLimits(0.42, 0.1, Reset)); // what the session file said after the turn
            return FakeCodeAgent.Ok();
        });
        var tools = new FakeTools();
        tools.Implementers["codex"] = agent;
        var git = new FakeGit();
        git.Diffs.Enqueue("d");
        var plan = new FlowPlan("", [Step("impl", "codex")]);

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = plan, LimitPause = new LimitPause(monitor, () => null) }, _ => { }, null, default);

        Assert.Equal(0.12, result.NodeUsage["impl"].FiveHourDelta!.Value, 6);
    }

    [Fact]
    public void A_node_is_estimated_from_the_most_specific_level_with_enough_history()
    {
        List<SpendSample> samples =
        [
            Sample("claude-code", StepKind.Implement, "opus", Spent(1_000_000, 0.1, 0.2, 4m)),
            Sample("claude-code", StepKind.Implement, "opus", Spent(2_000_000, 0.1, 0.15, 6m)),
            Sample("claude-code", StepKind.Implement, "opus", Spent(3_000_000, 0.2, 0.25, 8m)),
            Sample("claude-code", StepKind.Implement, "sonnet", Spent(500_000, 0.1, 0.11)),
            Sample("claude-code", StepKind.Review, null, Spent(200_000)),
            Sample("codex", StepKind.Implement, null, Spent(900_000)),
        ];
        string Name(string id) => id == "codex" ? "Codex" : "Claude Code";

        var opus = SpendEstimates.For(Step("a", "claude-code", model: "opus"), samples, Name)!;
        Assert.Equal(3, opus.Count);
        Assert.Contains("opus", opus.Basis);
        Assert.Equal(0.05, opus.Window!.Median, 6);
        Assert.Equal(2_000_000, opus.Tokens!.Median);
        Assert.Equal(6, opus.CostUsd!.Median, 6);
        Assert.Contains("~5 % 5h okna", opus.Describe());

        // Only one sonnet node: the estimate falls back to every Claude implement node.
        var sonnet = SpendEstimates.For(Step("b", "claude-code", model: "sonnet"), samples, Name)!;
        Assert.Equal(4, sonnet.Count);
        Assert.DoesNotContain("sonnet", sonnet.Basis);

        // Codex never had its window measured: tokens only.
        var codex = SpendEstimates.For(Step("c", "codex"), samples, Name)!;
        Assert.Null(codex.Window);
        Assert.Equal("≈900 k", codex.CardText);

        Assert.Null(SpendEstimates.For(Step("d", "grok"), samples, Name));
        Assert.Null(SpendEstimates.For(new FlowStep { Id = "e", Kind = StepKind.Approval, Title = "ok" }, samples, Name));
    }

    [Fact]
    public void Only_finished_nodes_that_spent_something_are_history()
    {
        var run = new RunRecord
        {
            Nodes =
            [
                new NodeSessionRecord("a", "A", StepKind.Implement, "claude-code", null, null, "s", StepState.Done) { Usage = Spent(10) },
                new NodeSessionRecord("b", "B", StepKind.Implement, "claude-code", null, null, "s", StepState.Failed) { Usage = Spent(10) },
                new NodeSessionRecord("c", "C", StepKind.Implement, "claude-code", null, null, "s", StepState.Done),
            ],
        };
        Assert.Single(SpendEstimates.FromRuns([run]));
    }

    [Fact]
    public void The_flow_forecast_adds_moves_per_window_and_finds_the_node_that_reaches_the_threshold()
    {
        var est = new NodeEstimate("x", 5, new Spread(1000, 500, 2000), new Spread(0.1, 0.05, 0.2), 5, new Spread(4, 2, 8));
        var agy = new NodeEstimate("x", 3, new Spread(1000, 500, 2000), null, 0, null);
        (FlowStep, NodeEstimate?)[] nodes =
        [
            (Step("s1", "claude-code"), est),
            (Step("s2", "claude-code"), est),
            (Step("s3", "claude-code"), est),
            (Step("s4", "antigravity"), agy),
            (Step("s5", "grok"), null),
            (new FlowStep { Id = "ok", Kind = StepKind.Approval, Title = "ok" }, null),
        ];
        var current = new Dictionary<string, PlanLimits> { ["claude-code"] = new(0.65, 0.2, Reset) };

        var forecast = SpendEstimates.Forecast(nodes, current.GetValueOrDefault, k => k, 0.9, Now);

        var claude = Assert.Single(forecast.Windows);
        Assert.Equal(0.3, claude.Added.Median, 6);
        Assert.Equal(3, claude.Nodes);
        Assert.Equal("s3", claude.WaitsAt); // 65 + 10 + 10 = 85 < 90, + 10 = 95
        Assert.True(forecast.Waits);
        Assert.Equal(12, forecast.CostUsd!.Value, 6);
        Assert.Equal(1, forecast.WithoutWindow);
        Assert.Equal(1, forecast.WithoutData);
        Assert.Contains("teď 65 %", forecast.Describe());
        Assert.Contains("počká na reset", forecast.Describe());

        // After the reset the window starts from zero: nothing waits.
        var later = SpendEstimates.Forecast(nodes, current.GetValueOrDefault, k => k, 0.9, Reset.AddMinutes(1));
        Assert.False(later.Waits);
    }
}
