using AgentFactory.Core.Flow;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Tests;

/// <summary>"Pokračovat od chyby": a run continues where it stopped, finished nodes are not paid for twice.</summary>
public class ResumeTests
{
    private static FlowStep Analysis(string id, string plugin, params string[] after) =>
        new() { Id = id, Kind = StepKind.Analysis, PluginId = plugin, Title = "Analýza " + id, Instruction = "Plán " + id, DependsOn = after };

    /// <summary>The owner's run of 2026-11-20: three proposals, three evaluations, a final evaluation that hit the usage limit.</summary>
    private static FlowPlan EraFlow() => new("Návrh éry.",
    [
        Analysis("s1", "claude"), Analysis("s2", "agy"), Analysis("s3", "codex"),
        Analysis("s4", "claude", "s1", "s2", "s3"), Analysis("s5", "agy", "s1", "s2", "s3"), Analysis("s6", "codex", "s1", "s2", "s3"),
        Analysis("s7", "claude", "s1", "s2", "s3", "s4", "s5", "s6"),
    ]);

    private static RunRecord Record(FlowPlan plan, IReadOnlyDictionary<string, StepState> states, RunStatus status = RunStatus.Failed,
        IReadOnlyDictionary<string, string>? sessions = null) => new()
        {
            Id = "20261120-143850-738e47",
            RepoPath = @"C:\repo",
            Status = status,
            Error = "You've hit your 5-hour limit",
            FlowSummary = plan.Summary,
            Flow = plan.Steps.ToList(),
            Nodes = plan.Steps.Select(s => new NodeSessionRecord(s.Id, s.Title, s.Kind, s.PluginId, null, null,
                sessions?.GetValueOrDefault(s.Id), states.GetValueOrDefault(s.Id, StepState.Pending))).ToList(),
            BaselineTreeIsh = "def4567",
        };

    private static List<HandoffFile> Handoffs(params string[] ids) =>
        [new("flow.md", "# Flow (staré)"), .. ids.Select(id => new HandoffFile(id + ".md", $"# Report {id}\nobsah {id}"))];

    private static Dictionary<string, StepState> States(StepState rest, params (string Id, StepState State)[] states)
    {
        var all = Enumerable.Range(1, 7).ToDictionary(i => $"s{i}", _ => rest);
        foreach (var (id, state) in states) all[id] = state;
        return all;
    }

    [Fact]
    public async Task Only_the_failed_final_evaluation_runs_again_and_reads_the_restored_reports()
    {
        using var dir = new TempDir();
        var plan = EraFlow();
        var run = Record(plan, States(StepState.Done, ("s7", StepState.Failed)));
        var resume = RunResume.Build(run, plan, Handoffs("s1", "s2", "s3", "s4", "s5", "s6", "s7"));
        Assert.Equal(["s1", "s2", "s3", "s4", "s5", "s6"], resume.Done.Order());
        Assert.False(resume.Handoffs.ContainsKey("s7")); // a failed node's leftovers never come back
        Assert.False(resume.Handoffs.ContainsKey("flow"));

        var tools = new FakeTools();
        var claude = new ReportingAnalyst("claude", "## Závěr\nVyhrál s3.");
        var other = new ReportingAnalyst("other", "nemělo běžet");
        tools.Analysts["claude"] = claude;
        tools.Analysts["agy"] = other;
        tools.Analysts["codex"] = other;
        var states = new List<(string, StepState)>();

        var result = await new FlowRunner(new FlowDependencies(tools, _ => new FakeGit())).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "Navrhni éru", Plan = plan, Resume = resume },
            _ => { }, (id, state) => { lock (states) states.Add((id, state)); }, default);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Empty(other.Requests);
        var asked = Assert.Single(claude.Requests); // s7 only, not s1 or s4
        Assert.Contains("obsah s1", asked.Prompt);
        Assert.Contains("obsah s6", asked.Prompt);
        Assert.Equal("# Report s4\nobsah s4\n", await File.ReadAllTextAsync(FlowContext.FileIn(dir.Path, "s4")));
        Assert.Contains("Vyhrál s3", await File.ReadAllTextAsync(FlowContext.FileIn(dir.Path, "s7")));
        Assert.DoesNotContain("staré", await File.ReadAllTextAsync(FlowContext.FlowFileIn(dir.Path))); // flow.md is written fresh
        Assert.Contains(("s1", StepState.Done), states);
        Assert.Equal("def4567", result.Baseline!.TreeIsh); // diffs keep covering the first run
    }

    [Fact]
    public void A_changed_plan_a_skipped_node_an_approval_and_a_missing_report_all_run_again_with_everything_after_them()
    {
        var plan = EraFlow();
        var run = Record(plan, States(StepState.Done, ("s3", StepState.Skipped), ("s7", StepState.Failed)));
        // s3 was Skipped (the runner marks nodes a failure kept from starting that way): s3 and all evaluations rerun.
        Assert.Equal(["s1", "s2"], RunResume.Build(run, plan, Handoffs("s1", "s2", "s3")).Done.Order());

        var all = Record(plan, States(StepState.Done, ("s7", StepState.Failed)));
        var edited = plan with { Steps = plan.Steps.Select(s => s.Id == "s2" ? s with { Instruction = "Jiný plán", PluginId = "claude" } : s).ToList() };
        Assert.Equal(["s1", "s3"], RunResume.Build(all, edited, Handoffs("s1", "s2", "s3", "s4", "s5", "s6")).Done.Order());

        // Another tool or model for a finished node does not matter; it already ran.
        var retooled = plan with { Steps = plan.Steps.Select(s => s.Id == "s1" ? s with { PluginId = "agy", Model = "x" } : s).ToList() };
        Assert.Contains("s1", RunResume.Build(all, retooled, Handoffs("s1", "s2", "s3", "s4", "s5", "s6")).Done);

        // An analysis whose report is gone is not done: its report is its whole result.
        Assert.DoesNotContain("s2", RunResume.Build(all, plan, Handoffs("s1", "s3", "s4", "s5", "s6")).Done);

        var gated = new FlowPlan("", [Analysis("a", "claude"), new FlowStep { Id = "g", Kind = StepKind.Approval, Title = "OK?", DependsOn = ["a"] },
            new FlowStep { Id = "f", Kind = StepKind.Implement, PluginId = "claude", Title = "Opravy", DependsOn = ["g"] }]);
        var gatedRun = Record(gated, new Dictionary<string, StepState> { ["a"] = StepState.Done, ["g"] = StepState.Done, ["f"] = StepState.Failed });
        // The record cannot tell an approval from a decline, so the user is asked again.
        Assert.Equal(["a"], RunResume.Build(gatedRun, gated, Handoffs("a", "g")).Done.Order());
        Assert.Equal("You've hit your 5-hour limit", RunResume.Build(gatedRun, gated, Handoffs("a")).Interrupted["f"]);
    }

    [Fact]
    public void An_approved_gate_at_the_start_is_skipped_with_its_answers_and_the_work_after_it_continues()
    {
        // The bubududu-game run of 18:06: s0 collected the owner's answers, s5 finished, s1 hit the usage limit.
        var plan = new FlowPlan("", [
            new FlowStep { Id = "s0", Kind = StepKind.Approval, Title = "Odpovědi majitele" },
            new FlowStep { Id = "s1", Kind = StepKind.Implement, PluginId = "claude", Title = "Engine", DependsOn = ["s0"] },
            new FlowStep { Id = "s5", Kind = StepKind.Implement, PluginId = "codex", Title = "Zadání obrázků", DependsOn = ["s0"] }]);
        var run = Record(plan, new Dictionary<string, StepState> { ["s0"] = StepState.Done, ["s1"] = StepState.Failed, ["s5"] = StepState.Done });
        var approved = FlowContext.ApprovalMarkdown(plan.Steps[0], new GateDecision(true, "2. Praha 30. léta"), 1);
        List<HandoffFile> files = [new("s0.md", approved), new("s5.md", "# s5\nhotovo")];

        var resume = RunResume.Build(run, plan, files);

        Assert.Equal(["s0", "s5"], resume.Done.Order());
        Assert.Contains("Praha 30. léta", resume.Handoffs["s0"]); // the answers reach s1 again
        Assert.True(resume.Interrupted.ContainsKey("s1"));

        // Declined, or sent back in the last round: asked again, and nothing after it is skipped.
        var declined = FlowContext.ApprovalMarkdown(plan.Steps[0], new GateDecision(false, "ne"), 1);
        Assert.Empty(RunResume.Build(run, plan, [new("s0.md", declined), new("s5.md", "# s5")]).Done);
        Assert.Empty(RunResume.Build(run, plan, [new("s5.md", "# s5")]).Done); // no saved handoff: asked again
        Assert.False(FlowContext.WasApproved("Kolo 1: **schváleno**\nKolo 2: **vráceno k opravě**"));
        Assert.True(FlowContext.WasApproved("Kolo 1: **vráceno k opravě**\n\nKolo 2: **schváleno**\n\nPoznámka: x"));
    }

    [Fact]
    public void A_finished_run_continues_from_its_state_and_a_node_picked_to_rerun_runs_again_with_what_follows()
    {
        var plan = new FlowPlan("", [
            new FlowStep { Id = "a", Kind = StepKind.Implement, PluginId = "claude", Title = "A" },
            new FlowStep { Id = "b", Kind = StepKind.Implement, PluginId = "claude", Title = "B", DependsOn = ["a"] },
            new FlowStep { Id = "c", Kind = StepKind.Implement, PluginId = "codex", Title = "C" }]);
        var done = Record(plan, plan.Steps.ToDictionary(s => s.Id, _ => StepState.Done), RunStatus.Completed);

        Assert.True(RunResume.CanContinue(done));
        Assert.False(RunResume.CanResume(done)); // Továrna does not offer a finished run by itself
        Assert.Equal(["a", "b", "c"], RunResume.Build(done, plan, Handoffs()).Done.Order());

        var rerun = RunResume.Build(done, plan, Handoffs(), new HashSet<string> { "a" });
        Assert.Equal(["c"], rerun.Done.Order()); // b builds on a, so it runs again too
        Assert.Empty(rerun.Interrupted); // a finished: it starts cold, not as interrupted work
    }

    [Fact]
    public void A_newer_run_that_did_no_work_does_not_hide_the_failed_one()
    {
        var plan = new FlowPlan("", [
            new FlowStep { Id = "s0", Kind = StepKind.Approval, Title = "Odpovědi" },
            new FlowStep { Id = "s1", Kind = StepKind.Implement, PluginId = "claude", Title = "Engine", DependsOn = ["s0"] },
            new FlowStep { Id = "s5", Kind = StepKind.Implement, PluginId = "codex", Title = "Zadání", DependsOn = ["s0"] }]);
        var failed = Record(plan, new Dictionary<string, StepState> { ["s0"] = StepState.Done, ["s1"] = StepState.Failed, ["s5"] = StepState.Done })
            with { StartedAt = new DateTimeOffset(2026, 11, 20, 18, 6, 0, TimeSpan.FromHours(1)) };
        var declinedGate = Record(plan, new Dictionary<string, StepState> { ["s0"] = StepState.Done, ["s1"] = StepState.Skipped, ["s5"] = StepState.Skipped })
            with { Status = RunStatus.NoChanges, StartedAt = new DateTimeOffset(2026, 11, 20, 21, 6, 0, TimeSpan.FromHours(1)) };

        Assert.Same(failed, RunResume.Offer([declinedGate, failed], failed.RepoPath));

        var didWork = declinedGate with { Status = RunStatus.Completed, Nodes = [.. declinedGate.Nodes.Select(n => n with { FinalState = StepState.Done })] };
        Assert.Null(RunResume.Offer([didWork, failed], failed.RepoPath)); // a newer run that did work replaced it
    }

    [Fact]
    public void Only_a_run_that_stopped_early_with_something_finished_offers_to_continue()
    {
        var plan = EraFlow();
        Assert.True(RunResume.CanResume(Record(plan, States(StepState.Done, ("s7", StepState.Failed)))));
        Assert.True(RunResume.CanResume(Record(plan, States(StepState.Done, ("s7", StepState.Failed)), RunStatus.Canceled)));
        Assert.False(RunResume.CanResume(Record(plan, States(StepState.Done), RunStatus.Completed)));
        Assert.False(RunResume.CanResume(Record(plan, States(StepState.Failed))));
    }

    [Fact]
    public async Task A_run_reports_progress_after_every_node_and_its_checkpoint_can_be_continued()
    {
        using var dir = new TempDir();
        var plan = new FlowPlan("", [
            Analysis("a", "claude"),
            new FlowStep { Id = "impl", Kind = StepKind.Implement, PluginId = "claude", Title = "Kód", Instruction = "Plán impl", DependsOn = ["a"] },
            Analysis("z", "claude", "impl"),
        ]);
        var tools = new FakeTools();
        tools.Analysts["claude"] = new ReportingAnalyst("claude", "## Report");
        var implementer = new FakeCodeAgent();
        implementer.Script.Enqueue(_ => FakeCodeAgent.Ok("sess-1"));
        tools.Implementers["claude"] = implementer;
        var git = new FakeGit();
        git.Diffs.Enqueue("diff");
        var seen = new List<RunProgress>();

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
            new FlowRunOptions
            {
                RepoPath = dir.Path, Task = "t", Plan = plan,
                // A checkpoint that cannot be saved must not fail the run.
                Progress = p => { lock (seen) seen.Add(p); throw new IOException("disk plný"); },
            }, _ => { }, null, default);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(4, seen.Count); // at the start, then after each of the three nodes
        Assert.NotNull(seen[0].Baseline);
        Assert.Empty(seen[0].NodeSessions);
        Assert.Equal("sess-1", seen[2].NodeSessions["impl"]);

        // The app died while "z" ran: the last checkpoint is all Historie has.
        var states = new Dictionary<string, StepState> { ["a"] = StepState.Done, ["impl"] = StepState.Done, ["z"] = StepState.Running };
        var checkpoint = RunStore.Checkpoint("20261120-180000-abc123", new FactoryTask { Id = "t1", Name = "Úloha" }, dir.Path, plan, DateTimeOffset.Now, seen[2], states);
        Assert.Equal(RunStatus.Interrupted, checkpoint.Status);
        Assert.Equal("20261120-180000-abc123", checkpoint.Id);
        Assert.Equal(seen[0].Baseline!.TreeIsh, checkpoint.BaselineTreeIsh);
        Assert.True(RunResume.CanResume(checkpoint));

        var resume = RunResume.Build(checkpoint, plan, Handoffs("a", "impl"));
        Assert.Equal(["a", "impl"], resume.Done.Order());
        Assert.Equal("sess-1", resume.Sessions["impl"]);

        // Cut short inside the implementer instead: it runs again and is told its partial work may be there.
        states["impl"] = StepState.Running;
        states["z"] = StepState.Pending;
        var midway = RunResume.Build(RunStore.Checkpoint("20261120-180000-abc123", new FactoryTask(), dir.Path, plan, DateTimeOffset.Now, seen[1], states), plan, Handoffs("a"));
        Assert.Equal(["a"], midway.Done.Order());
        Assert.True(midway.Interrupted.ContainsKey("impl"));
    }

    [Fact]
    public void Only_the_tasks_newest_run_is_offered_and_only_in_the_same_repository()
    {
        var plan = EraFlow();
        var failed = Record(plan, States(StepState.Done, ("s7", StepState.Failed))) with { StartedAt = new DateTimeOffset(2026, 11, 20, 14, 25, 0, TimeSpan.Zero) };
        Assert.Same(failed, RunResume.Offer([failed], @"C:\repo\"));
        Assert.Same(failed, RunResume.Offer([failed], @"c:\REPO"));
        Assert.Null(RunResume.Offer([failed], @"C:\jiny"));
        Assert.Null(RunResume.Offer([failed], ""));
        Assert.Null(RunResume.Offer([], @"C:\repo"));

        // A later run that finished replaced the context the failed one left; the failed one is not offered any more.
        var later = Record(plan, States(StepState.Done), RunStatus.Completed) with { Id = "20261120-170000-aaaaaa", StartedAt = failed.StartedAt.AddHours(2) };
        Assert.Null(RunResume.Offer([failed, later], @"C:\repo"));
        var interrupted = later with { Status = RunStatus.Interrupted };
        Assert.Same(interrupted, RunResume.Offer([failed, interrupted], @"C:\repo"));
    }

    [Fact]
    public async Task A_review_that_runs_again_sends_fixes_warm_into_the_skipped_implementers_session()
    {
        using var dir = new TempDir();
        var plan = new FlowPlan("", [
            new FlowStep { Id = "impl", Kind = StepKind.Implement, PluginId = "claude", Title = "Kód" },
            new FlowStep { Id = "rev", Kind = StepKind.Review, PluginId = "agy", Title = "Review", DependsOn = ["impl"], LoopTo = "impl" },
        ]);
        var run = Record(plan, new Dictionary<string, StepState> { ["impl"] = StepState.Done, ["rev"] = StepState.Failed },
            sessions: new Dictionary<string, string> { ["impl"] = "sess-old" });
        var resume = RunResume.Build(run, plan, Handoffs("impl"));

        var tools = new FakeTools();
        var implementer = new FakeCodeAgent();
        implementer.Script.Enqueue(_ => FakeCodeAgent.Ok("sess-old"));
        tools.Implementers["claude"] = implementer;
        tools.Reviewers["agy"] = new FakeReviewer(FakeReviewer.Changes(), FakeReviewer.Approve());
        var git = new FakeGit();
        git.Diffs.Enqueue("diff prvního běhu");

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git, new FakeGate(new GateDecision(false)))).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = plan, Resume = resume }, _ => { }, null, default);

        Assert.Equal(RunStatus.Approved, result.Status);
        var fix = Assert.Single(implementer.Requests); // no fresh implementation, only the fix
        Assert.Equal("sess-old", fix.ResumeSessionId);
        Assert.Equal("sess-old", result.NodeSessions["impl"]);
    }

    [Fact]
    public async Task An_interrupted_implementer_starts_cold_but_is_told_its_partial_work_may_be_there()
    {
        using var dir = new TempDir();
        var plan = new FlowPlan("", [
            Analysis("a", "claude"),
            new FlowStep { Id = "impl", Kind = StepKind.Implement, PluginId = "claude", Title = "Kód", DependsOn = ["a"] },
        ]);
        var run = Record(plan, new Dictionary<string, StepState> { ["a"] = StepState.Done, ["impl"] = StepState.Failed },
            sessions: new Dictionary<string, string> { ["impl"] = "sess-broken" });
        var resume = RunResume.Build(run, plan, Handoffs("a"));
        Assert.Empty(resume.Sessions); // a failed node's session is not continued: it starts cold

        var tools = new FakeTools();
        var implementer = new FakeCodeAgent();
        tools.Implementers["claude"] = implementer;
        var git = new FakeGit();
        git.Diffs.Enqueue("diff");

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = plan, Resume = resume }, _ => { }, null, default);

        Assert.Equal(RunStatus.Completed, result.Status);
        var request = Assert.Single(implementer.Requests);
        Assert.Null(request.ResumeSessionId);
        Assert.Contains("earlier attempt of this node was interrupted", request.Prompt);
        Assert.Contains("5-hour limit", request.Prompt);
        Assert.Contains("obsah a", request.Prompt);
    }
}
