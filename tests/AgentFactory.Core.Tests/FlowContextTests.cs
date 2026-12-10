using AgentFactory.Core.Flow;

namespace AgentFactory.Core.Tests;

public class FlowContextTests
{
    private static FlowStep Impl(string id, string plugin, params string[] after) =>
        new() { Id = id, Kind = StepKind.Implement, PluginId = plugin, Title = "Uzel " + id, DependsOn = after };

    private static FlowStep Review(string id, string loopTo, params string[] after) =>
        new() { Id = id, Kind = StepKind.Review, PluginId = "agy", Title = "Review", LoopTo = loopTo, DependsOn = after };

    private static CodeAgentResult WritesHandoff(CodeAgentRequest request, string id, string text)
    {
        File.WriteAllText(FlowContext.FileIn(request.WorkingDirectory, id), text);
        return FakeCodeAgent.Ok("sess-" + id);
    }

    [Fact]
    public async Task Nodes_start_cold_but_with_flow_md_and_their_sources_handoffs()
    {
        using var dir = new TempDir();
        var model = new FakeCodeAgent();
        model.Script.Enqueue(r => WritesHandoff(r, "model", "# Model\nEntita Task v src/model/task.ts, pole done je bool."));
        var api = new FakeCodeAgent();
        api.Script.Enqueue(_ => new CodeAgentResult(true, "sess-api", "Hotovo: CRUD endpointy v src/api.", 0, null));
        var reviewer = new FakeReviewer(FakeReviewer.Approve());
        var tools = new FakeTools();
        tools.Implementers["claude"] = model;
        tools.Implementers["codex"] = api;
        tools.Reviewers["agy"] = reviewer;
        var git = new FakeGit();
        git.Diffs.Enqueue("diff");
        var log = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>(); // nodes log from their own threads

        // A handoff from an earlier run must not leak into this one.
        Directory.CreateDirectory(FlowContext.FolderIn(dir.Path));
        await File.WriteAllTextAsync(FlowContext.FileIn(dir.Path, "old"), "stale");

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "Todo aplikace", Plan = new FlowPlan("Model, API, review.",
                [Impl("model", "claude"), Impl("api", "codex", "model"), Review("review", "api", "api")]) },
            log.Enqueue, null, default);

        Assert.Equal(RunStatus.Approved, result.Status);
        Assert.False(File.Exists(FlowContext.FileIn(dir.Path, "old")));

        var flow = await File.ReadAllTextAsync(FlowContext.FlowFileIn(dir.Path));
        Assert.Contains("Todo aplikace", flow);
        Assert.Contains("**api** Uzel api (implement, codex; po model)", flow);
        Assert.Contains("Subagenti uvnitř uzlu startují vždy warm", flow);

        var first = Assert.Single(model.Requests);
        Assert.Null(first.ResumeSessionId);
        Assert.Contains("No earlier node has run before you", first.Prompt);
        Assert.Contains($"write `{FlowContext.RelativeFile("model")}`", first.Prompt);
        Assert.Contains("Subagents start warm", first.Prompt);

        // The second node is a fresh session that already knows what the first one decided.
        var second = Assert.Single(api.Requests);
        Assert.Null(second.ResumeSessionId);
        Assert.Contains("pole done je bool", second.Prompt);
        Assert.Contains("### model: Uzel model", second.Prompt);

        // It forgot its handoff: the runner wrote one from its final answer, and the review read both.
        var apiHandoff = FlowContext.Read(dir.Path, "api")!;
        Assert.Contains("Agent předávku nenapsal", apiHandoff);
        Assert.Contains("CRUD endpointy", apiHandoff);
        Assert.Contains(log, e => e.Kind == AgentEventKind.Warning && e.Text.Contains("nenapsal předávku"));
        var context = Assert.Single(reviewer.Requests).Context!;
        Assert.Contains("pole done je bool", context);
        Assert.Contains("CRUD endpointy", context);
        Assert.Contains("schváleno", FlowContext.Read(dir.Path, "review"));
    }

    [Fact]
    public async Task Fixes_stay_warm_and_keep_the_handoff_current()
    {
        using var dir = new TempDir();
        var claude = new FakeCodeAgent();
        claude.Script.Enqueue(r => WritesHandoff(r, "impl", "# první verze"));
        claude.Script.Enqueue(r => WritesHandoff(r, "impl", "# první verze\n## Opravy\nnull check"));
        var tools = new FakeTools();
        tools.Implementers["claude"] = claude;
        tools.Reviewers["agy"] = new FakeReviewer(FakeReviewer.Changes("chybí null check"), FakeReviewer.Approve());
        var git = new FakeGit();
        git.Diffs.Enqueue("d1");
        git.Diffs.Enqueue("d2");

        await new FlowRunner(new FlowDependencies(tools, _ => git, new FakeGate(new GateDecision(false)))).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = new FlowPlan("", [Impl("impl", "claude"), Review("review", "impl", "impl")]) },
            _ => { }, null, default);

        Assert.Equal("sess-impl", claude.Requests[1].ResumeSessionId);
        Assert.Contains("update your handoff", claude.Requests[1].Prompt);
        Assert.Contains("## Opravy", FlowContext.Read(dir.Path, "impl"));
    }

    [Fact]
    public async Task The_users_decision_becomes_the_approval_nodes_handoff()
    {
        using var dir = new TempDir();
        var claude = new FakeCodeAgent();
        var tools = new FakeTools();
        tools.Implementers["claude"] = claude;
        var git = new FakeGit();
        git.Diffs.Enqueue("d");
        var gate = new FakeGate(new GateDecision(false, "Tlačítko je moc malé."), new GateDecision(true));
        var approval = new FlowStep { Id = "check", Kind = StepKind.Approval, Title = "Kontrola", LoopTo = "impl", DependsOn = ["impl"] };

        await new FlowRunner(new FlowDependencies(tools, _ => git, gate)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = new FlowPlan("", [Impl("impl", "claude"), approval]) },
            _ => { }, null, default);

        Assert.Contains("Kolo 2: **schváleno**", FlowContext.Read(dir.Path, "check"));
        Assert.Contains("update your handoff", claude.Requests[1].Prompt);
    }

    [Fact]
    public async Task What_the_user_writes_when_approving_reaches_the_nodes_after_the_gate()
    {
        using var dir = new TempDir();
        var claude = new FakeCodeAgent();
        var tools = new FakeTools();
        tools.Implementers["claude"] = claude;
        var git = new FakeGit();
        git.Diffs.Enqueue("");
        git.Diffs.Enqueue("d");
        var gate = new FakeGate(new GateDecision(true, "1) joystick 2) Kakaové město 3) Robík"));
        var questions = new FlowStep { Id = "s0", Kind = StepKind.Approval, Title = "Odpovědi majitele" }; // a plain gate, asked first

        await new FlowRunner(new FlowDependencies(tools, _ => git, gate)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = new FlowPlan("", [questions, Impl("impl", "claude", "s0")]) },
            _ => { }, null, default);

        var handoff = FlowContext.Read(dir.Path, "s0");
        Assert.Contains("Kolo 1: **schváleno**", handoff);
        Assert.Contains("Poznámka uživatele ke schválení", handoff);
        Assert.Contains("2) Kakaové město", handoff);
        Assert.Contains("2) Kakaové město", claude.Requests[0].Prompt); // quoted whole in the cold start of the next node
    }

    [Fact]
    public void Sources_are_all_ancestors_and_every_one_is_in_the_briefing()
    {
        var plan = new FlowPlan("", [Impl("a", "x"), Impl("b", "x", "a"), Impl("c", "x"), Impl("d", "x", "b", "c")]);
        Assert.Equal(["a", "b", "c"], FlowContext.Sources(plan, "d").Select(s => s.Id));
        Assert.Equal(["b", "d"], FlowContext.Readers(plan, "a").Select(s => s.Id));

        using var dir = new TempDir();
        Directory.CreateDirectory(FlowContext.FolderIn(dir.Path));
        File.WriteAllText(FlowContext.FileIn(dir.Path, "a"), "# A\n**Shrnutí:** Model hotový.\n\nPole done je bool.");
        var briefing = FlowContext.Briefing(dir.Path, plan, plan.Steps[3]);
        Assert.Contains("### a: Uzel a", briefing);
        Assert.Contains("### c: Uzel c", briefing);
        Assert.Contains("(no handoff written)", briefing);
        Assert.Contains("Pole done je bool.", briefing); // a short farther ancestor is still quoted whole
    }

    private static string Handoff(string summary, int length)
    {
        var head = $"# Report\n**Shrnutí:** {summary}\n\n## Nálezy\n";
        return head + new string('x', length - head.Length);
    }

    [Fact]
    public void A_short_direct_handoff_is_quoted_whole_and_a_long_one_is_a_summary_card_never_an_excerpt()
    {
        var plan = new FlowPlan("", [Impl("short", "x"), Impl("long", "x"), Impl("me", "x", "short", "long")]);
        using var dir = new TempDir();
        Directory.CreateDirectory(FlowContext.FolderIn(dir.Path));
        File.WriteAllText(FlowContext.FileIn(dir.Path, "short"), Handoff("Krátký.", 5_000));
        File.WriteAllText(FlowContext.FileIn(dir.Path, "long"), Handoff("Dlouhý report o bezpečnosti.", FlowContext.FullLimit + 1));

        var briefing = FlowContext.Briefing(dir.Path, plan, plan.Steps[2]);

        Assert.Contains("### short: Uzel short (`.agent-factory/context/short.md`, quoted in full)", briefing);
        Assert.Contains(new string('x', 4_000), briefing);
        Assert.Contains("Do not read its file again", briefing);
        Assert.Contains("summary only)", briefing);
        Assert.Contains("**Shrnutí:** Dlouhý report o bezpečnosti.", briefing);
        Assert.Contains("- 4: ## Nálezy", briefing); // headings carry 1-based line numbers for a partial read
        Assert.DoesNotContain("cut;", briefing);
        Assert.True(briefing.Length < 5_000 + 2_000, $"briefing has {briefing.Length} characters");
    }

    [Fact]
    public void Direct_dependencies_come_first_for_the_quote_budget_and_farther_ones_only_when_small()
    {
        // far → mid → me, and me also depends on three siblings that together exceed the budget.
        var plan = new FlowPlan("", [
            Impl("far", "x"), Impl("mid", "x", "far"), Impl("p1", "x"), Impl("p2", "x"), Impl("p3", "x"),
            Impl("me", "x", "mid", "p1", "p2", "p3")]);
        using var dir = new TempDir();
        Directory.CreateDirectory(FlowContext.FolderIn(dir.Path));
        var each = FlowContext.QuoteBudget / 3;
        File.WriteAllText(FlowContext.FileIn(dir.Path, "far"), Handoff("Vzdálený.", FlowContext.SmallLimit + 100));
        File.WriteAllText(FlowContext.FileIn(dir.Path, "mid"), Handoff("Prostřední.", 1_000));
        foreach (var id in new[] { "p1", "p2", "p3" })
            File.WriteAllText(FlowContext.FileIn(dir.Path, id), Handoff("Souběžný " + id + ".", each));

        var briefing = FlowContext.Briefing(dir.Path, plan, plan.Steps[5]);

        Assert.Contains("### far: Uzel far (`.agent-factory/context/far.md`, ", briefing);
        Assert.Contains("summary only)\n**Shrnutí:** Vzdálený.", briefing.Replace("\r\n", "\n"));
        Assert.Contains("### mid: Uzel mid (`.agent-factory/context/mid.md`, quoted in full)", briefing);
        Assert.Contains("### p1: Uzel p1 (`.agent-factory/context/p1.md`, quoted in full)", briefing);
        Assert.Contains("### p2: Uzel p2 (`.agent-factory/context/p2.md`, quoted in full)", briefing);
        Assert.Contains("### p3: Uzel p3 (`.agent-factory/context/p3.md`, ", briefing); // over budget
        Assert.DoesNotContain("### p3: Uzel p3 (`.agent-factory/context/p3.md`, quoted in full)", briefing);
        Assert.True(briefing.Length < FlowContext.QuoteBudget + 3_000, $"briefing has {briefing.Length} characters");
    }

    [Fact]
    public void A_summary_card_falls_back_to_the_first_paragraph_and_skips_headings_in_code()
    {
        var handoff = string.Join("\n",
            "# Implementace (Codex)",
            "",
            "_Agent předávku nenapsal; tohle je jeho závěrečná odpověď, zapsaná továrnou._",
            "",
            "Přidal jsem endpoint /tasks",
            "a testy k němu.",
            "",
            "```bash",
            "# not a heading",
            "```",
            "## Soubory",
            string.Join("\n", Enumerable.Range(1, 40).Select(i => $"### Část {i}")));

        var card = FlowContext.SummaryCard(handoff).Replace("\r\n", "\n");

        Assert.StartsWith("Přidal jsem endpoint /tasks a testy k němu.\n", card);
        Assert.Contains("- 1: # Implementace (Codex)", card);
        Assert.Contains("- 11: ## Soubory", card);
        Assert.DoesNotContain("not a heading", card);
        Assert.Contains("- … and 12 more", card);
    }

    [Fact]
    public void The_analysis_prompt_lists_the_graph_and_limits_reading()
    {
        var plan = new FlowPlan("", [
            new FlowStep { Id = "a1", Kind = StepKind.Analysis, PluginId = "claude", Title = "Audit", Instruction = "Projdi src/auth." },
            new FlowStep { Id = "a2", Kind = StepKind.Analysis, PluginId = "codex", Title = "Souhrn", DependsOn = ["a1"] }]);

        var prompt = Orchestration.Prompts.Analysis("úkol", plan, plan.Steps[0], "## Context from the flow", id => id.ToUpperInvariant());

        Assert.Contains("- a1 [analysis] Audit (CLAUDE)  <- YOU", prompt);
        Assert.Contains("- a2 [analysis] Souhrn (CODEX, after a1)", prompt);
        Assert.Contains(Orchestration.Prompts.ReadScope, prompt);
        Assert.Contains("Projdi src/auth.", prompt);
    }

    [Fact]
    public async Task Fix_round_without_updated_handoff_logs_warning_and_appends_fix_section()
    {
        using var dir = new TempDir();
        var claude = new FakeCodeAgent();
        claude.Script.Enqueue(r => WritesHandoff(r, "impl", "# první verze"));
        // Fix round returns an answer without touching impl.md.
        claude.Script.Enqueue(_ => new CodeAgentResult(true, "sess-impl", "Přidal jsem null check.", 0, null));
        var tools = new FakeTools();
        tools.Implementers["claude"] = claude;
        tools.Reviewers["agy"] = new FakeReviewer(FakeReviewer.Changes("chybí null check"), FakeReviewer.Approve());
        var git = new FakeGit();
        git.Diffs.Enqueue("d1");
        git.Diffs.Enqueue("d2");
        var log = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>(); // nodes log from their own threads

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git, new FakeGate(new GateDecision(false)))).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = new FlowPlan("", [Impl("impl", "claude"), Review("review", "impl", "impl")]) },
            log.Enqueue, null, default);

        Assert.Equal(RunStatus.Approved, result.Status);
        Assert.Contains(log, e => e.Kind == AgentEventKind.Warning && e.Text.Contains("neaktualizoval předávku"));
        var handoff = FlowContext.Read(dir.Path, "impl")!;
        Assert.Contains("# první verze", handoff);
        Assert.Contains("## Oprava (kolo 1)", handoff);
        Assert.Contains("Přidal jsem null check.", handoff);
    }

    [Fact]
    public async Task Locked_handoff_does_not_fail_briefing_or_get_overwritten_by_fallback()
    {
        using var dir = new TempDir();
        var plan = new FlowPlan("", [Impl("a", "claude"), Impl("b", "claude", "a")]);
        Directory.CreateDirectory(FlowContext.FolderIn(dir.Path));
        var path = FlowContext.FileIn(dir.Path, "a");
        await File.WriteAllTextAsync(path, "# skutečná předávka");

        // Exclusive lock simulates another process rewriting the file on Windows.
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var (status, text) = FlowContext.TryRead(dir.Path, "a");
            Assert.Equal(HandoffReadStatus.Unreadable, status);
            Assert.Null(text);
            var briefing = FlowContext.Briefing(dir.Path, plan, plan.Steps[1]);
            Assert.Contains("nejde přečíst", briefing);
        }

        // During a run, an unreadable handoff must not be overwritten with the fallback answer.
        FileStream? lockStream = null;
        var claude = new FakeCodeAgent();
        claude.Script.Enqueue(r =>
        {
            var file = FlowContext.FileIn(r.WorkingDirectory, "impl");
            File.WriteAllText(file, "# skutečná předávka agenta");
            lockStream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return new CodeAgentResult(true, "sess-impl", "fallback odpověď", 0, null);
        });
        var tools = new FakeTools();
        tools.Implementers["claude"] = claude;
        var git = new FakeGit();
        git.Diffs.Enqueue("d");
        var log = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>(); // nodes log from their own threads

        try
        {
            var result = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
                new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = new FlowPlan("", [Impl("impl", "claude")]) },
                log.Enqueue, null, default);
            Assert.Equal(RunStatus.Completed, result.Status);
        }
        finally
        {
            if (lockStream is not null) await lockStream.DisposeAsync();
        }

        Assert.Contains(log, e => e.Kind == AgentEventKind.Warning && e.Text.Contains("nepřepisuji"));
        Assert.Equal("# skutečná předávka agenta", FlowContext.Read(dir.Path, "impl"));
    }
}
