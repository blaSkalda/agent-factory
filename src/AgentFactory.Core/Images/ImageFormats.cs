using SkiaSharp;

namespace AgentFactory.Core.Images;

/// <summary>
/// An image saved as the file its path names (2026-11-22): Antigravity's generator returns a JPEG, and an images node
/// that asks for <c>assets/logo.png</c> used to get JPEG bytes under a <c>.png</c> name, which browsers forgive and
/// other tools do not. A mismatch is re-encoded (PNG lossless, JPEG at quality 92, WebP lossless); an unknown extension
/// or bytes that do not decode are written as they came.
/// </summary>
public static class ImageFormats
{
    public static string? MimeForPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        _ => null,
    };

    /// <summary>The bytes to write at <paramref name="path"/>, re-encoded when the generator returned another format.</summary>
    public static ImageData ForPath(ImageData data, string path)
    {
        if (MimeForPath(path) is not { } wanted || string.Equals(wanted, data.MimeType, StringComparison.OrdinalIgnoreCase)) return data;
        // SKBitmap.Decode throws on bytes no codec recognises; SKCodec.Create returns null instead.
        using var stream = new SKMemoryStream(data.Bytes);
        using var codec = SKCodec.Create(stream);
        if (codec is null) return data;
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null) return data;
        var (format, quality) = wanted switch
        {
            "image/jpeg" => (SKEncodedImageFormat.Jpeg, 92),
            "image/webp" => (SKEncodedImageFormat.Webp, 100),
            _ => (SKEncodedImageFormat.Png, 100),
        };
        using var encoded = bitmap.Encode(format, quality);
        return encoded is null ? data : new ImageData(encoded.ToArray(), wanted);
    }
}
