using AgentFactory.Core.Flow;
using AgentFactory.Core.Images;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Review;
using AgentFactory.Core.Updates;

namespace AgentFactory.Core.Tests;

/// <summary>
/// Agents, planners, gh and settings.json are untrusted input: a wrong JSON shape must end as "no result" or a
/// FormatException the caller reports, never an InvalidOperationException that fails a node or crashes the app.
/// </summary>
public class MalformedInputTests
{
    [Theory]
    [InlineData("""["logo.png"]""")]
    [InlineData("""[{"prompt": 123, "path": "a.png"}]""")]
    [InlineData("""[{"prompt": "fox", "path": null}]""")]
    public void Image_requests_of_the_wrong_shape_are_a_format_error(string json) =>
        Assert.Throws<FormatException>(() => ImageRequestFile.Parse(json));

    [Fact]
    public void A_plan_with_wrong_types_keeps_what_it_can()
    {
        var plan = FlowPlanParser.Parse("""
            {"summary": 5, "steps": [
              "nonsense",
              {"id": "s1", "kind": "implement", "plugin": "claude", "max_rounds": "three",
               "images": ["logo.png", {"prompt": 1, "path": "x.png"}, {"prompt": "fox", "path": "fox.png"}]}
            ]}
            """);

        Assert.NotNull(plan);
        var step = Assert.Single(plan.Steps);
        Assert.Equal("fox.png", Assert.Single(step.Images).OutputPath);
        Assert.Equal("", plan.Summary);
    }

    [Fact]
    public void A_review_whose_issues_are_not_objects_still_parses()
    {
        var review = ReviewParser.Parse("""{"verdict": "approve", "summary": "ok", "issues": ["bad", 3]}""", null);
        Assert.NotNull(review);
        Assert.Equal(2, review.Issues.Count);
        Assert.All(review.Issues, i => Assert.Equal("", i.File));
    }

    [Fact]
    public void A_release_with_odd_types_is_handled()
    {
        Assert.Null(AppUpdater.ParseRelease("""{"tagName": 4, "assets": []}"""));
        Assert.Null(AppUpdater.ParseRelease("[1, 2]"));
        var release = AppUpdater.ParseRelease("""{"tagName": "v1.2.3", "assets": ["x", {"name": "AgentFactory-1.2.3.msi", "digest": null}]}""");
        Assert.NotNull(release);
        Assert.Null(release.Sha256);
    }

    [Fact]
    public void A_settings_flow_with_null_fields_and_duplicate_ids_normalizes()
    {
        var damaged = new FlowStep { Id = null!, Kind = StepKind.Implement, PluginId = null!, DependsOn = null!, Images = null! };
        var twin = new FlowStep { Id = "s1", Kind = StepKind.Implement };
        ToolOffer[] offers = [new("claude", "Claude", "test", [Capability.Implement], true, "", "", [], [])];
        var (plan, _) = FlowValidator.Normalize(new FlowPlan("", [damaged, twin, twin]), offers, "claude");

        Assert.Equal(3, plan.Steps.Count);
        Assert.Equal(3, plan.Steps.Select(s => s.Id).Distinct().Count());
    }

    [Fact]
    public async Task A_process_that_exits_before_reading_its_input_reports_its_exit_code()
    {
        // A broken pipe while writing stdin used to surface as an IOException instead of the tool's own error.
        var spec = OperatingSystem.IsWindows()
            ? new ProcessSpec("cmd.exe", ["/c", "exit 3"], Path.GetTempPath(), new string('x', 2_000_000))
            : new ProcessSpec("sh", ["-c", "exit 3"], Path.GetTempPath(), new string('x', 2_000_000));

        var result = await new ProcessRunner().RunAsync(spec, null, null, default);

        Assert.Equal(3, result.ExitCode);
    }
}
