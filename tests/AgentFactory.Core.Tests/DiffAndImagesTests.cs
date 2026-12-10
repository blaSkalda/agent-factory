using AgentFactory.Core.Git;
using AgentFactory.Core.Images;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Tests;

public class DiffAndImagesTests
{
    private const string Diff = """
        diff --git a/src/a.ts b/src/a.ts
        index 1111111..2222222 100644
        --- a/src/a.ts
        +++ b/src/a.ts
        @@ -1,3 +1,3 @@
         const a = 1;
        -const b = 2;
        +const b = 3;
         export { a, b };
        diff --git a/docs/brief.md b/docs/brief.md
        new file mode 100644
        index 0000000..3333333
        --- /dev/null
        +++ b/docs/brief.md
        @@ -0,0 +1,3 @@
        +# Zadání
        +
        +- **kostým** Bubu
        diff --git a/assets/fox.png b/assets/fox.png
        new file mode 100644
        index 0000000..4444444
        Binary files /dev/null and b/assets/fox.png differ
        diff --git a/old.md b/old.md
        deleted file mode 100644
        index 5555555..0000000
        --- a/old.md
        +++ /dev/null
        @@ -1 +0,0 @@
        -pryč
        """;

    [Fact]
    public void A_diff_splits_into_files_with_status_counts_and_a_new_files_content()
    {
        var files = DiffFiles.Parse(Diff);

        Assert.Equal(["src/a.ts", "docs/brief.md", "assets/fox.png", "old.md"], files.Select(f => f.Path));
        Assert.Equal([DiffFileStatus.Modified, DiffFileStatus.Added, DiffFileStatus.Added, DiffFileStatus.Deleted], files.Select(f => f.Status));
        Assert.Equal((1, 1), (files[0].AddedCount, files[0].RemovedCount));
        Assert.Equal("# Zadání\n\n- **kostým** Bubu", files[1].NewFileContent);
        Assert.True(files[1].IsMarkdown);
        Assert.Null(files[0].NewFileContent); // a modified file's diff has only its hunks
        Assert.True(files[2] is { IsBinary: true, IsImage: true });
        Assert.Equal(DiffLineKind.Hunk, files[0].Lines.First(l => l.Text.StartsWith("@@", StringComparison.Ordinal)).Kind);
        Assert.Empty(DiffFiles.Parse(""));
    }

    [Fact]
    public void Run_images_come_from_the_diff_and_from_the_runs_own_Codex_and_Antigravity_sessions()
    {
        using var repo = new TempDir();
        using var home = new TempDir();
        Directory.CreateDirectory(Path.Combine(repo.Path, "assets"));
        File.WriteAllBytes(Path.Combine(repo.Path, "assets", "fox.png"), [1]);
        const string codexThread = "01a1f8c9-46ff-7d90-afef-1d817e25d0be";
        const string agyConversation = "c0052bc0-dfdf-498e-b218-96bac8a7f89b";
        var codexDir = Directory.CreateDirectory(Path.Combine(home.Path, ".codex", "generated_images", codexThread)).FullName;
        File.WriteAllBytes(Path.Combine(codexDir, "exec-1.png"), [1]);
        var agyDir = Directory.CreateDirectory(Path.Combine(home.Path, ".gemini", "antigravity-cli", "brain", agyConversation, "scratch")).FullName;
        File.WriteAllBytes(Path.Combine(agyDir, "01-portrait-start.png"), [1]);
        File.WriteAllText(Path.Combine(agyDir, "notes.txt"), "not an image");
        // Another session of the same tool that this run did not start: never looked at.
        Directory.CreateDirectory(Path.Combine(home.Path, ".codex", "generated_images", "99999999-0000-0000-0000-000000000000"));

        var images = RunImages.Collect(repo.Path, Diff,
            new Dictionary<string, (string, string)>
            {
                ["s5"] = (ToolSessions.Codex, codexThread),
                ["s4"] = (ToolSessions.Antigravity, agyConversation),
                ["x"] = (ToolSessions.Codex, "../../etc"), // not an id: skipped
            },
            new Dictionary<string, string> { ["s4"] = "Audit hratelnosti", ["s5"] = "Zadání obrázků" }, home.Path, Path.Combine(home.Path, ".codex"));

        Assert.Equal(["assets/fox.png", "exec-1.png", "scratch/01-portrait-start.png"], images.Select(i => i.RelativePath).Order());
        Assert.Contains(images, i => i.Provider == "Antigravity" && i.Prompt.Contains("Audit hratelnosti"));
    }
}
