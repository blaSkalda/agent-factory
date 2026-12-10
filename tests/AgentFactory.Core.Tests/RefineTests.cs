using AgentFactory.Core.Flow;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Tests;

/// <summary>The refined task beside the user's own and the refinement chat with the planner (2026-11-26).</summary>
public class RefineTests
{
    private static readonly IReadOnlyList<ToolOffer> Offers =
    [
        new("claude-code", "Claude Code", "Anthropic", [Capability.Implement, Capability.Review, Capability.Plan], true, "Max", "Claude",
            [new("claude-opus-5-5", "Claude Opus 5.5")], []),
        new("codex", "Codex", "OpenAI", [Capability.Implement, Capability.Review, Capability.Plan], true, "Plus", "Codex", [], []),
    ];

    private const string Proposal = """
        {"brief":"## Cíl\nPřihlášení přes Google.\n\n## Předpoklady\n- Předpoklad: jen web.","summary":"Jedna implementace","changes":"","steps":[
          {"id":"s1","kind":"implement","depends_on":[],"plugin":"claude-code","model":"claude-opus-5-5","title":"Login","plan":"src/auth","loop_to":"","images":[],"browser":false,"reason":"r"}
        ]}
        """;

    private const string Refined = """
        {"brief":"## Cíl\nPřihlášení přes Google, s testy.","summary":"Implementace a testy","changes":"- Přidán uzel s2: testy v Codexu.","steps":[
          {"id":"s1","kind":"implement","depends_on":[],"plugin":"claude-code","model":"claude-opus-5-5","title":"Login","plan":"src/auth","loop_to":"","images":[],"browser":false,"reason":"r"},
          {"id":"s2","kind":"implement","depends_on":["s1"],"plugin":"codex","model":"","title":"Testy","plan":"tests/auth","loop_to":"","images":[],"browser":false,"reason":"r"}
        ]}
        """;

    [Fact]
    public async Task A_proposal_carries_the_refined_task_and_the_prompt_asks_for_it()
    {
        var agent = new FakeJsonAgent(Proposal);
        var plan = await new FlowPlanner(agent).ProposeAsync("Přidej login přes Google", ".", null, Offers, _ => { }, default);

        Assert.StartsWith("## Cíl", plan.Brief);
        Assert.Contains("`brief`", agent.Requests[0].Prompt);
        Assert.Contains("Leave `changes` empty", agent.Requests[0].Prompt);
        Assert.Contains("\"brief\"", agent.Requests[0].Schema);
        // The validator keeps the brief (it rebuilds the plan with `with`).
        Assert.Equal(plan.Brief, FlowValidator.Normalize(plan, Offers, "claude-code").Plan.Brief);
    }

    [Fact]
    public async Task A_refinement_sends_the_current_graph_the_history_and_the_message_and_returns_what_changed()
    {
        var current = FlowPlanParser.Parse(Proposal)!;
        // The user's manual edit must reach the planner: the plan text of s1 changed by hand.
        current = current with { Steps = [current.Steps[0] with { Instruction = "src/auth a src/login" }] };
        var agent = new FakeJsonAgent(Refined);
        List<RefineTurn> history = [new("Jen web, ne mobil.", "- Rozsah zúžen na web.")];

        var (plan, changes) = await new FlowPlanner(agent).RefineAsync("Přidej login přes Google", current, history,
            "Přidej testy a dej je Codexu", ".", null, Offers, _ => { }, default);

        var prompt = agent.Requests[0].Prompt;
        Assert.Contains("src/auth a src/login", prompt);          // the graph as it is now
        Assert.Contains("Přihlášení přes Google.", prompt);       // the current brief
        Assert.Contains("Jen web, ne mobil.", prompt);            // earlier messages
        Assert.Contains("- Rozsah zúžen na web.", prompt);        // and what they changed
        Assert.EndsWith("Přidej testy a dej je Codexu" + Environment.NewLine, prompt); // the new message last
        Assert.Equal(2, plan.Steps.Count);
        Assert.Contains("s testy", plan.Brief);
        Assert.Equal("- Přidán uzel s2: testy v Codexu.", changes);
    }

    [Fact]
    public async Task An_answer_without_a_brief_keeps_the_one_the_user_has()
    {
        var current = FlowPlanParser.Parse(Proposal)!;
        var agent = new FakeJsonAgent("""{"summary":"x","changes":"- s1 je paralelně, protože nic nesdílí.","steps":[]}""");
        var (plan, changes) = await new FlowPlanner(agent).RefineAsync("t", current, [], "proč?", ".", null, Offers, _ => { }, default);
        Assert.Equal(current.Brief, plan.Brief);
        Assert.StartsWith("- s1", changes);
    }

    [Fact]
    public void The_current_graph_round_trips_through_the_planners_own_format()
    {
        var plan = FlowPlanParser.Parse(Proposal)!;
        var again = FlowPlanParser.Parse(FlowPlanParser.ToJson(plan))!;
        Assert.Equal(plan.Brief, again.Brief);
        var (a, b) = (plan.Steps[0], again.Steps[0]);
        Assert.Equal((a.Id, a.Kind, a.PluginId, a.Model, a.Title, a.Instruction, a.Reason), (b.Id, b.Kind, b.PluginId, b.Model, b.Title, b.Instruction, b.Reason));
        Assert.Contains("Přihlášení", FlowPlanParser.ToJson(plan)); // Czech stays readable, not \u-escaped
    }

    [Fact]
    public void Nodes_get_the_users_words_first_and_the_brief_marked_as_the_planners()
    {
        Assert.Equal("úkol", FlowPlanner.WithBrief("úkol", ""));
        var text = FlowPlanner.WithBrief("úkol", "## Cíl\nx");
        Assert.True(text.IndexOf("## Zadání uživatele", StringComparison.Ordinal) < text.IndexOf("## Upřesněné zadání", StringComparison.Ordinal));
        Assert.Contains("## Cíl\nx", text);
    }

    [Fact]
    public void A_task_keeps_its_brief_and_conversation()
    {
        using var dir = new TempDir();
        var store = new TaskStore(dir.Path);
        var saved = store.Save(new FactoryTask
        {
            TaskText = "t", Brief = "## Cíl", BriefTaskText = "t",
            Refinements = [new RefineTurn("bez obrázků", "- Odebrán uzel s3.")],
        });
        var loaded = store.Get(saved.Id)!;
        Assert.Equal("## Cíl", loaded.Brief);
        Assert.Equal("t", loaded.BriefTaskText);
        Assert.Equal("- Odebrán uzel s3.", Assert.Single(loaded.Refinements).Changes);
    }
}
