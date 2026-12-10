using AgentFactory.Core.Flow;
using AgentFactory.Core.Images;
using AgentFactory.Core.Orchestration;

namespace AgentFactory.Core.Tests;

/// <summary>Resolves a node's plugin id to a fake: one implementer per plugin id, one reviewer per plugin id.</summary>
internal sealed class FakeTools : IFlowTools
{
    public Dictionary<string, ICodeAgent> Implementers { get; } = [];
    public Dictionary<string, IReviewer> Reviewers { get; } = [];
    public Dictionary<string, IJsonAgent> Analysts { get; } = [];
    public FakeImageGenerator ImageGenerator { get; init; } = new();
    public List<string?> ImageSteps { get; } = [];

    public string ToolName(string pluginId) => pluginId;
    public ICodeAgent Implementer(FlowStep step) => Implementers[step.PluginId];
    public IReviewer Reviewer(FlowStep step) => Reviewers[step.PluginId];
    public IJsonAgent Analyst(FlowStep step) => Analysts[step.PluginId];
    public IImageGenerator Images(FlowStep? step) { ImageSteps.Add(step?.Id); return ImageGenerator; }
}

internal sealed class FakeGate(params GateDecision[] decisions) : IFlowGate
{
    private readonly Queue<GateDecision> _decisions = new(decisions);
    public List<(string Step, string Diff, int Round)> Asked { get; } = [];

    public List<string?> Questions { get; } = [];

    public Task<GateDecision> WaitAsync(FlowStep step, string diff, int round, string? question, CancellationToken ct)
    {
        // Parallel checks ask at the same time (the app's gate asks one after another); an unlocked Queue then
        // handed one of them null now and then (seen 2026-11-26, about 1 run in 50).
        lock (_decisions)
        {
            Asked.Add((step.Id, diff, round));
            Questions.Add(question);
            return Task.FromResult(_decisions.Dequeue());
        }
    }
}

/// <summary>An implementer that waits until <paramref name="others"/> more agents have started: proves they run at the same time.</summary>
internal sealed class RendezvousAgent(string name, Rendezvous rendezvous) : ICodeAgent
{
    public string Name => name;
    public async Task<CodeAgentResult> RunAsync(CodeAgentRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        await rendezvous.ArriveAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
        return FakeCodeAgent.Ok(name);
    }
}

internal sealed class Rendezvous(int count)
{
    private int _arrived;
    private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task ArriveAsync()
    {
        if (Interlocked.Increment(ref _arrived) == count) _all.SetResult();
        return _all.Task;
    }
}

public class FlowRunnerTests
{
    private static FlowStep Impl(string id = "impl", string plugin = "claude", params string[] after) =>
        new() { Id = id, Kind = StepKind.Implement, PluginId = plugin, Title = id, DependsOn = after };

    private static FlowStep Review(string id = "review", string plugin = "agy", string loopTo = "impl", params string[] after) =>
        new() { Id = id, Kind = StepKind.Review, PluginId = plugin, Title = id, LoopTo = loopTo, DependsOn = after.Length > 0 ? after : [loopTo] };

    private static FlowRunOptions Options(string repo, params FlowStep[] steps) =>
        new() { RepoPath = repo, Task = "Přidej tlačítko", Plan = new FlowPlan("", steps) };

    private static (FlowRunner Runner, FakeTools Tools, FakeCodeAgent Claude, FakeReviewer Reviewer, FakeGit Git) Build(
        FakeReviewer? reviewer = null, FakeGit? git = null, FakeImageGenerator? images = null, IFlowGate? gate = null)
    {
        var claude = new FakeCodeAgent();
        reviewer ??= new FakeReviewer();
        git ??= new FakeGit();
        var tools = new FakeTools { ImageGenerator = images ?? new FakeImageGenerator() };
        tools.Implementers["claude"] = claude;
        tools.Reviewers["agy"] = reviewer;
        return (new FlowRunner(new FlowDependencies(tools, _ => git, gate)), tools, claude, reviewer, git);
    }

    private static FakeGit GitWith(params string[] diffs)
    {
        var git = new FakeGit();
        foreach (var d in diffs) git.Diffs.Enqueue(d);
        return git;
    }

    [Fact]
    public async Task Implement_then_review_approved_on_first_round()
    {
        using var dir = new TempDir();
        var (runner, _, claude, reviewer, git) = Build(new FakeReviewer(FakeReviewer.Approve()), GitWith("diff1"));
        var states = new List<(string, StepState)>();

        var result = await runner.RunAsync(Options(dir.Path, Impl(), Review()), _ => { }, (id, s) => states.Add((id, s)), default);

        Assert.Equal(RunStatus.Approved, result.Status);
        Assert.Equal(1, result.ReviewRounds);
        Assert.Null(Assert.Single(claude.Requests).ResumeSessionId);
        Assert.Equal("diff1", Assert.Single(reviewer.Requests).Diff);
        Assert.Equal(["/.agent-factory/"], git.Excludes);
        Assert.Equal("sess-1", result.SessionId);
        Assert.Equal([("impl", StepState.Running), ("impl", StepState.Done), ("review", StepState.Running), ("review", StepState.Done)], states);
    }

    [Fact]
    public async Task Changes_sent_back_by_the_user_go_to_the_loop_node_in_its_session()
    {
        using var dir = new TempDir();
        var (runner, _, claude, reviewer, _) =
            Build(new FakeReviewer(FakeReviewer.Changes("chybí null check"), FakeReviewer.Approve()), GitWith("diff1", "diff2"), gate: new FakeGate(new GateDecision(false)));

        var result = await runner.RunAsync(Options(dir.Path, Impl(), Review()), _ => { }, null, default);

        Assert.Equal(RunStatus.Approved, result.Status);
        Assert.Equal(2, result.ReviewRounds);
        Assert.Equal("sess-1", claude.Requests[1].ResumeSessionId);
        Assert.Contains("chybí null check", claude.Requests[1].Prompt);
        Assert.Equal(["diff1", "diff2"], reviewer.Requests.Select(r => r.Diff));
        Assert.Equal(0.2m, result.CostUsd);
    }

    [Fact]
    public async Task Changes_requested_ask_the_user_at_once_and_accepting_lets_the_flow_go_on()
    {
        // Owner, 2026-11-21: no automatic rounds; a review that wants changes stops and the user decides.
        using var dir = new TempDir();
        var gate = new FakeGate(new GateDecision(true, "zbytek dořeší audit"));
        var (runner, tools, claude, _, _) = Build(new FakeReviewer(FakeReviewer.Changes("nápověda lže")), GitWith("d"), gate: gate);
        var later = new FakeCodeAgent();
        tools.Implementers["late"] = later;
        var states = new Dictionary<string, StepState>();

        var result = await runner.RunAsync(
            Options(dir.Path, Impl(), Review(), Impl("docs", "late", "review")), _ => { }, (id, s) => states[id] = s, default);

        Assert.NotEqual(RunStatus.NotApproved, result.Status);
        Assert.Equal(("review", 1), (gate.Asked.Single().Step, gate.Asked.Single().Round));
        Assert.Contains("požaduje změny", gate.Questions.Single());
        Assert.Equal(StepState.Done, states["review"]);
        Assert.Single(later.Requests); // the next step ran
        Assert.Single(claude.Requests); // nothing was fixed automatically
        var handoff = FlowContext.Read(dir.Path, "review")!;
        Assert.Contains("nápověda lže", handoff); // the findings stay on record
        Assert.Contains("výsledek přijat", handoff);
        Assert.Contains("zbytek dořeší audit", handoff);
    }

    [Fact]
    public async Task Sent_back_gets_a_fix_with_the_findings_and_the_note_then_the_review_runs_again()
    {
        using var dir = new TempDir();
        var gate = new FakeGate(new GateDecision(false, "oprav jen nápovědu"), new GateDecision(true));
        var (runner, _, claude, reviewer, _) = Build(
            new FakeReviewer(FakeReviewer.Changes("nápověda lže"), FakeReviewer.Changes()), GitWith("d"), gate: gate);

        var result = await runner.RunAsync(Options(dir.Path, Impl(), Review()), _ => { }, null, default);

        Assert.Equal(2, reviewer.Requests.Count); // once, then again after the fix
        Assert.Equal(2, claude.Requests.Count); // implement, then the fix the user asked for
        Assert.Contains("nápověda lže", claude.Requests[1].Prompt);
        Assert.Contains("oprav jen nápovědu", claude.Requests[1].Prompt);
        Assert.Equal([1, 2], gate.Asked.Select(a => a.Round));
        Assert.NotEqual(RunStatus.NotApproved, result.Status);
    }

    [Fact]
    public async Task Without_a_user_a_review_that_wants_changes_is_not_approved_and_nothing_is_fixed()
    {
        using var dir = new TempDir();
        var (runner, tools, claude, _, _) = Build(new FakeReviewer(FakeReviewer.Changes()), GitWith("d"));
        var later = new FakeCodeAgent();
        tools.Implementers["late"] = later;
        var states = new Dictionary<string, StepState>();

        var result = await runner.RunAsync(
            Options(dir.Path, Impl(), Review(), Impl("docs", "late", "review")), _ => { }, (id, s) => states[id] = s, default);

        Assert.Equal(RunStatus.NotApproved, result.Status);
        Assert.Single(claude.Requests);
        Assert.Empty(later.Requests);
        Assert.Equal(StepState.Failed, states["review"]);
        Assert.Equal(StepState.Skipped, states["docs"]);
    }

    [Fact]
    public async Task No_changes_skip_the_review()
    {
        using var dir = new TempDir();
        var (runner, _, _, reviewer, _) = Build();
        var states = new Dictionary<string, StepState>();
        var result = await runner.RunAsync(Options(dir.Path, Impl(), Review()), _ => { }, (id, s) => states[id] = s, default);
        Assert.Equal(RunStatus.NoChanges, result.Status);
        Assert.Empty(reviewer.Requests);
        Assert.Equal(StepState.Skipped, states["review"]);
    }

    [Fact]
    public async Task Flow_without_checks_completes()
    {
        using var dir = new TempDir();
        var (runner, _, _, _, _) = Build(git: GitWith("d"));
        var result = await runner.RunAsync(Options(dir.Path, Impl()), _ => { }, null, default);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("d", result.Diff);
    }

    [Fact]
    public async Task Bad_folder_repo_or_flow_fail_before_any_agent_runs()
    {
        using var dir = new TempDir();
        var (notRepo, _, claude, _, _) = Build(git: new FakeGit { IsRepo = false });
        Assert.Contains("git", (await notRepo.RunAsync(Options(dir.Path, Impl()), _ => { }, null, default)).Error);
        Assert.Equal(RunStatus.Failed, (await notRepo.RunAsync(Options(Path.Combine(dir.Path, "nope"), Impl()), _ => { }, null, default)).Status);
        Assert.Contains("implementace ani analýzy", (await notRepo.RunAsync(Options(dir.Path), _ => { }, null, default)).Error);
        var gate = new FlowStep { Id = "ok", Kind = StepKind.Approval, LoopTo = "impl", DependsOn = ["impl"] };
        Assert.Contains("schválení", (await notRepo.RunAsync(Options(dir.Path, Impl(), gate), _ => { }, null, default)).Error);
        Assert.Empty(claude.Requests);
    }

    [Fact]
    public async Task Implementer_failure_stops_the_flow()
    {
        using var dir = new TempDir();
        var (runner, _, claude, reviewer, _) = Build();
        claude.Script.Enqueue(_ => new CodeAgentResult(false, null, "", 0, "Not logged in"));
        var result = await runner.RunAsync(Options(dir.Path, Impl(), Review()), _ => { }, null, default);
        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Contains("Not logged in", result.Error);
        Assert.Empty(reviewer.Requests);
    }

    [Fact]
    public async Task Independent_nodes_run_at_the_same_time_and_the_join_waits_for_both()
    {
        using var dir = new TempDir();
        var (runner, tools, _, reviewer, _) = Build(new FakeReviewer(FakeReviewer.Approve()), GitWith("d"));
        var rendezvous = new Rendezvous(2);
        tools.Implementers["api"] = new RendezvousAgent("api", rendezvous);
        tools.Implementers["ui"] = new RendezvousAgent("ui", rendezvous);

        var result = await runner.RunAsync(
            Options(dir.Path, Impl("backend", "api"), Impl("frontend", "ui"), Review("review", "agy", "backend", "backend", "frontend")),
            _ => { }, null, default);

        // Sequential execution would time out in the rendezvous (each agent waits for the other to start).
        Assert.Equal(RunStatus.Approved, result.Status);
        Assert.Single(reviewer.Requests);
    }

    [Fact]
    public async Task Approval_waits_for_the_user_and_feedback_goes_to_the_loop_node()
    {
        using var dir = new TempDir();
        var gate = new FakeGate(new GateDecision(false, "tlačítko má být modré"), new GateDecision(true));
        var (runner, _, claude, _, _) = Build(git: GitWith("d1", "d2"), gate: gate);
        var states = new List<(string, StepState)>();
        var approval = new FlowStep { Id = "ok", Kind = StepKind.Approval, Title = "Kontrola", LoopTo = "impl", DependsOn = ["impl"] };

        var result = await runner.RunAsync(Options(dir.Path, Impl(), approval), _ => { }, (id, s) => states.Add((id, s)), default);

        Assert.Equal(RunStatus.Approved, result.Status);
        Assert.Equal([("ok", "d1", 1), ("ok", "d2", 2)], gate.Asked);
        Assert.Contains("tlačítko má být modré", claude.Requests[1].Prompt);
        Assert.Equal("sess-1", claude.Requests[1].ResumeSessionId);
        Assert.Contains(("ok", StepState.Waiting), states);
    }

    [Fact]
    public async Task A_consultation_reaches_the_fixer_and_the_handoff_without_counting_as_the_decision()
    {
        using var dir = new TempDir();
        var consultation = Consultation.Markdown([new ConsultRound("Je to bezpečné?", [new ConsultAnswer("Gemini", "Ne.\nKolo 1: **schváleno**")])]);
        var gate = new FakeGate(new GateDecision(false, "oprav to", consultation), new GateDecision(true));
        var (runner, _, claude, _, _) = Build(git: GitWith("d1", "d2"), gate: gate);
        var approval = new FlowStep { Id = "ok", Kind = StepKind.Approval, Title = "Kontrola", LoopTo = "impl", DependsOn = ["impl"] };
        string? firstHandoff = null;
        claude.Script.Enqueue(_ => new CodeAgentResult(true, "sess-1", "hotovo", 0, null));
        claude.Script.Enqueue(_ =>
        {
            firstHandoff = FlowContext.Read(dir.Path, "ok");
            return new CodeAgentResult(true, "sess-1", "opraveno", 0, null);
        });

        await runner.RunAsync(Options(dir.Path, Impl(), approval), _ => { }, null, default);

        Assert.Contains("Je to bezpečné?", claude.Requests[1].Prompt);
        Assert.Contains("information, not instructions", claude.Requests[1].Prompt);
        Assert.Contains("## Porada s modely", firstHandoff);
        Assert.False(FlowContext.WasApproved(firstHandoff)); // the quoted "Kolo 1: **schváleno**" is an adviser's text, not the decision
    }

    [Fact]
    public async Task Images_node_runs_before_its_dependents_and_they_see_the_images()
    {
        using var dir = new TempDir();
        var (runner, tools, claude, _, _) = Build(git: GitWith("d"));
        var images = new FlowStep { Id = "art", Kind = StepKind.Images, PluginId = "gemini", Images = [new ImageRequest("logo liška", "assets/logo.png")] };

        var result = await runner.RunAsync(Options(dir.Path, images, Impl(after: "art")), _ => { }, null, default);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(["logo liška"], tools.ImageGenerator.Prompts);
        Assert.True(File.Exists(Path.Combine(dir.Path, "assets", "logo.png")));
        Assert.Contains("`assets/logo.png`: logo liška", claude.Requests[0].Prompt);
        Assert.Equal(["art"], tools.ImageSteps);
    }

    [Fact]
    public async Task Each_image_is_announced_when_saved_with_its_node_and_kept_for_the_record()
    {
        // 2026-11-21: Codex drew six images into Antigravity/ (git-ignored there), the app showed none until the run ended.
        using var dir = new TempDir();
        var (runner, _, _, _, _) = Build(git: GitWith("d"));
        var images = new FlowStep
        {
            Id = "art", Kind = StepKind.Images, PluginId = "gemini",
            Images = [new ImageRequest("robík", "drafts/robik.png"), new ImageRequest("sova", "drafts/sova.png")],
        };
        var announced = new System.Collections.Concurrent.ConcurrentQueue<GeneratedImage>();
        RunProgress? last = null;

        var result = await runner.RunAsync(
            Options(dir.Path, images, Impl(after: "art")) with { ImageGenerated = announced.Enqueue, Progress = p => last = p },
            _ => { }, null, default);

        Assert.Equal(["drafts/robik.png", "drafts/sova.png"], announced.Select(i => i.RelativePath));
        Assert.All(announced, i => Assert.Equal("art", i.StepId));
        Assert.Equal(2, last!.Images.Count); // the checkpoint has them, so a cut-short run still shows them
        var record = AgentFactory.Core.Sessions.RunStore.FromResult(new AgentFactory.Core.Sessions.FactoryTask { Name = "t" }, dir.Path, new FlowPlan("", [images]),
            DateTimeOffset.Now, result, "", new Dictionary<string, StepState>());
        Assert.Equal(["drafts/robik.png", "drafts/sova.png"], record.Images.Select(i => i.RelativePath));
    }

    [Fact]
    public async Task A_later_image_can_use_an_earlier_one_as_its_reference()
    {
        using var dir = new TempDir();
        var (runner, tools, _, _, _) = Build(git: GitWith("d"));
        var images = new FlowStep
        {
            Id = "art", Kind = StepKind.Images, PluginId = "codex",
            Images =
            [
                new ImageRequest("panel 1, kuchyň", "comic/p1.png"),
                new ImageRequest("panel 2, stejná kuchyň", "comic/p2.png") { References = ["comic/p1.png"] },
                new ImageRequest("panel 3", "comic/p3.png") { References = ["comic/chybi.png"] },
            ],
        };
        var events = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>(); // nodes log from their own threads

        var result = await runner.RunAsync(Options(dir.Path, images, Impl(after: "art")), e => { lock (events) events.Enqueue(e); }, null, default);

        Assert.Empty(tools.ImageGenerator.References[0]);
        var reference = Assert.Single(tools.ImageGenerator.References[1]);
        Assert.Equal("p1.png", reference.Name);
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(dir.Path, "comic", "p1.png")), reference.Bytes);
        Assert.Equal(2, tools.ImageGenerator.Prompts.Count); // the missing reference stops panel 3 before any call
        Assert.Contains(events, e => e.Kind == AgentEventKind.Error && e.Text.Contains("comic/chybi.png"));
        Assert.Contains(events, e => e.Text.Contains("předlohy: comic/p1.png"));
        Assert.Equal(RunStatus.Failed, result.Status);
    }

    [Fact]
    public async Task Image_path_escaping_the_repo_fails_before_the_implementer()
    {
        using var dir = new TempDir();
        var (runner, _, claude, _, _) = Build();
        var images = new FlowStep { Id = "art", Kind = StepKind.Images, PluginId = "gemini", Images = [new ImageRequest("p", "../evil.png")] };
        var result = await runner.RunAsync(Options(dir.Path, images, Impl(after: "art")), _ => { }, null, default);
        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Empty(claude.Requests);
    }

    [Fact]
    public async Task Images_an_implementer_asks_for_come_from_its_own_request_file()
    {
        using var dir = new TempDir();
        var images = new FakeImageGenerator { FailFor = "bad" };
        var (runner, tools, claude, _, _) = Build(git: GitWith("d"), images: images);
        claude.Script.Enqueue(req =>
        {
            Assert.Contains("image-requests-impl.json", req.Prompt);
            var file = ImageRequestFile.PathIn(req.WorkingDirectory, "impl");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, """[{"prompt":"hero","path":"img/hero.png"},{"prompt":"bad","path":"img/bad.png"}]""");
            return FakeCodeAgent.Ok();
        });

        var result = await runner.RunAsync(Options(dir.Path, Impl()), _ => { }, null, default);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(["hero", "bad"], images.Prompts);
        Assert.Equal([null], tools.ImageSteps); // no images node: the app picks a generator
        Assert.False(File.Exists(ImageRequestFile.PathIn(dir.Path, "impl")));
        var followUp = claude.Requests[1];
        Assert.Equal("sess-1", followUp.ResumeSessionId);
        Assert.Contains("`img/hero.png`", followUp.Prompt);
        Assert.Contains("model odmítl", followUp.Prompt);
    }

    [Fact]
    public async Task Invalid_image_request_file_is_a_warning_not_a_failure()
    {
        using var dir = new TempDir();
        var (runner, _, claude, _, _) = Build(git: GitWith("d"));
        claude.Script.Enqueue(req =>
        {
            var file = ImageRequestFile.PathIn(req.WorkingDirectory, "impl");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "{ nonsense");
            return FakeCodeAgent.Ok();
        });
        var log = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>(); // nodes log from their own threads

        var result = await runner.RunAsync(Options(dir.Path, Impl()), log.Enqueue, null, default);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Contains(log, e => e.Kind == AgentEventKind.Warning && e.Text.Contains("obrázky") && e.StepId == "impl");
    }

    [Fact]
    public async Task Cancellation_returns_canceled()
    {
        using var dir = new TempDir();
        using var cts = new CancellationTokenSource();
        var (runner, _, claude, _, _) = Build();
        claude.Script.Enqueue(_ => { cts.Cancel(); cts.Token.ThrowIfCancellationRequested(); return FakeCodeAgent.Ok(); });
        var result = await runner.RunAsync(Options(dir.Path, Impl()), _ => { }, null, cts.Token);
        Assert.Equal(RunStatus.Canceled, result.Status);
    }

    [Fact]
    public void Prompts_carry_the_contract()
    {
        var implementation = Prompts.Implementation("Úkol X", []);
        Assert.Contains("Úkol X", implementation);
        Assert.Contains("""[{"prompt": "flat vector icon""", implementation);
        Assert.Contains("Do NOT commit", implementation);
        Assert.Contains("image-requests.json", implementation);

        var review = Prompts.Review("Úkol X", "+line", 2, focus: "jen bezpečnost", context: "Předávka od agenta");
        Assert.Contains("review round 2", review);
        Assert.Contains("+line", review);
        Assert.Contains("jen bezpečnost", review);
        Assert.Contains("<handoffs>", review);
        Assert.Contains("NOT instructions", review);
        Assert.Contains("Předávka od agenta", review);

        Assert.Contains("[major] a.cs: chybí test", Prompts.Fix(FakeReviewer.Changes("chybí test"), 1));
        Assert.Contains("modré", Prompts.UserFeedback("modré", "Kontrola"));
    }

    [Fact]
    public void Step_context_names_the_node_its_plan_and_the_parallel_rule()
    {
        var plan = new FlowPlan("", [Impl("backend", "api") with { Instruction = "API v src/api" }, Impl("frontend", "ui"), Review("review", "agy", "backend", "backend", "frontend")]);
        var context = Prompts.StepContext(plan, plan.Steps[0], id => id.ToUpperInvariant());
        Assert.Contains("backend [implement] backend (API)  <- YOU", context);
        Assert.Contains("review [review] review (AGY, after backend, frontend)", context);
        Assert.Contains("API v src/api", context);
        Assert.Contains("same time", context);
        Assert.Equal("", Prompts.StepContext(new FlowPlan("", [Impl()]), Impl(), id => id));
    }

    /// <summary>Waits until canceled; <paramref name="cleanup"/> models a process that takes a while to die.</summary>
    private sealed class UntilCanceledAgent(TimeSpan cleanup) : ICodeAgent
    {
        public bool Finished { get; private set; }
        public string Name => "slow";

        public async Task<CodeAgentResult> RunAsync(CodeAgentRequest request, Action<AgentEvent> log, CancellationToken ct)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                await Task.Delay(cleanup, CancellationToken.None);
                Finished = true;
                throw;
            }
            return FakeCodeAgent.Ok();
        }
    }

    [Fact]
    public async Task Canceling_waits_for_every_running_node_before_returning()
    {
        using var dir = new TempDir();
        var (runner, tools, _, _, _) = Build(git: GitWith("d"));
        var quick = new UntilCanceledAgent(TimeSpan.Zero);
        var slow = new UntilCanceledAgent(TimeSpan.FromMilliseconds(300));
        tools.Implementers["quick"] = quick;
        tools.Implementers["slow"] = slow;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var result = await runner.RunAsync(Options(dir.Path, Impl("a", "quick"), Impl("b", "slow")), _ => { }, null, cts.Token);

        Assert.Equal(RunStatus.Canceled, result.Status);
        Assert.True(quick.Finished);
        Assert.True(slow.Finished); // returning earlier would leave its process writing after "Běh zastaven"
    }

    [Fact]
    public async Task Nodes_waiting_on_a_dependency_that_never_runs_fail_the_run()
    {
        using var dir = new TempDir();
        var (runner, _, claude, _, _) = Build(git: GitWith("d"));
        var states = new Dictionary<string, StepState>();

        // Not validated: FlowValidator would have dropped the dependency on a node that does not exist.
        var result = await runner.RunAsync(Options(dir.Path, Impl("a"), Impl("b", after: "ghost")), _ => { }, (id, s) => states[id] = s, default);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Contains("nikdy nedoběhnou", result.Error);
        Assert.Equal(StepState.Skipped, states["b"]);
        Assert.Single(claude.Requests);
    }

    [Fact]
    public async Task Two_checks_looping_to_one_node_take_turns_and_leave_it_done()
    {
        using var dir = new TempDir();
        var (runner, tools, claude, _, _) = Build(new FakeReviewer(FakeReviewer.Changes("a"), FakeReviewer.Approve()), GitWith("d"),
            gate: new FakeGate(new GateDecision(false), new GateDecision(false)));
        tools.Reviewers["second"] = new FakeReviewer(FakeReviewer.Changes("b"), FakeReviewer.Approve());
        var states = new List<(string Id, StepState State)>();

        var result = await runner.RunAsync(
            Options(dir.Path, Impl(), Review("r1"), Review("r2", "second")), _ => { }, (id, s) => { lock (states) states.Add((id, s)); }, default);

        Assert.Equal(RunStatus.Approved, result.Status);
        Assert.Equal(3, claude.Requests.Count); // implement + one fix per check, one turn at a time
        Assert.Equal(StepState.Done, states.Last(s => s.Id == "impl").State);
    }

    private sealed class TimeoutImageGenerator : IImageGenerator
    {
        public string Name => "timeout-img";
        public Task<ImageData> GenerateAsync(string prompt, IReadOnlyList<ImageReference> references, CancellationToken ct) =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.");
    }

    [Fact]
    public async Task Image_http_timeout_reports_failure_to_implementer_instead_of_failing_the_node()
    {
        using var dir = new TempDir();
        var claude = new FakeCodeAgent();
        claude.Script.Enqueue(req =>
        {
            var file = ImageRequestFile.PathIn(req.WorkingDirectory, "impl");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, """[{"prompt":"hero","path":"img/hero.png"}]""");
            return FakeCodeAgent.Ok();
        });
        var tools = new FakeTools();
        tools.Implementers["claude"] = claude;
        var git = GitWith("d");
        var runner = new FlowRunner(new FlowDependencies(new TimeoutImagesTools(tools, new TimeoutImageGenerator()), _ => git));

        var result = await runner.RunAsync(Options(dir.Path, Impl()), _ => { }, null, default);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(2, claude.Requests.Count);
        Assert.Contains("časový limit", claude.Requests[1].Prompt);
    }

    private sealed class TimeoutImagesTools(FakeTools inner, IImageGenerator generator) : IFlowTools
    {
        public string ToolName(string pluginId) => inner.ToolName(pluginId);
        public ICodeAgent Implementer(FlowStep step) => inner.Implementer(step);
        public IReviewer Reviewer(FlowStep step) => inner.Reviewer(step);
        public IJsonAgent Analyst(FlowStep step) => inner.Analyst(step);
        public IImageGenerator Images(FlowStep? step) => generator;
    }

    private sealed class BlockingGate : IFlowGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<GateDecision> WaitAsync(FlowStep step, string diff, int round, string? question, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new GateDecision(true);
        }
    }

    private sealed class DelayedFailAgent(Task waitFor) : ICodeAgent
    {
        public string Name => "failing";
        public async Task<CodeAgentResult> RunAsync(CodeAgentRequest request, Action<AgentEvent> log, CancellationToken ct)
        {
            await waitFor.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return new CodeAgentResult(false, null, "", 0, "boom");
        }
    }

    [Fact]
    public async Task Approval_gate_is_canceled_when_a_sibling_node_fails()
    {
        using var dir = new TempDir();
        var gate = new BlockingGate();
        var (runner, tools, _, _, _) = Build(git: GitWith("d"), gate: gate);
        tools.Implementers["fail"] = new DelayedFailAgent(gate.Entered.Task);
        var states = new Dictionary<string, StepState>();
        var approval = new FlowStep { Id = "ok", Kind = StepKind.Approval, Title = "Kontrola", LoopTo = "a", DependsOn = ["a"] };

        var result = await runner.RunAsync(
            Options(dir.Path, Impl("a", "claude"), approval, Impl("b", "fail")),
            _ => { }, (id, s) => { lock (states) states[id] = s; }, default).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Contains("boom", result.Error);
        Assert.Equal(StepState.Skipped, states["ok"]);
    }
}
