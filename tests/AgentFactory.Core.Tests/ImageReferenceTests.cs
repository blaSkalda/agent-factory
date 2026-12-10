using System.Text.Json;
using AgentFactory.Core.Codex;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Images;

namespace AgentFactory.Core.Tests;

/// <summary>Reference images: the model sees existing art so a series stays consistent (owner, 2026-11-20).</summary>
public class ImageReferenceTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 7, 7];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1];

    [Fact]
    public void An_agents_request_file_may_list_references()
    {
        var requests = ImageRequestFile.Parse("""
            [{"prompt": "panel 2, same kitchen", "path": "comic/p2.png", "references": ["comic/p1.png", " costumes/cook.png ", "comic/p1.png"]},
             {"prompt": "logo", "path": "assets/logo.png"}]
            """);
        Assert.Equal(["comic/p1.png", "costumes/cook.png"], requests[0].References);
        Assert.Empty(requests[1].References);
    }

    [Theory]
    [InlineData("""[{"prompt": "x", "path": "a.png", "references": "comic/p1.png"}]""")]
    [InlineData("""[{"prompt": "x", "path": "a.png", "references": [1]}]""")]
    [InlineData("""[{"prompt": "x", "path": "a.png", "references": ["1.png","2.png","3.png","4.png","5.png","6.png","7.png"]}]""")]
    public void A_bad_references_list_is_a_format_error(string json) =>
        Assert.Throws<FormatException>(() => ImageRequestFile.Parse(json));

    [Fact]
    public void A_plan_carries_references_and_the_schema_requires_them()
    {
        var plan = FlowPlanParser.Parse("""
            {"summary": "s", "steps": [{"id": "art", "kind": "images", "depends_on": [], "plugin": "codex", "model": "", "title": "t",
              "plan": "p", "loop_to": "", "max_rounds": 0, "reason": "r",
              "images": [{"prompt": "panel 2", "path": "comic/p2.png", "references": ["comic/p1.png"]},
                         {"prompt": "panel 3", "path": "comic/p3.png", "references": 5}]}]}
            """);
        Assert.NotNull(plan);
        var images = plan.Steps.Single().Images;
        Assert.Equal(["comic/p1.png"], images[0].References);
        Assert.Empty(images[1].References); // a broken list loses the references, not the image
        using var schema = JsonDocument.Parse(FlowPlanParser.Schema);
        Assert.Contains("references", schema.RootElement.GetRawText());
    }

    [Fact]
    public async Task References_are_read_from_inside_the_repository_and_must_be_images()
    {
        using var repo = new TempDir();
        Directory.CreateDirectory(Path.Combine(repo.Path, "comic"));
        await File.WriteAllBytesAsync(Path.Combine(repo.Path, "comic", "p1.png"), Png);
        await File.WriteAllBytesAsync(Path.Combine(repo.Path, "comic", "cook.jpg"), Jpeg);
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "comic", "fake.png"), "not an image");

        var loaded = await ImageReferences.LoadAsync(repo.Path, ["comic/p1.png", "comic/cook.jpg"], default);
        Assert.Equal(["image/png", "image/jpeg"], loaded.Select(r => r.MimeType));
        Assert.Equal(Png, loaded[0].Bytes);

        Assert.Contains("není obrázek", (await Assert.ThrowsAsync<ImageGenerationException>(() =>
            ImageReferences.LoadAsync(repo.Path, ["comic/fake.png"], default))).Message);
        Assert.Contains("v repozitáři není", (await Assert.ThrowsAsync<ImageGenerationException>(() =>
            ImageReferences.LoadAsync(repo.Path, ["comic/p9.png"], default))).Message);
        Assert.Contains("mimo repozitář", (await Assert.ThrowsAsync<ImageGenerationException>(() =>
            ImageReferences.LoadAsync(repo.Path, ["../secret.png"], default))).Message);
        await Assert.ThrowsAsync<ImageGenerationException>(() =>
            ImageReferences.LoadAsync(repo.Path, [".git/x.png"], default));
        await Assert.ThrowsAsync<ImageGenerationException>(() =>
            ImageReferences.LoadAsync(repo.Path, Enumerable.Range(1, 7).Select(i => $"{i}.png").ToList(), default));
    }

    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, "image/png")]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xDB }, "image/jpeg")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50 }, "image/webp")]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, "image/gif")]
    [InlineData(new byte[] { 0x4D, 0x5A, 0x90, 0x00 }, null)] // an exe named .png
    public void The_type_comes_from_the_bytes(byte[] bytes, string? mime) => Assert.Equal(mime, ImageReferences.Sniff(bytes));

    [Fact]
    public void Typed_references_split_on_commas_semicolons_and_lines() =>
        Assert.Equal(["a.png", "b/c.png", "d.png"], ImageReferences.Split(" a.png, b/c.png;\n d.png ,"));

    [Fact]
    public void Gemini_gets_the_references_inline_before_the_text()
    {
        var body = JsonSerializer.Serialize(GeminiImageGenerator.BuildRequestBody("panel 2",
            [new ImageReference("p1.png", Png, "image/png")]));
        using var doc = JsonDocument.Parse(body);
        var parts = doc.RootElement.GetProperty("contents")[0].GetProperty("parts");
        Assert.Equal(2, parts.GetArrayLength());
        Assert.Equal("image/png", parts[0].GetProperty("inline_data").GetProperty("mime_type").GetString());
        Assert.Equal(Png, Convert.FromBase64String(parts[0].GetProperty("inline_data").GetProperty("data").GetString()!));
        Assert.Contains("references", parts[1].GetProperty("text").GetString());
        Assert.EndsWith("panel 2", parts[1].GetProperty("text").GetString());

        var plain = JsonSerializer.Serialize(GeminiImageGenerator.BuildRequestBody("logo"));
        Assert.Contains("\"text\":\"logo\"", plain);
        Assert.DoesNotContain("inline_data", plain);
    }

    [Fact]
    public async Task OpenAI_sends_references_to_the_edit_endpoint_as_image_files()
    {
        using var form = OpenAiImageGenerator.BuildEditContent("panel 2", "gpt-image-1", "1024x1024",
            [new ImageReference("p1.png", Png, "image/png"), new ImageReference("cook.jpg", Jpeg, "image/jpeg")]);
        var text = await form.ReadAsStringAsync();
        Assert.Equal(2, text.Split("name=\"image[]\"").Length - 1);
        Assert.Contains("reference-2.jpg", text);
        Assert.Contains("gpt-image-1", text);
    }

    [Fact]
    public async Task Codex_attaches_private_copies_with_one_i_each_before_the_other_flags()
    {
        using var home = new TempDir();
        using var work = new TempDir();
        const string thread = "01a1f860-54f7-7473-93de-17281f888835";
        List<byte[]> attached = [];
        var runner = new FakeCodexImageRun(thread, t =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(home.Path, "generated_images", t)).FullName;
            File.WriteAllBytes(Path.Combine(dir, "exec-1.png"), Png);
        });
        var wrapped = new CapturingRunner(runner, spec =>
        {
            for (var i = 0; i < spec.Arguments.Count; i++)
                if (spec.Arguments[i] == "-i") attached.Add(File.ReadAllBytes(spec.Arguments[i + 1]));
        });
        var generator = new CodexImageGenerator(wrapped, "codex", home.Path, workingDirectory: work.Path);

        await generator.GenerateAsync("panel 2", [new ImageReference("p1.png", Png, "image/png"), new ImageReference("cook.jpg", Jpeg, "image/jpeg")], default);

        var args = Assert.Single(runner.Calls).Arguments;
        Assert.Equal("exec", args[0]);
        Assert.Equal(["-i", "-i"], new[] { args[1], args[3] });
        Assert.StartsWith(work.Path, args[2]);
        Assert.EndsWith(".jpg", args[4]);
        Assert.Equal("--json", args[5]);
        Assert.Equal("-", args[^1]);
        Assert.Equal([Png, Jpeg], attached);
        Assert.Contains("references", runner.Calls[0].StdIn);
        Assert.False(Directory.Exists(Path.GetDirectoryName(args[2]))); // the copies are gone afterwards
    }

    [Fact]
    public void Codex_refuses_a_reference_path_with_a_comma() =>
        Assert.Throws<ImageGenerationException>(() => CodexImageGenerator.BuildArguments(null, ["C:/a,b/ref.png"]));
}

/// <summary>Lets a test look at a process call while its files still exist.</summary>
internal sealed class CapturingRunner(Processes.IProcessRunner inner, Action<Processes.ProcessSpec> onCall) : Processes.IProcessRunner
{
    public Task<Processes.ProcessResult> RunAsync(Processes.ProcessSpec spec, Action<string>? onStdOutLine, Action<string>? onStdErrLine, CancellationToken ct)
    {
        onCall(spec);
        return inner.RunAsync(spec, onStdOutLine, onStdErrLine, ct);
    }
}
