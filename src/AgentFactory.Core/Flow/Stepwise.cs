namespace AgentFactory.Core.Flow;

/// <summary>
/// A layer of a step-by-step run has ended (owner, 2026-12-10: "návrh flow → ideální flow path → no retry → fog of war →
/// recreate next steps → když vše jde jak má → ideal flow execution → pokud ne, interaktivní tvorba dalších kroků →
/// repeat"). Nothing runs now; the check decides whether the rest of the path goes on and how.
/// </summary>
/// <param name="Plan">The plan as it ran so far.</param>
/// <param name="Finished">The nodes of this layer, in plan order.</param>
/// <param name="Done">Every node that has ended so far (this layer and all before it).</param>
/// <param name="Problems">
/// What the runner itself knows went wrong in this layer, by node: a review that wanted changes, a gate the user did not
/// approve. Each of them is a deviation, whatever the planner thinks.
/// </param>
/// <param name="Diff">The repository against the run's baseline now.</param>
public sealed record StepwiseLayer(
    FlowPlan Plan,
    IReadOnlyList<FlowStep> Finished,
    IReadOnlySet<string> Done,
    IReadOnlyDictionary<string, string> Problems,
    string Diff);

/// <summary>What the planner made of a finished layer.</summary>
/// <param name="Plan">The whole plan: the finished nodes as they were, the rest revealed or re-planned.</param>
/// <param name="Deviation">Czech: what differs from the expectation; "" when on track.</param>
/// <param name="Changes">Czech: what changed in the rest of the path, 1–5 lines.</param>
public sealed record StepCheck(bool OnTrack, string Deviation, FlowPlan Plan, string Changes);

public static class StepwiseFlow
{
    /// <summary>
    /// The plan to go on with: the nodes that have ended exactly as they ran (a check or the user cannot rewrite the
    /// past), then every other node of <paramref name="next"/> in its order. A node of <paramref name="next"/> with an
    /// ended node's id is ignored.
    /// </summary>
    public static FlowPlan Merge(FlowPlan ran, FlowPlan next, IReadOnlySet<string> done)
    {
        var kept = ran.Steps.Where(s => done.Contains(s.Id)).ToList();
        var rest = next.Steps.Where(s => !done.Contains(s.Id)).ToList();
        return next with
        {
            Summary = string.IsNullOrWhiteSpace(next.Summary) ? ran.Summary : next.Summary,
            Brief = string.IsNullOrWhiteSpace(next.Brief) ? ran.Brief : next.Brief,
            Steps = [.. kept, .. rest],
        };
    }

    /// <summary>The runner's own problems as the lines of a deviation, so the user sees them even when the planner did not.</summary>
    public static string Describe(StepwiseLayer layer) =>
        string.Join("\n", layer.Finished.Where(s => layer.Problems.ContainsKey(s.Id)).Select(s => $"- {s.Title}: {layer.Problems[s.Id]}"));
}
