using System.Text.Json;

namespace AgentFactory.Core.Images;

/// <summary>
/// The hand-off file through which the implementation agent asks for images: it writes
/// <c>.agent-factory/image-requests.json</c> as <c>[{"prompt": "...", "path": "assets/x.png"}]</c> and the
/// orchestrator generates them after its turn.
/// </summary>
public static class ImageRequestFile
{
    /// <summary>
    /// One file per flow step (<c>image-requests-&lt;step&gt;.json</c>), so steps running at the same time never pick
    /// up each other's requests; outside a flow <c>image-requests.json</c>.
    /// </summary>
    public static string FileName(string? stepId = null)
    {
        if (string.IsNullOrEmpty(stepId)) return "image-requests.json";
        // A step id from a hand-edited task file must not reach a path (audit GEM-15).
        if (!Flow.FlowContext.IsSafeId(stepId)) throw new InvalidOperationException($"Neplatné id uzlu: {stepId}");
        return $"image-requests-{stepId}.json";
    }

    public static string PathIn(string repoRoot, string? stepId = null) => Path.Combine(repoRoot, RepoPaths.WorkDir, FileName(stepId));

    /// <summary>Reads and deletes the request file. Returns an empty list when there is none.</summary>
    public static async Task<IReadOnlyList<ImageRequest>> TakeAsync(string repoRoot, CancellationToken ct, string? stepId = null)
    {
        var path = PathIn(repoRoot, stepId);
        if (!File.Exists(path)) return [];
        // The work folder or the file itself may be a link an agent planted: reading or deleting through it would touch a
        // file outside the repository. A request file is a few kilobytes (agy code review H-10).
        if (Security.LinkGuard.CrossesLink(repoRoot, path))
            // Not deleted either: through a linked folder, Delete would remove the file at the link's target.
            throw new FormatException("Soubor s požadavky na obrázky vede přes odkaz mimo repozitář; nepoužit ani nesmazán.");
        if (new FileInfo(path).Length > MaxFileBytes)
        {
            File.Delete(path);
            throw new FormatException($"Soubor s požadavky na obrázky má víc než {MaxFileBytes / 1024} kB; nepoužit.");
        }
        var json = await File.ReadAllTextAsync(path, ct);
        File.Delete(path);
        return Parse(json);
    }

    /// <summary>A request file holds at most <see cref="MaxPerTurn"/> short items.</summary>
    public const long MaxFileBytes = 1024 * 1024;

    /// <summary>
    /// Image requests an agent may make in one turn. Each one is a paid API call or plan usage; a prompt-injected
    /// agent could otherwise ask for hundreds (audit GEM-05).
    /// </summary>
    public const int MaxPerTurn = 20;

    /// <summary>The optional "references" array of an item: repository paths, at most <see cref="ImageReferences.MaxPerImage"/>.</summary>
    public static IReadOnlyList<string> ReadReferences(JsonElement item)
    {
        if (!item.TryGetProperty("references", out var refs) || refs.ValueKind == JsonValueKind.Null) return [];
        if (refs.ValueKind != JsonValueKind.Array || refs.EnumerateArray().Any(r => r.ValueKind != JsonValueKind.String))
            throw new FormatException("'references' musí být pole cest (řetězců).");
        var paths = refs.EnumerateArray().Select(r => r.GetString()!.Trim()).Where(r => r.Length > 0).Distinct().ToList();
        if (paths.Count > ImageReferences.MaxPerImage)
            throw new FormatException($"Obrázek má {paths.Count} předloh; najednou jde nejvýš {ImageReferences.MaxPerImage}.");
        return paths;
    }

    public static IReadOnlyList<ImageRequest> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        var root = doc.RootElement;
        // Accept both a bare array and {"images": [...]}.
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("images", out var inner))
            root = inner;
        if (root.ValueKind != JsonValueKind.Array)
            throw new FormatException("image-requests.json musí být pole objektů {prompt, path}.");

        var requests = new List<ImageRequest>();
        if (root.GetArrayLength() > MaxPerTurn)
            throw new FormatException($"image-requests.json žádá {root.GetArrayLength()} obrázků; najednou jde nejvýš {MaxPerTurn}.");
        foreach (var item in root.EnumerateArray())
        {
            // An agent's file is untrusted input: a wrong shape (["logo.png"], {"prompt": 123}) is a FormatException
            // the runner reports as a warning, never an InvalidOperationException that fails the node.
            if (item.ValueKind != JsonValueKind.Object)
                throw new FormatException("image-requests.json musí být pole objektů {prompt, path}.");
            var prompt = item.TryGetProperty("prompt", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            var path = item.TryGetProperty("path", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            if (string.IsNullOrWhiteSpace(prompt) || string.IsNullOrWhiteSpace(path))
                throw new FormatException("Každá položka v image-requests.json potřebuje neprázdné 'prompt' a 'path'.");
            requests.Add(new ImageRequest(prompt.Trim(), path.Trim()) { References = ReadReferences(item) });
        }
        return requests;
    }
}
