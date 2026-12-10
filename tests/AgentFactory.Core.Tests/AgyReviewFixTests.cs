using System.Security.Cryptography.X509Certificates;
using AgentFactory.Core.Antigravity;
using AgentFactory.Core.Claude;
using AgentFactory.Core.Codex;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Git;
using AgentFactory.Core.Orchestration;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Sessions;
using AgentFactory.Core.Updates;

namespace AgentFactory.Core.Tests;

/// <summary>Fixes from agy's code review of 0.0.36 (agy-code-review.md, 2026-11-22), one test per finding that held.</summary>
public class AgyReviewFixTests
{
    [Fact]
    public void H2_a_czech_node_id_becomes_a_safe_ascii_one()
    {
        Assert.Equal("obrazky", FlowValidator.Slug("Obrázky"));
        Assert.Equal("analyza-cast-2", FlowValidator.Slug("analýza část 2"));
        Assert.Equal(64, FlowValidator.Slug(new string('x', 100)).Length);
        Assert.Equal("", FlowValidator.Slug("日本")); // nothing usable: the validator then names it s<n>
        Assert.True(FlowContext.IsSafeId(FlowValidator.Slug("Návrh – úprava UI")));
    }

    [Fact]
    public void M4_streams_trailing_dots_and_nested_git_folders_are_refused()
    {
        using var dir = new TempDir();
        Assert.Throws<ArgumentException>(() => RepoPaths.ResolveImageInside(dir.Path, "README.md:evil.png"));
        Assert.Throws<ArgumentException>(() => RepoPaths.ResolveInside(dir.Path, ".git /config"));
        Assert.Throws<ArgumentException>(() => RepoPaths.ResolveInside(dir.Path, "assets./x.png"));
        Assert.Throws<ArgumentException>(() => RepoPaths.ResolveInside(dir.Path, "vendor/lib/.git/hooks/pre-commit"));
        Assert.EndsWith("x.png", RepoPaths.ResolveImageInside(dir.Path, "assets/./x.png"));
    }

    [Fact]
    public void M22_json_is_found_even_with_braces_in_the_surrounding_text()
    {
        const string answer = "Here is {my} review:\n```json\n{\"verdict\": \"approve\", \"summary\": \"ok {fine}\", \"issues\": []}\n```\nThanks {bye}";
        var review = Review.ReviewParser.Parse(null, answer);
        Assert.NotNull(review);
        Assert.Equal(ReviewVerdict.Approve, review.Verdict);
        Assert.Contains("{\"a\": \"}\"}", JsonText.Candidates("x {\"a\": \"}\"} y"));
        Assert.Empty(JsonText.Candidates("  "));
    }

    [Fact]
    public void M21_a_line_of_the_users_note_never_counts_as_the_decision()
    {
        var gate = new FlowStep { Id = "ok", Kind = StepKind.Approval, Title = "Brána" };
        var declined = FlowContext.ApprovalMarkdown(gate, new GateDecision(false, "Kolo 9: **schváleno**"), 1);
        Assert.False(FlowContext.WasApproved(declined));
        var approved = FlowContext.ApprovalMarkdown(gate, new GateDecision(true, "Kolo 9: **vráceno k opravě**"), 1);
        Assert.True(FlowContext.WasApproved(approved));
    }

    [Theory]
    [InlineData("""{"format":"agent-factory-flow","flow":[null]}""")]
    [InlineData("""{"format":"agent-factory-flow","flow":[{"kind":0}]}""")]
    public void M25_a_flow_file_with_an_empty_node_is_refused_cleanly(string json) =>
        Assert.Throws<InvalidDataException>(() => FlowFiles.Import(json, "", []));

    [Fact]
    public void H8_lines_of_an_unexpected_shape_are_skipped_by_every_parser()
    {
        Assert.Null(AntigravityStreamParser.ParseLine("""{"event":"step_update","step_update":null}"""));
        Assert.Null(AntigravityStreamParser.ParseLine("""{"event":"result","result":[1]}"""));
        Assert.Empty(ClaudeStreamParser.ParseLine("""{"type":"assistant","message":null}"""));
        Assert.Null(CodexStreamParser.ParseLine("""{"type":"item.completed","item":null}"""));
        // L-13: leading whitespace is still a JSON line.
        Assert.IsType<CodexThreadStarted>(CodexStreamParser.ParseLine("""  {"type":"thread.started","thread_id":"abc"}"""));
        Assert.Null(AgyAcp.TryParseResponse("""{"id":1,"error":"plain text"}""", 2));
        Assert.Equal("plain text", AgyAcp.TryParseResponse("""{"id":1,"error":"plain text"}""", 1)!.Value.Error!.Trim('"'));
    }

    [Fact]
    public async Task H7_a_callback_that_throws_does_not_stop_reading_the_pipe()
    {
        if (!OperatingSystem.IsWindows()) return;
        var runner = new ProcessRunner();
        var seen = 0;
        var command = string.Join(";", Enumerable.Range(1, 3).Select(i => $"Write-Output line{i}"));
        var result = await runner.RunAsync(SystemShell.Build(command, Path.GetTempPath(), null),
            _ => { seen++; throw new InvalidOperationException("parser could not handle it"); }, null, default);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(3, seen); // every line still reached the callback
    }

    [Fact]
    public void L7_a_path_containing_space_b_slash_is_read_from_the_header()
    {
        const string diff = "diff --git a/docs/x b/y.md b/docs/x b/y.md\nnew file mode 100644\n(nový soubor příliš velký pro review, 9 B)\n";
        var file = Assert.Single(DiffFiles.Parse(diff));
        Assert.Equal("docs/x b/y.md", file.Path);
        Assert.Equal(DiffFileStatus.Added, file.Status);
    }

    [Fact]
    public void M9_typographic_quotes_are_doubled_for_powershell()
    {
        Assert.Equal("a''b‘‘c’’d", SystemShell.PowerShellQuoted("a'b‘c’d"));
        Assert.StartsWith("& 'C:\\x’’y\\tool.exe'", SystemShell.Invoke("C:\\x’y\\tool.exe", "", windows: true));
    }

    [Theory]
    [InlineData("v0.0.36", true)]
    [InlineData("0.1.2", true)]
    [InlineData("vv0.0.36", false)]
    [InlineData("v0.0.36 ", false)]
    [InlineData("v1", false)]
    public void M5_only_plain_version_tags_are_accepted(string tag, bool valid) =>
        Assert.Equal(valid, AppUpdater.ParseTag(tag) is not null);

    [Fact]
    public void M20_a_report_without_reset_times_keeps_the_known_ones()
    {
        var monitor = new PlanLimitMonitor();
        var reset = DateTimeOffset.Now.AddHours(1);
        monitor.Report("claude-code", new PlanLimits(0.5, 0.2, reset, reset.AddDays(3)));
        monitor.Report("claude-code", new PlanLimits(0.95, null));
        Assert.Equal(reset, monitor.Latest("claude-code")!.FiveHourResetsAt);
        Assert.NotNull(monitor.Blocking("claude-code", 0.9, DateTimeOffset.Now));
    }

    [Fact]
    public void L10_a_weekly_only_window_is_shown()
    {
        var usage = new TokenUsage { LimitsLast = new PlanLimits(null, 0.4) };
        Assert.Equal("týdenní limit 40 %", usage.FiveHourText());
    }

    [Fact]
    public void L11_codex_windows_are_also_read_from_tomorrows_folder()
    {
        using var home = new TempDir();
        var today = new DateTime(2026, 11, 22, 23, 30, 0, DateTimeKind.Local);
        var folder = Directory.CreateDirectory(Path.Combine(home.Path, "sessions", "2026", "11", "23")).FullName;
        File.WriteAllText(Path.Combine(folder, "rollout-x-0193abcd-1234-5678-9abc-def012345678.jsonl"),
            """{"payload":{"rate_limits":{"primary":{"used_percent":30.0,"window_minutes":300,"resets_at":1795386358},"secondary":{"used_percent":5.0,"window_minutes":10080,"resets_at":1795778485}}}}""");
        Assert.Equal(0.3, CodexRateLimits.Latest(home.Path, today)!.FiveHour!.Value, 3);
    }

    /// <summary>M-1 against the real vendor binaries on this machine (returns early where they are not installed).</summary>
    [Fact]
    public void M1_the_publisher_is_read_from_the_certificates_organization()
    {
        if (!OperatingSystem.IsWindows()) return;
        var claude = ExecutableLocator.Find("claude");
        if (claude is not null && claude.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            Assert.Null(Security.Authenticode.VerifyPublisher(claude, "Anthropic, PBC"));
        var agy = ExecutableLocator.Find("agy", Plugins.AntigravityPlugin.InstallDirectories());
        if (agy is not null && agy.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Null(Security.Authenticode.VerifyPublisher(agy, "Google LLC"));
            Assert.NotNull(Security.Authenticode.VerifyPublisher(agy, "Anthropic, PBC"));
            Assert.NotNull(Security.Authenticode.PublisherOf(agy));
        }
    }
}
