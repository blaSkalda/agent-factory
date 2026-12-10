using AgentFactory.Core.Flow;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Tests;

public class FollowUpFlowTests
{
    private static RunRecord Run()
    {
        var plan = new FlowPlan("Etapa 0", [
            new FlowStep { Id = "s1", Kind = StepKind.Implement, PluginId = "claude-code", Title = "Engine" },
            new FlowStep { Id = "s6", Kind = StepKind.Implement, PluginId = "claude-code", Title = "Opravy a nasazení", DependsOn = ["s1"] },
            new FlowStep { Id = "s7", Kind = StepKind.Approval, Title = "Majitel zahraje level 1", DependsOn = ["s6"] }]);
        return new RunRecord
        {
            Id = "20261120-212624-ac7929", TaskName = "Moderni Era", RepoPath = @"C:\repo", Status = RunStatus.Approved,
            TaskText = "Sestav flow pro ETAPU 0. Další etapy dostanou vlastní flow.",
            StartedAt = new DateTimeOffset(2026, 11, 20, 21, 26, 0, TimeSpan.FromHours(1)),
            FlowSummary = plan.Summary, Flow = plan.Steps.ToList(),
        };
    }

    [Fact]
    public void The_follow_up_task_puts_the_owners_decision_and_the_final_report_first_and_the_rest_as_cards()
    {
        var engine = "# Engine\n**Shrnutí:** mapa a pravidla hotová.\n\n## Soubory\n" + new string('x', 20_000);
        List<HandoffFile> handoffs =
        [
            new("flow.md", "# Flow"),
            new("s1.md", engine),
            new("s6.md", "# Opravy\nNasazeno na https://example.test, bot7 prošel."),
            new("s7.md", "# Majitel zahraje level 1 (schválení uživatelem)\n\nKolo 1: **schváleno**\n\nPoznámka uživatele ke schválení:\n\nVýhybka je moc malá, jinak OK."),
        ];

        var text = FollowUpFlow.TaskText(Run(), handoffs, ".agent-factory/previous/20261120-212624-ac7929", "Pokračuj etapou 1.");

        Assert.StartsWith("NAVAZUJÍCÍ FLOW na běh „Moderni Era“", text);
        Assert.Contains("Pokračuj etapou 1.", text);
        Assert.True(text.IndexOf("Výhybka je moc malá", StringComparison.Ordinal) < text.IndexOf("Nasazeno na", StringComparison.Ordinal));
        Assert.Contains("`.agent-factory/previous/20261120-212624-ac7929/s1.md`", text);
        Assert.Contains("**Shrnutí:** mapa a pravidla hotová.", text); // s1 is a card, not quoted
        Assert.DoesNotContain(new string('x', 100), text);
        Assert.Contains("Další etapy dostanou vlastní flow.", text);
    }

    [Theory]
    [InlineData("Moderni Era", "Moderni Era v2")]
    [InlineData("Moderni Era v2", "Moderni Era v3")]
    [InlineData("Moderni Era – navazující", "Moderni Era v3")]
    [InlineData("Moderni Era – navazující – navazující", "Moderni Era v4")] // the owner's task of 2026-11-21
    [InlineData("Moderni Era – navazující 2", "Moderni Era v3")]
    [InlineData("Era 20. stoleti", "Era 20. stoleti v2")]
    public void Follow_up_tasks_are_numbered_versions_not_ever_longer_names(string current, string expected) =>
        Assert.Equal(expected, FollowUpFlow.NextTaskName(current, []));

    [Fact]
    public void A_version_another_task_already_has_is_skipped() =>
        Assert.Equal("Moderni Era v4", FollowUpFlow.NextTaskName("Moderni Era v2", ["Moderni Era v3", "jiná úloha"]));

    [Fact]
    public void The_previous_handoffs_are_copied_where_no_run_empties_them_and_odd_names_are_skipped()
    {
        using var repo = new TempDir();
        var folder = FollowUpFlow.WritePrevious(repo.Path, "20261120-212624-ac7929",
            [new("s7.md", "schváleno"), new("flow.md", "# Flow"), new("../evil.md", "x"), new("notes.txt", "x")]);

        Assert.Equal(".agent-factory/previous/20261120-212624-ac7929", folder);
        var full = Path.Combine(repo.Path, ".agent-factory", "previous", "20261120-212624-ac7929");
        Assert.Equal(["flow.md", "s7.md"], Directory.GetFiles(full).Select(Path.GetFileName).Order());
        Assert.Throws<ArgumentException>(() => FollowUpFlow.WritePrevious(repo.Path, "../x", []));
    }
}
