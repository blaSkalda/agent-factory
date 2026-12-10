namespace AgentFactory.Core.Updates;

/// <summary>
/// Updates the tool and retries once when it refused a call because it is too old (a new model needs a new CLI).
/// Returns true from the delegate only when a new version got installed; otherwise the original failure stands.
/// </summary>
public delegate Task<bool> UpdateTool(Action<string>? output, CancellationToken ct);

/// <summary>Marks one invocation of a tool active so a sibling retry update waits for it to exit first.</summary>
public delegate Task<IDisposable> AcquireTool(CancellationToken ct);

/// <summary>
/// The tool ran fine but its answer was unusable (no valid JSON verdict). The text may quote the model or the
/// analysed repository, so it must never be taken as the CLI saying it is outdated (audit OPR-03).
/// </summary>
public sealed class ModelOutputException(string message) : InvalidOperationException(message);

public static class UpdateRetry
{
    public static ICodeAgent Wrap(ICodeAgent inner, UpdateTool update, AcquireTool? acquire = null) => new CodeAgent(inner, update, acquire);
    public static IReviewer Wrap(IReviewer inner, UpdateTool update, AcquireTool? acquire = null) => new Reviewer(inner, update, acquire);
    public static IJsonAgent Wrap(IJsonAgent inner, UpdateTool update, AcquireTool? acquire = null) => new JsonAgent(inner, update, acquire);

    private static async Task<IDisposable?> AcquireAsync(AcquireTool? acquire, CancellationToken ct) =>
        acquire is not null ? await acquire(ct) : null;

    private static async Task<bool> UpdateAsync(string name, string reason, UpdateTool update, Action<AgentEvent> log, CancellationToken ct)
    {
        log(AgentEvent.Now(AgentRole.Orchestrator, AgentEventKind.Warning,
            $"{name} je na tenhle požadavek zastaralý ({Short(reason)}). Aktualizuji ho a zkusím to znovu…"));
        var updated = await update(line => log(AgentEvent.Now(AgentRole.Orchestrator, AgentEventKind.Info, line)), ct);
        log(updated
            ? AgentEvent.Now(AgentRole.Orchestrator, AgentEventKind.Info, $"{name} aktualizován, opakuji.")
            : AgentEvent.Now(AgentRole.Orchestrator, AgentEventKind.Error, $"{name} se aktualizovat nepodařilo (nebo už je nejnovější)."));
        return updated;
    }

    private static string Short(string text) => text.Length <= 160 ? text : text[..157] + "…";

    private sealed class CodeAgent(ICodeAgent inner, UpdateTool update, AcquireTool? acquire) : ICodeAgent
    {
        public string Name => inner.Name;

        public async Task<CodeAgentResult> RunAsync(CodeAgentRequest request, Action<AgentEvent> log, CancellationToken ct)
        {
            CodeAgentResult result;
            using (await AcquireAsync(acquire, ct))
                result = await inner.RunAsync(request, log, ct);
            if (result.Success || !CliUpdate.IsOutdatedMessage(result.Error)) return result;
            if (!await UpdateAsync(Name, result.Error!, update, log, ct)) return result;
            using (await AcquireAsync(acquire, ct))
                return await inner.RunAsync(request, log, ct);
        }
    }

    private sealed class Reviewer(IReviewer inner, UpdateTool update, AcquireTool? acquire) : IReviewer
    {
        public string Name => inner.Name;

        public async Task<ReviewResult> ReviewAsync(ReviewRequest request, Action<AgentEvent> log, CancellationToken ct)
        {
            try
            {
                using (await AcquireAsync(acquire, ct))
                    return await inner.ReviewAsync(request, log, ct);
            }
            catch (InvalidOperationException ex) when (ex is not ModelOutputException && CliUpdate.IsOutdatedMessage(ex.Message))
            {
                if (!await UpdateAsync(Name, ex.Message, update, log, ct)) throw;
            }
            using (await AcquireAsync(acquire, ct))
                return await inner.ReviewAsync(request, log, ct);
        }
    }

    private sealed class JsonAgent(IJsonAgent inner, UpdateTool update, AcquireTool? acquire) : IJsonAgent
    {
        public string Name => inner.Name;

        public async Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct)
        {
            try
            {
                using (await AcquireAsync(acquire, ct))
                    return await inner.AskAsync(request, log, ct);
            }
            catch (InvalidOperationException ex) when (ex is not ModelOutputException && CliUpdate.IsOutdatedMessage(ex.Message))
            {
                if (!await UpdateAsync(Name, ex.Message, update, log, ct)) throw;
            }
            using (await AcquireAsync(acquire, ct))
                return await inner.AskAsync(request, log, ct);
        }
    }
}
