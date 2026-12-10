using AgentFactory.Core.Git;
using AgentFactory.Core.Images;
using AgentFactory.Core.Orchestration;

namespace AgentFactory.Core.Flow;

/// <summary>Creates the adapter for a node from the plugin it names. The app resolves plugins; tests pass fakes.</summary>
public interface IFlowTools
{
    string ToolName(string pluginId);
    ICodeAgent Implementer(FlowStep step);
    IReviewer Reviewer(FlowStep step);
    /// <summary>A read-only tool that answers with schema-enforced JSON, for an analysis node.</summary>
    IJsonAgent Analyst(FlowStep step);
    /// <summary>
    /// The image generator for an images node, or for images an implementer requests when the flow has no images
    /// node (<paramref name="step"/> null): the app then picks any connected image plugin.
    /// </summary>
    IImageGenerator Images(FlowStep? step);
}

/// <summary>Where an approval node asks the user. The UI shows the diff and waits for a decision.</summary>
public interface IFlowGate
{
    /// <param name="question">What the user decides, when it is not a plain approval node (a review out of rounds); null otherwise.</param>
    Task<GateDecision> WaitAsync(FlowStep step, string diff, int round, string? question, CancellationToken ct);
}

public sealed record FlowDependencies(
    IFlowTools Tools, Func<string, IGitWorkspace> GitFactory, IFlowGate? Gate = null, Browser.INodeBrowsers? Browsers = null);

public sealed record FlowRunOptions
{
    public required string RepoPath { get; init; }
    public required string Task { get; init; }
    public required FlowPlan Plan { get; init; }
    /// <summary>Continue a past run: its finished nodes are skipped and their handoffs restored.</summary>
    public FlowResume? Resume { get; init; }
    /// <summary>
    /// Called once the baseline is taken and again whenever a node ends, with the baseline and the tool sessions known
    /// so far. The app saves a checkpoint of the run from it, so a run cut short (app closed, crash) can still be
    /// continued. Called on a worker thread; an exception from it is ignored.
    /// </summary>
    public Action<RunProgress>? Progress { get; init; }

    /// <summary>A node's browser started (step id, DevTools address), so the app can show it live. Called on a worker thread.</summary>
    public Action<string, string>? BrowserStarted { get; init; }

    /// <summary>
    /// An image an images node (or an implementer's request) just saved. Called on a worker thread. Needed because a
    /// repository may ignore its drafts folder (bubududu-game ignores `Antigravity/**/*.png`), so the image is in no diff.
    /// </summary>
    public Action<GeneratedImage>? ImageGenerated { get; init; }

    /// <summary>Wait for a plan window to reset before a tool goes over the threshold (2026-11-22); null = never wait.</summary>
    public LimitPause? LimitPause { get; init; }

    /// <summary>
    /// Step-by-step mode ("mlha války", owner 2026-12-10). Non-null: the next layer of nodes starts only once every
    /// running node has ended and this check has answered, with the plan to go on with (only nodes that have not run
    /// may differ; <see cref="StepwiseFlow.Merge"/>) or null to stop. Nothing is retried: a review that wants changes and a
    /// gate the user declines end their node as done, with the problem in <see cref="StepwiseLayer.Problems"/>, and
    /// the check turns it into a deviation. Called on a worker thread.
    /// </summary>
    public Func<StepwiseLayer, CancellationToken, Task<FlowPlan?>>? AfterLayer { get; init; }
}

/// <summary>
/// Runs a <see cref="FlowPlan"/> as a graph: every node whose dependencies are done starts, so independent nodes run
/// at the same time. Implement nodes keep their session; a review or approval that asks for changes sends them to
/// its <see cref="FlowStep.LoopTo"/> node, which fixes in the same session, then the check repeats. One run per
/// session at a time (a lock per node), so two checks looping to the same node take turns. When a node fails,
/// running nodes finish, nothing new starts. Nothing is ever committed; the human commits.
/// </summary>
public sealed class FlowRunner(FlowDependencies deps)
{
    private FlowDependencies Deps { get; } = deps;

    /// <summary>Skipped counts as done for dependants (a review with nothing to review).</summary>
    /// <summary>Declined: the user decided at a plain approval gate not to go on; the node is done, nothing starts after it.</summary>
    private enum Outcome { Done, Skipped, Failed, NotApproved, Declined }

    private sealed class StepSession(FlowStep step, ICodeAgent agent)
    {
        public FlowStep Step { get; } = step;
        public ICodeAgent Agent { get; } = agent;
        public string? SessionId { get; set; }
        /// <summary>The agent's last answer; becomes the handoff if the agent did not write one.</summary>
        public string LastText { get; set; } = "";
        public SemaphoreSlim Turn { get; } = new(1, 1);
        /// <summary>Fixes sent to this node and not finished yet; guarded by <see cref="Shared.Lock"/>.</summary>
        public int ActiveFixes { get; set; }
        /// <summary>A fix round failed; a sibling fix finishing later must not show the node as done again.</summary>
        public bool FixFailed { get; set; }
    }

    /// <summary>State shared by nodes running at the same time; every access goes through the lock.</summary>
    private sealed class Shared
    {
        public readonly object Lock = new();
        public readonly List<GeneratedImage> Images = [];
        public readonly Dictionary<string, StepSession> Sessions = [];
        public string? LastSession;
        public decimal Cost;
        /// <summary>What each node's tools reported spending (step id → sum).</summary>
        public readonly Dictionary<string, TokenUsage> Usage = [];
        public ReviewResult? LastReview;
        public int Rounds;
        public bool Checked;
        public bool Analysed;
        public string? Error;
        /// <summary>Step-by-step runs: what went wrong in a node that still ended as done (see <see cref="FlowRunOptions.AfterLayer"/>).</summary>
        public readonly Dictionary<string, string> Problems = [];
    }

    public async Task<RunResult> RunAsync(
        FlowRunOptions options,
        Action<AgentEvent> log,
        Action<string, StepState>? onStep,
        CancellationToken ct)
    {
        var shared = new Shared();
        var plan = options.Plan;
        var diff = "";
        GitBaseline? runBaseline = null;
        var resume = options.Resume;
        // Only nodes of this plan, and only those whose every dependency is skipped too (the builder ensures it;
        // a hand-made resume must not let a node run before something it depends on).
        var resumed = new HashSet<string>();
        if (resume is not null)
            // Lazy, in plan order: a step is checked after its dependencies were (or were not) added.
            foreach (var step in plan.Steps.Where(s => resume.Done.Contains(s.Id) && s.DependsOn.All(resumed.Contains)))
                resumed.Add(step.Id);

        Dictionary<string, string> SessionsSoFar() // under shared.Lock
        {
            var sessions = shared.Sessions
                .Where(s => !string.IsNullOrEmpty(s.Value.SessionId))
                .ToDictionary(s => s.Key, s => s.Value.SessionId!);
            // A skipped implement node keeps the session it had, so Historie still offers to continue it.
            if (resume is not null)
                foreach (var (id, session) in resume.Sessions)
                    if (resumed.Contains(id)) sessions.TryAdd(id, session);
            return sessions;
        }

        RunResult Result(RunStatus status, string? error = null)
        {
            lock (shared.Lock)
            {
                // Every Claude call now reports its price, reviews and analyses included; implementers' own cost
                // (shared.Cost) is the fallback for agents that report a price only in their result.
                var reported = shared.Usage.Values.Where(u => u.CostUsd is not null).Sum(u => u.CostUsd!.Value);
                return new(status, shared.Rounds, shared.LastReview, shared.Images.ToList(), diff, shared.LastSession,
                    reported > 0 ? reported : shared.Cost, error)
                {
                    NodeSessions = SessionsSoFar(),
                    NodeUsage = new Dictionary<string, TokenUsage>(shared.Usage),
                    Baseline = runBaseline,
                };
            }
        }

        void Checkpoint()
        {
            if (options.Progress is not { } progress) return;
            RunProgress now;
            lock (shared.Lock) now = new(runBaseline, SessionsSoFar()) { NodeUsage = new Dictionary<string, TokenUsage>(shared.Usage), Images = shared.Images.ToList() };
            try { progress(now); }
            catch (Exception) { /* a checkpoint that cannot be saved must not fail the run */ }
        }

        var repo = Path.GetFullPath(options.RepoPath);
        if (!Directory.Exists(repo)) return Result(RunStatus.Failed, $"Složka neexistuje: {repo}");
        if (string.IsNullOrWhiteSpace(options.Task)) return Result(RunStatus.Failed, "Zadání je prázdné.");
        if (plan.Steps.All(s => s.Kind is not (StepKind.Implement or StepKind.Analysis)))
            return Result(RunStatus.Failed, "Flow nemá žádný uzel implementace ani analýzy.");
        if (plan.Steps.Any(s => s.Kind == StepKind.Approval && !resumed.Contains(s.Id)) && Deps.Gate is null)
            return Result(RunStatus.Failed, "Flow má uzel schválení, ale aplikace nemá jak se zeptat.");

        try
        {
            var git = Deps.GitFactory(repo);
            if (!await git.IsRepositoryAsync(ct))
                return Result(RunStatus.Failed, "Cílová složka není git repozitář. Review potřebuje diff, spusť v ní nejdřív `git init`.");

            await git.EnsureLocalExcludeAsync($"/{RepoPaths.WorkDir}/", ct);
            // A resumed run diffs against the first run's start, so its earlier changes stay in the diff and reviews.
            var baseline = resumed.Count > 0 && resume!.Baseline is { } earlier ? earlier : await git.CaptureBaselineAsync(ct);
            runBaseline = baseline;
            await FlowContext.StartRunAsync(repo, options.Task, plan, Deps.Tools.ToolName, ct);
            Log(log, AgentRole.Orchestrator, AgentEventKind.Info,
                $"Start v {repo} (baseline {Short(baseline.TreeIsh)}). Flow: {Czech.Count(plan.Steps.Count, "uzel", "uzly", "uzlů")}, "
                + $"{Czech.Count(plan.Layers().Values.DefaultIfEmpty(0).Max() + 1, "vrstva", "vrstvy", "vrstev")}. Kontext si uzly předávají v {FlowContext.Folder}/.");

            using var gateCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var context = new RunContext(this, options, repo, git, baseline, shared, log, onStep, gateCts.Token);

            // Scheduler: start everything whose dependencies are done; on a failure, start nothing new.
            var done = new HashSet<string>();
            var pending = plan.Steps.ToList();
            if (resumed.Count > 0)
            {
                foreach (var step in plan.Steps.Where(s => resumed.Contains(s.Id)))
                {
                    if (resume!.Handoffs.TryGetValue(step.Id, out var handoff) && FlowContext.IsSafeId(step.Id))
                        await FlowContext.WriteAsync(repo, step.Id, handoff, ct);
                    done.Add(step.Id);
                    pending.Remove(step);
                    onStep?.Invoke(step.Id, StepState.Done);
                    lock (shared.Lock)
                    {
                        shared.Analysed |= step.Kind == StepKind.Analysis;
                        shared.Checked |= step.Kind is StepKind.Review or StepKind.Approval;
                    }
                }
                Log(log, AgentRole.Orchestrator, AgentEventKind.Info,
                    $"Pokračuji v běhu {resume!.FromRunId}: hotové uzly {string.Join(", ", resumed)} se přeskočí (jejich předávky jsou zpět v {FlowContext.Folder}/), "
                    + (pending.Count == 0 ? "nic dalšího nezbývá." : $"znovu poběží {string.Join(", ", pending.Select(s => s.Id))}."));
            }
            Checkpoint();
            var running = new Dictionary<Task<Outcome>, FlowStep>();
            var finishedLayer = new List<FlowStep>();
            var stopped = false;
            var notApproved = false;
            var declined = false;
            while (true)
            {
                // Canceled just as a node finished: start nothing new; the running ones end with the cancellation.
                if (!stopped && !ct.IsCancellationRequested && options.AfterLayer is { } check && running.Count == 0 && finishedLayer.Count > 0)
                {
                    // Step by step: the layer has ended; the check reveals (or the user re-plans) what comes next.
                    var layer = await LayerAsync(plan, finishedLayer, done, shared, git, baseline, ct);
                    finishedLayer.Clear();
                    var next = await check(layer, ct);
                    if (next is null)
                    {
                        stopped = declined = true;
                        Log(log, AgentRole.Orchestrator, AgentEventKind.Info, "Běh ukončen po kontrole kroku; další uzly se nespustí.");
                    }
                    else
                    {
                        plan = StepwiseFlow.Merge(plan, next, done);
                        pending = plan.Steps.Where(s => !done.Contains(s.Id)).ToList();
                        context.Plan = plan;
                        await FlowContext.WriteFlowAsync(repo, options.Task, plan, Deps.Tools.ToolName, ct);
                    }
                }
                if (!stopped && !ct.IsCancellationRequested && (options.AfterLayer is null || running.Count == 0))
                {
                    foreach (var step in pending.Where(s => s.DependsOn.All(done.Contains)).ToList())
                    {
                        pending.Remove(step);
                        running[context.RunNodeAsync(step, ct)] = step;
                    }
                }
                if (running.Count == 0) break;

                var finished = await Task.WhenAny(running.Keys);
                var node = running[finished];
                running.Remove(finished);
                Outcome outcome;
                try
                {
                    outcome = await finished; // rethrows cancellation
                }
                catch (OperationCanceledException)
                {
                    // Canceled: the other nodes are being canceled too. Wait until their processes are gone, so
                    // nothing still writes into the repository or logs after the run says it stopped.
                    await DrainAsync(running.Keys);
                    throw;
                }
                Checkpoint(); // the node's handoff and session are final now
                if (outcome is Outcome.Done or Outcome.Skipped) { done.Add(node.Id); finishedLayer.Add(node); continue; }
                stopped = true;
                if (outcome == Outcome.Declined)
                {
                    declined = true;
                    // The user's decision, not a failure: finish what runs, start nothing after the gate.
                    if (running.Count > 0)
                        Log(log, AgentRole.Orchestrator, AgentEventKind.Info, "Dokončuji běžící uzly, další se podle tvého rozhodnutí nespustí.");
                    continue;
                }
                notApproved |= outcome == Outcome.NotApproved;
                // Do not keep an approval node waiting for the user once another node has already failed the run.
                await gateCts.CancelAsync();
                if (running.Count > 0)
                    Log(log, AgentRole.Orchestrator, AgentEventKind.Warning, "Dokončuji běžící uzly, další se už nespustí.");
            }
            foreach (var rest in pending) onStep?.Invoke(rest.Id, StepState.Skipped);
            ct.ThrowIfCancellationRequested(); // the last node finished as the user canceled: still "stopped"

            // Nodes left over without a failure: their dependencies can never finish (a cycle or a missing node; the
            // validator repairs both, so only a plan that skipped it gets here). Not a success.
            var blocked = !stopped && pending.Count > 0
                ? $"Uzly {string.Join(", ", pending.Select(s => s.Id))} čekají na závislosti, které nikdy nedoběhnou (cyklus nebo neexistující uzel)."
                : null;
            if (blocked is not null) Log(log, AgentRole.Orchestrator, AgentEventKind.Error, blocked);

            diff = await git.DiffSinceAsync(baseline, ct);
            string? error;
            lock (shared.Lock) error = shared.Error ?? blocked;
            if (error is not null) return Result(RunStatus.Failed, error);
            if (notApproved)
            {
                Log(log, AgentRole.Orchestrator, AgentEventKind.Warning, "Výsledek nebyl schválen; je v pracovní složce, zkontroluj ho ručně.");
                return Result(RunStatus.NotApproved);
            }
            if (diff.Length == 0)
            {
                bool analysed;
                lock (shared.Lock) analysed = shared.Analysed;
                if (analysed)
                {
                    // An analysis flow is not supposed to change code: its result is the reports.
                    Log(log, AgentRole.Orchestrator, AgentEventKind.Success,
                        $"Hotovo. Kód se neměnil; reporty analýz jsou v předávkách ({FlowContext.Folder}/) a v Historii.");
                    return Result(RunStatus.Completed);
                }
                Log(log, AgentRole.Orchestrator, AgentEventKind.Warning, "Flow nic nezměnil.");
                return Result(RunStatus.NoChanges);
            }
            bool wasChecked;
            lock (shared.Lock) wasChecked = shared.Checked;
            // A declined gate is the user's decision, not a failure, but the run is then not "approved" either: the check
            // counted before the user said no (agy code review L-4).
            return Result(wasChecked && !declined ? RunStatus.Approved : RunStatus.Completed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Log(log, AgentRole.Orchestrator, AgentEventKind.Warning, "Běh zastaven.");
            return Result(RunStatus.Canceled);
        }
        catch (Exception ex)
        {
            Log(log, AgentRole.Orchestrator, AgentEventKind.Error, ex.Message);
            return Result(RunStatus.Failed, ex.Message);
        }
    }

    private static async Task<StepwiseLayer> LayerAsync(
        FlowPlan plan, List<FlowStep> finished, HashSet<string> done, Shared shared, IGitWorkspace git, GitBaseline baseline, CancellationToken ct)
    {
        var diff = await git.DiffSinceAsync(baseline, ct);
        Dictionary<string, string> problems;
        lock (shared.Lock) problems = finished.Where(s => shared.Problems.ContainsKey(s.Id)).ToDictionary(s => s.Id, s => shared.Problems[s.Id]);
        var order = plan.Steps.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i);
        return new StepwiseLayer(plan, finished.OrderBy(s => order.GetValueOrDefault(s.Id)).ToList(), new HashSet<string>(done), problems, diff);
    }

    /// <summary>Waits for nodes that are still running; their own outcome no longer matters (the run is stopping).</summary>
    private static async Task DrainAsync(IEnumerable<Task<Outcome>> running)
    {
        try
        {
            await Task.WhenAll(running);
        }
        catch (Exception)
        {
            // Every one of them is expected to end canceled.
        }
    }

    /// <summary>Everything one run's nodes share; one instance per <see cref="RunAsync"/>.</summary>
    private sealed class RunContext(
        FlowRunner runner,
        FlowRunOptions options,
        string repo,
        IGitWorkspace git,
        GitBaseline baseline,
        Shared shared,
        Action<AgentEvent> log,
        Action<string, StepState>? onStep,
        CancellationToken gateCt) : IDisposable
    {
        private readonly IFlowTools _tools = runner.Deps.Tools;
        private IImageGenerator? _onDemand;
        private readonly Lock _imagesLock = new();

        /// <summary>Called once every node has ended (<see cref="RunAsync"/> drains them first).</summary>
        public void Dispose() { /* nothing left to release since _imagesLock became a Lock */ }

        /// <summary>The plan as it runs; a step-by-step run replaces it between layers.</summary>
        public FlowPlan Plan { get; set; } = options.Plan;

        private bool Stepwise => options.AfterLayer is not null;

        /// <summary>Step-by-step runs: the node ends as done, and the check after its layer sees the problem as a deviation.</summary>
        private void Problem(FlowStep step, string problem)
        {
            lock (shared.Lock) shared.Problems[step.Id] = problem;
        }

        public async Task<Outcome> RunNodeAsync(FlowStep step, CancellationToken ct)
        {
            await Task.Yield(); // let the scheduler start sibling nodes before this one does any work
            onStep?.Invoke(step.Id, StepState.Running);
            var stepLog = Counted(WithStep(log, step.Id), step.Id);
            var windowBefore = await WindowAsync(step, ct);
            try
            {
                var outcome = step.Kind switch
                {
                    StepKind.Images => await ImagesAsync(step, stepLog, ct),
                    StepKind.Implement => await ImplementAsync(step, stepLog, ct),
                    StepKind.Review => await ReviewAsync(step, stepLog, ct),
                    StepKind.Analysis => await AnalysisAsync(step, stepLog, ct),
                    _ => await ApprovalAsync(step, stepLog, ct),
                };
                if (outcome == Outcome.Done) onStep?.Invoke(step.Id, StepState.Done);
                return outcome;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                onStep?.Invoke(step.Id, StepState.Failed);
                throw;
            }
            catch (OperationCanceledException) when (gateCt.IsCancellationRequested)
            {
                // Another node failed while this one waited for a limit reset (WaitForLimitAsync): it never started.
                onStep?.Invoke(step.Id, StepState.Skipped);
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, $"{step.Title}: čekání na reset limitu zrušeno, jiný uzel ve flow selhal.");
                return Outcome.Skipped;
            }
            catch (Exception ex)
            {
                return Fail(step, ex.Message);
            }
            finally
            {
                var windowAfter = await WindowAsync(step, ct);
                TokenUsage? spent;
                lock (shared.Lock)
                {
                    // Only a node whose tool reported spending gets a window: one that never called its tool spent nothing.
                    if (shared.Usage.GetValueOrDefault(step.Id) is { } reported)
                        shared.Usage[step.Id] = reported.WithWindow(windowBefore, windowAfter);
                    spent = shared.Usage.GetValueOrDefault(step.Id);
                }
                if (spent is { IsEmpty: false })
                    Log(log, AgentRole.Orchestrator, AgentEventKind.Info, $"Spotřeba uzlu: {spent.Describe()}", step.Id);
            }
        }

        /// <summary>
        /// The node's plan window as the limit monitor knows it now, asked fresh first from a tool that reports only on
        /// request (agy's <c>/usage</c>; the app throttles it). Measures what a node moved the window
        /// (<see cref="TokenUsage.WithWindow"/>) for the spending estimate; a failure only leaves the last known state.
        /// </summary>
        private async Task<PlanLimits?> WindowAsync(FlowStep step, CancellationToken ct)
        {
            if (options.LimitPause is not { } pause || string.IsNullOrEmpty(step.PluginId)) return null;
            if (pause.Refresh is { } refresh && !ct.IsCancellationRequested)
            {
                try { await refresh(step.PluginId, ct); }
                catch (Exception) { /* measuring is a nicety: the last known window stands, and a cancel must not escape a finally */ }
            }
            return pause.Monitor.Latest(LimitPause.KeyFor(step.PluginId, step.Model));
        }

        /// <summary>Passes the plan windows a tool reports to the limit monitor, under the tool that reported them.</summary>
        private Action<AgentEvent> Watched(Action<AgentEvent> stepLog, string limitKey) => evt =>
        {
            // Under the same key the pause reads (agy code review L-2); for Claude and Codex that is the plugin itself.
            if (evt.Usage?.LimitsLast is { } limits) options.LimitPause?.Monitor.Report(limitKey, limits);
            stepLog(evt);
        };

        /// <summary>
        /// Holds the node while its tool has a plan window at or over the threshold (<see cref="LimitPause"/>): the node
        /// shows "čeká na reset limitu", looks again every minute (the user may switch the pause off, the window resets)
        /// and goes on by itself. Canceling the run ends the wait.
        /// </summary>
        private async Task WaitForLimitAsync(FlowStep step, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            if (options.LimitPause is not { } pause || string.IsNullOrEmpty(step.PluginId)) return;
            var key = LimitPause.KeyFor(step.PluginId, step.Model);
            var waited = false;
            // A sibling that fails cancels gateCt: a node waiting hours for a reset must not then start on a failed run
            // (agy code review H-3). RunNodeAsync turns that cancellation into "skipped".
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct, gateCt);
            ct = wake.Token;
            while (await BlockingAsync(pause, step.PluginId, key, ct) is { } wait)
            {
                if (!waited)
                {
                    waited = true;
                    onStep?.Invoke(step.Id, StepState.WaitingForLimit);
                    Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning,
                        $"{_tools.ToolName(step.PluginId)}: {wait.Describe(pause.Threshold() ?? wait.Used)}. Uzel čeká na reset, pak pokračuje sám.");
                }
                var left = wait.ResetsAt - pause.Now() + pause.AfterReset;
                await pause.Delay(TimeSpan.FromTicks(Math.Clamp(left.Ticks, 0, pause.CheckEvery.Ticks)), ct);
            }
            if (!waited) return;
            onStep?.Invoke(step.Id, StepState.Running);
            Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Info, $"{_tools.ToolName(step.PluginId)}: limit pod prahem, uzel pokračuje.");
        }

        private static async Task<LimitWait?> BlockingAsync(LimitPause pause, string pluginId, string key, CancellationToken ct)
        {
            if (pause.Threshold() is null) return null; // switched off: no need to ask any tool
            if (pause.Refresh is { } refresh)
            {
                // Asking a tool for its windows is a nicety: a failure keeps the last known state (agy code review M-19).
                try { await refresh(pluginId, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* last known windows decide */ }
            }
            return pause.Blocking(key);
        }

        /// <summary>Adds every usage report of a node's tools to that node's total (<see cref="RunResult.NodeUsage"/>).</summary>
        private Action<AgentEvent> Counted(Action<AgentEvent> stepLog, string stepId) => evt =>
        {
            if (evt.Usage is { } usage)
                lock (shared.Lock) shared.Usage[stepId] = shared.Usage.TryGetValue(stepId, out var sum) ? sum.Add(usage) : usage;
            stepLog(evt);
        };

        private Outcome Fail(FlowStep step, string error)
        {
            lock (shared.Lock) shared.Error ??= error;
            onStep?.Invoke(step.Id, StepState.Failed);
            Log(log, AgentRole.Orchestrator, AgentEventKind.Error, error, step.Id);
            return Outcome.Failed;
        }

        private async Task<Outcome> ImagesAsync(FlowStep step, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            await WaitForLimitAsync(step, stepLog, ct);
            if (step.Images.Count == 0)
            {
                Log(stepLog, AgentRole.Images, AgentEventKind.Info, $"{_tools.ToolName(step.PluginId)} generuje obrázky, o které si implementace řekne.");
                return Outcome.Done;
            }
            IImageGenerator? generator = null;
            foreach (var request in step.Images)
            {
                var (image, error) = await TryGenerateAsync(repo, step.Id, request, () => generator ??= _tools.Images(step), stepLog, ct);
                if (image is null) return Fail(step, $"Obrázek {request.OutputPath}: {error}");
                lock (shared.Lock) shared.Images.Add(image);
                Announce(image);
            }
            List<GeneratedImage> mine;
            lock (shared.Lock) mine = shared.Images.Where(i => i.StepId == step.Id).ToList(); // this node's, not the run's (agy review L-3)
            await HandoffAsync(step, FlowContext.ImagesMarkdown(step, mine), stepLog, ct);
            return Outcome.Done;
        }

        private async Task<Outcome> ImplementAsync(FlowStep step, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            var session = new StepSession(step, _tools.Implementer(step));
            lock (shared.Lock) shared.Sessions[step.Id] = session;
            Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Info, $"{session.Agent.Name} · {step.Title}…");

            var checkers = Plan.Steps.Where(s => s.HasLoop && s.LoopTo == step.Id)
                .Select(s => s.Kind == StepKind.Approval ? "the user" : _tools.ToolName(s.PluginId)).Distinct().ToList();
            List<GeneratedImage> imagesSoFar;
            lock (shared.Lock) imagesSoFar = shared.Images.ToList();
            var prompt = Prompts.Implementation(
                options.Task, imagesSoFar,
                checkers.Count > 0 ? string.Join(", ", checkers) : "a later step, if any",
                Prompts.StepContext(Plan, step, _tools.ToolName),
                step.Id)
                + "\n" + FlowContext.Briefing(repo, Plan, step)
                + "\n" + FlowContext.HandoffRules(step, FlowContext.Readers(Plan, step.Id))
                + (options.Resume?.Interrupted.TryGetValue(step.Id, out var why) == true ? "\n" + Prompts.Interrupted(why, step.Id) : "");
            if (step.UsesBrowser) prompt += await BrowserPromptAsync(step, stepLog, ct);
            var sources = FlowContext.Sources(Plan, step.Id);
            Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Info, sources.Count == 0
                ? "Nová session (cold) s flow.md."
                : $"Nová session (cold) s flow.md a předávkami: {string.Join(", ", sources.Select(s => s.Id + ".md"))}.");

            var error = await RunAgentAsync(session, prompt, stepLog, ct);
            if (error is not null) return Fail(step, $"{session.Agent.Name}: {error}");
            await EnsureHandoffAsync(session, stepLog, ct);
            return Outcome.Done;
        }

        /// <summary>The node's muted browser, announced to the app and described to the agent; nothing when none can start.</summary>
        private async Task<string> BrowserPromptAsync(FlowStep step, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            if (runner.Deps.Browsers is not { } browsers) return "";
            string? url = null;
            try { url = await browsers.StartAsync(step.Id, ct); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, $"Prohlížeč pro uzel se nepodařilo spustit: {ex.Message}");
            }
            if (url is null)
            {
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, "Prohlížeč pro uzel není k dispozici (Chrome ani Edge nenalezen); agent si případně spustí vlastní.");
                return "";
            }
            Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Info, $"Prohlížeč uzlu (ztlumený, sledovatelný v Průběhu): {url}");
            try { options.BrowserStarted?.Invoke(step.Id, url); }
            catch (Exception) { /* the live view is optional; the node runs without it */ }
            return "\n" + Prompts.Browser(url);
        }

        /// <summary>
        /// A read-only study of the repository by the node's plan: the tool answers with a summary and a report, the
        /// report becomes the node's handoff (what later nodes and the user read). Nothing is changed.
        /// </summary>
        private async Task<Outcome> AnalysisAsync(FlowStep step, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            var analyst = _tools.Analyst(step);
            var sources = FlowContext.Sources(Plan, step.Id);
            Log(stepLog, AgentRole.Reviewer, AgentEventKind.Info, $"{analyst.Name} · {step.Title}: analýza jen pro čtení"
                + (sources.Count == 0 ? " (cold, jen flow.md)…" : $" s předávkami {string.Join(", ", sources.Select(s => s.Id + ".md"))}…"));
            await WaitForLimitAsync(step, stepLog, ct);
            var answer = await analyst.AskAsync(
                new JsonRequest(repo, Prompts.Analysis(options.Task, Plan, step, FlowContext.Briefing(repo, Plan, step), _tools.ToolName), Prompts.AnalysisSchema, step.Model),
                Watched(stepLog, LimitPause.KeyFor(step.PluginId, step.Model)), ct);
            var (summary, report) = ParseAnalysis(answer);
            if (string.IsNullOrWhiteSpace(report))
                return Fail(step, $"{analyst.Name}: analýza nevrátila žádný report.");
            await HandoffAsync(step, $"# {step.Title} (analýza, {analyst.Name})\n\n{(string.IsNullOrWhiteSpace(summary) ? "" : $"**Shrnutí:** {summary.Trim()}\n\n")}{report.Trim()}", stepLog, ct);
            Log(stepLog, AgentRole.Reviewer, AgentEventKind.Success, string.IsNullOrWhiteSpace(summary) ? $"{step.Title}: report hotový." : summary.Trim());
            lock (shared.Lock) shared.Analysed = true;
            return Outcome.Done;
        }

        /// <summary>The analysis JSON (summary + report); free text from a tool that ignored the schema is the report itself.</summary>
        private static (string Summary, string Report) ParseAnalysis(string answer)
        {
            var text = answer?.Trim() ?? "";
            foreach (var candidate in JsonText.Candidates(text))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(candidate);
                    var root = doc.RootElement;
                    string Get(string name) => root.ValueKind == System.Text.Json.JsonValueKind.Object && root.TryGetProperty(name, out var v)
                                               && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";
                    var report = Get("report");
                    if (report.Length > 0) return (Get("summary"), report);
                }
                catch (System.Text.Json.JsonException) { /* not this candidate */ }
            }
            return ("", text); // not the JSON shape: the whole answer is the report
        }

        private async Task<Outcome> ReviewAsync(FlowStep step, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            // No automatic fix rounds (owner, 2026-11-21: "zrušíme kola… dáme uživateli možnost vrátit manuálně, pokud krok
            // neuspěje automaticky"). A review that wants changes stops and asks: accept and go on, or send the findings
            // back with a note, after which the review runs again. Without a gate (headless use) it ends NotApproved.
            // Step by step nothing is sent back, so a review needs no implementer to fix (and may follow analyses only).
            var fixer = Stepwise ? null : Fixer(step);
            var reviewer = _tools.Reviewer(step);
            var round = 0;
            while (true)
            {
                round++;
                var diff = await git.DiffSinceAsync(baseline, ct);
                if (diff.Length == 0)
                {
                    Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, "Zatím žádné změny, není co reviewovat.");
                    onStep?.Invoke(step.Id, StepState.Skipped);
                    return Outcome.Skipped;
                }

                lock (shared.Lock) shared.Checked = true;
                Log(stepLog, AgentRole.Reviewer, AgentEventKind.Info,
                    $"{reviewer.Name}: {(round == 1 ? "review" : $"review po {round - 1}. opravě")} ({diff.Length:N0} znaků diffu)…");
                await WaitForLimitAsync(step, stepLog, ct);
                var review = await reviewer.ReviewAsync(
                    new ReviewRequest(repo, options.Task, diff, round, step.Model, fixer?.Agent.Name ?? "implementace", Blank(step.Instruction),
                        FlowContext.Briefing(repo, Plan, step)), Watched(stepLog, LimitPause.KeyFor(step.PluginId, step.Model)), ct);
                lock (shared.Lock) { shared.LastReview = review; shared.Rounds = round; } // together: the result pairs them
                LogReview(stepLog, review);
                await HandoffAsync(step, FlowContext.ReviewMarkdown(step, reviewer.Name, review, round), stepLog, ct);

                if (review.Verdict == ReviewVerdict.Approve)
                {
                    Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Success, $"{step.Title}: schváleno.");
                    return Outcome.Done;
                }
                if (Stepwise)
                {
                    Problem(step, $"review požaduje změny ({review.Issues.Count} nálezů, jsou v jeho předávce)");
                    Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, $"{step.Title}: požaduje změny. Bez opakování: o dalších krocích se rozhodne po kontrole.");
                    return Outcome.Done;
                }
                if (runner.Deps.Gate is null) return NotApproved(step);
                var decision = await AskUserAsync(step, diff, round, review, reviewer.Name, stepLog, ct);
                if (decision is null) return Outcome.Skipped;
                if (decision.Approved) return Outcome.Done;

                var fixPrompt = Prompts.Fix(review, round, reviewer.Name);
                if (!string.IsNullOrWhiteSpace(decision.Feedback)) fixPrompt += "\n\n" + Prompts.UserFeedback(decision.Feedback, step.Title);
                fixPrompt += Prompts.Consulted(decision.Consultation);
                var error = await FixAsync(fixer!, fixPrompt, round, ct);
                if (error is not null) return Fail(step, $"{fixer!.Agent.Name} (oprava): {error}");
            }
        }

        /// <summary>
        /// A review that wants changes: the user sees its findings (the node's handoff) and either accepts the result
        /// (the flow goes on) or sends it back with a note (a fix in the implementer's session, then the review again).
        /// Null when the wait was canceled because another node failed.
        /// </summary>
        private async Task<GateDecision?> AskUserAsync(
            FlowStep step, string diff, int round, ReviewResult review, string reviewerName, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            onStep?.Invoke(step.Id, StepState.Waiting);
            var question = $"Review „{step.Title}“ požaduje změny ({review.Issues.Count} nálezů, jsou v předávce níže). "
                           + "Přijmout výsledek a pokračovat dalším krokem, nebo vrátit k opravě (nálezy a tvoje poznámka půjdou implementérovi, pak review proběhne znovu)?";
            Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, $"{step.Title}: požaduje změny, čeká na tvoje rozhodnutí.");
            GateDecision decision;
            try
            {
                decision = await runner.Deps.Gate!.WaitAsync(step, diff, round, question, gateCt);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                onStep?.Invoke(step.Id, StepState.Skipped);
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, $"{step.Title}: rozhodnutí zrušeno, jiný uzel ve flow selhal.");
                return null;
            }
            onStep?.Invoke(step.Id, StepState.Running);
            var note = string.IsNullOrWhiteSpace(decision.Feedback) ? "" : $"\n\nPoznámka uživatele:\n\n{decision.Feedback.Trim()}";
            var verdict = decision.Approved ? "výsledek přijat a flow pokračuje, i když review chtělo změny" : "vráceno k opravě";
            await HandoffAsync(step, FlowContext.ReviewMarkdown(step, reviewerName, review, round)
                + $"\n## Rozhodnutí uživatele po kole {round}\n\n**{verdict}**{note}\n"
                + (string.IsNullOrWhiteSpace(decision.Consultation) ? "" : $"\n{decision.Consultation.Trim()}\n"), stepLog, ct);
            Log(stepLog, AgentRole.Orchestrator, decision.Approved ? AgentEventKind.Success : AgentEventKind.Warning,
                decision.Approved ? $"{step.Title}: přijato uživatelem, pokračuje se." : $"{step.Title}: vráceno uživatelem k opravě.");
            return decision;
        }

        private async Task<Outcome> ApprovalAsync(FlowStep step, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            // No loop target: a plain gate after analyses (approve = go on, decline = stop here).
            // A step-by-step check can add an approval after the start-up check for a gate ran.
            if (runner.Deps.Gate is null) return Fail(step, "Flow má uzel schválení, ale aplikace nemá jak se zeptat.");
            var fixer = step.LoopTo is null || Stepwise ? null : Fixer(step);
            var round = 0;
            while (true) // the user decides when it ends; no round limit
            {
                round++;
                var diff = await git.DiffSinceAsync(baseline, ct);
                lock (shared.Lock) shared.Checked = true;
                onStep?.Invoke(step.Id, StepState.Waiting);
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, $"{step.Title}: čeká na tvoje schválení.");
                GateDecision decision;
                try
                {
                    decision = await runner.Deps.Gate.WaitAsync(step, diff, round, null, gateCt);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    onStep?.Invoke(step.Id, StepState.Skipped);
                    Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, $"{step.Title}: schválení zrušeno, jiný uzel ve flow selhal.");
                    return Outcome.Skipped;
                }
                onStep?.Invoke(step.Id, StepState.Running);
                await HandoffAsync(step, FlowContext.ApprovalMarkdown(step, decision, round), stepLog, ct);

                if (decision.Approved)
                {
                    Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Success, 
                        $"{step.Title}: schváleno uživatelem{(string.IsNullOrWhiteSpace(decision.Feedback) ? "" : " s poznámkou (je v předávce)")}.");
                    return Outcome.Done;
                }
                if (Stepwise)
                {
                    // No retry: what the user wrote goes to the check, which stops and re-plans with the user.
                    Problem(step, "uživatel neschválil" + (string.IsNullOrWhiteSpace(decision.Feedback) ? "" : $": {decision.Feedback.Trim()}"));
                    Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, $"{step.Title}: neschváleno. O dalších krocích se rozhodne po kontrole.");
                    onStep?.Invoke(step.Id, StepState.Done);
                    return Outcome.Done;
                }
                if (fixer is null)
                {
                    Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Info,
                        $"{step.Title}: rozhodnuto nepokračovat{(string.IsNullOrWhiteSpace(decision.Feedback) ? "" : $" ({decision.Feedback.Trim()})")}. Další uzly se nespustí.");
                    onStep?.Invoke(step.Id, StepState.Done);
                    return Outcome.Declined;
                }
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, $"{step.Title}: vráceno s připomínkami: {decision.Feedback}");

                var error = await FixAsync(fixer, Prompts.UserFeedback(decision.Feedback, step.Title) + Prompts.Consulted(decision.Consultation), round, ct);
                if (error is not null) return Fail(step, $"{fixer.Agent.Name} (oprava): {error}");
            }
        }

        private Outcome NotApproved(FlowStep step)
        {
            onStep?.Invoke(step.Id, StepState.Failed);
            Log(log, AgentRole.Orchestrator, AgentEventKind.Warning, $"„{step.Title}“ požaduje změny a není, kdo by rozhodl (běh bez uživatele).", step.Id);
            return Outcome.NotApproved;
        }

        private StepSession Fixer(FlowStep step)
        {
            lock (shared.Lock)
            {
                if (step.LoopTo is not { } target)
                    throw new InvalidOperationException($"„{step.Title}“ nemá implementační uzel, který by opravoval.");
                if (shared.Sessions.TryGetValue(target, out var session)) return session;
                // A resumed run skipped the implementer; its fixes continue the session it ended with last time (warm).
                // Its session may be gone (deleted in "Úklid sessions", never recorded): then the fixes start a fresh one,
                // which reads the handoffs like any cold node, rather than failing the check before it ran (agy review H-4).
                if (options.Resume is { } resume && resume.Done.Contains(target)
                    && Plan.Steps.FirstOrDefault(s => s.Id == target && s.Kind == StepKind.Implement) is { } implementer)
                    return shared.Sessions[target] = new StepSession(implementer, _tools.Implementer(implementer))
                    {
                        SessionId = resume.Sessions.TryGetValue(target, out var id) ? id : null,
                    };
                throw new InvalidOperationException($"„{step.Title}“ nemá implementační uzel, který by opravoval.");
            }
        }

        /// <summary>Sends findings back to an implement node, which runs again (and goes back to "done") in its session.</summary>
        private async Task<string?> FixAsync(StepSession fixer, string prompt, int round, CancellationToken ct)
        {
            // Two checks looping to one node take turns in its session; the node shows "done" only once the last
            // of them has finished, not when the first one does while the second is still fixing.
            lock (shared.Lock) fixer.ActiveFixes++;
            onStep?.Invoke(fixer.Step.Id, StepState.Running);
            // Counted: a fix round spends in the implementer's session, so it counts to that node (agy review H-1).
            var fixLog = Counted(WithStep(log, fixer.Step.Id), fixer.Step.Id);
            string? error = null;
            try
            {
                if (!await fixer.Turn.WaitAsync(0, ct))
                {
                    Log(fixLog, AgentRole.Orchestrator, AgentEventKind.Info,
                        $"{fixer.Agent.Name} opraví ve své session (warm), až doběhne jeho předchozí běh…");
                    await fixer.Turn.WaitAsync(ct);
                }
                try
                {
                    Log(fixLog, AgentRole.Orchestrator, AgentEventKind.Info,
                        $"{fixer.Agent.Name} opravuje ve své session (warm)…");
                    var beforeWrite = FlowContext.LastWrite(repo, fixer.Step.Id);
                    var (_, beforeText) = FlowContext.TryRead(repo, fixer.Step.Id);
                    // The fallback section must quote this round's answer, not an earlier one if this one is empty.
                    lock (shared.Lock) fixer.LastText = "";
                    error = await RunAgentCoreAsync(fixer, prompt + FlowContext.FixReminder(fixer.Step), fixLog, ct);
                    if (error is null)
                        await EnsureHandoffAfterFixAsync(fixer, round, beforeWrite, beforeText, fixLog, ct);
                }
                finally
                {
                    fixer.Turn.Release();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A fix that threw used to leave error null, and the node showed "done" (agy code review M-18).
                error = ex.Message;
            }
            finally
            {
                bool last, failed;
                lock (shared.Lock)
                {
                    if (error is not null) fixer.FixFailed = true;
                    last = --fixer.ActiveFixes == 0;
                    failed = fixer.FixFailed;
                }
                // Canceled counts as failed, as for a node canceled mid-run; it must not stay "running".
                if (error is not null || (last && (failed || ct.IsCancellationRequested))) onStep?.Invoke(fixer.Step.Id, StepState.Failed);
                else if (last) onStep?.Invoke(fixer.Step.Id, StepState.Done);
            }
            return error;
        }

        /// <summary>An implementer that ended without its handoff gets one from its final answer, so readers never start blind.</summary>
        private async Task EnsureHandoffAsync(StepSession session, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            var (status, text) = FlowContext.TryRead(repo, session.Step.Id);
            if (status == HandoffReadStatus.Unreadable)
            {
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning,
                    $"Předávku {session.Step.Id}.md teď nejde přečíst; nepřepisuji ji.");
                return;
            }
            if (status == HandoffReadStatus.Ok && !string.IsNullOrWhiteSpace(text))
            {
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Info,
                    $"📄 Předávka {session.Step.Id}.md ({text.Split('\n').Length} řádků).");
                return;
            }
            Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning,
                $"{session.Agent.Name} nenapsal předávku; továrna ji zapsala z jeho závěrečné odpovědi.");
            await FlowContext.WriteAsync(repo, session.Step.Id, FlowContext.FallbackMarkdown(session.Step, session.Agent.Name, session.LastText), ct);
        }

        /// <summary>After a fix round, verifies the agent updated its handoff; otherwise appends a fix section with a warning.</summary>
        private async Task EnsureHandoffAfterFixAsync(
            StepSession session, int round, DateTime? beforeWrite, string? beforeText, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            var (status, text) = FlowContext.TryRead(repo, session.Step.Id);
            if (status == HandoffReadStatus.Unreadable)
            {
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning,
                    $"Předávku {session.Step.Id}.md teď nejde přečíst; nepřepisuji ji.");
                return;
            }
            if (status == HandoffReadStatus.Missing || string.IsNullOrWhiteSpace(text))
            {
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning,
                    $"{session.Agent.Name} nenapsal předávku; továrna ji zapsala z jeho závěrečné odpovědi.");
                await FlowContext.WriteAsync(repo, session.Step.Id, FlowContext.FallbackMarkdown(session.Step, session.Agent.Name, session.LastText), ct);
                return;
            }
            var afterWrite = FlowContext.LastWrite(repo, session.Step.Id);
            var changed = afterWrite != beforeWrite || !string.Equals(text, beforeText, StringComparison.Ordinal);
            if (changed)
            {
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Info,
                    $"📄 Předávka {session.Step.Id}.md aktualizována ({text.Split('\n').Length} řádků).");
                return;
            }
            Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning,
                $"{session.Agent.Name} po opravě neaktualizoval předávku; továrna připsala sekci z jeho odpovědi.");
            var updated = text.TrimEnd() + "\n\n" + FlowContext.FixFallbackSection(round, session.LastText);
            await FlowContext.WriteAsync(repo, session.Step.Id, updated, ct);
        }

        /// <summary>Writes the handoff of a node the runner speaks for (review, approval, images).</summary>
        private async Task HandoffAsync(FlowStep step, string markdown, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            await FlowContext.WriteAsync(repo, step.Id, markdown, ct);
            Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Info, $"📄 Předávka {step.Id}.md.");
        }

        /// <summary>One turn of an implement node's session, plus the images it asked for. Turns of one session never overlap.</summary>
        private async Task<string?> RunAgentAsync(StepSession session, string prompt, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            await session.Turn.WaitAsync(ct);
            try { return await RunAgentCoreAsync(session, prompt, stepLog, ct); }
            finally { session.Turn.Release(); }
        }

        private async Task<string?> RunAgentCoreAsync(StepSession session, string prompt, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            var error = await TurnAsync(session, prompt, stepLog, ct);
            if (error is not null) return error;

            IReadOnlyList<ImageRequest> requests;
            try
            {
                requests = await ImageRequestFile.TakeAsync(repo, ct, session.Step.Id);
            }
            catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
            {
                Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Warning, $"Neplatný soubor s požadavky na obrázky: {ex.Message}");
                return null;
            }
            if (requests.Count == 0) return null;

            Log(stepLog, AgentRole.Images, AgentEventKind.Info, $"{session.Agent.Name} požaduje {requests.Count} obrázk(y).");
            var generated = new List<GeneratedImage>();
            var failed = new List<(ImageRequest, string)>();
            foreach (var request in requests)
            {
                var (image, imageError) = await TryGenerateAsync(repo, session.Step.Id, request, OnDemandImages, stepLog, ct);
                if (image is not null)
                {
                    generated.Add(image);
                    Announce(image);
                }
                else failed.Add((request, imageError!));
            }
            lock (shared.Lock) shared.Images.AddRange(generated);

            Log(stepLog, AgentRole.Orchestrator, AgentEventKind.Info, $"{session.Agent.Name} zapracovává vygenerované obrázky…");
            var followUp = await TurnAsync(session, Prompts.ImagesReady(generated, failed), stepLog, ct);
            return followUp is null ? null : $"obrázky: {followUp}";
        }

        private async Task<string?> TurnAsync(StepSession session, string prompt, Action<AgentEvent> stepLog, CancellationToken ct)
        {
            await WaitForLimitAsync(session.Step, stepLog, ct);
            var result = await session.Agent.RunAsync(
                new CodeAgentRequest(repo, prompt, session.SessionId, session.Step.Model, session.Step.Mode), Watched(stepLog, LimitPause.KeyFor(session.Step.PluginId, session.Step.Model)), ct);
            lock (shared.Lock)
            {
                session.SessionId = result.SessionId ?? session.SessionId;
                if (!string.IsNullOrWhiteSpace(result.FinalText)) session.LastText = result.FinalText;
                shared.LastSession = session.SessionId ?? shared.LastSession;
                shared.Cost += result.CostUsd;
            }
            return result.Success ? null : result.Error ?? "neznámá chyba";
        }

        /// <summary>Images implementers ask for go to the first images node's plugin, else to whatever the app picks.</summary>
        private IImageGenerator OnDemandImages()
        {
            // A plain lock: picking the generator is quick, and nothing awaits inside (agy code review L-1).
            lock (_imagesLock) return _onDemand ??= _tools.Images(Plan.Steps.FirstOrDefault(s => s.Kind == StepKind.Images));
        }

        /// <summary>A saved image goes to the app at once, so the Obrázky tab fills while the node is still drawing.</summary>
        private void Announce(GeneratedImage image)
        {
            try { options.ImageGenerated?.Invoke(image); }
            catch (Exception) { /* showing it is optional; the image is saved and in the result anyway */ }
        }

        private static async Task<(GeneratedImage? Image, string? Error)> TryGenerateAsync(
            string repo,
            string stepId,
            ImageRequest request,
            Func<IImageGenerator> generator,
            Action<AgentEvent> log,
            CancellationToken ct)
        {
            try
            {
                var fullPath = RepoPaths.ResolveImageInside(repo, request.OutputPath);
                // References are read now, after earlier images of the node exist, so a later panel can build on them.
                var references = await ImageReferences.LoadAsync(repo, request.References, ct);
                var gen = generator();
                Log(log, AgentRole.Images, AgentEventKind.Info, $"{gen.Name}: {request.OutputPath}"
                    + (references.Count == 0 ? "" : $" (předlohy: {string.Join(", ", request.References)})"));
                var generated = await gen.GenerateAsync(request.Prompt, references, log, ct);
                var data = ImageFormats.ForPath(generated, fullPath);
                if (!ReferenceEquals(data, generated))
                    Log(log, AgentRole.Images, AgentEventKind.Info, $"{gen.Name} vrátil {generated.MimeType}, převedeno na {data.MimeType} podle přípony.");

                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                await File.WriteAllBytesAsync(fullPath, data.Bytes, ct);
                Log(log, AgentRole.Images, AgentEventKind.Success, $"Uloženo {request.OutputPath} ({data.Bytes.Length / 1024} kB, {data.MimeType})");
                return (new GeneratedImage(request.Prompt, RepoPaths.ToRepoRelative(repo, fullPath), fullPath, gen.Name) { StepId = stepId }, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var message = ex is OperationCanceledException ? "vypršel časový limit při generování obrázku" : ex.Message;
                Log(log, AgentRole.Images, AgentEventKind.Error, $"{request.OutputPath}: {message}");
                return (null, message);
            }
        }

        private static void LogReview(Action<AgentEvent> log, ReviewResult review)
        {
            var kind = review.Verdict == ReviewVerdict.Approve ? AgentEventKind.Success : AgentEventKind.Warning;
            var verdict = review.Verdict == ReviewVerdict.Approve ? "SCHVÁLENO" : "POŽADUJE ZMĚNY";
            Log(log, AgentRole.Reviewer, kind, $"{verdict}: {review.Summary}");
            foreach (var issue in review.Issues)
                Log(log, AgentRole.Reviewer, AgentEventKind.Text, $"[{issue.Severity}] {issue.File} {issue.Description}".Trim());
        }

        /// <summary>Tags every event an adapter logs with the node it belongs to.</summary>
        private static Action<AgentEvent> WithStep(Action<AgentEvent> log, string stepId) =>
            evt => log(evt.StepId is null ? evt with { StepId = stepId } : evt);

        private static string? Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static string Short(string hash) => hash.Length > 8 ? hash[..8] : hash;
    private static void Log(Action<AgentEvent> log, AgentRole role, AgentEventKind kind, string text, string? stepId = null) =>
        log(AgentEvent.Now(role, kind, text) with { StepId = stepId });
}
