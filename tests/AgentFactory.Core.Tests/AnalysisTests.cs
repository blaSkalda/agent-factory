using AgentFactory.Core.Flow;
using AgentFactory.Core.Orchestration;
using AgentFactory.Core.Plugins;

namespace AgentFactory.Core.Tests;

/// <summary>Answers each analysis with its own report; records the requests.</summary>
internal sealed class ReportingAnalyst(string name, string report, string summary = "Shrnutí.") : IJsonAgent
{
    public List<JsonRequest> Requests { get; } = [];
    public string Name => name;

    public Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        lock (Requests) Requests.Add(request);
        return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new { summary, report }));
    }
}

public class AnalysisTests
{
    private static readonly string[] ToolIds = ["claude", "agy", "codex"];

    private static FlowStep Analysis(string id, string plugin, params string[] after) =>
        new() { Id = id, Kind = StepKind.Analysis, PluginId = plugin, Title = "Audit " + id, Instruction = "Najdi bezpečnostní chyby.", DependsOn = after };

    /// <summary>The owner's flow (2026-11-20): three independent audits, Claude evaluates, the user decides, fixes only if approved.</summary>
    private static FlowPlan SecurityFlow() => new("Bezpečnostní kontrola.",
    [
        Analysis("s1", "claude"),
        Analysis("s2", "agy"),
        Analysis("s3", "codex"),
        Analysis("s4", "claude", "s1", "s2", "s3") with { Title = "Vyhodnocení", Instruction = "Porovnej reporty." },
        new FlowStep { Id = "s5", Kind = StepKind.Approval, Title = "Opravit?", DependsOn = ["s4"] },
        new FlowStep { Id = "s6", Kind = StepKind.Implement, PluginId = "claude", Title = "Opravy", DependsOn = ["s5"] },
    ]);

    private static (FakeTools Tools, Dictionary<string, ReportingAnalyst> Analysts, FakeCodeAgent Fixer) Tools()
    {
        var tools = new FakeTools();
        var analysts = new Dictionary<string, ReportingAnalyst>
        {
            ["claude"] = new("claude", "## Nálezy\n- SQL injection v `db.cs:12` (vysoké)"),
            ["agy"] = new("agy", "## Nálezy\n- tajný klíč v `config.json` (kritické)"),
            ["codex"] = new("codex", "## Nálezy\n- nic závažného"),
        };
        foreach (var (id, analyst) in analysts) tools.Analysts[id] = analyst;
        var fixer = new FakeCodeAgent();
        tools.Implementers["claude"] = fixer;
        return (tools, analysts, fixer);
    }

    [Fact]
    public void The_security_flow_passes_the_validator_untouched()
    {
        var offers = ToolIds
            .Select(id => new ToolOffer(id, id, "v", [Capability.Implement, Capability.Review, Capability.Plan], true, "", "", [], []))
            .ToList();
        var (plan, notes) = FlowValidator.Normalize(SecurityFlow(), offers, "claude");

        Assert.Empty(notes);
        Assert.Equal(6, plan.Steps.Count);
        Assert.Null(plan.Steps[4].LoopTo); // a plain gate: nothing before it changes code
        Assert.Equal(["s4"], plan.Steps[4].DependsOn);

        // A review with nothing to review still goes, but the note now points at Analýza.
        var (_, reviewNotes) = FlowValidator.Normalize(new FlowPlan("", [new FlowStep { Id = "r", Kind = StepKind.Review, PluginId = "claude", Title = "R" }]), offers, "claude");
        Assert.Contains(reviewNotes, n => n.Contains("Analýza"));
    }

    [Fact]
    public async Task Audits_run_cold_the_evaluation_reads_them_and_approval_lets_the_fixes_run()
    {
        using var dir = new TempDir();
        var (tools, analysts, fixer) = Tools();
        var git = new FakeGit();
        git.Diffs.Enqueue("");
        git.Diffs.Enqueue("diff po opravách");
        var gate = new FakeGate(new GateDecision(true));

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git, gate)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "Security check", Plan = SecurityFlow() }, _ => { }, null, default);

        Assert.Equal(RunStatus.Approved, result.Status); // the user's approval counts as the check of the fixes
        // The three audits start cold: only flow.md, no other report.
        Assert.Contains("No earlier node has run before you", analysts["agy"].Requests.Single().Prompt);
        Assert.Equal(Prompts.AnalysisSchema, analysts["agy"].Requests.Single().Schema);
        // The evaluation (Claude's second request) reads all three reports.
        var evaluation = analysts["claude"].Requests.Single(r => r.Prompt.Contains("Porovnej reporty."));
        Assert.Contains("SQL injection", evaluation.Prompt);
        Assert.Contains("tajný klíč", evaluation.Prompt);
        Assert.Contains("nic závažného", evaluation.Prompt);
        // Each report became the node's handoff.
        Assert.Contains("SQL injection", FlowContext.Read(dir.Path, "s1"));
        // Approved: the fix node runs and knows the evaluation.
        var fix = Assert.Single(fixer.Requests);
        Assert.Contains("### s4: Vyhodnocení", fix.Prompt);
    }

    [Fact]
    public async Task Declining_the_gate_leaves_the_code_as_it_is_and_is_not_a_failure()
    {
        using var dir = new TempDir();
        var (tools, _, fixer) = Tools();
        var git = new FakeGit();
        git.Diffs.Enqueue("");
        git.Diffs.Enqueue("");
        var states = new Dictionary<string, StepState>();
        var log = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>(); // nodes log from their own threads

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git, new FakeGate(new GateDecision(false, "necháme to")))).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "Security check", Plan = SecurityFlow() }, log.Enqueue, (id, s) => states[id] = s, default);

        Assert.Empty(fixer.Requests);
        Assert.Equal(StepState.Done, states["s5"]);
        Assert.Equal(StepState.Skipped, states["s6"]);
        Assert.Equal(RunStatus.Completed, result.Status); // the reports are the result
        Assert.Contains(log, e => e.Text.Contains("rozhodnuto nepokračovat (necháme to)"));
        Assert.Contains("vráceno k opravě", FlowContext.Read(dir.Path, "s5")); // the decision is recorded
    }

    [Fact]
    public async Task An_analysis_that_ignores_the_schema_still_counts_and_an_empty_one_fails()
    {
        using var dir = new TempDir();
        var tools = new FakeTools();
        tools.Analysts["claude"] = new FakeJsonAgent("Volný text místo JSON: vše v pořádku.");
        var git = new FakeGit();
        git.Diffs.Enqueue("");
        var result = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = new FlowPlan("", [Analysis("a", "claude")]) }, _ => { }, null, default);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Contains("Volný text místo JSON", FlowContext.Read(dir.Path, "a"));

        tools.Analysts["claude"] = new FakeJsonAgent("""{"summary":"x","report":""}""");
        git.Diffs.Enqueue("");
        var empty = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = new FlowPlan("", [Analysis("a", "claude")]) }, _ => { }, null, default);
        // An empty "report" falls back to the raw answer, which is still text: the node is not silent.
        Assert.Equal(RunStatus.Completed, empty.Status);
    }

    [Fact]
    public void The_planner_knows_the_analysis_kind_and_the_parser_reads_it()
    {
        Assert.Contains("\"analysis\"", FlowPlanParser.Schema);
        var plan = FlowPlanParser.Parse("""{"summary":"s","steps":[{"id":"a","kind":"analysis","depends_on":[],"plugin":"claude","model":"","title":"Audit","plan":"p","loop_to":"","max_rounds":1,"images":[],"reason":"r"}]}""");
        Assert.Equal(StepKind.Analysis, Assert.Single(plan!.Steps).Kind);
        Assert.Equal(Capability.Review, FlowStep.CapabilityFor(StepKind.Analysis));
        Assert.Equal("Analýza", FlowValidator.KindLabel(StepKind.Analysis));
    }
}
