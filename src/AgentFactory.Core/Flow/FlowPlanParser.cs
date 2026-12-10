using System.Text.Json;

namespace AgentFactory.Core.Flow;

/// <summary>The planner's answer format and its parser.</summary>
public static class FlowPlanParser
{
    /// <summary>
    /// Every object closed and every property required, so the same schema works with Codex's strict structured
    /// output, Claude's <c>--json-schema</c> and agy's <c>--json-schema</c>. Empty strings stand for "none".
    /// </summary>
    public const string Schema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["brief", "summary", "changes", "steps"],
          "properties": {
            "brief": { "type": "string" },
            "summary": { "type": "string" },
            "changes": { "type": "string" },
            "steps": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["id", "kind", "depends_on", "plugin", "model", "title", "plan", "expected", "sketch", "loop_to", "images", "browser", "reason"],
                "properties": {
                  "id": { "type": "string" },
                  "kind": { "type": "string", "enum": ["images", "implement", "review", "approval", "analysis"] },
                  "depends_on": { "type": "array", "items": { "type": "string" } },
                  "plugin": { "type": "string" },
                  "model": { "type": "string" },
                  "title": { "type": "string" },
                  "plan": { "type": "string" },
                  "expected": { "type": "string" },
                  "sketch": { "type": "boolean" },
                  "loop_to": { "type": "string" },
                  "images": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "additionalProperties": false,
                      "required": ["prompt", "path", "references"],
                      "properties": {
                        "prompt": { "type": "string" },
                        "path": { "type": "string" },
                        "references": { "type": "array", "items": { "type": "string" } }
                      }
                    }
                  },
                  "browser": { "type": "boolean" },
                  "reason": { "type": "string" }
                }
              }
            }
          }
        }
        """;

    /// <summary>
    /// The answer of a step-by-step check (<see cref="FlowPlanner.CheckAsync"/>): the plan's schema plus the verdict
    /// on the layer that just finished and, on a deviation, what differs.
    /// </summary>
    public static readonly string CheckSchema = BuildCheckSchema();

    private static string BuildCheckSchema()
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(Schema)!.AsObject();
        var required = root["required"]!.AsArray();
        required.Add("verdict");
        required.Add("deviation");
        var properties = root["properties"]!.AsObject();
        properties["verdict"] = System.Text.Json.Nodes.JsonNode.Parse("""{ "type": "string", "enum": ["on_track", "deviation"] }""");
        properties["deviation"] = System.Text.Json.Nodes.JsonNode.Parse("""{ "type": "string" }""");
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>The verdict of a check answer: on track unless it says "deviation"; null when the answer has no plan.</summary>
    public static (bool OnTrack, string Deviation)? Verdict(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var candidate in Orchestration.JsonText.Candidates(text))
        {
            if (TryParse(candidate) is null) continue;
            using var doc = JsonDocument.Parse(candidate);
            var deviation = Str(doc.RootElement, "deviation")?.Trim() ?? "";
            var verdict = Str(doc.RootElement, "verdict")?.Trim().ToLowerInvariant();
            // A missing verdict with a stated deviation is a deviation: stopping once too often is cheap, running on is not.
            return (verdict == "on_track" || (verdict is null && deviation.Length == 0), deviation);
        }
        return null;
    }

    /// <summary>Reads the planner's JSON (or the first JSON object inside free text). Null when nothing usable is there.</summary>
    public static FlowPlan? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var candidate in Orchestration.JsonText.Candidates(text))
            if (TryParse(candidate) is { } plan) return plan;
        return null;
    }

    /// <summary>The planner's "changes" line (what a refinement changed), from the same JSON <see cref="Parse"/> reads; "" when absent.</summary>
    public static string Changes(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        foreach (var candidate in Orchestration.JsonText.Candidates(text))
        {
            if (TryParse(candidate) is null) continue;
            using var doc = JsonDocument.Parse(candidate);
            return Str(doc.RootElement, "changes")?.Trim() ?? "";
        }
        return "";
    }

    /// <summary>
    /// The plan in the planner's own answer format, so a refinement shows the planner the current graph (the user's
    /// manual edits included) in the shape it answers in.
    /// </summary>
    public static string ToJson(FlowPlan plan) => JsonSerializer.Serialize(new
    {
        brief = plan.Brief,
        summary = plan.Summary,
        steps = plan.Steps.Select(s => new
        {
            id = s.Id,
            kind = s.Kind.ToString().ToLowerInvariant(),
            depends_on = s.DependsOn,
            plugin = s.PluginId,
            model = s.Model ?? "",
            title = s.Title,
            plan = s.Instruction,
            expected = s.Expected,
            sketch = s.Sketch,
            loop_to = s.LoopTo ?? "",
            images = s.Images.Select(i => new { prompt = i.Prompt, path = i.OutputPath, references = i.References }),
            browser = s.UsesBrowser,
            reason = s.Reason,
        }),
    }, IndentedJson);

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // Czech stays readable for the planner
    };

    private static FlowPlan? TryParse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Array)
                return null;

            var steps = new List<FlowStep>();
            foreach (var item in stepsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                StepKind? kind = Str(item, "kind")?.Trim().ToLowerInvariant() switch
                {
                    "implement" => StepKind.Implement,
                    "review" => StepKind.Review,
                    "images" => StepKind.Images,
                    "approval" => StepKind.Approval,
                    "analysis" => StepKind.Analysis,
                    _ => null,
                };
                if (kind is null) continue;

                var images = new List<ImageRequest>();
                if (item.TryGetProperty("images", out var imagesEl) && imagesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var image in imagesEl.EnumerateArray())
                        if (Str(image, "prompt") is { Length: > 0 } prompt && Str(image, "path") is { Length: > 0 } path)
                        {
                            // A bad references list loses the references, not the image: the plan is repaired, not refused.
                            IReadOnlyList<string> references;
                            try { references = Images.ImageRequestFile.ReadReferences(image); }
                            catch (FormatException) { references = []; }
                            images.Add(new ImageRequest(prompt.Trim(), path.Trim()) { References = references });
                        }
                }

                var deps = new List<string>();
                if (item.TryGetProperty("depends_on", out var depsEl) && depsEl.ValueKind == JsonValueKind.Array)
                    deps.AddRange(depsEl.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.String)
                        .Select(d => d.GetString()!.Trim()).Where(d => d.Length > 0));

                steps.Add(new FlowStep
                {
                    Id = Str(item, "id")?.Trim() ?? "",
                    Kind = kind.Value,
                    PluginId = Str(item, "plugin")?.Trim() ?? "",
                    Model = Blank(Str(item, "model")),
                    Title = Str(item, "title")?.Trim() ?? "",
                    Instruction = (Str(item, "plan") ?? Str(item, "instruction"))?.Trim() ?? "",
                    DependsOn = deps,
                    LoopTo = Blank(Str(item, "loop_to")),
                    Images = images,
                    Reason = Str(item, "reason")?.Trim() ?? "",
                    Expected = Str(item, "expected")?.Trim() ?? "",
                    Sketch = item.TryGetProperty("sketch", out var sketch) && sketch.ValueKind == JsonValueKind.True,
                    Browser = item.TryGetProperty("browser", out var browser) && browser.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? browser.GetBoolean() : null,
                });
            }
            return new FlowPlan(Str(root, "summary")?.Trim() ?? "", steps) { Brief = Str(root, "brief")?.Trim() ?? "" };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A string property, or null; never throws on a wrong shape (the planner's JSON is untrusted).</summary>
    private static string? Str(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
