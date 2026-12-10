using AgentFactory.Core.Git;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Tests;

/// <summary>Runs against the real git binary: the baseline trick (stash create) is the part worth proving.</summary>
public class GitWorkspaceTests
{
    private static readonly string? Git = ExecutableLocator.Find("git");

    private static async Task<GitWorkspace> InitRepoAsync(string path, bool withCommit)
    {
        var runner = new ProcessRunner();
        async Task Run(params string[] args)
        {
            var r = await runner.RunAsync(new ProcessSpec(Git!, args, path), null, null, default);
            Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.StdErr}");
        }
        await Run("init", "-q");
        await Run("config", "user.email", "test@example.com");
        await Run("config", "user.name", "Test");
        await Run("config", "core.autocrlf", "false");
        if (withCommit)
        {
            await File.WriteAllTextAsync(Path.Combine(path, "tracked.txt"), "one\n");
            await Run("add", ".");
            await Run("commit", "-q", "-m", "init");
        }
        return new GitWorkspace(runner, Git!, path);
    }

    [Fact]
    public async Task Diff_shows_only_changes_made_after_the_baseline()
    {
        Assert.NotNull(Git);
        using var dir = new TempDir();
        var git = await InitRepoAsync(dir.Path, withCommit: true);

        // Pre-existing dirt the run must not take credit for.
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "tracked.txt"), "one\nuser edit\n");
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "notes.txt"), "user's own untracked file\n");

        Assert.True(await git.IsRepositoryAsync(default));
        var baseline = await git.CaptureBaselineAsync(default);

        // The "agent" works.
        await File.AppendAllTextAsync(Path.Combine(dir.Path, "tracked.txt"), "agent edit\n");
        Directory.CreateDirectory(Path.Combine(dir.Path, "src"));
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "src", "new.cs"), "class New {}\n");
        Directory.CreateDirectory(Path.Combine(dir.Path, RepoPaths.WorkDir));
        await File.WriteAllTextAsync(Path.Combine(dir.Path, RepoPaths.WorkDir, "review-schema.json"), "{}");

        var diff = await git.DiffSinceAsync(baseline, default);

        Assert.Contains("+agent edit", diff);
        Assert.DoesNotContain("+user edit", diff);
        Assert.Contains("src/new.cs", diff);
        Assert.Contains("+class New {}", diff);
        Assert.DoesNotContain("notes.txt", diff);
        Assert.DoesNotContain("review-schema", diff);

        // Capturing the baseline must not have touched the stash list.
        var stashList = await new ProcessRunner().RunAsync(new ProcessSpec(Git, ["stash", "list"], dir.Path), null, null, default);
        Assert.Equal("", stashList.StdOut.Trim());
    }

    [Fact]
    public async Task Repository_without_commits_uses_empty_tree()
    {
        Assert.NotNull(Git);
        using var dir = new TempDir();
        var git = await InitRepoAsync(dir.Path, withCommit: false);

        var baseline = await git.CaptureBaselineAsync(default);
        Assert.Equal(GitWorkspace.EmptyTree, baseline.TreeIsh);

        await File.WriteAllTextAsync(Path.Combine(dir.Path, "a.txt"), "hello\n");
        Assert.Contains("+hello", await git.DiffSinceAsync(baseline, default));
    }

    [Fact]
    public async Task Local_exclude_is_added_once()
    {
        Assert.NotNull(Git);
        using var dir = new TempDir();
        var git = await InitRepoAsync(dir.Path, withCommit: false);

        await git.EnsureLocalExcludeAsync("/.agent-factory/", default);
        await git.EnsureLocalExcludeAsync("/.agent-factory/", default);

        var exclude = await File.ReadAllTextAsync(Path.Combine(dir.Path, ".git", "info", "exclude"));
        Assert.Equal(1, exclude.Split('\n').Count(l => l.Trim() == "/.agent-factory/"));
    }

    [Fact]
    public async Task Plain_folder_is_not_a_repository()
    {
        Assert.NotNull(Git);
        using var dir = new TempDir();
        // Temp may sit inside a repo on some machines; a fresh folder under the temp root normally does not.
        var git = new GitWorkspace(new ProcessRunner(), Git, dir.Path);
        Assert.False(await git.IsRepositoryAsync(default));
    }

    [Fact]
    public void Long_diff_is_truncated_with_a_note()
    {
        var huge = new string('x', GitWorkspace.MaxDiffChars + 10);
        var truncated = GitWorkspace.Truncate(huge);
        Assert.StartsWith(new string('x', 100), truncated);
        Assert.Contains("zkrácen", truncated);
        Assert.Equal("small", GitWorkspace.Truncate("small"));
    }
}
