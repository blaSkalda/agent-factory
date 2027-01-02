using AgentFactory.Core.Git;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Tests;

/// <summary>Against the real git binary: a run's worktree, taking its changes over, removing it.</summary>
public class GitWorktreesTests
{
    private static readonly string? Git = ExecutableLocator.Find("git");
    private readonly ProcessRunner _runner = new();

    private async Task<string> GitAsync(string folder, params string[] args)
    {
        var r = await _runner.RunAsync(new ProcessSpec(Git!, args, folder), null, null, default);
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.StdErr}");
        return r.StdOut;
    }

    private async Task<GitWorktrees> InitAsync(string path)
    {
        await GitAsync(path, "init", "-q");
        await GitAsync(path, "config", "user.email", "test@example.com");
        await GitAsync(path, "config", "user.name", "Test");
        await GitAsync(path, "config", "core.autocrlf", "false");
        await File.WriteAllTextAsync(Path.Combine(path, "tracked.txt"), "one\ntwo\nthree\n");
        await File.WriteAllTextAsync(Path.Combine(path, "old.txt"), "to be deleted\n");
        await File.WriteAllTextAsync(Path.Combine(path, "windows.txt"), "a\r\nb\r\n");
        await GitAsync(path, "add", ".");
        await GitAsync(path, "commit", "-q", "-m", "init");
        return new GitWorktrees(_runner, Git!, path);
    }

    [Fact]
    public async Task A_run_gets_its_own_folder_and_branch_from_head()
    {
        Assert.NotNull(Git);
        using var dir = new TempDir();
        var worktrees = await InitAsync(dir.Path);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "tracked.txt"), "user's uncommitted edit\n");

        var wt = await worktrees.CreateAsync("20270101-120000-abc123", "Přidat košík", default);

        Assert.True(GitWorktrees.Exists(wt));
        Assert.Equal("agent-factory/pridat-kosik-20270101-120000-abc123", wt.Branch);
        Assert.StartsWith(Path.Combine(dir.Path, ".agent-factory", "worktrees"), wt.Path, StringComparison.OrdinalIgnoreCase);
        // From HEAD: the main checkout's uncommitted edit is not there, and the main checkout does not see the worktree.
        Assert.Equal("one\ntwo\nthree\n", await File.ReadAllTextAsync(Path.Combine(wt.Path, "tracked.txt")));
        Assert.DoesNotContain("worktrees", await GitAsync(dir.Path, "status", "--porcelain"));
        Assert.Equal(wt.Branch, (await GitAsync(wt.Path, "rev-parse", "--abbrev-ref", "HEAD")).Trim());
    }

    [Fact]
    public async Task Adopt_brings_edits_new_deleted_and_binary_files_over_uncommitted()
    {
        Assert.NotNull(Git);
        using var dir = new TempDir();
        var worktrees = await InitAsync(dir.Path);
        var wt = await worktrees.CreateAsync("20270101-120000-abc123", "task", default);

        await File.WriteAllTextAsync(Path.Combine(wt.Path, "tracked.txt"), "one\nTWO\nthree\n");
        await File.WriteAllTextAsync(Path.Combine(wt.Path, "windows.txt"), "a\r\nB\r\n");
        Directory.CreateDirectory(Path.Combine(wt.Path, "src"));
        await File.WriteAllTextAsync(Path.Combine(wt.Path, "src", "new.txt"), "fresh\n");
        byte[] image = [0x89, 0x50, 0x4E, 0x47, 0, 1, 2, 3, 255, 254, 0, 0, 13, 10];
        await File.WriteAllBytesAsync(Path.Combine(wt.Path, "logo.png"), image);
        File.Delete(Path.Combine(wt.Path, "old.txt"));
        // An agent that commits in its worktree anyway: the commit's change still comes over.
        await File.WriteAllTextAsync(Path.Combine(wt.Path, "committed.txt"), "by the agent\n");
        await GitAsync(wt.Path, "add", "committed.txt");
        await GitAsync(wt.Path, "commit", "-q", "-m", "agent");
        // The factory's own folder in the worktree never comes over.
        Directory.CreateDirectory(Path.Combine(wt.Path, ".agent-factory", "context"));
        await File.WriteAllTextAsync(Path.Combine(wt.Path, ".agent-factory", "context", "s1.md"), "handoff");

        var result = await worktrees.AdoptAsync(wt, default);

        Assert.True(result.Applied);
        Assert.False(result.Conflicts);
        Assert.Equal(6, result.Files);
        Assert.Equal("one\nTWO\nthree\n", await File.ReadAllTextAsync(Path.Combine(dir.Path, "tracked.txt")));
        Assert.Equal("a\r\nB\r\n", await File.ReadAllTextAsync(Path.Combine(dir.Path, "windows.txt")));
        Assert.Equal("fresh\n", await File.ReadAllTextAsync(Path.Combine(dir.Path, "src", "new.txt")));
        Assert.Equal(image, await File.ReadAllBytesAsync(Path.Combine(dir.Path, "logo.png")));
        Assert.Equal("by the agent\n", await File.ReadAllTextAsync(Path.Combine(dir.Path, "committed.txt")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "old.txt")));
        Assert.False(File.Exists(Path.Combine(dir.Path, ".agent-factory", "context", "s1.md")));
        // Uncommitted and unstaged in the main checkout; the worktree's own index was not touched either.
        Assert.Equal("", (await GitAsync(dir.Path, "diff", "--cached", "--name-only")).Trim());
        Assert.Equal("", (await GitAsync(wt.Path, "diff", "--cached", "--name-only")).Trim());
    }

    [Fact]
    public async Task Adopt_with_nothing_changed_does_nothing()
    {
        Assert.NotNull(Git);
        using var dir = new TempDir();
        var worktrees = await InitAsync(dir.Path);
        var wt = await worktrees.CreateAsync("20270101-120000-abc123", "task", default);

        var result = await worktrees.AdoptAsync(wt, default);

        Assert.Equal(0, result.Files);
        Assert.False(result.Applied);
    }

    [Fact]
    public async Task Adopt_over_a_main_checkout_that_moved_on_merges_or_reports_the_conflict()
    {
        Assert.NotNull(Git);
        using var dir = new TempDir();
        var worktrees = await InitAsync(dir.Path);
        var wt = await worktrees.CreateAsync("20270101-120000-abc123", "task", default);
        await File.WriteAllTextAsync(Path.Combine(wt.Path, "tracked.txt"), "one\ntwo from the run\nthree\n");
        // Meanwhile the same line changed and was committed in the main checkout.
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "tracked.txt"), "one\ntwo from the user\nthree\n");
        await GitAsync(dir.Path, "commit", "-q", "-am", "user");

        var result = await worktrees.AdoptAsync(wt, default);

        Assert.True(result.Conflicts);
        Assert.True(result.Applied);
        Assert.Contains("<<<<<<<", await File.ReadAllTextAsync(Path.Combine(dir.Path, "tracked.txt")));
    }

    [Fact]
    public async Task Remove_deletes_the_folder_with_its_uncommitted_work_and_the_branch()
    {
        Assert.NotNull(Git);
        using var dir = new TempDir();
        var worktrees = await InitAsync(dir.Path);
        var wt = await worktrees.CreateAsync("20270101-120000-abc123", "task", default);
        await File.WriteAllTextAsync(Path.Combine(wt.Path, "scratch.txt"), "uncommitted");

        await worktrees.RemoveAsync(wt, default);

        Assert.False(Directory.Exists(wt.Path));
        Assert.DoesNotContain("agent-factory/", await GitAsync(dir.Path, "branch", "--list"));
        await worktrees.RemoveAsync(wt, default); // already gone: no error
    }

    [Fact]
    public async Task A_worktree_record_from_elsewhere_is_refused()
    {
        Assert.NotNull(Git);
        using var dir = new TempDir();
        using var other = new TempDir();
        var worktrees = await InitAsync(dir.Path);
        var wt = await worktrees.CreateAsync("20270101-120000-abc123", "task", default);

        await Assert.ThrowsAsync<InvalidOperationException>(() => worktrees.RemoveAsync(wt with { Path = other.Path }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worktrees.RemoveAsync(wt with { Branch = "master" }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worktrees.RemoveAsync(wt with { Branch = "agent-factory/--force" + " x" }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worktrees.AdoptAsync(wt with { BaseCommit = "--output=x" }, default));
        Assert.True(Directory.Exists(other.Path));
    }

    [Fact]
    public async Task A_repository_without_a_commit_has_nothing_to_branch_from()
    {
        Assert.NotNull(Git);
        using var dir = new TempDir();
        await GitAsync(dir.Path, "init", "-q");
        var worktrees = new GitWorktrees(_runner, Git, dir.Path);

        await Assert.ThrowsAsync<InvalidOperationException>(() => worktrees.CreateAsync("20270101-120000-abc123", "task", default));
    }
}
