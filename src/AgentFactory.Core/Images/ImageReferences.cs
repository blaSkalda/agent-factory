namespace AgentFactory.Core.Images;

/// <summary>A reference image as the generator receives it: already read and checked, never a path to open.</summary>
public sealed record ImageReference(string Name, byte[] Bytes, string MimeType);

/// <summary>
/// Loads the references of one image request (owner, 2026-11-20: Codex's own imagegen skill keeps panels consistent
/// by attaching neighbouring shots, costumes and the original scene). The paths come from a plan or an agent's
/// request file, so they get the same checks as output paths (inside the repository, no links, no .git, an image
/// extension), and the bytes must really be an image. Generators get the bytes, not the path: a file swapped after
/// the check is never read again.
/// </summary>
public static class ImageReferences
{
    /// <summary>
    /// References per image. Gemini's image models work best with a few; gpt-image-1 edits take up to 16; every one
    /// is sent to a vendor, so the cap stays low.
    /// </summary>
    public const int MaxPerImage = 6;

    /// <summary>Per file: OpenAI's edit endpoint takes up to 50 MB, Gemini's inline data far less in total.</summary>
    public const long MaxBytes = 15 * 1024 * 1024;

    public static async Task<IReadOnlyList<ImageReference>> LoadAsync(string repoRoot, IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0) return [];
        if (paths.Count > MaxPerImage)
            throw new ImageGenerationException($"Obrázek má {paths.Count} předloh; najednou jde nejvýš {MaxPerImage}.");
        var references = new List<ImageReference>();
        foreach (var path in paths)
        {
            string full;
            try
            {
                full = RepoPaths.ResolveImageInside(repoRoot, path);
            }
            catch (ArgumentException ex)
            {
                var reason = ex.ParamName is null ? ex.Message : ex.Message.Replace($" (Parameter '{ex.ParamName}')", "");
                throw new ImageGenerationException($"Předloha {path}: {reason}");
            }
            var info = new FileInfo(full);
            if (!info.Exists) throw new ImageGenerationException($"Předloha {path} v repozitáři není.");
            if (info.Length > MaxBytes)
                throw new ImageGenerationException($"Předloha {path} má {info.Length / (1024 * 1024)} MB; nejvýš {MaxBytes / (1024 * 1024)} MB.");
            var bytes = await File.ReadAllBytesAsync(full, ct);
            var mime = Sniff(bytes) ?? throw new ImageGenerationException($"Předloha {path} není obrázek PNG, JPEG, WebP ani GIF.");
            references.Add(new ImageReference(Path.GetFileName(full), bytes, mime));
        }
        return references;
    }

    /// <summary>The image type from the file's first bytes, never from its name; null when it is no known image.</summary>
    public static string? Sniff(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "image/jpeg";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        if (bytes.Length >= 6 && (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8))) return "image/gif";
        return null;
    }

    public static string Extension(string mime) => mime switch
    {
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        _ => ".png",
    };

    /// <summary>Paths typed by a person: one per line, or separated by commas or semicolons.</summary>
    public static IReadOnlyList<string> Split(string? text) =>
        (text ?? "").Split(['\n', '\r', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
