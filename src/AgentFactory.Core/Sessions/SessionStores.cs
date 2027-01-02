using System.Text.Json;
using AgentFactory.Core.Flow;

namespace AgentFactory.Core.Sessions;

/// <summary>
/// One piece of work the user keeps around: a repository, a task, a default tool and the flow graph. The app holds
/// several and switches between them (owner, 2026-11-20: "session management").
/// </summary>
public sealed record FactoryTask
{
    public string Id { get; init; } = StoreFiles.NewId();
    public string Name { get; init; } = "Nová úloha";
    public string RepoPath { get; init; } = "";
    public string TaskText { get; init; } = "";
    public string DefaultToolId { get; init; } = "";
    public string DefaultModel { get; init; } = "";
    public string FlowSummary { get; init; } = "";
    public List<FlowStep> Flow { get; init; } = [];
    /// <summary>The planner's refined task (<see cref="FlowPlan.Brief"/>); runs get it beside <see cref="TaskText"/>.</summary>
    public string Brief { get; init; } = "";
    /// <summary>The task text the brief was made from: when the user edits the task later, the brief may be stale.</summary>
    public string BriefTaskText { get; init; } = "";
    /// <summary>The user's refinement messages since the last proposal, with what the planner changed.</summary>
    public List<RefineTurn> Refinements { get; init; } = [];
    /// <summary>Run the flow step by step: ideal path, no retry, re-planned after every layer (2026-12-10).</summary>
    public bool Stepwise { get; init; }
    /// <summary>Run in a git worktree of its own (<see cref="Git.GitWorktrees"/>), so other tasks can run on the repository meanwhile.</summary>
    public bool UseWorktree { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>An implement node of a finished run and the tool session it ended with; the handle for a follow-up.</summary>
/// <param name="SessionId">The tool's own session id (Claude session, agy conversation, Codex thread); null if none started.</param>
/// <param name="SessionDeleted">The user deleted the tool's session data; a follow-up can no longer continue it.</param>
public sealed record NodeSessionRecord(
    string StepId,
    string Title,
    StepKind Kind,
    string PluginId,
    string? Model,
    string? Mode,
    string? SessionId,
    StepState FinalState,
    bool SessionDeleted = false)
{
    /// <summary>What the node's tools reported spending in this run, follow-ups included; null when nothing was reported.</summary>
    public TokenUsage? Usage { get; init; }
}

/// <summary>A message the user sent to a node after the run, and how it went.</summary>
public sealed record FollowUpRecord(DateTimeOffset At, string StepId, string Message, bool Success, string Summary);

/// <summary>Everything worth keeping about one flow run (the large parts live next to it: log, diff, handoffs).</summary>
public sealed record RunRecord
{
    public string Id { get; init; } = StoreFiles.NewId();
    public string TaskId { get; init; } = "";
    public string TaskName { get; init; } = "";
    public string RepoPath { get; init; } = "";
    public string TaskText { get; init; } = "";
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset EndedAt { get; init; }
    public RunStatus Status { get; init; }
    public string? Error { get; init; }
    public string StatusText { get; init; } = "";
    public string FlowSummary { get; init; } = "";
    public List<FlowStep> Flow { get; init; } = [];
    public List<NodeSessionRecord> Nodes { get; init; } = [];
    /// <summary><c>git stash create</c> tree of the run's start; follow-ups diff against it too.</summary>
    public string? BaselineTreeIsh { get; init; }
    public List<string> BaselineUntracked { get; init; } = [];
    public string? ReviewSummary { get; init; }
    public decimal CostUsd { get; init; }
    public List<FollowUpRecord> FollowUps { get; init; } = [];
    /// <summary>Images the run's images nodes saved (the repository may ignore their folder, so the diff does not show them).</summary>
    public List<GeneratedImage> Images { get; init; } = [];
    /// <summary>The run this one continued ("Pokračovat od stavu"); null for a fresh run.</summary>
    public string? ResumedFromRunId { get; init; }
    /// <summary>The git worktree the run worked in; null = the repository folder itself.</summary>
    public Git.RunWorktree? Worktree { get; init; }

    public FlowPlan Plan => new(FlowSummary, Flow);
    /// <summary>Where the run's files, handoffs and tool sessions live: its worktree, or the repository.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string WorkPath => Worktree?.Path ?? RepoPath;
    public Git.GitBaseline? Baseline => BaselineTreeIsh is null ? null : new(BaselineTreeIsh, BaselineUntracked.ToHashSet());
}

internal static class StoreFiles
{
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Sortable by time and safe as a folder name: 20261120-143005-1a2b3c.</summary>
    public static string NewId() => $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";

    /// <summary>Ids come from our own files, but a damaged or hand-edited file must not turn into a path outside the store.</summary>
    public static bool IsSafeId(string id) =>
        id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>
    /// Writes through a temporary file of its own (two writers never share one) and replaces the target, retrying briefly
    /// while a reader holds it (Windows refuses the move then); the temporary file never stays behind (agy review H-5).
    /// </summary>
    public static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, text);
            const int attempts = 5;
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < attempts)
                {
                    Thread.Sleep(40 * attempt);
                }
            }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a stray .tmp is harmless */ }
        }
    }

    public static T? Read<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            // Shared for writing and deleting, so a reader never blocks WriteAtomic's replace.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream, Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }
}

/// <summary>The user's tasks, one JSON file each in <c>%APPDATA%\AgentFactory\tasks</c>.</summary>
public sealed class TaskStore(string folder)
{
    public string Folder { get; } = folder;

    public IReadOnlyList<FactoryTask> List()
    {
        if (!Directory.Exists(Folder)) return [];
        return Directory.EnumerateFiles(Folder, "*.json")
            .Select(StoreFiles.Read<FactoryTask>)
            .OfType<FactoryTask>()
            .Where(t => StoreFiles.IsSafeId(t.Id))
            .OrderByDescending(t => t.UpdatedAt)
            .ToList();
    }

    public FactoryTask? Get(string id) => StoreFiles.IsSafeId(id) ? StoreFiles.Read<FactoryTask>(PathOf(id)) : null;

    public FactoryTask Save(FactoryTask task)
    {
        if (!StoreFiles.IsSafeId(task.Id)) throw new ArgumentException($"Neplatné id úlohy: {task.Id}");
        var saved = task with { UpdatedAt = DateTimeOffset.Now };
        StoreFiles.WriteAtomic(PathOf(task.Id), JsonSerializer.Serialize(saved, StoreFiles.Json));
        return saved;
    }

    public void Delete(string id)
    {
        if (StoreFiles.IsSafeId(id) && File.Exists(PathOf(id))) File.Delete(PathOf(id));
    }

    private string PathOf(string id) => Path.Combine(Folder, id + ".json");
}

/// <summary>A handoff file kept with a run (copied from the repository's <c>.agent-factory/context</c>).</summary>
public sealed record HandoffFile(string Name, string Text);

/// <summary>
/// Finished runs, one folder each in <c>%APPDATA%\AgentFactory\runs\&lt;id&gt;</c>: <c>run.json</c>, <c>log.txt</c>,
/// <c>diff.patch</c> and <c>context/*.md</c> (the handoffs, copied because the next run empties the repository's
/// context folder).
/// </summary>
public sealed class RunStore(string folder)
{
    public string Folder { get; } = folder;

    public void Save(RunRecord run, string log, string diff, string? contextFolder)
    {
        var dir = DirOf(run.Id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "log.txt"), Security.SecretRedactor.Redact(log));
        File.WriteAllText(Path.Combine(dir, "diff.patch"), diff);
        if (contextFolder is not null && Directory.Exists(contextFolder))
        {
            var target = Path.Combine(dir, "context");
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(contextFolder, "*.md"))
            {
                // A link would copy whatever it points at (a secret file) into the history (audit C-04).
                if (Security.LinkGuard.IsLink(file)) continue;
                try { File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true); }
                catch (IOException) { /* a handoff still being written by a tool: the rest is worth keeping */ }
            }
        }
        Update(run);
    }

    /// <summary>Rewrites run.json (after a follow-up or a deleted session).</summary>
    public void Update(RunRecord run) =>
        StoreFiles.WriteAtomic(Path.Combine(DirOf(run.Id), "run.json"), JsonSerializer.Serialize(run, StoreFiles.Json));

    public IReadOnlyList<RunRecord> List(string? taskId = null)
    {
        if (!Directory.Exists(Folder)) return [];
        return Directory.EnumerateDirectories(Folder)
            .Select(d => StoreFiles.Read<RunRecord>(Path.Combine(d, "run.json")))
            .OfType<RunRecord>()
            .Where(r => StoreFiles.IsSafeId(r.Id) && (taskId is null || r.TaskId == taskId))
            .OrderByDescending(r => r.StartedAt)
            .ToList();
    }

    public RunRecord? Get(string id) => StoreFiles.IsSafeId(id) ? StoreFiles.Read<RunRecord>(Path.Combine(DirOf(id), "run.json")) : null;

    public string ReadLog(string id) => ReadText(id, "log.txt");
    public string ReadDiff(string id) => ReadText(id, "diff.patch");

    public void AppendLog(string id, string text) => File.AppendAllText(Path.Combine(DirOf(id), "log.txt"), Security.SecretRedactor.Redact(text));
    public void WriteDiff(string id, string diff) => StoreFiles.WriteAtomic(Path.Combine(DirOf(id), "diff.patch"), diff);

    public IReadOnlyList<HandoffFile> Handoffs(string id)
    {
        // The id is checked before DirOf, which throws on a bad one (the check after it never ran; agy code review M-23),
        // and a handoff that cannot be read right now is left out instead of failing the whole list.
        if (!StoreFiles.IsSafeId(id)) return [];
        var dir = Path.Combine(DirOf(id), "context");
        if (!Directory.Exists(dir)) return [];
        var files = new List<HandoffFile>();
        foreach (var f in Directory.EnumerateFiles(dir, "*.md")
                     .OrderBy(f => Path.GetFileName(f) == FlowContext.FlowFileName ? 0 : 1).ThenBy(f => f, StringComparer.Ordinal))
        {
            try { files.Add(new HandoffFile(Path.GetFileName(f), File.ReadAllText(f))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* skipped */ }
        }
        return files;
    }

    public void Delete(string id)
    {
        if (StoreFiles.IsSafeId(id) && Directory.Exists(DirOf(id))) Directory.Delete(DirOf(id), recursive: true);
    }

    private string ReadText(string id, string name)
    {
        if (!StoreFiles.IsSafeId(id)) return "";
        var path = Path.Combine(DirOf(id), name);
        try { return File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    private string DirOf(string id) =>
        StoreFiles.IsSafeId(id) ? Path.Combine(Folder, id) : throw new ArgumentException($"Neplatné id běhu: {id}");

    /// <summary>
    /// The record of a run that is still going, saved after every node (owner, 2026-11-20: continue "od chyby /
    /// přerušení"). If the app is closed or dies, this is what Historie has: status <see cref="RunStatus.Interrupted"/>,
    /// the nodes' states as of the last checkpoint, the baseline and the sessions known so far. The final record of a
    /// run that does end replaces it under the same id.
    /// </summary>
    public static RunRecord Checkpoint(
        string id, FactoryTask task, string repoPath, FlowPlan plan, DateTimeOffset startedAt, RunProgress? progress,
        IReadOnlyDictionary<string, StepState> states)
    {
        var record = FromResult(task, repoPath, plan, startedAt, null, "Běh nedoběhl: aplikace byla zavřena nebo spadla, než skončil.", states,
            "běh přerušen (aplikace skončila dřív než flow)", id);
        return record with
        {
            Status = RunStatus.Interrupted,
            Nodes = record.Nodes.Select(n => (progress is not null && progress.NodeSessions.TryGetValue(n.StepId, out var session)
                ? n with { SessionId = session } : n) with { Usage = progress?.NodeUsage.GetValueOrDefault(n.StepId) }).ToList(),
            CostUsd = progress?.NodeUsage.Values.Sum(u => u.CostUsd ?? 0) ?? 0,
            Images = progress?.Images.ToList() ?? [],
            BaselineTreeIsh = progress?.Baseline?.TreeIsh,
            BaselineUntracked = progress?.Baseline?.UntrackedFiles.ToList() ?? [],
        };
    }

    /// <summary>The record of a finished run: plan, node sessions, baseline and result.</summary>
    public static RunRecord FromResult(
        FactoryTask task, string repoPath, FlowPlan plan, DateTimeOffset startedAt, RunResult? result, string statusText,
        IReadOnlyDictionary<string, StepState> states, string? error = null, string? id = null) => new()
        {
            Id = id ?? StoreFiles.NewId(),
            TaskId = task.Id,
            TaskName = task.Name,
            RepoPath = repoPath,
            TaskText = task.TaskText,
            StartedAt = startedAt,
            EndedAt = DateTimeOffset.Now,
            Status = result?.Status ?? RunStatus.Failed,
            Error = result?.Error ?? error,
            StatusText = statusText,
            FlowSummary = plan.Summary,
            Flow = plan.Steps.ToList(),
            Nodes = plan.Steps.Select(s => new NodeSessionRecord(
                s.Id, s.Title, s.Kind, s.PluginId, s.Model, s.Mode,
                result is not null && result.NodeSessions.TryGetValue(s.Id, out var session) ? session : null,
                states.TryGetValue(s.Id, out var state) ? state : StepState.Pending)
            {
                Usage = result?.NodeUsage.GetValueOrDefault(s.Id),
            }).ToList(),
            BaselineTreeIsh = result?.Baseline?.TreeIsh,
            BaselineUntracked = result?.Baseline?.UntrackedFiles.ToList() ?? [],
            ReviewSummary = result?.LastReview?.Summary,
            CostUsd = result?.CostUsd ?? 0,
            Images = result?.Images.ToList() ?? [],
        };
}

/// <summary>
/// The diff of a run that did not live to its end (owner, 2026-11-24: "u posledního běhu vidím obrázky jen od jednoho
/// agenta"). Until 0.0.39 a checkpoint saved no diff, so a run interrupted before any approval had an empty
/// <c>diff.patch</c>, and Obrázky, which finds repository images through the diff, missed every image the nodes saved
/// into the repository. Such a run's diff is taken again against its stored baseline on first opening and saved, so the
/// next opening shows the same thing. It also contains whatever changed in the repository since the run stopped.
/// </summary>
public static class RunDiffs
{
    public static bool NeedsRecovery(RunRecord run, string storedDiff) =>
        run.Status == RunStatus.Interrupted && storedDiff.Length == 0 && run.Baseline is not null && Directory.Exists(run.WorkPath);

    /// <summary>The stored diff, or one taken by <paramref name="diffSince"/> and written to the store; null on a failure.</summary>
    public static async Task<string> ReadOrRecoverAsync(RunStore store, RunRecord run, Func<Git.GitBaseline, Task<string>> diffSince)
    {
        var stored = store.ReadDiff(run.Id);
        if (!NeedsRecovery(run, stored)) return stored;
        string diff;
        try { diff = await diffSince(run.Baseline!); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return stored; }
        try { store.WriteDiff(run.Id, diff); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* shown anyway; taken again next time */ }
        return diff;
    }
}
