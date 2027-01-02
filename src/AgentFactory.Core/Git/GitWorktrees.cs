using AgentFactory.Core.Flow;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Security;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Git;

/// <summary>
/// The git worktree one run works in: its folder, the branch checked out there and the commit it started from.
/// Kept in the run record, so a later session of the app can continue in it, take its changes over or remove it.
/// </summary>
public sealed record RunWorktree(string Path, string Branch, string BaseCommit);

/// <summary>What <see cref="GitWorktrees.AdoptAsync"/> did in the main checkout.</summary>
/// <param name="Files">Changed files in the worktree (0 = nothing to take over).</param>
/// <param name="Applied">The changes are in the main checkout (possibly with conflict markers).</param>
/// <param name="Conflicts">Applied by a three-way merge that left conflicts to resolve; git's own words are in <paramref name="Detail"/>.</param>
public sealed record AdoptResult(int Files, bool Applied, bool Conflicts, string Detail);

/// <summary>
/// A worktree per run (owner, 2027-01-01: "potřeboval bych aby to umělo worktree a více sessions zároveň"), so several
/// tasks can run on one repository at the same time without editing each other's files. The worktree sits in
/// <c>.agent-factory/worktrees/&lt;run id&gt;</c> of the repository (git-excluded like the rest of that folder; inside the
/// repository, so a tool walking up for instruction files still finds the ones above it), on its own branch
/// <c>agent-factory/&lt;task&gt;-&lt;run id&gt;</c> created from HEAD. The factory still commits nothing: the run's changes stay
/// uncommitted in the worktree until the user takes them over (<see cref="AdoptAsync"/>: a patch of everything since the
/// start commit, applied to the main checkout as uncommitted changes) or removes the worktree.
/// </summary>
public sealed class GitWorktrees(IProcessRunner runner, string gitExecutable, string repoPath)
{
    public const string Folder = RepoPaths.WorkDir + "/worktrees";
    public const string BranchPrefix = "agent-factory/";

    private static readonly string[] SafeConfig =
        ["-c", "core.quotepath=off", "-c", "core.fsmonitor=false", "-c", "diff.external=", "-c", "core.pager=cat"];

    public static string PathFor(string repoPath, string runId) =>
        System.IO.Path.GetFullPath(System.IO.Path.Combine(repoPath, RepoPaths.WorkDir, "worktrees", runId));

    public static string BranchFor(string taskName, string runId)
    {
        var slug = FlowValidator.Slug(taskName);
        if (slug.Length > 40) slug = slug[..40].TrimEnd('-', '_');
        return BranchPrefix + (slug.Length == 0 ? runId : $"{slug}-{runId}");
    }

    /// <summary>The worktree's folder is still there (the user may have removed it by hand).</summary>
    public static bool Exists(RunWorktree worktree) =>
        Directory.Exists(worktree.Path) && File.Exists(System.IO.Path.Combine(worktree.Path, ".git"));

    /// <summary>Creates the run's worktree from HEAD. Uncommitted changes of the main checkout are not in it.</summary>
    public async Task<RunWorktree> CreateAsync(string runId, string taskName, CancellationToken ct)
    {
        if (!StoreFiles.IsSafeId(runId)) throw new InvalidOperationException($"Neplatné id běhu: {runId}");
        var head = await GitAsync(repoPath, null, ct, "rev-parse", "--verify", "-q", "HEAD^{commit}");
        var commit = head.StdOut.Trim();
        if (head.ExitCode != 0 || !GitWorkspace.IsObjectId(commit))
            throw new InvalidOperationException("Repozitář nemá žádný commit, worktree z něj nejde vytvořit. Udělej první commit, nebo vypni „Běžet ve worktree“.");
        await new GitWorkspace(runner, gitExecutable, repoPath).EnsureLocalExcludeAsync(RepoPaths.WorkDir + "/", ct);

        var worktree = new RunWorktree(PathFor(repoPath, runId), BranchFor(taskName, runId), commit);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(worktree.Path)!);
        var added = await GitAsync(repoPath, null, ct, "worktree", "add", "-q", "-b", worktree.Branch, worktree.Path, commit);
        if (added.ExitCode != 0)
            throw new InvalidOperationException($"git worktree add selhal: {added.StdErr.Trim()}");
        return worktree;
    }

    /// <summary>
    /// Takes the worktree's changes since its start commit (tracked, new and deleted files, commits an agent made there
    /// included) over into the main checkout as uncommitted changes. A plain apply first, which touches only the files;
    /// when the main checkout has moved on, a three-way apply, which may leave conflict markers and stages what merged.
    /// </summary>
    public async Task<AdoptResult> AdoptAsync(RunWorktree worktree, CancellationToken ct)
    {
        Validate(worktree);
        if (!Exists(worktree)) throw new InvalidOperationException("Worktree běhu už neexistuje.");
        var temp = PrivateTemp.Folder("worktrees");
        var stamp = Guid.NewGuid().ToString("N");
        var index = System.IO.Path.Combine(temp, stamp + ".index");
        var patch = System.IO.Path.Combine(temp, stamp + ".patch");
        try
        {
            // A throwaway index: the worktree's own index and files are not touched.
            var env = new Dictionary<string, string?> { ["GIT_INDEX_FILE"] = index };
            await MustAsync(worktree.Path, env, ct, "read-tree", worktree.BaseCommit);
            await MustAsync(worktree.Path, env, ct, "add", "-A", "--", ".");
            // The factory's own folder is git-excluded already; if that line is gone from info/exclude, it still stays out.
            await MustAsync(worktree.Path, env, ct, "rm", "-r", "-q", "--cached", "--ignore-unmatch", "--", RepoPaths.WorkDir);
            var names = await MustAsync(worktree.Path, env, ct, "diff", "--cached", "--name-only", "-z", worktree.BaseCommit);
            var files = names.StdOut.Split('\0').Count(f => f.Trim('\r', '\n').Length > 0);
            if (files == 0) return new AdoptResult(0, false, false, "");
            // Into a file, never through stdout: a patch must keep its bytes (CRLF lines, binary hunks).
            await MustAsync(worktree.Path, env, ct, "diff", "--cached", "--binary", "--no-color", "--no-ext-diff", "--no-textconv",
                "--output=" + patch, worktree.BaseCommit);

            var check = await GitAsync(repoPath, null, ct, "apply", "--check", "--whitespace=nowarn", patch);
            if (check.ExitCode == 0)
            {
                await MustAsync(repoPath, null, ct, "apply", "--whitespace=nowarn", patch);
                return new AdoptResult(files, true, false, "");
            }
            var merged = await GitAsync(repoPath, null, ct, "apply", "--3way", "--whitespace=nowarn", patch);
            var detail = (merged.StdErr.Trim().Length > 0 ? merged.StdErr : check.StdErr).Trim();
            // Exit 0: everything merged cleanly. Exit 1 with "with conflicts": applied, markers left. Anything else: nothing applied.
            if (merged.ExitCode == 0) return new AdoptResult(files, true, false, "");
            var conflicts = detail.Contains("with conflicts", StringComparison.OrdinalIgnoreCase);
            return new AdoptResult(files, conflicts, conflicts, detail);
        }
        finally
        {
            TryDelete(index);
            TryDelete(index + ".lock");
            TryDelete(patch);
        }
    }

    /// <summary>Removes the worktree with everything uncommitted in it, and its branch.</summary>
    public async Task RemoveAsync(RunWorktree worktree, CancellationToken ct)
    {
        Validate(worktree);
        if (Directory.Exists(worktree.Path))
        {
            var removed = await GitAsync(repoPath, null, ct, "worktree", "remove", "--force", worktree.Path);
            if (removed.ExitCode != 0 && Directory.Exists(worktree.Path))
                throw new InvalidOperationException($"git worktree remove selhal: {removed.StdErr.Trim()}");
        }
        await GitAsync(repoPath, null, ct, "worktree", "prune");
        await GitAsync(repoPath, null, ct, "branch", "-D", worktree.Branch); // already gone is fine
    }

    /// <summary>
    /// A worktree record comes back from run.json: before its path is removed or its branch deleted, it must be one this
    /// class could have created for this repository.
    /// </summary>
    private void Validate(RunWorktree worktree)
    {
        var id = System.IO.Path.GetFileName(worktree.Path.TrimEnd('\\', '/'));
        var expected = StoreFiles.IsSafeId(id) ? PathFor(repoPath, id) : "";
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (expected.Length == 0 || !string.Equals(System.IO.Path.GetFullPath(worktree.Path).TrimEnd('\\', '/'), expected, comparison))
            throw new InvalidOperationException($"Worktree nepatří k tomuhle repozitáři: {worktree.Path}");
        if (!worktree.Branch.StartsWith(BranchPrefix, StringComparison.Ordinal) || worktree.Branch.Length == BranchPrefix.Length
            || !worktree.Branch[BranchPrefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidOperationException($"Neplatná větev worktree: {worktree.Branch}");
        if (!GitWorkspace.IsObjectId(worktree.BaseCommit))
            throw new InvalidOperationException($"Neplatný výchozí commit worktree: {worktree.BaseCommit}");
        if (LinkGuard.IsLink(System.IO.Path.Combine(repoPath, RepoPaths.WorkDir)) || LinkGuard.IsLink(System.IO.Path.Combine(repoPath, RepoPaths.WorkDir, "worktrees")))
            throw new InvalidOperationException("Složka worktree je odkaz, nepoužiju ji.");
    }

    private async Task<ProcessResult> MustAsync(string folder, IReadOnlyDictionary<string, string?>? env, CancellationToken ct, params string[] args)
    {
        var result = await GitAsync(folder, env, ct, args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"git {args[0]} selhal: {result.StdErr.Trim()}");
        return result;
    }

    private Task<ProcessResult> GitAsync(string folder, IReadOnlyDictionary<string, string?>? env, CancellationToken ct, params string[] args) =>
        runner.RunAsync(new ProcessSpec(gitExecutable, [.. SafeConfig, .. args], folder, null, env), null, null, ct);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a leftover in the private temp folder */ }
    }
}
