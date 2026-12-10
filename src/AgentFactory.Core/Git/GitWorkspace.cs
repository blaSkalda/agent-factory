using System.Globalization;
using System.Text;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Git;

/// <param name="TreeIsh">Commit or tree that captures the tracked files as they were when the run started.</param>
/// <param name="UntrackedFiles">Untracked files that already existed then; they are left out of the run's diff.</param>
public sealed record GitBaseline(string TreeIsh, IReadOnlySet<string> UntrackedFiles);

public interface IGitWorkspace
{
    Task<bool> IsRepositoryAsync(CancellationToken ct);
    Task EnsureLocalExcludeAsync(string pattern, CancellationToken ct);
    Task<GitBaseline> CaptureBaselineAsync(CancellationToken ct);
    Task<string> DiffSinceAsync(GitBaseline baseline, CancellationToken ct);
}

/// <summary>
/// Read-mostly git access for one repository. Nothing here commits, stages or stashes: the baseline comes from
/// <c>git stash create</c>, which builds a snapshot commit without touching the index, worktree or stash list.
/// </summary>
public sealed class GitWorkspace(IProcessRunner runner, string gitExecutable, string repoPath) : IGitWorkspace
{
    public const string EmptyTree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";
    public const int MaxDiffChars = 150_000;
    private const int MaxUntrackedFileBytes = 200_000;
    private static readonly string ExcludeWorkDir = $":(exclude){RepoPaths.WorkDir}";

    public async Task<bool> IsRepositoryAsync(CancellationToken ct)
    {
        var result = await GitAsync(ct, "rev-parse", "--is-inside-work-tree");
        return result.ExitCode == 0 && result.StdOut.Trim() == "true";
    }

    public async Task EnsureLocalExcludeAsync(string pattern, CancellationToken ct)
    {
        var pathResult = await GitAsync(ct, "rev-parse", "--git-path", "info/exclude");
        if (pathResult.ExitCode != 0) return;
        var excludePath = Path.GetFullPath(Path.Combine(repoPath, pathResult.StdOut.Trim()));
        // A .git file of a hostile repository can point anywhere; only ever append to an info/exclude file (GEM-08).
        if (!Path.GetFileName(excludePath).Equals("exclude", StringComparison.Ordinal)
            || !Path.GetFileName(Path.GetDirectoryName(excludePath) ?? "").Equals("info", StringComparison.Ordinal))
            return;

        var existing = File.Exists(excludePath) ? await File.ReadAllTextAsync(excludePath, ct) : "";
        if (existing.Split('\n').Any(line => line.Trim() == pattern)) return;

        Directory.CreateDirectory(Path.GetDirectoryName(excludePath)!);
        var prefix = existing.Length == 0 || existing.EndsWith('\n') ? "" : "\n";
        await File.AppendAllTextAsync(excludePath, $"{prefix}# agent-factory\n{pattern}\n", ct);
    }

    public async Task<GitBaseline> CaptureBaselineAsync(CancellationToken ct)
    {
        string treeIsh;
        var head = await GitAsync(ct, "rev-parse", "--verify", "-q", "HEAD");
        if (head.ExitCode != 0)
        {
            treeIsh = EmptyTree; // No commits yet.
        }
        else
        {
            var stash = await GitAsync(ct, "stash", "create");
            var snapshot = stash.StdOut.Trim();
            treeIsh = stash.ExitCode == 0 && snapshot.Length > 0 ? snapshot : head.StdOut.Trim();
        }
        return new GitBaseline(treeIsh, await ListUntrackedAsync(ct));
    }

    public async Task<string> DiffSinceAsync(GitBaseline baseline, CancellationToken ct)
    {
        // The baseline can come back from a saved run.json: it must be an object id, never an option (GEM-08).
        if (!IsObjectId(baseline.TreeIsh))
            throw new InvalidOperationException($"Neplatný výchozí stav gitu: {baseline.TreeIsh}");
        var diff = new StringBuilder();
        var tracked = await GitAsync(ct, "diff", "--no-color", "--no-ext-diff", "--no-textconv", baseline.TreeIsh, "--", ".", ExcludeWorkDir);
        if (tracked.ExitCode != 0)
            throw new InvalidOperationException($"git diff selhal: {tracked.StdErr.Trim()}");
        diff.Append(tracked.StdOut);

        foreach (var file in (await ListUntrackedAsync(ct)).Except(baseline.UntrackedFiles).Order(StringComparer.Ordinal))
        {
            if (diff.Length >= MaxDiffChars) break;
            // A parallel node or a build may delete a temporary file between ls-files and here: skip it.
            var info = new FileInfo(Path.Combine(repoPath, file));
            if (!info.Exists) continue;
            long length;
            try { length = info.Length; }
            catch (FileNotFoundException) { continue; }
            if (length > MaxUntrackedFileBytes)
            {
                // "new file mode" so the diff view lists it as added, not modified (agy code review L-7).
                diff.AppendLine(CultureInfo.InvariantCulture, $"diff --git a/{file} b/{file}\nnew file mode 100644\n(nový soubor příliš velký pro review, {length} B)");
                continue;
            }
            // --no-index exits 1 when the files differ, which is always the case here.
            var added = await GitAsync(ct, "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--no-index", "--", "/dev/null", file);
            if (added.ExitCode is 0 or 1) diff.Append(added.StdOut);
        }

        return Truncate(diff.ToString());
    }

    public static string Truncate(string diff) =>
        diff.Length <= MaxDiffChars
            ? diff
            : diff[..MaxDiffChars] + $"\n\n[… diff zkrácen, celkem {diff.Length} znaků …]\n";

    private async Task<IReadOnlySet<string>> ListUntrackedAsync(CancellationToken ct)
    {
        var result = await GitAsync(ct, "ls-files", "--others", "--exclude-standard", "-z");
        // A failed listing is not "no untracked files": the baseline and the diff would be wrong (agy code review L-7).
        if (result.ExitCode != 0) throw new InvalidOperationException($"git ls-files selhal: {result.StdErr.Trim()}");
        return result.StdOut
            .Split('\0')
            .Select(f => f.Trim('\r', '\n')) // the runner reads stdout line by line and re-adds a newline
            .Where(f => f.Length > 0 && !f.StartsWith(RepoPaths.WorkDir + "/", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
    }

    public static bool IsObjectId(string value) =>
        value.Length is 40 or 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    /// <summary>
    /// The factory runs git outside every agent's sandbox, in a repository an agent may have edited: settings in
    /// .git/config that make git run a program (fsmonitor, an external diff, textconv) are switched off for its
    /// own calls (audit C-05, GEM-08). <c>--no-textconv</c> on each diff covers .gitattributes drivers.
    /// </summary>
    private static readonly string[] SafeConfig =
        ["-c", "core.quotepath=off", "-c", "core.fsmonitor=false", "-c", "diff.external=", "-c", "core.pager=cat"];

    private Task<ProcessResult> GitAsync(CancellationToken ct, params string[] args) =>
        runner.RunAsync(
            new ProcessSpec(gitExecutable, [.. SafeConfig, .. args], repoPath),
            null,
            null,
            ct);
}
