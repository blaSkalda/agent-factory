using AgentFactory.Core.Codex;
using AgentFactory.Core.Images;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Tests;

/// <summary>
/// Plays codex exec: streams the JSONL a real image run produced (2026-11-20, codex-cli 0.171.0) and lets the test
/// drop files where the built-in image_gen tool saves them.
/// </summary>
internal sealed class FakeCodexImageRun(string thread, Action<string>? saveImages, int exitCode = 0, bool completeTurn = true) : IProcessRunner
{
    public List<ProcessSpec> Calls { get; } = [];

    public Task<ProcessResult> RunAsync(ProcessSpec spec, Action<string>? onStdOutLine, Action<string>? onStdErrLine, CancellationToken ct)
    {
        Calls.Add(spec);
        var lines = new List<string>
        {
            $$"""{"type":"thread.started","thread_id":"{{thread}}"}""",
            """{"type":"turn.started"}""",
            """{"type":"item.completed","item":{"id":"item_0","type":"agent_message","text":"Generated the fox head icon with a transparent background."}}""",
        };
        if (completeTurn) lines.Add("""{"type":"turn.completed","usage":{"input_tokens":1,"output_tokens":1}}""");
        saveImages?.Invoke(thread);
        foreach (var line in lines) onStdOutLine?.Invoke(line);
        return Task.FromResult(new ProcessResult(exitCode, string.Join("\n", lines), exitCode == 0 ? "" : "boom"));
    }
}

public class CodexImageTests
{
    private const string Thread = "01a1f860-54f7-7473-93de-17281f888835";
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    private static string ImagesDir(string home, string thread) => Path.Combine(home, "generated_images", thread);

    [Fact]
    public async Task The_image_comes_from_the_threads_folder_in_codex_home()
    {
        using var home = new TempDir();
        using var work = new TempDir();
        var runner = new FakeCodexImageRun(Thread, t =>
        {
            Directory.CreateDirectory(ImagesDir(home.Path, t));
            File.WriteAllBytes(Path.Combine(ImagesDir(home.Path, t), "exec-1.png"), Png);
        });
        var generator = new CodexImageGenerator(runner, "codex.cmd", home.Path, workingDirectory: work.Path);

        var image = await generator.GenerateAsync("flat icon of a red fox", default);

        Assert.Equal(Png, image.Bytes);
        Assert.Equal("image/png", image.MimeType);
        var call = Assert.Single(runner.Calls);
        Assert.Equal(["exec", "--json", "--skip-git-repo-check", "--sandbox", "read-only", "-"], call.Arguments);
        Assert.Equal(work.Path, call.WorkingDirectory);
        Assert.Contains("flat icon of a red fox", call.StdIn);
        Assert.Contains("built-in image generation tool (image_gen)", call.StdIn);
        Assert.Contains("any API key", call.StdIn); // never the image_gen.py fallback, which needs OPENAI_API_KEY
    }

    [Fact]
    public async Task The_newest_image_wins_and_other_files_are_ignored()
    {
        using var home = new TempDir();
        var runner = new FakeCodexImageRun(Thread, t =>
        {
            var dir = Directory.CreateDirectory(ImagesDir(home.Path, t)).FullName;
            File.WriteAllBytes(Path.Combine(dir, "older.png"), [1]);
            File.SetLastWriteTimeUtc(Path.Combine(dir, "older.png"), DateTime.UtcNow.AddMinutes(-5));
            File.WriteAllBytes(Path.Combine(dir, "newer.jpg"), [2]);
            File.WriteAllText(Path.Combine(dir, "notes.txt"), "not an image");
            File.SetLastWriteTimeUtc(Path.Combine(dir, "notes.txt"), DateTime.UtcNow.AddMinutes(1));
        });

        var image = await new CodexImageGenerator(runner, "codex", home.Path, model: "gpt-5.6").GenerateAsync("x", default);

        Assert.Equal([2], image.Bytes);
        Assert.Equal("image/jpeg", image.MimeType);
        Assert.Equal(["exec", "--json", "--skip-git-repo-check", "--sandbox", "read-only", "--model", "gpt-5.6", "-"], runner.Calls[0].Arguments);
    }

    [Fact]
    public async Task No_image_failed_turn_or_a_strange_thread_id_are_clear_errors()
    {
        using var home = new TempDir();

        var none = await Assert.ThrowsAsync<ImageGenerationException>(() =>
            new CodexImageGenerator(new FakeCodexImageRun(Thread, null), "codex", home.Path).GenerateAsync("x", default));
        Assert.Contains("není žádný obrázek", none.Message);
        Assert.Contains("Generated the fox head icon", none.Message); // the agent's answer helps diagnose

        var failed = await Assert.ThrowsAsync<ImageGenerationException>(() =>
            new CodexImageGenerator(new FakeCodexImageRun(Thread, null, exitCode: 1, completeTurn: false), "codex", home.Path).GenerateAsync("x", default));
        Assert.Contains("nevygeneroval", failed.Message);

        var escape = await Assert.ThrowsAsync<ImageGenerationException>(() =>
            new CodexImageGenerator(new FakeCodexImageRun("..\\..\\x", null), "codex", home.Path).GenerateAsync("x", default));
        Assert.Contains("id vlákna", escape.Message);
    }

    [Fact]
    public async Task Codex_offers_images_with_only_the_default_model()
    {
        var runner = new FakeProcessRunner();
        var context = new PluginContext(runner, new HttpClient(), _ => null, (name, _) => name == "codex" ? @"C:\nodejs\codex.cmd" : null);
        IPlugin codex = new CodexPlugin(context);

        Assert.True(codex.Info.Can(Capability.Images));
        Assert.Empty(await codex.ListModelsAsync(Capability.Images, default));
        Assert.Empty(runner.Calls); // no `codex debug models` for the images picker
        Assert.IsType<CodexImageGenerator>(codex.CreateImageGenerator(null));

        IPlugin missing = new CodexPlugin(new PluginContext(runner, new HttpClient(), _ => null, (_, _) => null));
        Assert.Throws<ImageGenerationException>(() => missing.CreateImageGenerator(null));
    }
}
