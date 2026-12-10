using AgentFactory.Core.Flow;
using AgentFactory.Core.Plugins;

namespace AgentFactory.Core.Tests;

/// <summary>Step-by-step runs: ideal path, no retry, fog of war, re-planning after every layer (owner, 2026-12-10).</summary>
public class StepwiseTests
{
    private static FlowStep Impl(string id, string instruction = "", bool sketch = false, params string[] after) =>
        new() { Id = id, Kind = StepKind.Implement, PluginId = "claude", Title = id, Instruction = instruction, Sketch = sketch, DependsOn = after };

    private static (FlowRunner Runner, FakeCodeAgent Claude, FakeReviewer Reviewer) Build(FakeReviewer? reviewer = null, IFlowGate? gate = null, string diff = "diff")
    {
        var claude = new FakeCodeAgent();
        var tools = new FakeTools();
        tools.Implementers["claude"] = claude;
        tools.Reviewers["agy"] = reviewer ?? new FakeReviewer();
        var git = new FakeGit();
        git.Diffs.Enqueue(diff);
        return (new FlowRunner(new FlowDependencies(tools, _ => git, gate)), claude, (FakeReviewer)tools.Reviewers["agy"]);
    }

    [Fact]
    public async Task Each_layer_is_checked_before_the_next_starts_and_the_check_reveals_the_sketched_node()
    {
        using var dir = new TempDir();
        var (runner, claude, _) = Build();
        var layers = new List<StepwiseLayer>();
        var plan = new FlowPlan("", [Impl("s1", "model"), Impl("s2", "jen náčrt", sketch: true, "s1")]);

        var result = await runner.RunAsync(new FlowRunOptions
        {
            RepoPath = dir.Path, Task = "úkol", Plan = plan,
            AfterLayer = (layer, _) =>
            {
                layers.Add(layer);
                // The check re-plans s2 in detail; it also tries to rewrite s1, which already ran.
                return Task.FromResult<FlowPlan?>(layer.Plan with
                {
                    Steps = [Impl("s1", "PŘEPSÁNO"), Impl("s2", "podrobný plán z předávky s1", sketch: false, "s1")],
                });
            },
        }, _ => { }, null, default);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(2, layers.Count); // after s1 and after s2 (the last layer is checked too)
        Assert.Equal(["s1"], layers[0].Finished.Select(s => s.Id));
        Assert.Equal(["s2"], layers[1].Finished.Select(s => s.Id));
        Assert.Equal("model", layers[1].Plan.Steps[0].Instruction); // what ran stays as it ran
        Assert.Contains("podrobný plán z předávky s1", claude.Requests[1].Prompt);
        Assert.Contains("podrobný plán z předávky s1", await File.ReadAllTextAsync(FlowContext.FlowFileIn(dir.Path)));
    }

    [Fact]
    public async Task A_review_that_wants_changes_is_not_retried_and_reaches_the_check_as_a_problem()
    {
        using var dir = new TempDir();
        var gate = new FakeGate(); // asking it would throw: nothing may be asked
        var (runner, claude, reviewer) = Build(new FakeReviewer(FakeReviewer.Changes()), gate);
        StepwiseLayer? second = null;
        var plan = new FlowPlan("", [
            Impl("s1"),
            new FlowStep { Id = "r1", Kind = StepKind.Review, PluginId = "agy", Title = "Review", LoopTo = "s1", DependsOn = ["s1"] },
        ]);

        var result = await runner.RunAsync(new FlowRunOptions
        {
            RepoPath = dir.Path, Task = "úkol", Plan = plan,
            AfterLayer = (layer, _) =>
            {
                if (layer.Finished.Any(s => s.Id == "r1")) { second = layer; return Task.FromResult<FlowPlan?>(null); } // the user stops
                return Task.FromResult<FlowPlan?>(layer.Plan);
            },
        }, _ => { }, null, default);

        Assert.Single(claude.Requests);      // no fix round
        Assert.Single(reviewer.Requests);
        Assert.Empty(gate.Asked);
        Assert.Contains("požaduje změny", second!.Problems["r1"]);
        Assert.Contains("Review", StepwiseFlow.Describe(second));
        Assert.Equal(RunStatus.Completed, result.Status); // stopped by the user's decision, not a failure
    }

    [Fact]
    public async Task A_check_that_answers_null_stops_the_run_before_the_next_layer()
    {
        using var dir = new TempDir();
        var (runner, claude, _) = Build();
        var states = new List<(string, StepState)>();

        await runner.RunAsync(new FlowRunOptions
        {
            RepoPath = dir.Path, Task = "úkol", Plan = new FlowPlan("", [Impl("s1"), Impl("s2", after: "s1")]),
            AfterLayer = (_, _) => Task.FromResult<FlowPlan?>(null),
        }, _ => { }, (id, s) => states.Add((id, s)), default);

        Assert.Single(claude.Requests);
        Assert.Contains(("s2", StepState.Skipped), states);
    }

    [Fact]
    public async Task A_declined_gate_goes_to_the_check_instead_of_ending_the_run()
    {
        using var dir = new TempDir();
        var (runner, _, _) = Build(gate: new FakeGate(new GateDecision(false, "jinak")));
        StepwiseLayer? checkedGate = null;
        var plan = new FlowPlan("", [Impl("s1"), new FlowStep { Id = "a1", Kind = StepKind.Approval, Title = "Schválení", LoopTo = "s1", DependsOn = ["s1"] }]);

        await runner.RunAsync(new FlowRunOptions
        {
            RepoPath = dir.Path, Task = "úkol", Plan = plan,
            AfterLayer = (layer, _) =>
            {
                if (layer.Finished.Any(s => s.Id == "a1")) checkedGate = layer;
                return Task.FromResult<FlowPlan?>(layer.Plan);
            },
        }, _ => { }, null, default);

        Assert.Equal("uživatel neschválil: jinak", checkedGate!.Problems["a1"]);
    }

    [Fact]
    public void Merge_keeps_what_ran_and_takes_the_rest_from_the_new_plan()
    {
        var ran = new FlowPlan("starý", [Impl("s1", "a"), Impl("s2", "b", after: "s1")]) { Brief = "brief" };
        var next = new FlowPlan("", [Impl("s1", "X"), Impl("s3", "nový", after: "s1")]);

        var merged = StepwiseFlow.Merge(ran, next, new HashSet<string> { "s1" });

        Assert.Equal(["s1", "s3"], merged.Steps.Select(s => s.Id));
        Assert.Equal("a", merged.Steps[0].Instruction);
        Assert.Equal("starý", merged.Summary);
        Assert.Equal("brief", merged.Brief);
    }

    private static readonly IReadOnlyList<ToolOffer> Offers =
    [
        new("claude-code", "Claude Code", "Anthropic", [Capability.Implement, Capability.Review, Capability.Plan], true, "Max", "Claude", [], []),
    ];

    [Fact]
    public async Task The_check_quotes_the_layer_with_expectations_and_parses_the_verdict()
    {
        using var dir = new TempDir();
        await FlowContext.StartRunAsync(dir.Path, "úkol", new FlowPlan("", []), id => id, default);
        await FlowContext.WriteAsync(dir.Path, "s1", "# s1\n\n**Shrnutí:** model je v src/Model.cs, ale bez validace.", default);
        var ran = new FlowPlan("", [
            Impl("s1", "model") with { Expected = "Model s validací v src/Model.cs." },
            Impl("s2", "API", sketch: true, "s1") with { Expected = "Endpoint /items." },
        ]);
        var layer = new StepwiseLayer(ran, [ran.Steps[0]], new HashSet<string> { "s1" }, new Dictionary<string, string>(),
            "diff --git a/src/Model.cs b/src/Model.cs\nnew file mode 100644\n--- /dev/null\n+++ b/src/Model.cs\n@@ -0,0 +1 @@\n+class Model {}\n");
        var agent = new FakeJsonAgent("""
            {"verdict":"deviation","deviation":"- Chybí validace.","brief":"","summary":"s","changes":"- s2 doplní validaci.","steps":[
              {"id":"s1","kind":"implement","depends_on":[],"plugin":"claude-code","model":"","title":"PŘEPSÁNO","plan":"x","expected":"","sketch":false,"loop_to":"","images":[],"browser":false,"reason":""},
              {"id":"s2","kind":"implement","depends_on":["s1"],"plugin":"claude-code","model":"","title":"API a validace","plan":"src/Api.cs + validace v src/Model.cs","expected":"Endpoint /items, validace.","sketch":false,"loop_to":"","images":[],"browser":false,"reason":""}
            ]}
            """);

        var check = await new FlowPlanner(agent).CheckAsync("úkol", layer, dir.Path, null, Offers, _ => { }, default);

        var prompt = agent.Requests[0].Prompt;
        Assert.Contains("Model s validací v src/Model.cs.", prompt);   // the expectation
        Assert.Contains("bez validace", prompt);                       // the handoff, quoted
        Assert.Contains("src/Model.cs (added", prompt);                // the changed files
        Assert.Contains("\"verdict\"", agent.Requests[0].Schema);
        Assert.DoesNotContain("Leave `changes` empty", prompt);
        Assert.False(check.OnTrack);
        Assert.Equal("- Chybí validace.", check.Deviation);
        Assert.Equal("s1", check.Plan.Steps[0].Title);                 // the past is kept
        Assert.False(check.Plan.Steps[1].Sketch);
        Assert.Equal("Endpoint /items, validace.", check.Plan.Steps[1].Expected);
    }

    [Fact]
    public async Task A_stepwise_proposal_asks_for_the_ideal_path_with_sketches_and_expectations()
    {
        var agent = new FakeJsonAgent("""{"brief":"","summary":"","changes":"","steps":[]}""");
        await new FlowPlanner(agent).ProposeAsync("úkol", ".", null, Offers, _ => { }, default, stepwise: true);
        Assert.Contains("IDEAL PATH", agent.Requests[0].Prompt);
        Assert.Contains("\"sketch\"", agent.Requests[0].Schema);

        var plain = new FakeJsonAgent("""{"brief":"","summary":"","changes":"","steps":[]}""");
        await new FlowPlanner(plain).ProposeAsync("úkol", ".", null, Offers, _ => { }, default);
        Assert.DoesNotContain("IDEAL PATH", plain.Requests[0].Prompt);
        Assert.Contains("`sketch` to false", plain.Requests[0].Prompt);
    }

    [Fact]
    public void Expected_and_sketch_survive_the_planner_json_round_trip()
    {
        var plan = new FlowPlan("", [Impl("s1") with { Expected = "Hotovo, když …", Sketch = true }]);
        var back = FlowPlanParser.Parse(FlowPlanParser.ToJson(plan))!;
        Assert.Equal("Hotovo, když …", back.Steps[0].Expected);
        Assert.True(back.Steps[0].Sketch);
    }
}
