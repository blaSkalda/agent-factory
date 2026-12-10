using AgentFactory.Core.Claude;
using AgentFactory.Core.Codex;
using AgentFactory.Core.Flow;

namespace AgentFactory.Core.Tests;

/// <summary>Waiting for a plan window to reset before a tool runs it dry (2026-11-22).</summary>
public class LimitPauseTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Claude_reports_both_windows_with_their_resets()
    {
        // Measured 2026-11-22, Claude Code with Haiku: the event as the CLI printed it.
        const string line = """{"type":"rate_limit_event","rate_limit_info":{"status":"allowed_warning","resetsAt":1795932000,"rateLimitType":"seven_day","utilization":0.26,"unifiedWindows":{"five_hour":{"utilization":0.89,"resetsAt":1795383600,"status":"allowed"},"seven_day":{"utilization":0.26,"resetsAt":1795932000,"status":"allowed"}}}}""";
        var limits = Assert.IsType<ClaudeRateLimit>(Assert.Single(ClaudeStreamParser.ParseLine(line))).Limits;
        Assert.Equal(0.89, limits.FiveHour);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1795383600), limits.FiveHourResetsAt);
        Assert.Equal(0.26, limits.SevenDay);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1795932000), limits.SevenDayResetsAt);
    }

    [Fact]
    public void Codex_windows_are_read_from_its_session_file()
    {
        // The shape of the session file's token_count line (measured 2026-11-22, codex-cli 0.171).
        string[] lines =
        [
            """{"type":"session_meta","payload":{}}""",
            """{"type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"used_percent":10.0,"window_minutes":300,"resets_at":1795386000},"secondary":{"used_percent":50.0,"window_minutes":10080,"resets_at":1795778485}}}}""",
            """{"type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"used_percent":16.0,"window_minutes":300,"resets_at":1795386358},"secondary":{"used_percent":58.0,"window_minutes":10080,"resets_at":1795778485}}}}""",
            "not json \"rate_limits\"",
        ];
        var limits = CodexRateLimits.Parse(lines)!;
        Assert.Equal(0.16, limits.FiveHour!.Value, 3);
        Assert.Equal(0.58, limits.SevenDay!.Value, 3);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1795386358), limits.FiveHourResetsAt);
        Assert.Null(CodexRateLimits.Parse(["""{"type":"x"}"""]));

        using var home = new TempDir();
        var day = new DateTime(2026, 11, 22, 12, 0, 0, DateTimeKind.Local);
        var folder = Directory.CreateDirectory(Path.Combine(home.Path, "sessions", "2026", "11", "22")).FullName;
        File.WriteAllLines(Path.Combine(folder, "rollout-2026-11-22T19-55-48-0193abcd-1234-5678-9abc-def012345678.jsonl"), lines);
        Assert.Equal(0.58, CodexRateLimits.FromSession(home.Path, "0193abcd-1234-5678-9abc-def012345678", day)!.SevenDay!.Value, 3);
        Assert.Null(CodexRateLimits.FromSession(home.Path, "../../etc", day));
        Assert.Null(CodexRateLimits.FromSession(home.Path, "0193abcd-0000-0000-0000-000000000000", day));
    }

    [Fact]
    public void Antigravity_usage_is_read_per_model_group()
    {
        // `agy -p /usage` as it printed on 2026-11-22.
        const string stdout = "Gemini Models\tWeekly Limit Remaining\t99%\t2026-11-29T18:07:53Z\n"
                              + "Gemini Models\tFive Hour Limit Remaining\t3%\t2026-11-22T23:07:53Z\n"
                              + "Claude and GPT models\tWeekly Limit Remaining\t100%\t2026-11-29T20:56:55Z\n"
                              + "Claude and GPT models\tFive Hour Limit Remaining\t100%\t2026-11-23T01:56:55Z\n"
                              + "Gemini 4 Argon\tGemini 4 Argon Weekly Limit\t100%\t2026-11-29T20:56:55Z\n"
                              + "some other line\n";
        var limits = Antigravity.AgyUsage.ToLimits(Antigravity.AgyUsage.Parse(stdout));
        Assert.Equal(3, limits.Count);
        var gemini = limits[Antigravity.AgyUsage.GeminiKey];
        Assert.Equal(0.97, gemini.FiveHour!.Value, 3);
        Assert.Equal(0.01, gemini.SevenDay!.Value, 3);
        Assert.Equal(new DateTimeOffset(2026, 11, 22, 23, 7, 53, TimeSpan.Zero), gemini.FiveHourResetsAt);
        Assert.Null(limits[Antigravity.AgyUsage.ArgonKey].FiveHour); // Argon has a weekly window only
        Assert.Equal(0, limits[Antigravity.AgyUsage.ClaudeGptKey].SevenDay);

        Assert.Equal(Antigravity.AgyUsage.GeminiKey, LimitPause.KeyFor("antigravity", null));
        Assert.Equal(Antigravity.AgyUsage.GeminiKey, LimitPause.KeyFor("antigravity", "gemini-4-neon-high"));
        Assert.Equal(Antigravity.AgyUsage.ArgonKey, LimitPause.KeyFor("antigravity", "gemini-4-argon-medium"));
        Assert.Equal(Antigravity.AgyUsage.ClaudeGptKey, LimitPause.KeyFor("antigravity", "claude-opus-5-5"));
        Assert.Equal("claude-code", LimitPause.KeyFor("claude-code", "claude-opus-5-5"));
    }

    [Fact]
    public async Task An_antigravity_node_asks_for_usage_and_waits_on_its_own_model_group()
    {
        using var dir = new TempDir();
        var agy = new FakeCodeAgent();
        var tools = new FakeTools();
        tools.Implementers["antigravity"] = agy;
        var git = new FakeGit();
        git.Diffs.Enqueue("d");
        var clock = Now;
        var monitor = new PlanLimitMonitor();
        var asked = 0;
        var pause = new LimitPause(monitor, () => 0.9)
        {
            Now = () => clock,
            Delay = (span, _) => { clock += span; return Task.CompletedTask; },
            Refresh = (plugin, _) =>
            {
                asked++;
                // Gemini is nearly spent; Claude and GPT are not, so a node on a Claude model would not wait.
                monitor.Report(Antigravity.AgyUsage.GeminiKey, new PlanLimits(0.97, 0.01, Now.AddMinutes(2), Now.AddDays(7)));
                monitor.Report(Antigravity.AgyUsage.ClaudeGptKey, new PlanLimits(0, 0, Now.AddHours(5), Now.AddDays(7)));
                return Task.CompletedTask;
            },
        };
        var states = new List<StepState>();
        var plan = new FlowPlan("", [new FlowStep { Id = "impl", Kind = StepKind.Implement, PluginId = "antigravity", Title = "Kód" }]);

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = plan, LimitPause = pause }, _ => { }, (_, s) => states.Add(s), default);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Contains(StepState.WaitingForLimit, states);
        Assert.True(asked >= 3); // before the first check and on every look while waiting
        Assert.True(clock >= Now.AddMinutes(2));
    }

    [Fact]
    public void A_window_over_the_threshold_blocks_until_it_resets_and_the_later_reset_wins()
    {
        var monitor = new PlanLimitMonitor();
        monitor.Report("claude-code", new PlanLimits(0.92, 0.95, Now.AddHours(1), Now.AddDays(2)));
        var wait = monitor.Blocking("claude-code", 0.9, Now)!;
        Assert.Equal("týdenní", wait.Window); // both are over: waiting for the 5-hour reset alone would not do
        Assert.Null(monitor.Blocking("claude-code", 0.96, Now));
        Assert.Null(monitor.Blocking("antigravity", 0.5, Now)); // a tool that reports nothing is never held
        Assert.Null(monitor.Blocking("claude-code", 0.9, Now.AddDays(3))); // both windows have turned over

        monitor.Report("claude-code", new PlanLimits(0.1, null, Now.AddHours(5))); // a report with one window keeps the other
        Assert.Equal(0.95, monitor.Latest("claude-code")!.SevenDay);
        Assert.Equal(Now.AddDays(2), monitor.Latest("claude-code")!.SevenDayResetsAt);
    }

    [Fact]
    public async Task A_node_waits_for_the_reset_and_then_goes_on_by_itself()
    {
        using var dir = new TempDir();
        var claude = new FakeCodeAgent();
        var tools = new FakeTools();
        tools.Implementers["claude"] = claude;
        var git = new FakeGit();
        git.Diffs.Enqueue("d");
        var clock = Now;
        var monitor = new PlanLimitMonitor();
        monitor.Report("claude", new PlanLimits(0.93, 0.2, Now.AddMinutes(3), Now.AddDays(4)));
        var delays = new List<TimeSpan>();
        var pause = new LimitPause(monitor, () => 0.9)
        {
            Now = () => clock,
            Delay = (span, _) => { delays.Add(span); clock += span; return Task.CompletedTask; },
        };
        var states = new List<StepState>();
        var log = new List<string>();
        var plan = new FlowPlan("", [new FlowStep { Id = "impl", Kind = StepKind.Implement, PluginId = "claude", Title = "Kód" }]);

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = plan, LimitPause = pause },
            e => { lock (log) log.Add(e.Text); }, (_, s) => states.Add(s), default);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30)], delays);
        Assert.Equal([StepState.Running, StepState.WaitingForLimit, StepState.Running, StepState.Done], states);
        Assert.Contains(log, l => l.Contains("5h limit 93 %") && l.Contains("čeká na reset"));
        Assert.Single(claude.Requests); // it ran once, after the wait
    }

    [Fact]
    public async Task Switching_the_pause_off_releases_a_waiting_node_and_reports_reach_the_monitor()
    {
        using var dir = new TempDir();
        var claude = new FakeCodeAgent
        {
            SpendPerTurn = new TokenUsage { LimitsLast = new PlanLimits(0.5, 0.3, Now.AddHours(2), Now.AddDays(1)) },
        };
        var tools = new FakeTools();
        tools.Implementers["claude"] = claude;
        var git = new FakeGit();
        git.Diffs.Enqueue("d");
        var monitor = new PlanLimitMonitor();
        monitor.Report("claude", new PlanLimits(0.99, null, Now.AddHours(4)));
        double? threshold = 0.9;
        var pause = new LimitPause(monitor, () => threshold)
        {
            Now = () => Now,
            Delay = (_, _) => { threshold = null; return Task.CompletedTask; }, // the user switches it off while it waits
        };
        var plan = new FlowPlan("", [new FlowStep { Id = "impl", Kind = StepKind.Implement, PluginId = "claude", Title = "Kód" }]);

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = plan, LimitPause = pause }, _ => { }, null, default);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(0.5, monitor.Latest("claude")!.FiveHour); // the tool's own report replaced the old one
    }
}
