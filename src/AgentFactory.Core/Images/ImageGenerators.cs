using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace AgentFactory.Core.Images;

public sealed record ImageData(byte[] Bytes, string MimeType);

public interface IImageGenerator
{
    string Name { get; }

    /// <param name="references">Images the model should match (characters, costumes, style); may be empty.</param>
    Task<ImageData> GenerateAsync(string prompt, IReadOnlyList<ImageReference> references, CancellationToken ct);

    /// <summary>
    /// The same with the tool's own reports (tokens, plan windows) passed on: the CLI generators spend from the plan like
    /// any node (agy code review L-16). API generators report nothing and keep the default.
    /// </summary>
    Task<ImageData> GenerateAsync(string prompt, IReadOnlyList<ImageReference> references, Action<AgentEvent> log, CancellationToken ct) =>
        GenerateAsync(prompt, references, ct);
}

public static class ImageGeneratorExtensions
{
    public static Task<ImageData> GenerateAsync(this IImageGenerator generator, string prompt, CancellationToken ct) =>
        generator.GenerateAsync(prompt, [], ct);

    /// <summary>The line every API generator puts before the description when references are attached.</summary>
    public static string WithReferences(string prompt, int count) => count == 0 ? prompt :
        $"The {count} attached image(s) are references: keep the characters, costumes, places and drawing style "
        + $"consistent with them unless the description says otherwise. Do not copy them; draw the new image.\n\n{prompt}";
}

public sealed class ImageGenerationException(string message) : Exception(message);

/// <summary>
/// Gemini image model through the Gemini API (generateContent). Billed to the key's Google Cloud project, where
/// the Google AI Pro monthly Cloud credits apply. Falls back to a second model when the first one is unknown,
/// the same pair <c>_tools/gemini-image-mcp</c> uses.
/// </summary>
public sealed class GeminiImageGenerator(
    HttpClient http,
    string apiKey,
    string model = GeminiImageGenerator.DefaultModel,
    string? fallbackModel = GeminiImageGenerator.DefaultFallbackModel) : IImageGenerator
{
    public const string DefaultModel = "gemini-2.5-flash-image";
    public const string DefaultFallbackModel = "gemini-3.1-flash-image";
    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta/models/";

    public string Name => $"Gemini ({model})";

    public async Task<ImageData> GenerateAsync(string prompt, IReadOnlyList<ImageReference> references, CancellationToken ct)
    {
        try
        {
            return await GenerateWithModelAsync(model, prompt, references, ct);
        }
        catch (ModelNotFoundException) when (!string.IsNullOrWhiteSpace(fallbackModel) && fallbackModel != model)
        {
            return await GenerateWithModelAsync(fallbackModel, prompt, references, ct);
        }
    }

    private async Task<ImageData> GenerateWithModelAsync(string modelName, string prompt, IReadOnlyList<ImageReference> references, CancellationToken ct)
    {
        // The model name becomes part of the URL the API key is sent to (audit GEM-17).
        if (!Security.CliArgs.IsSafe(modelName) || modelName.Contains("..") || modelName.Contains('/'))
            throw new ImageGenerationException($"Neplatný název modelu: {modelName}");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}{modelName}:generateContent")
        {
            Content = JsonContent.Create(BuildRequestBody(prompt, references)),
        };
        request.Headers.Add("x-goog-api-key", apiKey);

        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new ModelNotFoundException();
        if (!response.IsSuccessStatusCode)
            throw new ImageGenerationException($"Gemini API {(int)response.StatusCode}: {ApiErrorMessage(body)}");
        return ParseResponse(body);
    }

    /// <summary>References go first as inline images, then the text (Gemini's editing and composition shape).</summary>
    public static object BuildRequestBody(string prompt, IReadOnlyList<ImageReference>? references = null)
    {
        references ??= [];
        var parts = references
            .Select(r => (object)new { inline_data = new { mime_type = r.MimeType, data = Convert.ToBase64String(r.Bytes) } })
            .Append(new { text = ImageGeneratorExtensions.WithReferences(prompt, references.Count) })
            .ToArray();
        return new
        {
            contents = new[] { new { parts } },
            generationConfig = new { responseModalities = new[] { "TEXT", "IMAGE" } },
        };
    }

    /// <summary>The image from a generateContent answer; an answer of an unexpected shape is a clear error (agy review M-27).</summary>
    public static ImageData ParseResponse(string json)
    {
        try { return ParseResponseCore(json); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException)
        {
            throw new ImageGenerationException($"Gemini vrátil odpověď v nečekaném tvaru: {ex.Message}");
        }
    }

    private static ImageData ParseResponseCore(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? textReply = null;

        if (root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array)
        {
            foreach (var candidate in candidates.EnumerateArray())
            {
                if (!candidate.TryGetProperty("content", out var content)
                    || !content.TryGetProperty("parts", out var parts)
                    || parts.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var part in parts.EnumerateArray())
                {
                    if ((part.TryGetProperty("inlineData", out var inline) || part.TryGetProperty("inline_data", out inline))
                        && inline.TryGetProperty("data", out var data))
                    {
                        // The REST API answers in camelCase; some proxies in snake_case.
                        string? mime = null;
                        if (inline.TryGetProperty("mimeType", out var m) || inline.TryGetProperty("mime_type", out m)) mime = m.GetString();
                        return new ImageData(Convert.FromBase64String(data.GetString() ?? ""), mime ?? "image/png");
                    }
                    if (part.TryGetProperty("text", out var text))
                        textReply ??= text.GetString();
                }
            }
        }

        if (root.TryGetProperty("promptFeedback", out var feedback)
            && feedback.TryGetProperty("blockReason", out var blockReason))
            throw new ImageGenerationException($"Gemini prompt zablokoval: {blockReason.GetString()}");

        throw new ImageGenerationException(
            "Gemini nevrátil obrázek." + (textReply is null ? "" : $" Odpověď: {textReply}"));
    }

    internal static string ApiErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("message", out var message))
                return message.GetString() ?? body;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not JSON, or not the usual error object; return as-is.
        }
        return body.Length > 300 ? body[..300] + "…" : body;
    }

    public sealed class ModelNotFoundException : Exception;
}

/// <summary>OpenAI Images API. Billed separately on platform.openai.com; a ChatGPT subscription does not cover it.</summary>
public sealed class OpenAiImageGenerator(
    HttpClient http,
    string apiKey,
    string model = OpenAiImageGenerator.DefaultModel,
    string size = "1024x1024") : IImageGenerator
{
    public const string DefaultModel = "gpt-image-1";

    public string Name => $"OpenAI ({model})";

    public async Task<ImageData> GenerateAsync(string prompt, IReadOnlyList<ImageReference> references, CancellationToken ct)
    {
        // With references the edit endpoint takes them as input images (gpt-image-1 accepts several); without, generations.
        using var request = references.Count == 0
            ? new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/images/generations")
            {
                Content = JsonContent.Create(BuildRequestBody(prompt, model, size)),
            }
            : new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/images/edits")
            {
                Content = BuildEditContent(prompt, model, size, references),
            };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new ImageGenerationException(
                $"OpenAI API {(int)response.StatusCode}: {GeminiImageGenerator.ApiErrorMessage(body)}");
        return ParseResponse(body);
    }

    public static object BuildRequestBody(string prompt, string model, string size) =>
        new { model, prompt, size, n = 1 };

    public static MultipartFormDataContent BuildEditContent(string prompt, string model, string size, IReadOnlyList<ImageReference> references)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(model), "model" },
            { new StringContent(ImageGeneratorExtensions.WithReferences(prompt, references.Count)), "prompt" },
            { new StringContent(size), "size" },
            { new StringContent("1"), "n" },
        };
        for (var i = 0; i < references.Count; i++)
        {
            var file = new ByteArrayContent(references[i].Bytes);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(references[i].MimeType);
            form.Add(file, "image[]", $"reference-{i + 1}{ImageReferences.Extension(references[i].MimeType)}");
        }
        return form;
    }

    public static ImageData ParseResponse(string json)
    {
        try { return ParseResponseCore(json); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException)
        {
            throw new ImageGenerationException($"OpenAI vrátil odpověď v nečekaném tvaru: {ex.Message}");
        }
    }

    private static ImageData ParseResponseCore(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Array
            && data.GetArrayLength() > 0
            && data[0].TryGetProperty("b64_json", out var b64))
            return new ImageData(Convert.FromBase64String(b64.GetString() ?? ""), "image/png");
        throw new ImageGenerationException("OpenAI nevrátil obrázek (chybí data[0].b64_json).");
    }
}

