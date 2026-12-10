using AgentFactory.Core.Flow;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Sessions;

/// <summary>
/// A message to one implement node after its run, continued in the node's own tool session (warm): it remembers its
/// plan, its work and the handoffs it started with, so nothing is re-run.
/// </summary>
public static class NodeFollowUp
{
    public static bool CanContinue(NodeSessionRecord node) =>
        node.Kind == StepKind.Implement && !string.IsNullOrWhiteSpace(node.SessionId) && !node.SessionDeleted;

    public static string Prompt(string message, string stepId) => $"""
        The user is back after the flow run and continues your session with a new request:

        {message.Trim()}

        Same rules as before: work in this repository, do NOT commit, push, stash or create branches. Then update
        your handoff `{FlowContext.RelativeFile(stepId)}` (add what you changed now and why) and end with a short
        summary in Czech.
        """;

    public static Task<CodeAgentResult> RunAsync(
        ICodeAgent agent, NodeSessionRecord node, string repoPath, string message, Action<AgentEvent> log, CancellationToken ct)
    {
        if (!CanContinue(node))
            throw new InvalidOperationException($"Uzel „{node.Title}“ nemá session, ve které by šlo pokračovat.");
        return agent.RunAsync(new CodeAgentRequest(repoPath, Prompt(message, node.StepId), node.SessionId, node.Model, node.Mode), log, ct);
    }
}

/// <summary>Where a tool keeps one session on disk, and how big it is. Empty <see cref="Paths"/> = not found.</summary>
public sealed record ToolSessionInfo(string PluginId, string SessionId, IReadOnlyList<string> Paths, long Bytes)
{
    public bool Exists => Paths.Count > 0;
}

/// <summary>
/// The tools' own session storage, measured 2026-11-20:
/// <list type="bullet">
/// <item>Claude Code: <c>~/.claude/projects/&lt;encoded working dir&gt;/&lt;id&gt;.jsonl</c> (plus an <c>&lt;id&gt;/</c> folder when subagents ran).</item>
/// <item>Codex: <c>~/.codex/sessions/YYYY/MM/DD/rollout-…-&lt;id&gt;.jsonl</c>; deleted through its own <c>codex delete &lt;id&gt;</c>.</item>
/// <item>Antigravity CLI: <c>~/.gemini/antigravity-cli/conversations/&lt;id&gt;.db</c> (+ <c>-wal</c>/<c>-shm</c>) and <c>brain/&lt;id&gt;/</c>.</item>
/// </list>
/// Only sessions the factory itself started (from run records) are offered for deletion.
/// </summary>
public static class ToolSessions
{
    public const string Claude = "claude-code";
    public const string Antigravity = "antigravity";
    public const string Codex = "codex";
    public const string Grok = "grok";

    /// <summary>
    /// A session id that can only ever name one file and never reads as a flag: letters, digits, dashes (UUID-like),
    /// starting with a letter or digit.
    /// </summary>
    public static bool IsSafeId(string id) =>
        id.Length is >= 8 and <= 80 && char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static ToolSessionInfo Locate(string pluginId, string sessionId, string home)
    {
        // A tool's folder that cannot be listed (permissions, a folder vanishing mid-scan) means "nothing found", not a
        // failed cleanup page (agy code review L-8).
        try { return LocateCore(pluginId, sessionId, home); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(pluginId, sessionId, [], 0); }
    }

    private static ToolSessionInfo LocateCore(string pluginId, string sessionId, string home)
    {
        if (!IsSafeId(sessionId)) return new(pluginId, sessionId, [], 0);
        var paths = new List<string>();
        switch (pluginId)
        {
            case Claude:
                var projects = Path.Combine(home, ".claude", "projects");
                if (Directory.Exists(projects))
                    foreach (var project in Directory.EnumerateDirectories(projects))
                    {
                        var file = Path.Combine(project, sessionId + ".jsonl");
                        if (File.Exists(file)) paths.Add(file);
                        var dir = Path.Combine(project, sessionId);
                        if (Directory.Exists(dir)) paths.Add(dir);
                    }
                break;
            case Codex:
                var sessions = Path.Combine(home, ".codex", "sessions");
                if (Directory.Exists(sessions))
                    paths.AddRange(Directory.EnumerateFiles(sessions, $"rollout-*-{sessionId}.jsonl", SearchOption.AllDirectories));
                break;
            case Antigravity:
                var root = Path.Combine(home, ".gemini", "antigravity-cli");
                foreach (var suffix in new[] { ".db", ".db-wal", ".db-shm" })
                {
                    var file = Path.Combine(root, "conversations", sessionId + suffix);
                    if (File.Exists(file)) paths.Add(file);
                }
                var brain = Path.Combine(root, "brain", sessionId);
                if (Directory.Exists(brain)) paths.Add(brain);
                break;
            case Grok:
                // Documented: ~/.grok/sessions/, keyed by working directory; the layout inside is not, so anything
                // named after the session id counts (not measured: no signed-in run yet).
                var grokSessions = Path.Combine(home, ".grok", "sessions");
                if (Directory.Exists(grokSessions))
                    paths.AddRange(Directory.EnumerateFileSystemEntries(grokSessions, $"*{sessionId}*", SearchOption.AllDirectories)
                        .Where(p => !paths.Any(known => p.StartsWith(known + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))));
                break;
        }
        return new(pluginId, sessionId, paths, paths.Sum(SizeOf));
    }

    /// <summary>
    /// Deletes one session permanently. Codex goes through its own <c>codex delete</c> when the exe is known (it also
    /// cleans its index); everything else removes the located files. Returns null on success, otherwise the reason.
    /// </summary>
    public static async Task<string?> DeleteAsync(ToolSessionInfo session, IProcessRunner runner, string? codexExecutable, CancellationToken ct, string? grokExecutable = null)
    {
        if (!IsSafeId(session.SessionId)) return "Neplatné id session.";
        // Grok's own `grok sessions delete <id>` first, like Codex (it knows its own layout); files as the fallback.
        if (session.PluginId == Grok && grokExecutable is not null)
        {
            try
            {
                var result = await runner.RunAsync(new ProcessSpec(grokExecutable, ["sessions", "delete", session.SessionId], AgentFactory.Core.Security.PrivateTemp.Folder("probe"), null, AgentFactory.Core.Security.AgentEnvironment.ForOtherTool()), null, null, ct);
                if (result.ExitCode == 0) return null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Fall back to removing the files below.
            }
        }
        if (session.PluginId == Codex && codexExecutable is not null)
        {
            try
            {
                var result = await runner.RunAsync(new ProcessSpec(codexExecutable, ["delete", session.SessionId], AgentFactory.Core.Security.PrivateTemp.Folder("probe"), null, AgentFactory.Core.Security.AgentEnvironment.ForOtherTool()), null, null, ct);
                if (result.ExitCode == 0) return null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Fall back to removing the files below.
            }
        }
        if (!session.Exists) return null; // nothing left on disk
        try
        {
            foreach (var path in session.Paths)
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                else if (File.Exists(path)) File.Delete(path);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Session {session.SessionId} nejde smazat: {ex.Message}";
        }
    }

    private static long SizeOf(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            return Directory.Exists(path)
                ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
                : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
