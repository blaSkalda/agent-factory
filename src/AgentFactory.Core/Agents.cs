namespace AgentFactory.Core;

/// <param name="Mode">Tool-specific permission/execution mode; null = the agent's default.</param>
public sealed record CodeAgentRequest(
    string WorkingDirectory,
    string Prompt,
    string? ResumeSessionId,
    string? Model,
    string? Mode);

public sealed record CodeAgentResult(bool Success, string? SessionId, string FinalText, decimal CostUsd, string? Error);

/// <summary>Implements a task in a repository. Resuming a session must keep the agent's earlier context.</summary>
public interface ICodeAgent
{
    string Name { get; }
    Task<CodeAgentResult> RunAsync(CodeAgentRequest request, Action<AgentEvent> log, CancellationToken ct);
}

/// <param name="ImplementerName">Shown to the reviewer so its prompt can name who wrote the code.</param>
/// <param name="Focus">What this review step should concentrate on (from the flow); null = a general review.</param>
/// <param name="Context">The flow's handoffs the reviewer starts with (<see cref="Flow.FlowContext.Briefing"/>); null outside a flow.</param>
public sealed record ReviewRequest(
    string WorkingDirectory,
    string Task,
    string Diff,
    int Round,
    string? Model,
    string ImplementerName = "another agent",
    string? Focus = null,
    string? Context = null);

/// <summary>Reviews a diff and returns a structured verdict. Must not modify the repository.</summary>
public interface IReviewer
{
    string Name { get; }
    Task<ReviewResult> ReviewAsync(ReviewRequest request, Action<AgentEvent> log, CancellationToken ct);
}

/// <param name="Schema">JSON schema the answer must match. Tools with strict structured output (Codex) need every
/// object closed (<c>additionalProperties: false</c>) and every property required; schemas here are written that way.</param>
/// <param name="Effort">Reasoning effort (<see cref="Plugins.Effort"/>); null = the tool's default.</param>
public sealed record JsonRequest(string WorkingDirectory, string Prompt, string Schema, string? Model, string? Effort = null);

/// <summary>
/// Answers one question read-only with schema-enforced JSON. Used by the flow planner; must not modify the repository.
/// Returns the raw JSON text (or the free-text answer when the tool returned no structured output).
/// </summary>
public interface IJsonAgent
{
    string Name { get; }
    Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct);
}
