using AgentFactory.Core.Claude;
using AgentFactory.Core.Git;
using AgentFactory.Core.Images;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Review;

namespace AgentFactory.Core.Tests;

/// <summary>Replays canned stdout and stderr lines and records what it was asked to run.</summary>
internal sealed class FakeProcessRunner(params string[] stdoutLines) : IProcessRunner
{
    public List<ProcessSpec> Calls { get; } = [];
    public int ExitCode { get; init; }
    public string StdErr { get; init; } = "";

    public Task<ProcessResult> RunAsync(ProcessSpec spec, Action<string>? onStdOutLine, Action<string>? onStdErrLine, CancellationToken ct)
    {
        Calls.Add(spec);
        foreach (var line in stdoutLines) onStdOutLine?.Invoke(line);
        foreach (var line in StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries)) onStdErrLine?.Invoke(line);
        return Task.FromResult(new ProcessResult(ExitCode, string.Join("\n", stdoutLines), StdErr));
    }
}

internal sealed class FakeCodeAgent : ICodeAgent
{
    public List<CodeAgentRequest> Requests { get; } = [];
    public Queue<Func<CodeAgentRequest, CodeAgentResult>> Script { get; } = new();
    public string Name => "fake-implementer";
    /// <summary>Reported as the tool would, once per turn (see <see cref="AgentEvent.Spent"/>).</summary>
    public TokenUsage? SpendPerTurn { get; set; }

    public Task<CodeAgentResult> RunAsync(CodeAgentRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        Func<CodeAgentRequest, CodeAgentResult> step;
        lock (Requests) // parallel nodes share one fake
        {
            Requests.Add(request);
            step = Script.Count > 0 ? Script.Dequeue() : _ => Ok();
        }
        if (SpendPerTurn is { } spent) log(AgentEvent.Spent(AgentRole.Implementer, spent));
        return Task.FromResult(step(request));
    }

    public static CodeAgentResult Ok(string session = "sess-1", decimal cost = 0.1m) => new(true, session, "Hotovo", cost, null);
}

internal sealed class FakeReviewer(params ReviewResult[] verdicts) : IReviewer
{
    private readonly Queue<ReviewResult> _verdicts = new(verdicts);
    public List<ReviewRequest> Requests { get; } = [];
    public string Name => "fake-reviewer";

    public Task<ReviewResult> ReviewAsync(ReviewRequest request, Action<AgentEvent> log, CancellationToken ct)
    {
        lock (Requests) // parallel checks share one fake
        {
            Requests.Add(request);
            return Task.FromResult(_verdicts.Dequeue());
        }
    }

    public static ReviewResult Approve() => new(ReviewVerdict.Approve, "OK", []);
    public static ReviewResult Changes(string text = "chyba") =>
        new(ReviewVerdict.ChangesRequested, "Je třeba opravit", [new ReviewIssue("major", "a.cs", text)]);
}

internal sealed class FakeGit : IGitWorkspace
{
    public bool IsRepo { get; init; } = true;
    public Queue<string> Diffs { get; } = new();
    public List<string> Excludes { get; } = [];

    public Task<bool> IsRepositoryAsync(CancellationToken ct) => Task.FromResult(IsRepo);
    public Task EnsureLocalExcludeAsync(string pattern, CancellationToken ct) { Excludes.Add(pattern); return Task.CompletedTask; }
    public Task<GitBaseline> CaptureBaselineAsync(CancellationToken ct) =>
        Task.FromResult(new GitBaseline("abc123", new HashSet<string>()));
    public Task<string> DiffSinceAsync(GitBaseline baseline, CancellationToken ct) =>
        Task.FromResult(Diffs.Count switch { > 1 => Diffs.Dequeue(), 1 => Diffs.Peek(), _ => "" });
}

internal sealed class FakeImageGenerator : IImageGenerator
{
    public List<string> Prompts { get; } = [];
    public List<IReadOnlyList<ImageReference>> References { get; } = [];
    public string? FailFor { get; init; }
    public string Name => "fake-images";

    public Task<ImageData> GenerateAsync(string prompt, IReadOnlyList<ImageReference> references, CancellationToken ct)
    {
        Prompts.Add(prompt);
        References.Add(references);
        if (prompt == FailFor) throw new ImageGenerationException("model odmítl");
        // A real PNG signature, so a generated image can be the reference of a later one.
        return Task.FromResult(new ImageData([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1], "image/png"));
    }
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "af-test-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal); // git object files are read-only
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException) { /* a temp folder Windows still holds is left for the OS to clean */ }
        catch (UnauthorizedAccessException) { /* a temp folder Windows still holds is left for the OS to clean */ }
    }
}
