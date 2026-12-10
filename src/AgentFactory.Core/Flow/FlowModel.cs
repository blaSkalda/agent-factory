using AgentFactory.Core.Plugins;

namespace AgentFactory.Core.Flow;

/// <summary>What a flow node does.</summary>
public enum StepKind
{
    /// <summary>
    /// Generates the listed images. It also serves the image requests implementers write while working; a node with
    /// no images listed does only that.
    /// </summary>
    Images,
    /// <summary>Works on the repository by its plan. Its session is kept, so a review can send it back to fix things.</summary>
    Implement,
    /// <summary>A tool reviews the diff; on "changes requested" its <see cref="FlowStep.LoopTo"/> node fixes, then it reviews again.</summary>
    Review,
    /// <summary>
    /// The user's stop: the flow waits until the user approves, or sends feedback for the loop node to fix. With no
    /// implement node before it (an analysis-only flow) it is a plain gate: approve = continue, decline = stop.
    /// </summary>
    Approval,
    /// <summary>
    /// A read-only tool studies the repository by its plan (an audit, research, a comparison, an evaluation of other
    /// analyses) and writes a report, which becomes its handoff. Changes nothing; needs no implementation before it.
    /// Added last so saved flows (kinds stored as numbers) keep their meaning.
    /// </summary>
    Analysis,
}

/// <summary>
/// One node of the flow graph: a plan of its own, a tool and model to carry it out, and the nodes it waits for.
/// Nodes whose dependencies are done run at the same time; a review or approval node adds a loop edge back to the
/// implement node that fixes what it finds.
/// </summary>
public sealed partial record FlowStep
{
    public required string Id { get; init; }
    public required StepKind Kind { get; init; }
    /// <summary>Plugin that carries the node out; empty for <see cref="StepKind.Approval"/>.</summary>
    public string PluginId { get; init; } = "";
    /// <summary>Model id for the tool's <c>--model</c>; null = the tool's default.</summary>
    public string? Model { get; init; }
    public string Title { get; init; } = "";
    /// <summary>The node's plan: what to do and where (implement), what to check (review, approval), what to study (analysis).</summary>
    public string Instruction { get; init; } = "";
    /// <summary>Ids of nodes that must finish first. Only earlier nodes in the list, so the graph has no cycles.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];
    /// <summary>Implement only: tool-specific permission mode; null = the plugin's default.</summary>
    public string? Mode { get; init; }
    /// <summary>Review and approval: id of the implement node (one this node depends on, directly or not) that fixes the findings.</summary>
    public string? LoopTo { get; init; }
    /// <summary>Images only: images to generate.</summary>
    public IReadOnlyList<ImageRequest> Images { get; init; } = [];
    /// <summary>Why the planner chose this tool and model; shown to the user.</summary>
    public string Reason { get; init; } = "";
    /// <summary>
    /// Implement only: the node uses a web browser (playtest, UI check, screenshots), so the factory starts a muted one
    /// the user can watch (<see cref="Browser.INodeBrowsers"/>). Null = decided from the plan text (plans saved before
    /// the flag existed, plans written by hand).
    /// </summary>
    public bool? Browser { get; init; }

    /// <summary>
    /// What must be true when the node went as planned, checkable from its handoff and the diff. In step-by-step runs
    /// (<see cref="StepwiseLayer"/>) the planner compares the result with it after every layer; "" = not stated.
    /// </summary>
    public string Expected { get; init; } = "";

    /// <summary>
    /// Step-by-step runs ("mlha války", owner 2026-12-10): a node the planner has only sketched (title, goal, expected
    /// result). It is planned in detail once the nodes before it have finished, from what they actually did.
    /// </summary>
    public bool Sketch { get; init; }

    public bool UsesBrowser => Kind == StepKind.Implement && (Browser ?? BrowserWords().IsMatch(Title + " " + Instruction));

    [System.Text.RegularExpressions.GeneratedRegex(@"prohlížeč|prohlizec|browser|chrome|playwright|puppeteer|headless|devtools", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex BrowserWords();

    /// <summary>The capability a plugin needs to carry out the node; null for an approval, which the user does.</summary>
    public static Capability? CapabilityFor(StepKind kind) => kind switch
    {
        StepKind.Implement => Capability.Implement,
        StepKind.Review or StepKind.Analysis => Capability.Review, // any tool that can review read-only can analyse
        StepKind.Images => Capability.Images,
        _ => null,
    };

    public bool HasLoop => Kind is StepKind.Review or StepKind.Approval;
}

public sealed record FlowPlan(string Summary, IReadOnlyList<FlowStep> Steps)
{
    /// <summary>
    /// The planner's restatement of the user's task: goal, scope, where, done-when, assumptions (owner, 2026-11-26:
    /// "originální prompt, vygenerovaný prompt a pak drive mode na upřesnění"). "" for flows not planned by AI.
    /// </summary>
    public string Brief { get; init; } = "";

    /// <summary>Every node <paramref name="id"/> waits for, directly or through other nodes.</summary>
    public IReadOnlySet<string> Ancestors(string id)
    {
        var byId = Steps.ToDictionary(s => s.Id);
        var seen = new HashSet<string>();
        var stack = new Stack<string>(byId.TryGetValue(id, out var start) ? start.DependsOn : []);
        while (stack.Count > 0)
        {
            var next = stack.Pop();
            if (!seen.Add(next) || !byId.TryGetValue(next, out var step)) continue;
            foreach (var dep in step.DependsOn) stack.Push(dep);
        }
        return seen;
    }

    /// <summary>
    /// Depth of every node (longest dependency chain from a root). Nodes of equal depth can run side by side; the
    /// graph is drawn in these layers.
    /// </summary>
    public IReadOnlyDictionary<string, int> Layers()
    {
        var layers = new Dictionary<string, int>();
        foreach (var step in Steps) // dependencies always point to earlier nodes
            layers[step.Id] = step.DependsOn.Where(layers.ContainsKey).Select(d => layers[d] + 1).DefaultIfEmpty(0).Max();
        return layers;
    }
}

public enum StepState
{
    Pending,
    Running,
    /// <summary>An approval node waiting for the user.</summary>
    Waiting,
    Done,
    Failed,
    Skipped,
    /// <summary>The node's tool is at the limit threshold; it waits for the window to reset (<see cref="LimitPause"/>). Last on purpose: records store the number.</summary>
    WaitingForLimit,
}

/// <summary>What the user decided at an approval node.</summary>
/// <param name="Consultation">The "Porada s modely" the user held before deciding (<see cref="Flow.Consultation.Markdown"/>), or empty.</param>
public sealed record GateDecision(bool Approved, string Feedback = "", string Consultation = "");

/// <summary>A tool as the planner and the validator see it: what it can do, whether it is connected, its models.</summary>
public sealed record ToolOffer(
    string PluginId,
    string Name,
    string Vendor,
    IReadOnlyList<Capability> Capabilities,
    bool Ready,
    string Billing,
    string Description,
    IReadOnlyList<ModelOption> Models,
    IReadOnlyList<string> Modes)
{
    public bool Can(Capability capability) => Capabilities.Contains(capability);

    public static ToolOffer From(PluginInfo info, bool ready, IReadOnlyList<ModelOption> models) =>
        new(info.Id, info.Name, info.Vendor, info.Capabilities, ready, info.Billing, info.Description, models, info.ImplementModes);
}
