using System.Text.RegularExpressions;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Updates;

/// <param name="Succeeded">The update command finished without error (whether or not anything changed).</param>
/// <param name="Detail">One line for the user, e.g. "2.1.239 → 2.1.329" or the error.</param>
public sealed record ToolUpdateResult(bool Succeeded, string? VersionBefore, string? VersionAfter, string Detail)
{
    /// <summary>A new version is installed; worth re-probing the plugin and retrying a refused call.</summary>
    public bool Changed => Succeeded && VersionAfter is not null && VersionAfter != VersionBefore;
}

/// <summary>
/// Updates a CLI tool in place. A tool installed with npm is updated with <c>npm install -g &lt;package&gt;@latest</c>,
/// not with its own <c>update</c> command: Claude Code's npm shim runs a native <c>claude.exe</c>, and a running exe
/// cannot be replaced on Windows. Anything else (agy's own installer, Claude's native installer) runs
/// <c>&lt;tool&gt; update</c>; all three CLIs have it (checked 2026-11-20).
/// </summary>
public static partial class CliUpdate
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(6);

    /// <summary>The command that updates <paramref name="executable"/>.</summary>
    public static ProcessSpec Command(string executable, string? npmPackage, string? npm, string workingDirectory) =>
        npmPackage is not null && npm is not null && IsNpmInstall(executable, npmPackage)
            ? new ProcessSpec(npm, ["install", "-g", $"{npmPackage}@latest"], workingDirectory)
            : new ProcessSpec(executable, ["update"], workingDirectory);

    /// <summary>
    /// True when the executable belongs to a global npm install of <paramref name="npmPackage"/>: either it lives
    /// inside <c>node_modules/&lt;package&gt;</c> (a native exe behind an npm shim) or it is the shim next to it.
    /// </summary>
    public static bool IsNpmInstall(string executable, string npmPackage)
    {
        var packagePath = Path.Combine("node_modules", npmPackage.Replace('/', Path.DirectorySeparatorChar));
        if (executable.Contains(packagePath, StringComparison.OrdinalIgnoreCase)) return true;
        var dir = Path.GetDirectoryName(executable);
        return dir is not null && File.Exists(Path.Combine(dir, packagePath, "package.json"));
    }

    /// <summary>The first x.y.z in a <c>--version</c> output ("2.1.239 (Claude Code)", "codex-cli 0.170.0").</summary>
    public static string? ParseVersion(string text) => VersionRegex().Match(text) is { Success: true } m ? m.Value : null;

    /// <summary>
    /// Whether a tool's error says the tool itself is too old, e.g. Claude Code 2.1.239 on 2026-11-19:
    /// "… does not support this model; version 2.1.280 or newer is required. Run 'claude update'".
    /// </summary>
    public static bool IsOutdatedMessage(string? text) =>
        text is not null && OutdatedRegex().IsMatch(text);

    public static async Task<string?> VersionAsync(
        IProcessRunner runner, string executable, CancellationToken ct, IReadOnlyDictionary<string, string?>? environment = null)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await runner.RunAsync(new ProcessSpec(executable, ["--version"], AgentFactory.Core.Security.PrivateTemp.Folder("probe"), null, environment), null, null, timeout.Token);
            return ParseVersion(result.StdOut + "\n" + result.StdErr);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Runs the update and reports the version before and after. Never throws for an ordinary failure.</summary>
    /// <param name="environment">Overrides for every process started here (Claude: <see cref="Claude.ClaudeCli.EnvironmentOverrides"/>).</param>
    public static async Task<ToolUpdateResult> RunAsync(
        IProcessRunner runner, string executable, string? npmPackage, string? npm, Action<string>? output, CancellationToken ct,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        var before = await VersionAsync(runner, executable, ct, environment);
        var spec = Command(executable, npmPackage, npm, AgentFactory.Core.Security.PrivateTemp.Folder("probe")) with { Environment = environment };
        output?.Invoke($"> {Path.GetFileName(spec.FileName)} {string.Join(' ', spec.Arguments)}");
        ProcessResult result;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            result = await runner.RunAsync(spec, output, output, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, before, before, $"aktualizace nedoběhla do {Timeout.TotalMinutes:0} minut");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new(false, before, before, ex.Message);
        }

        var after = await VersionAsync(runner, executable, ct, environment);
        if (result.ExitCode != 0)
        {
            var reason = LastLine(result.StdErr) ?? LastLine(result.StdOut) ?? $"kód {result.ExitCode}";
            return new(false, before, after, $"aktualizace selhala: {reason}");
        }
        string detail;
        if (after is null) detail = "aktualizováno";
        else detail = before is null || before == after ? $"aktuální ({after})" : $"{before} → {after}";
        return new(true, before, after, detail);
    }

    private static string? LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();

    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"or newer is required|(claude|codex|agy) update|please (update|upgrade)|update to the latest version", RegexOptions.IgnoreCase)]
    private static partial Regex OutdatedRegex();
}

/// <summary>
/// Keeps the CLI tools current behind the scenes. Updates run one at a time (two npm installs at once corrupt each
/// other), and a tool updated in the last <see cref="RecentWindow"/> is not updated again: parallel flow nodes that
/// all hit "your CLI is too old" share one update.
/// </summary>
public sealed class ToolUpdater(IReadOnlyList<IPlugin> plugins, TimeProvider? clock = null) : IDisposable
{
    /// <summary>How often the startup / periodic update runs.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(12);
    public static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(15);

    /// <summary>Whether the user allows updates behind the scenes. A refusal as "too old" only reports when off (audit OPR-03).</summary>
    public Func<bool> AutoUpdateAllowed { get; set; } = () => true;

    /// <summary>A plugin the user switched off is left alone by the update batch (2026-11-23).</summary>
    public Func<IPlugin, bool> IsEnabled { get; set; } = _ => true;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Dispose() => _gate.Dispose();
    private readonly Dictionary<string, (DateTimeOffset At, ToolUpdateResult Result)> _recent = [];

    private sealed class PluginState
    {
        public int ActiveCalls;
        public int PendingUpdates;
        public TaskCompletionSource CallsIdle = Completed();
        public TaskCompletionSource UpdatesDone = Completed();
    }

    // A batch (UpdateAllAsync) and the tools' users (a plan, a run) exclude each other; both sides decide under
    // _state, so there is no window between "nobody is using the tools" and "the batch has started".
    // Per-plugin active calls are tracked under the same lock so a mid-run retry update waits for sibling nodes
    // using the same plugin to exit before replacing its executable.
    private readonly object _state = new();
    private readonly Dictionary<string, PluginState> _plugins = new(StringComparer.Ordinal);
    private int _users;
    private bool _batchRunning;
    private TaskCompletionSource _batchDone = Completed();

    private PluginState StateOf(string pluginId)
    {
        if (!_plugins.TryGetValue(pluginId, out var state))
            _plugins[pluginId] = state = new PluginState();
        return state;
    }

    public static bool IsDue(DateTimeOffset? lastRun, DateTimeOffset now) => lastRun is null || now - lastRun >= Interval;

    /// <summary>True while an update is running; flow runs wait for it (an exe cannot be replaced while it runs).</summary>
    public bool IsBusy
    {
        get { lock (_state) return _batchRunning || _gate.CurrentCount == 0; }
    }

    /// <summary>True while a plan or a run holds <see cref="UseAsync"/>; a batch update does not start then.</summary>
    public bool InUse
    {
        get { lock (_state) return _users > 0; }
    }

    /// <summary>Waits until no update is running: the whole batch, not just the tool being updated right now.</summary>
    public async Task WaitIdleAsync(CancellationToken ct)
    {
        Task batch;
        lock (_state) batch = _batchDone.Task;
        await batch.WaitAsync(ct);
        await _gate.WaitAsync(ct);
        _gate.Release();
    }

    /// <summary>
    /// Marks the tools as in use for as long as the returned handle lives (a plan, a run): waits for a running batch
    /// to finish, and no batch starts until the handle is disposed. A refused-as-too-old retry still updates the one
    /// tool that asked (<see cref="UpdateForRetryAsync"/>).
    /// </summary>
    public async Task<IDisposable> UseAsync(CancellationToken ct)
    {
        while (true)
        {
            Task batch;
            lock (_state)
            {
                if (!_batchRunning)
                {
                    _users++;
                    return new Use(this);
                }
                batch = _batchDone.Task;
            }
            await batch.WaitAsync(ct);
        }
    }

    private sealed class Use(ToolUpdater owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            lock (owner._state) owner._users--;
        }
    }

    /// <summary>
    /// Updates every installed tool that can update itself. Returns one line per tool, or null without updating
    /// anything when a plan or a run is using the tools (or another batch runs): the caller tries again later.
    /// </summary>
    public async Task<IReadOnlyList<(IPlugin Plugin, ToolUpdateResult Result)>?> UpdateAllAsync(Action<string>? output, CancellationToken ct)
    {
        TaskCompletionSource done;
        lock (_state)
        {
            if (_users > 0 || _batchRunning) return null;
            _batchRunning = true;
            done = _batchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            var results = new List<(IPlugin, ToolUpdateResult)>();
            foreach (var plugin in plugins.Where(p => IsEnabled(p)))
            {
                if (await UpdateAsync(plugin, output, force: true, ct) is { } result)
                    results.Add((plugin, result));
            }
            return results;
        }
        finally
        {
            lock (_state) _batchRunning = false;
            done.TrySetResult();
        }
    }

    /// <summary>
    /// Marks one invocation of <paramref name="pluginId"/> as active while the returned handle lives. Waits while a
    /// mid-run retry update for the same plugin is pending or running, and makes such an update wait until every
    /// sibling call on this plugin finishes so the executable is never replaced underneath a running process.
    /// </summary>
    public async Task<IDisposable> UseToolAsync(string pluginId, CancellationToken ct)
    {
        while (true)
        {
            Task waitUpdates;
            lock (_state)
            {
                var ps = StateOf(pluginId);
                if (ps.PendingUpdates == 0)
                {
                    if (ps.ActiveCalls++ == 0)
                        ps.CallsIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    return new ToolUse(this, pluginId);
                }
                waitUpdates = ps.UpdatesDone.Task;
            }
            await waitUpdates.WaitAsync(ct);
        }
    }

    private sealed class ToolUse(ToolUpdater owner, string pluginId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            TaskCompletionSource? idle = null;
            lock (owner._state)
            {
                var ps = owner.StateOf(pluginId);
                if (--ps.ActiveCalls == 0) idle = ps.CallsIdle;
            }
            idle?.TrySetResult();
        }
    }

    /// <summary>
    /// Updates one tool after it refused a call as too old. True when a new version got installed, i.e. a retry
    /// has a chance. Waits until sibling calls using the same plugin have finished so the binary is not replaced
    /// while running. Parallel nodes that hit the refusal share one update: a successful update that finished after
    /// <paramref name="refusedAt"/> (the moment the call failed) is reused. One that finished before the refusal is
    /// not, since the refusal came from the already updated tool; nor is a failed one, which may have been transient.
    /// The app's callers (<see cref="UpdateRetry"/>) call this right after the refusal and leave
    /// <paramref name="refusedAt"/> at its default, "now": the gap only risks one extra update, never a wrong reuse.
    /// </summary>
    public async Task<bool> UpdateForRetryAsync(string pluginId, Action<string>? output, CancellationToken ct, DateTimeOffset? refusedAt = null)
    {
        var plugin = plugins.FirstOrDefault(p => p.Info.Id == pluginId);
        if (plugin is null) return false;
        if (!AutoUpdateAllowed())
        {
            output?.Invoke($"{plugin.Info.Name} je zastaralý, ale automatické aktualizace jsou vypnuté. Aktualizuj ho ručně (Pluginy → Aktualizace).");
            return false;
        }
        var at = refusedAt ?? _clock.GetUtcNow();

        Task waitCalls;
        lock (_state)
        {
            var ps = StateOf(pluginId);
            if (ps.PendingUpdates++ == 0)
                ps.UpdatesDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waitCalls = ps.ActiveCalls > 0 ? ps.CallsIdle.Task : Task.CompletedTask;
        }
        try
        {
            if (!waitCalls.IsCompleted)
            {
                output?.Invoke($"Čekám, než ostatní uzly nástroje {plugin.Info.Name} doběhnou před jeho aktualizací…");
                await waitCalls.WaitAsync(ct);
            }
            return await UpdateAsync(plugin, output, force: false, ct, at) is { Changed: true };
        }
        finally
        {
            TaskCompletionSource? done = null;
            lock (_state)
            {
                var ps = StateOf(pluginId);
                if (--ps.PendingUpdates == 0) done = ps.UpdatesDone;
            }
            done?.TrySetResult();
        }
    }

    private async Task<ToolUpdateResult?> UpdateAsync(IPlugin plugin, Action<string>? output, bool force, CancellationToken ct, DateTimeOffset? refusedAt = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var id = plugin.Info.Id;
            var now = _clock.GetUtcNow();
            if (!force && _recent.TryGetValue(id, out var recent) && now - recent.At < RecentWindow
                && (refusedAt is null || recent.At >= refusedAt))
                return recent.Result;
            var result = await plugin.UpdateAsync(output, ct);
            if (result is { Succeeded: true }) _recent[id] = (_clock.GetUtcNow(), result);
            else _recent.Remove(id);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TaskCompletionSource Completed()
    {
        var tcs = new TaskCompletionSource();
        tcs.SetResult();
        return tcs;
    }
}
