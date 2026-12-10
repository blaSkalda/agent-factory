namespace AgentFactory.Core;

/// <summary>Which pipeline role produced a log line. Which plugin plays the role is the user's choice.</summary>
public enum AgentRole
{
    Orchestrator,
    Implementer,
    Reviewer,
    Images,
}

public enum AgentEventKind
{
    Info,
    Text,
    Tool,
    Warning,
    Error,
    Success,
}

/// <param name="StepId">The flow step that produced the line; set by the flow runner, null outside a step.</param>
public sealed record AgentEvent(DateTimeOffset Time, AgentRole Role, AgentEventKind Kind, string Text, string? StepId = null)
{
    /// <summary>
    /// What the tool reported spending (<see cref="Core.TokenUsage"/>). Adapters send it as an event with empty
    /// <see cref="Text"/>: the runner sums it per node and the log shows one summary line per node instead.
    /// </summary>
    public TokenUsage? Usage { get; init; }

    public bool IsUsageOnly => Usage is not null && string.IsNullOrEmpty(Text);

    public static AgentEvent Spent(AgentRole role, TokenUsage usage) => Now(role, AgentEventKind.Info, "") with { Usage = usage };

    public static AgentEvent Now(AgentRole role, AgentEventKind kind, string text) =>
        new(DateTimeOffset.Now, role, kind, text);
}

/// <summary>An image to generate. <see cref="OutputPath"/> is relative to the repository root.</summary>
public sealed record ImageRequest(string Prompt, string OutputPath)
{
    /// <summary>
    /// Existing images in the repository (relative paths) the model gets as references: characters, costumes, style,
    /// the neighbouring panels. An image generated earlier in the same node can be a reference for a later one.
    /// </summary>
    public IReadOnlyList<string> References { get; init; } = [];
}

public sealed record GeneratedImage(string Prompt, string RelativePath, string FullPath, string Provider)
{
    /// <summary>The node whose session produced it, when known (Průběh shows images per session).</summary>
    public string? StepId { get; init; }
}

public enum ReviewVerdict
{
    Approve,
    ChangesRequested,
}

public sealed record ReviewIssue(string Severity, string File, string Description);

public sealed record ReviewResult(ReviewVerdict Verdict, string Summary, IReadOnlyList<ReviewIssue> Issues);

public enum RunStatus
{
    /// <summary>Every review step approved the changes.</summary>
    Approved,
    /// <summary>A review step ran out of rounds with changes still requested; later steps were skipped.</summary>
    NotApproved,
    /// <summary>The flow had no review step; the implementation finished.</summary>
    Completed,
    /// <summary>The implementation agent changed nothing.</summary>
    NoChanges,
    Failed,
    Canceled,
    /// <summary>
    /// The run never reported an end: the app was closed, crashed or was replaced by an update while it ran. Only a
    /// saved checkpoint carries this (the runner itself never returns it). Added last: records store the number.
    /// </summary>
    Interrupted,
}

/// <summary>What a running flow knows so far, for a checkpoint of the run (<see cref="Flow.FlowRunOptions.Progress"/>).</summary>
public sealed record RunProgress(Git.GitBaseline? Baseline, IReadOnlyDictionary<string, string> NodeSessions)
{
    public IReadOnlyDictionary<string, TokenUsage> NodeUsage { get; init; } = new Dictionary<string, TokenUsage>();
    /// <summary>Images the run's images nodes and implementers' requests saved so far.</summary>
    public IReadOnlyList<GeneratedImage> Images { get; init; } = [];
}

public sealed record RunResult(
    RunStatus Status,
    int ReviewRounds,
    ReviewResult? LastReview,
    IReadOnlyList<GeneratedImage> Images,
    string Diff,
    string? SessionId,
    decimal CostUsd,
    string? Error)
{
    /// <summary>
    /// The session each implement node ended with (step id → the tool's session id), so a later message can continue
    /// that node warm (<see cref="Sessions.NodeFollowUp"/>). Empty when no implement node started.
    /// </summary>
    public IReadOnlyDictionary<string, string> NodeSessions { get; init; } = new Dictionary<string, string>();

    /// <summary>What each node's tools reported spending (step id → <see cref="TokenUsage"/>); nodes that reported nothing are missing.</summary>
    public IReadOnlyDictionary<string, TokenUsage> NodeUsage { get; init; } = new Dictionary<string, TokenUsage>();

    /// <summary>The git snapshot the run's diff is taken against (<c>git stash create</c>); null before it was taken.</summary>
    public Git.GitBaseline? Baseline { get; init; }
}
