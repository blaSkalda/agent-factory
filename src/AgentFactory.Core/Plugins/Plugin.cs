using AgentFactory.Core.Images;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Plugins;

/// <summary>What a plugin can do in a flow. Each flow step needs one capability; the user (or the planner) picks the plugin.</summary>
public enum Capability
{
    Implement,
    Review,
    Images,
    /// <summary>Can propose a flow: answers read-only with schema-enforced JSON (see <see cref="IJsonAgent"/>).</summary>
    Plan,
}

public enum ConnectionState
{
    Checking,
    NotInstalled,
    NotConnected,
    Ready,
    Error,
}

public sealed record PluginStatus(ConnectionState State, string Detail)
{
    public bool IsReady => State == ConnectionState.Ready;
    public static PluginStatus Checking { get; } = new(ConnectionState.Checking, "ověřuji…");
}

public enum ConnectActionKind
{
    /// <summary>
    /// Run <see cref="ConnectAction.Value"/> inside the app in this OS's own shell (<see cref="SystemShell"/>),
    /// with its output shown on the plugin card. No separate window.
    /// </summary>
    RunCommand,
    /// <summary>
    /// Removes the API key named <see cref="ConnectAction.Value"/> from the app's own store (owner, 2026-11-23: every
    /// plugin can sign out). A key in the user's environment stays: the app does not change the user's variables.
    /// </summary>
    ForgetSecret,
    /// <summary>Plugin-specific work (<see cref="IPlugin.RunTaskAsync"/>), e.g. a sign-in that needs a protocol, not a shell.</summary>
    PluginTask,
    /// <summary>Ask the user for a secret and store it under the name in <see cref="ConnectAction.Value"/>.</summary>
    EnterSecret,
    OpenUrl,
}

/// <summary>
/// A step the user can take to connect a plugin. Plain data: the UI decides how to carry it out, so the plugins
/// stay free of UI and testable.
/// </summary>
/// <param name="Confirm">A yes/no question the app asks before running the action (a sign-out); null = runs at once.</param>
public sealed record ConnectAction(ConnectActionKind Kind, string Label, string Value, string? Hint = null, string? Confirm = null);

/// <param name="Id">What the tool's <c>--model</c> flag takes.</param>
/// <param name="Label">What the user sees in the picker.</param>
/// <param name="Description">What the model is good for; shown as a tooltip and given to the flow planner.</param>
public sealed record ModelOption(string Id, string Label, string? Description = null);

public sealed record PluginInfo(
    string Id,
    string Name,
    string Vendor,
    string Description,
    string Billing,
    IReadOnlyList<Capability> Capabilities,
    IReadOnlyList<string> ImplementModes,
    bool Experimental = false)
{
    public bool Can(Capability capability) => Capabilities.Contains(capability);
}

/// <summary>What plugins get from the host: process runner, HTTP, secrets and executable lookup (all fakeable).</summary>
/// <param name="UpdateRunner">
/// Optional separate runner for CLI self-updates (<c>npm install -g</c>, <c>agy update</c>) so closing the app can
/// kill running agents without cutting an in-progress package install in half. Falls back to <see cref="Runner"/>.
/// </param>
public sealed record PluginContext(
    IProcessRunner Runner,
    HttpClient Http,
    Func<string, string?> GetSecret,
    Func<string, IEnumerable<string>?, string?> FindExecutable,
    IProcessRunner? UpdateRunner = null)
{
    public IProcessRunner EffectiveUpdateRunner => UpdateRunner ?? Runner;

    public static PluginContext Create(IProcessRunner runner, HttpClient http, Func<string, string?> getSecret, IProcessRunner? updateRunner = null) =>
        new(runner, http, getSecret, ExecutableLocator.Find, updateRunner);
}

public interface IPlugin
{
    PluginInfo Info { get; }

    /// <summary>Checks installation and sign-in. Must not throw for ordinary "not set up" states.</summary>
    Task<PluginStatus> ProbeAsync(CancellationToken ct);

    /// <summary>What the user can do next from this state (install, sign in, enter a key, open a page).</summary>
    IReadOnlyList<ConnectAction> ConnectActions(PluginStatus status);

    /// <summary>Runs a <see cref="ConnectActionKind.PluginTask"/>. Returns null on success, otherwise the reason.</summary>
    Task<string?> RunTaskAsync(string taskId, Action<string> output, CancellationToken ct) =>
        throw new NotSupportedException($"{Info.Name} nemá úlohu {taskId}.");

    /// <summary>
    /// Models the user can pick for a role. Empty means only the tool's own default is offered (the UI always adds
    /// "výchozí model" on top). Must not throw for ordinary "not set up" states.
    /// </summary>
    Task<IReadOnlyList<ModelOption>> ListModelsAsync(Capability role, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ModelOption>>([]);

    /// <summary>
    /// Updates the tool itself to its newest version (see <see cref="Updates.CliUpdate"/>). Null when the plugin has
    /// nothing to update (API-key plugins) or the tool is not installed. Must not throw for an ordinary failure.
    /// </summary>
    Task<Updates.ToolUpdateResult?> UpdateAsync(Action<string>? output, CancellationToken ct) =>
        Task.FromResult<Updates.ToolUpdateResult?>(null);

    /// <summary>
    /// How to open one of this tool's sessions interactively, in its own terminal window (<see cref="Sessions.InteractiveSessions"/>).
    /// Null when the tool keeps no sessions or is not installed.
    /// </summary>
    Sessions.InteractiveCommand? InteractiveSession(string sessionId, string? model) => null;

    ICodeAgent CreateImplementer() => throw new NotSupportedException($"{Info.Name} neumí implementovat.");
    IJsonAgent CreatePlanner() => throw new NotSupportedException($"{Info.Name} neumí navrhnout flow.");
    IReviewer CreateReviewer() => throw new NotSupportedException($"{Info.Name} neumí review.");
    IImageGenerator CreateImageGenerator(string? model) => throw new NotSupportedException($"{Info.Name} neumí obrázky.");
}
