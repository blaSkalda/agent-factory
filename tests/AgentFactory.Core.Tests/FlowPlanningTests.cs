using AgentFactory.Core.Codex;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Plugins;

namespace AgentFactory.Core.Tests;

internal sealed class FakeJsonAgent(string answer) : IJsonAgent
{
    public List<JsonRequest> Requests { get; } = [];
    public string Name => "fake-planner";
    public Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(answer);
    }
}

public class FlowPlanningTests
{
    private static readonly ToolOffer Claude = new("claude-code", "Claude Code", "Anthropic",
        [Capability.Implement, Capability.Review, Capability.Plan], true, "Max", "Claude",
        [new("claude-opus-5-5", "Claude Opus 5.5", "špička"), new("claude-haiku-5-5", "Claude Haiku 5.5")], ["acceptEdits"]);
    private static readonly ToolOffer Agy = new("antigravity", "Antigravity", "Google",
        [Capability.Implement, Capability.Review, Capability.Plan], true, "AI Pro", "Gemini", [new("gemini-4", "Gemini 4")], ["default"]);
    private static readonly ToolOffer Codex = new("codex", "Codex", "OpenAI",
        [Capability.Implement, Capability.Review, Capability.Plan], false, "Plus", "Codex", [], []);
    private static readonly ToolOffer Images = new("gemini-images", "Gemini obrázky", "Google",
        [Capability.Images], true, "API", "img", [], []);
    private static readonly IReadOnlyList<ToolOffer> Offers = [Claude, Agy, Codex, Images];

    private const string PlannerAnswer = """
        {"summary":"Backend a UI paralelně","steps":[
          {"id":"s1","kind":"implement","depends_on":[],"plugin":"claude-code","model":"claude-opus-5-5","title":"Datový model","plan":"Přidej entitu","loop_to":"","max_rounds":0,"images":[],"reason":"složité"},
          {"id":"s2","kind":"implement","depends_on":["s1"],"plugin":"antigravity","model":"","title":"API","plan":"src/api","loop_to":"","max_rounds":0,"images":[],"reason":""},
          {"id":"s3","kind":"implement","depends_on":["s1"],"plugin":"claude-code","model":"claude-haiku-5-5","title":"UI","plan":"src/ui","loop_to":"","max_rounds":0,"images":[],"reason":""},
          {"id":"s4","kind":"review","depends_on":["s2","s3"],"plugin":"antigravity","model":"gemini-4","title":"Review","plan":"bezpečnost","loop_to":"s2","max_rounds":2,"images":[],"reason":"jiný dodavatel"},
          {"id":"s5","kind":"approval","depends_on":["s4"],"plugin":"","model":"","title":"Kontrola","plan":"Podívej se na UI","loop_to":"s3","max_rounds":3,"images":[],"reason":""}
        ]}
        """;

    [Fact]
    public void Parser_reads_nodes_dependencies_plans_and_approvals()
    {
        var plan = FlowPlanParser.Parse("Tady je návrh:\n" + PlannerAnswer)!;
        Assert.Equal("Backend a UI paralelně", plan.Summary);
        Assert.Equal(5, plan.Steps.Count);
        Assert.Equal(["s1"], plan.Steps[2].DependsOn);
        Assert.Equal("src/ui", plan.Steps[2].Instruction);
        Assert.Equal(StepKind.Approval, plan.Steps[4].Kind);
        Assert.Null(plan.Steps[1].Model);
        Assert.Null(FlowPlanParser.Parse("nic"));
        Assert.Null(FlowPlanParser.Parse("""{"summary":"x"}"""));
    }

    [Fact]
    public void A_valid_plan_survives_validation_unchanged_and_layers_show_the_parallel_part()
    {
        var (plan, notes) = FlowValidator.Normalize(FlowPlanParser.Parse(PlannerAnswer)!, Offers, "claude-code");
        Assert.Empty(notes);
        Assert.Equal(["s1", "s2", "s3", "s4", "s5"], plan.Steps.Select(s => s.Id));
        Assert.Equal("s3", plan.Steps[4].LoopTo);
        var layers = plan.Layers();
        Assert.Equal([0, 1, 1, 2, 3], plan.Steps.Select(s => layers[s.Id]));
        Assert.Equal(new HashSet<string> { "s1", "s2", "s3", "s4" }, plan.Ancestors("s5"));
    }

    [Fact]
    public void Validator_repairs_tools_models_ids_dependencies_and_loops()
    {
        var plan = new FlowPlan("", [
            new FlowStep { Id = "a", Kind = StepKind.Implement, PluginId = "codex", Model = "gpt" },          // not connected
            new FlowStep { Id = "a", Kind = StepKind.Implement, PluginId = "claude-code", Model = "gpt-9" },  // duplicate id, unknown model
            new FlowStep { Id = "r", Kind = StepKind.Review, PluginId = "gemini-images", DependsOn = ["zzz"] }, // cannot review, bad dep
            new FlowStep { Id = "g", Kind = StepKind.Approval, PluginId = "claude-code", Model = "x", LoopTo = "nope", DependsOn = ["a"] },
        ]);

        var (fixedPlan, notes) = FlowValidator.Normalize(plan, Offers, "antigravity");
        var steps = fixedPlan.Steps;

        Assert.Equal("antigravity", steps[0].PluginId);
        Assert.Null(steps[0].Model);
        Assert.Equal("s2", steps[1].Id);
        Assert.Null(steps[1].Model);
        Assert.Equal("antigravity", steps[2].PluginId);
        Assert.Equal(["s2"], steps[2].DependsOn); // no valid dependency: waits for the last implementer
        Assert.Equal("s2", steps[2].LoopTo);
        Assert.Equal(("", (string?)null), (steps[3].PluginId, steps[3].Model));
        Assert.Equal("a", steps[3].LoopTo);
        Assert.True(notes.Count >= 5);
    }

    [Fact]
    public void Validator_drops_checks_without_an_implementer_and_dependencies_on_later_nodes()
    {
        var plan = new FlowPlan("", [
            new FlowStep { Id = "r", Kind = StepKind.Review, PluginId = "antigravity" },
            new FlowStep { Id = "i", Kind = StepKind.Implement, PluginId = "claude-code", DependsOn = ["later"] },
            new FlowStep { Id = "later", Kind = StepKind.Implement, PluginId = "claude-code" },
        ]);
        var (fixedPlan, notes) = FlowValidator.Normalize(plan, Offers, null);
        Assert.Equal(["i", "later"], fixedPlan.Steps.Select(s => s.Id));
        Assert.Empty(fixedPlan.Steps[0].DependsOn);
        Assert.Equal(2, notes.Count);
    }

    [Fact]
    public void Validator_makes_dependents_of_reviewed_implementer_wait_for_its_review()
    {
        var plan = new FlowPlan("", [
            new FlowStep { Id = "s1", Kind = StepKind.Implement, PluginId = "claude-code", Title = "Model" },
            new FlowStep { Id = "s2", Kind = StepKind.Review, PluginId = "antigravity", Title = "Review modelu", DependsOn = ["s1"], LoopTo = "s1" },
            new FlowStep { Id = "s3", Kind = StepKind.Implement, PluginId = "claude-code", Title = "API", DependsOn = ["s1"] },
        ]);

        var (fixedPlan, notes) = FlowValidator.Normalize(plan, Offers, "claude-code");

        Assert.Equal(["s1", "s2"], fixedPlan.Steps[2].DependsOn);
        Assert.Contains(notes, n => n.Contains("API") && n.Contains("Review modelu"));
    }

    [Fact]
    public void Validator_also_makes_a_node_wait_for_a_review_listed_after_it_and_reorders()
    {
        var plan = new FlowPlan("", [
            new FlowStep { Id = "s1", Kind = StepKind.Implement, PluginId = "claude-code", Title = "Model" },
            new FlowStep { Id = "s2", Kind = StepKind.Implement, PluginId = "claude-code", Title = "Docs", DependsOn = ["s1", null!] },
            new FlowStep { Id = "s3", Kind = StepKind.Review, PluginId = "antigravity", Title = "Review modelu", DependsOn = ["s1"], LoopTo = "s1" },
            // A review that waits for the node itself must not be added (cycle): Docs is done before its fixes start.
            new FlowStep { Id = "s4", Kind = StepKind.Review, PluginId = "antigravity", Title = "Celkové review", DependsOn = ["s2"], LoopTo = "s1" },
        ]);

        var (fixedPlan, notes) = FlowValidator.Normalize(plan, Offers, "claude-code");

        Assert.Equal(["s1", "s3", "s2", "s4"], fixedPlan.Steps.Select(s => s.Id));
        Assert.Equal(["s1", "s3"], fixedPlan.Steps.Single(s => s.Id == "s2").DependsOn);
        Assert.Contains(notes, n => n.Contains("Docs") && n.Contains("Review modelu"));
        Assert.DoesNotContain(notes, n => n.Contains("Celkové review") && n.Contains("Docs"));
    }

    [Fact]
    public void Basic_template_implements_with_the_default_tool_and_reviews_with_another_vendor()
    {
        var plan = FlowTemplates.Basic(Offers, "claude-code", "claude-opus-5-5");
        var impl = plan.Steps.Single(s => s.Kind == StepKind.Implement);
        Assert.Equal(("claude-code", "claude-opus-5-5"), (impl.PluginId, impl.Model));
        var review = plan.Steps.Single(s => s.Kind == StepKind.Review);
        Assert.Equal(("antigravity", "impl"), (review.PluginId, review.LoopTo));
        Assert.Equal(["impl"], review.DependsOn);
        Assert.Contains(plan.Steps, s => s.Kind == StepKind.Images);
        Assert.Empty(FlowValidator.Normalize(plan, Offers, "claude-code").Notes);
        Assert.Empty(FlowTemplates.Basic([Images], null, null).Steps);
    }

    [Fact]
    public async Task Planner_asks_the_default_tool_with_the_schema_and_the_connected_catalog()
    {
        var agent = new FakeJsonAgent(PlannerAnswer);
        var plan = await new FlowPlanner(agent).ProposeAsync("Udělej todo app", "C:/repo", "claude-opus-5-5", Offers, _ => { }, default);

        Assert.Equal(5, plan.Steps.Count);
        var request = Assert.Single(agent.Requests);
        Assert.Equal(("C:/repo", "claude-opus-5-5", FlowPlanParser.Schema), (request.WorkingDirectory, request.Model, request.Schema));
        Assert.Contains("Udělej todo app", request.Prompt);
        Assert.Contains("plugin `claude-code`", request.Prompt);
        Assert.Contains("model `claude-opus-5-5`: Claude Opus 5.5 - špička", request.Prompt);
        Assert.DoesNotContain("plugin `codex`", request.Prompt);
        Assert.Contains("Not connected (do not use): Codex", request.Prompt);
        Assert.Contains("AT THE SAME TIME", request.Prompt);
        Assert.Contains("FRESH session", request.Prompt); // Claude assumed node 2 continued node 1's session (live, 2026-11-19)
        // Plans scope what a node reads (run 20261120-143850 sent every node to the same eight documents).
        Assert.Contains("name the files and folders it should read", request.Prompt);
        Assert.Contains($"up to {FlowContext.FullLimit} characters each", request.Prompt);
        Assert.Contains("Antigravity loads AGENTS.md and GEMINI.md", request.Prompt); // measured 2026-11-20, agy 1.5.13

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new FlowPlanner(new FakeJsonAgent("nevím")).ProposeAsync("x", ".", null, Offers, _ => { }, default));
    }

    [Fact]
    public void Codex_model_catalog_lists_only_visible_models_by_priority()
    {
        // Trimmed from `codex debug models` (codex-cli 0.170.0, 2026-11-19).
        const string json = """
            {"models":[
              {"slug":"gpt-reserve","display_name":"GPT-Reserve","visibility":"hide","priority":1},
              {"slug":"gpt-5.6-terra","display_name":"GPT-5.6-Terra","description":"Legacy balanced","visibility":"list","priority":3},
              {"slug":"gpt-6-luna","display_name":"GPT-6-Luna","description":"Fast","visibility":"list","priority":2},
              {"slug":"codex-auto-review","display_name":"Codex Auto Review","visibility":"hide","priority":5}
            ]}
            """;
        var models = CodexCli.ParseModels(json);
        Assert.Equal(["gpt-6-luna", "gpt-5.6-terra"], models.Select(m => m.Id));
        Assert.Equal("Fast", models[0].Description);
        Assert.Empty(CodexCli.ParseModels("not json"));
    }

    [Fact]
    public void Json_agents_ask_read_only_with_the_schema()
    {
        var claude = AgentFactory.Core.Claude.ClaudeJsonAgent.BuildArguments(FlowPlanParser.Schema, "claude-opus-5-5");
        Assert.Contains("Read,Grep,Glob", claude);
        Assert.Equal(["--model", "claude-opus-5-5"], claude[^2..]);
        Assert.DoesNotContain('\n', claude[claude.IndexOf("--json-schema") + 1]);

        var path = Processes.JsonSchemaFile.Write(FlowPlanParser.Schema);
        Assert.StartsWith(Security.PrivateTemp.Folder("schemas"), path);
        Assert.Equal(path, Processes.JsonSchemaFile.Write(FlowPlanParser.Schema));
    }
}
