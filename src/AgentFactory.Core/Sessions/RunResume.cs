using AgentFactory.Core.Flow;

namespace AgentFactory.Core.Sessions;

/// <summary>
/// Decides which nodes of a past run can be skipped when the run continues ("Pokračovat od stavu" in Historie):
/// <list type="bullet">
/// <item>the node ended <see cref="StepState.Done"/> (Skipped is not enough: the runner marks every node a failure
///   kept from starting as Skipped);</item>
/// <item>its plan is unchanged: same kind, plan text and dependencies as in the run (a different tool or model does
///   not matter, it already ran);</item>
/// <item>everything it depends on is skipped too, so nothing runs before what it builds on;</item>
/// <item>an approval only when its saved handoff says it was approved (<see cref="FlowContext.WasApproved"/>): the
///   record alone does not tell approve from decline. The handoff carries the user's note, so the answers a gate at
///   the start of a flow collected are not asked again (owner, 2026-11-20: a run whose first node collected answers to
///   six questions could not be continued at all, because everything after that gate had to run again);</item>
/// <item>an analysis also needs its handoff, which is its whole result.</item>
/// </list>
/// The rest runs again; implementers that had started are told their partial work may be in the repository.
/// </summary>
public static class RunResume
{
    /// <summary>A run worth continuing on its own: it stopped early and at least one node finished (Továrna offers it).</summary>
    public static bool CanResume(RunRecord run) =>
        run.Status is RunStatus.Failed or RunStatus.Canceled or RunStatus.NotApproved or RunStatus.Interrupted
        && CanContinue(run);

    /// <summary>
    /// Any run with a finished node can be continued from the state it ended in, whatever its status (owner, 2026-11-20:
    /// "pokračovat od stavu, ne od chyby, a možnost rerun node"): a finished run too, with nodes the user picks to run again.
    /// </summary>
    /// <remarks>
    /// An approval counts in a run that stopped early: a gate that collected the owner's answers and then a failing node
    /// used to leave nothing to continue, and the answers had to be typed again (agy code review M-24). Whether the gate
    /// really approved is checked from its handoff in <see cref="Build"/>; a declined gate is never skipped.
    /// </remarks>
    public static bool CanContinue(RunRecord run) =>
        run.Nodes.Any(n => n.FinalState == StepState.Done
                           && (n.Kind != StepKind.Approval || run.Status is RunStatus.Failed or RunStatus.Canceled or RunStatus.Interrupted));

    /// <summary>
    /// The run Továrna offers to continue for a task: its newest run that did any work, when that one stopped early in
    /// this repository. A newer run that did no work (no node but approvals finished, e.g. the user declined the first
    /// gate) does not hide an older failed one: that is exactly the run where a user who tried again ends up
    /// (2026-11-20, 21:06 after 18:06). An older failed run behind a run that did work is not offered.
    /// </summary>
    public static RunRecord? Offer(IReadOnlyList<RunRecord> taskRuns, string repoPath)
    {
        var latest = taskRuns.OrderByDescending(r => r.StartedAt).FirstOrDefault(DidWork);
        return latest is not null && CanResume(latest) && SameFolder(latest.RepoPath, repoPath) ? latest : null;
    }

    private static bool DidWork(RunRecord run) =>
        run.Status == RunStatus.Interrupted // still running or cut off: whatever it did is not known yet
        || run.Nodes.Any(n => n.Kind != StepKind.Approval && n.FinalState is StepState.Done or StepState.Failed or StepState.Running);

    public static bool SameFolder(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try { return string.Equals(Path.GetFullPath(a.Trim()).TrimEnd('\\', '/'), Path.GetFullPath(b.Trim()).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <param name="rerun">Nodes the user wants to run again although they finished; everything that depends on them runs again too.</param>
    public static FlowResume Build(RunRecord run, FlowPlan plan, IReadOnlyList<HandoffFile> handoffs, IReadOnlySet<string>? rerun = null)
    {
        var before = run.Flow.Where(s => FlowContext.IsSafeId(s.Id)).GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());
        var states = run.Nodes.GroupBy(n => n.StepId).ToDictionary(g => g.Key, g => g.First());
        var texts = handoffs
            .Where(h => h.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && h.Name != FlowContext.FlowFileName)
            .Select(h => (Id: h.Name[..^3], h.Text))
            .Where(h => FlowContext.IsSafeId(h.Id))
            .GroupBy(h => h.Id).ToDictionary(g => g.Key, g => g.First().Text);

        var done = new HashSet<string>();
        foreach (var step in plan.Steps) // dependencies always point to earlier nodes
        {
            if (!states.TryGetValue(step.Id, out var node) || node.FinalState != StepState.Done) continue;
            if (rerun?.Contains(step.Id) == true) continue;
            if (step.Kind == StepKind.Approval && !FlowContext.WasApproved(texts.GetValueOrDefault(step.Id))) continue;
            if (!before.TryGetValue(step.Id, out var old) || !SamePlan(old, step)) continue;
            if (!step.DependsOn.All(done.Contains)) continue;
            if (step.Kind == StepKind.Analysis && string.IsNullOrWhiteSpace(texts.GetValueOrDefault(step.Id))) continue;
            done.Add(step.Id);
        }

        var interrupted = plan.Steps
            .Where(s => !done.Contains(s.Id) && s.Kind == StepKind.Implement
                        && states.TryGetValue(s.Id, out var n) && n.FinalState is StepState.Failed or StepState.Running)
            .ToDictionary(s => s.Id, _ => run.Error ?? "");

        return new FlowResume
        {
            FromRunId = run.Id,
            Baseline = run.Baseline,
            Done = done,
            Handoffs = texts.Where(t => done.Contains(t.Key)).ToDictionary(t => t.Key, t => t.Value),
            Sessions = run.Nodes
                .Where(n => done.Contains(n.StepId) && n.Kind == StepKind.Implement && n.SessionId is not null && !n.SessionDeleted)
                .GroupBy(n => n.StepId).ToDictionary(g => g.Key, g => g.First().SessionId!),
            Interrupted = interrupted,
        };
    }

    private static bool SamePlan(FlowStep a, FlowStep b) =>
        a.Kind == b.Kind
        && string.Equals(a.Instruction.Trim(), b.Instruction.Trim(), StringComparison.Ordinal)
        && a.DependsOn.ToHashSet().SetEquals(b.DependsOn)
        // An images node whose prompt or references changed draws again, not only one whose paths changed (agy review M-24).
        && (a.Kind != StepKind.Images || a.Images.Select(ImageKey).SequenceEqual(b.Images.Select(ImageKey)));

    private static string ImageKey(ImageRequest image) =>
        System.Text.Json.JsonSerializer.Serialize(new { image.OutputPath, Prompt = image.Prompt.Trim(), image.References });
}
