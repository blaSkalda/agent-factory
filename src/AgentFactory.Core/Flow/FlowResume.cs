using AgentFactory.Core.Git;

namespace AgentFactory.Core.Flow;

/// <summary>
/// Continuing a past run from where it stopped (owner, 2026-11-20: a node hit the plan's usage limit, the app was
/// closed, "nevím jak pokračovat tam, kde to selhalo"). The nodes in <see cref="Done"/> do not run again: their
/// handoffs are put back into the context folder, so the nodes after them start exactly as they would have. Built
/// from a run record by <see cref="Sessions.RunResume"/>.
/// </summary>
public sealed record FlowResume
{
    /// <summary>The run this one continues (shown in the log and kept in the new run's record).</summary>
    public required string FromRunId { get; init; }
    /// <summary>The first run's baseline, so the diff (and every review) covers that run's changes too. Null: take a new one.</summary>
    public GitBaseline? Baseline { get; init; }
    /// <summary>Nodes that finished and are skipped; every one of their dependencies is in the set too.</summary>
    public IReadOnlySet<string> Done { get; init; } = new HashSet<string>();
    /// <summary>The done nodes' handoffs (step id → markdown), written back before anything starts.</summary>
    public IReadOnlyDictionary<string, string> Handoffs { get; init; } = new Dictionary<string, string>();
    /// <summary>Tool sessions of done implement nodes, so a review that runs again can send fixes there warm.</summary>
    public IReadOnlyDictionary<string, string> Sessions { get; init; } = new Dictionary<string, string>();
    /// <summary>Nodes that started last time and did not finish; an implementer is told its partial work may be in the repository.</summary>
    public IReadOnlyDictionary<string, string> Interrupted { get; init; } = new Dictionary<string, string>();
}
