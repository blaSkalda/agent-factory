using System.Text.Json;

namespace AgentFactory.Core.Review;

public static class ReviewParser
{
    /// <summary>JSON schema handed to the reviewer via <c>--json-schema</c>.</summary>
    public const string Schema = """
        {
          "type": "object",
          "properties": {
            "verdict": { "type": "string", "enum": ["approve", "changes_requested"] },
            "summary": { "type": "string" },
            "issues": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "severity": { "type": "string", "enum": ["blocker", "major", "minor"] },
                  "file": { "type": "string" },
                  "description": { "type": "string" }
                },
                "required": ["severity", "file", "description"]
              }
            }
          },
          "required": ["verdict", "summary", "issues"]
        }
        """;

    /// <summary>
    /// The same schema with <c>additionalProperties: false</c> on every object, which OpenAI's strict structured
    /// outputs require (every property is already listed as required).
    /// </summary>
    public const string StrictSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "verdict": { "type": "string", "enum": ["approve", "changes_requested"] },
            "summary": { "type": "string" },
            "issues": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "severity": { "type": "string", "enum": ["blocker", "major", "minor"] },
                  "file": { "type": "string" },
                  "description": { "type": "string" }
                },
                "required": ["severity", "file", "description"]
              }
            }
          },
          "required": ["verdict", "summary", "issues"]
        }
        """;

    /// <summary>The schema on one line, for tools that take it as a command-line argument.</summary>
    public static string SchemaCompact { get; } =
        JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(Schema));

    /// <summary>
    /// Reads the reviewer's JSON. Prefers the schema-enforced structured output; falls back to the first JSON
    /// object found in the free-text response. Returns null when neither parses.
    /// </summary>
    public static ReviewResult? Parse(string? structuredOutput, string? responseText)
    {
        if (TryParseJson(structuredOutput) is { } fromStructured) return fromStructured;
        if (responseText is null) return null;

        foreach (var candidate in Orchestration.JsonText.Candidates(responseText))
            if (TryParseJson(candidate) is { } parsed) return parsed;
        return null;
    }

    private static ReviewResult? TryParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("verdict", out var verdictEl) || verdictEl.ValueKind != JsonValueKind.String)
                return null;

            var issues = new List<ReviewIssue>();
            if (root.TryGetProperty("issues", out var issuesEl) && issuesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in issuesEl.EnumerateArray())
                {
                    // Anything that is not an object ("issues": ["fix x", 3]) is still a finding, with its own text as the
                    // description instead of an empty one (agy code review L-6).
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        issues.Add(new ReviewIssue("minor", "", item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.GetRawText()));
                        continue;
                    }
                    issues.Add(new ReviewIssue(
                        Normalize(Str(item, "severity") ?? "minor"),
                        Str(item, "file") ?? "",
                        Str(item, "description") ?? ""));
                }
            }

            var verdict = Normalize(verdictEl.GetString() ?? "") == "approve"
                ? ReviewVerdict.Approve
                : ReviewVerdict.ChangesRequested;
            return Normalize(new ReviewResult(verdict, Str(root, "summary") ?? "", issues));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>An "approve" that still lists a blocker or major issue is not an approval.</summary>
    public static ReviewResult Normalize(ReviewResult review)
    {
        var hasSerious = review.Issues.Any(i => i.Severity is "blocker" or "major");
        return review.Verdict == ReviewVerdict.Approve && hasSerious
            ? review with { Verdict = ReviewVerdict.ChangesRequested }
            : review;
    }

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();

    /// <summary>A string property, or null; an issue that is not an object (["bad"]) must not throw.</summary>
    private static string? Str(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
