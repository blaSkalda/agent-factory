using AgentFactory.Core.Flow;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Tests;

/// <summary>An interrupted run saved without a diff gets it from its baseline once (owner, 2026-11-24).</summary>
public class RunDiffTests
{
    private static RunRecord Interrupted(string repo, string? baseline = "0123456789abcdef0123456789abcdef01234567") =>
        RunStore.Checkpoint("run-1", new FactoryTask { Name = "Menu" }, repo,
            new FlowPlan("", [new FlowStep { Id = "s1", Kind = StepKind.Implement, PluginId = "claude", Title = "s1" }]),
            DateTimeOffset.Now, baseline is null ? null : new RunProgress(new Git.GitBaseline(baseline, new HashSet<string>()), new Dictionary<string, string>()),
            new Dictionary<string, StepState> { ["s1"] = StepState.Done });

    [Fact]
    public async Task An_interrupted_run_without_a_diff_takes_it_from_its_baseline_and_keeps_it()
    {
        using var dir = new TempDir();
        var store = new RunStore(Path.Combine(dir.Path, "runs"));
        var run = Interrupted(dir.Path);
        store.Save(run, "log", "", null);
        var calls = 0;

        var diff = await RunDiffs.ReadOrRecoverAsync(store, run, _ => { calls++; return Task.FromResult("diff --git a/x.png b/x.png"); });

        Assert.Equal("diff --git a/x.png b/x.png", diff);
        Assert.Equal(diff, store.ReadDiff(run.Id));
        Assert.Equal(diff, await RunDiffs.ReadOrRecoverAsync(store, run, _ => { calls++; return Task.FromResult("later"); }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_finished_run_a_run_without_baseline_or_a_failing_git_keeps_what_is_stored()
    {
        using var dir = new TempDir();
        var store = new RunStore(Path.Combine(dir.Path, "runs"));
        var finished = Interrupted(dir.Path) with { Status = RunStatus.Completed };
        store.Save(finished, "log", "", null);
        Assert.Equal("", await RunDiffs.ReadOrRecoverAsync(store, finished, _ => Task.FromResult("x")));

        var noBaseline = Interrupted(dir.Path, null);
        Assert.False(RunDiffs.NeedsRecovery(noBaseline, ""));
        Assert.False(RunDiffs.NeedsRecovery(Interrupted(Path.Combine(dir.Path, "gone")), ""));
        Assert.False(RunDiffs.NeedsRecovery(Interrupted(dir.Path), "already"));

        var failing = Interrupted(dir.Path);
        Assert.Equal("", await RunDiffs.ReadOrRecoverAsync(store, failing, _ => throw new InvalidOperationException("git diff selhal")));
    }
}
