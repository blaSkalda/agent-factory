using System.Collections.Concurrent;
using System.Diagnostics;
using AgentFactory.Core.Security;

namespace AgentFactory.Core.Sessions;

/// <summary>
/// How to open one tool session in the tool's own interactive UI: the executable, its arguments and the environment
/// changes (null value = remove the variable). The working directory is the run's repository: Claude Code files its
/// sessions by working directory and finds a session only from there.
/// </summary>
public sealed record InteractiveCommand(string Executable, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string?> Environment);

/// <summary>
/// The user steps into a node's tool session (owner, 2026-11-22: "Uživatel by měl mít možnost vstoupit do CLI
/// session"). The tool runs interactively in its own terminal window, resumed on the node's session, so the user talks
/// to the same agent that did the work; the factory's next fix into that session sees what was said there.
/// Measured 2026-11-22: <c>claude --resume &lt;id&gt;</c>, <c>codex resume &lt;id&gt;</c>, <c>agy --conversation &lt;id&gt;</c>.
/// No permission mode is passed: interactively the user approves the tool's actions themselves.
/// </summary>
public static class InteractiveSessions
{
    public static IReadOnlyList<string> ClaudeArguments(string sessionId, string? model) =>
        [.. ModelArgument("--model", model), "--resume", SessionId(sessionId)];

    public static IReadOnlyList<string> CodexArguments(string sessionId, string? model) =>
        ["resume", .. ModelArgument("--model", model), SessionId(sessionId)];

    public static IReadOnlyList<string> AntigravityArguments(string sessionId, string? model) =>
        [.. ModelArgument("--model", model), "--conversation", SessionId(sessionId)];

    /// <summary><c>grok --resume &lt;id&gt;</c> (grok 1.0.92 help: resume by id or title).</summary>
    public static IReadOnlyList<string> GrokArguments(string sessionId, string? model) =>
        [.. ModelArgument("--model", model), "--resume", SessionId(sessionId)];

    private static string SessionId(string id) =>
        ToolSessions.IsSafeId(id) ? id : throw new InvalidOperationException($"Neplatné id session: „{id}“.");

    private static string[] ModelArgument(string flag, string? model) =>
        string.IsNullOrWhiteSpace(model) ? [] : [flag, CliArgs.Value(model, "model")];
}

/// <summary>
/// The terminal windows the user opened on tool sessions, by session id. While one is open, the factory must not
/// drive the same session (a fix from a review, a follow-up): two processes on one session would interleave turns.
/// </summary>
public sealed class OpenSessions : IDisposable
{
    private readonly ConcurrentDictionary<string, Process> _open = new(StringComparer.Ordinal);

    /// <summary>A window closed (the user ended the tool); the argument is the session id.</summary>
    public event Action<string>? Closed;

    public bool IsOpen(string? sessionId) => sessionId is not null && _open.TryGetValue(sessionId, out var p) && !HasExited(p);

    /// <summary>
    /// Starts the tool in a new console window of its own (Windows: a console program started by a GUI program
    /// without <c>CreateNoWindow</c> gets one; the default terminal, e.g. Windows Terminal, hosts it). Returns null on
    /// success, otherwise the reason.
    /// </summary>
    public string? Open(string sessionId, InteractiveCommand command, string workingDirectory)
    {
        if (!OperatingSystem.IsWindows()) return "Vstup do session v terminálu zatím umí jen Windows.";
        if (IsOpen(sessionId)) return "Tahle session už je otevřená v terminálu.";
        if (!Directory.Exists(workingDirectory)) return $"Složka repozitáře neexistuje: {workingDirectory}";
        var viaCmd = command.Executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || command.Executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        if (viaCmd && command.Arguments.Any(CliArgs.HasCmdMetacharacters)) return "Argumenty obsahují znaky, které by cmd.exe vyložil jako příkaz.";

        var info = new ProcessStartInfo(command.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = workingDirectory,
        };
        foreach (var arg in command.Arguments) info.ArgumentList.Add(arg);
        foreach (var (name, value) in command.Environment)
        {
            if (value is null) info.Environment.Remove(name);
            else info.Environment[name] = value;
        }

        // Registered before Start, so a window that closes at once is removed by its own Exited handler instead of being
        // stored afterwards as a dead process; a failed start is removed and disposed here (agy code review H-6).
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.Exited += (_, _) =>
        {
            _open.TryRemove(new KeyValuePair<string, Process>(sessionId, process));
            process.Dispose();
            Closed?.Invoke(sessionId);
        };
        _open[sessionId] = process;
        try
        {
            if (process.Start()) return null;
            Forget(sessionId, process);
            return "Terminál se nespustil.";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Forget(sessionId, process);
            return $"Terminál se nespustil: {ex.Message}";
        }
    }

    private void Forget(string sessionId, Process process)
    {
        _open.TryRemove(new KeyValuePair<string, Process>(sessionId, process));
        process.Dispose();
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return true; } // disposed after exit
    }

    /// <summary>Forgets the windows; they stay open (closing the factory does not end the user's own terminal).</summary>
    public void Dispose() => _open.Clear();
}
