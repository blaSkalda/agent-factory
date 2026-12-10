using System.Text.Json.Nodes;
using AgentFactory.Core.Browser;
using AgentFactory.Core.Flow;

namespace AgentFactory.Core.Tests;

/// <summary>The factory's own browser for nodes that need one (2026-11-21: a playtest played music nobody could stop).</summary>
public class BrowserTests
{
    private sealed class FakeBrowsers(string? url) : INodeBrowsers
    {
        public List<string> Started { get; } = [];
        public Task<string?> StartAsync(string stepId, CancellationToken ct) { Started.Add(stepId); return Task.FromResult(url); }
        public void StopAll() { /* nothing to stop */ }
    }

    [Fact]
    public void The_planner_marks_browser_nodes_and_old_plans_are_read_from_their_text()
    {
        var plan = FlowPlanParser.Parse("""
            {"summary":"s","steps":[
              {"id":"s1","kind":"implement","depends_on":[],"plugin":"claude-code","model":"","title":"Audit","plan":"zahraj level","loop_to":"","max_rounds":1,"images":[],"browser":true,"reason":""},
              {"id":"s2","kind":"implement","depends_on":[],"plugin":"claude-code","model":"","title":"Kód","plan":"uprav prohlížeč","loop_to":"","max_rounds":1,"images":[],"browser":false,"reason":""}]}
            """)!;
        Assert.True(plan.Steps[0].UsesBrowser);
        Assert.False(plan.Steps[1].UsesBrowser); // the planner said no, whatever the text says

        var saved = new FlowStep { Id = "s5", Kind = StepKind.Implement, Title = "Živý audit L2–L6 v prohlížeči v rozměru telefonu" };
        Assert.True(saved.UsesBrowser); // a plan from before the flag
        Assert.False(new FlowStep { Id = "a", Kind = StepKind.Analysis, Title = "audit v prohlížeči" }.UsesBrowser); // read-only roles cannot drive one
        Assert.Contains("\"browser\"", FlowPlanParser.Schema);
    }

    [Fact]
    public async Task A_browser_node_gets_the_address_and_the_rule_not_to_start_its_own_and_the_app_hears_of_it()
    {
        using var dir = new TempDir();
        var claude = new FakeCodeAgent();
        var tools = new FakeTools();
        tools.Implementers["claude"] = claude;
        var git = new FakeGit();
        git.Diffs.Enqueue("d");
        var browsers = new FakeBrowsers("http://127.0.0.1:9333");
        var announced = new List<(string, string)>();
        var plan = new FlowPlan("", [
            new FlowStep { Id = "audit", Kind = StepKind.Implement, PluginId = "claude", Title = "Audit", Browser = true },
            new FlowStep { Id = "code", Kind = StepKind.Implement, PluginId = "claude", Title = "Kód", Browser = false }]);

        await new FlowRunner(new FlowDependencies(tools, _ => git, null, browsers)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = plan, BrowserStarted = (id, url) => announced.Add((id, url)) }, _ => { }, null, default);

        Assert.Equal(["audit"], browsers.Started);
        Assert.Equal([("audit", "http://127.0.0.1:9333")], announced);
        var auditPrompt = claude.Requests.Single(r => r.Prompt.Contains("## Browser")).Prompt;
        Assert.Contains("http://127.0.0.1:9333", auditPrompt);
        Assert.Contains("Do NOT start another Chrome", auditPrompt);
        Assert.Single(claude.Requests, r => r.Prompt.Contains("## Browser"));
    }

    [Fact]
    public void The_factory_browser_is_headless_private_and_listens_on_localhost_only()
    {
        var args = ChromeBrowsers.Arguments(@"C:\tmp\p");
        Assert.DoesNotContain("--mute-audio", args); // the sound switch mutes its tabs instead (BrowserSound)
        Assert.Contains("--enable-unsafe-extension-debugging", args);
        Assert.Contains("--autoplay-policy=no-user-gesture-required", args);
        var fallback = ChromeBrowsers.Arguments(@"C:\tmp\p", soundSwitch: false);
        Assert.Contains("--mute-audio", fallback); // no switch, no sound at all
        Assert.DoesNotContain("--enable-unsafe-extension-debugging", fallback);
        Assert.Contains("--headless=new", args);
        Assert.Contains("--remote-debugging-address=127.0.0.1", args);
        Assert.Contains(@"--user-data-dir=C:\tmp\p", args);
        Assert.Equal(53211, ChromeBrowsers.PortFrom("53211\n/devtools/browser/abc"));
        Assert.Null(ChromeBrowsers.PortFrom("not a port"));
        Assert.Null(ChromeBrowsers.PortFrom(null));
        Assert.True(CdpWatcher.IsLocalDevTools("http://127.0.0.1:53211"));
        Assert.False(CdpWatcher.IsLocalDevTools("http://example.com:53211")); // the app never watches a browser elsewhere
    }

    [Fact]
    public void The_sound_extension_is_written_from_the_assembly()
    {
        var folder = BrowserSound.ExtensionFolder();
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json")))!;
        Assert.Equal(3, manifest["manifest_version"]!.GetValue<int>());
        Assert.Contains("agentFactorySetMuted", File.ReadAllText(Path.Combine(folder, "sw.js")));
    }

    /// <summary>Real Chrome or Edge (returns early when neither is installed): tabs start muted and the switch works both ways.</summary>
    [Fact]
    public async Task A_real_factory_browser_starts_muted_and_the_sound_can_be_switched()
    {
        if (ChromeBrowsers.FindBrowser() is null) return;
        using var browsers = new ChromeBrowsers();
        INodeBrowsers nodeBrowsers = browsers;
        var url = await browsers.StartAsync("sound-test", CancellationToken.None);
        Assert.NotNull(url);
        Assert.True(nodeBrowsers.HasSoundSwitch("sound-test"));
        Assert.False(await nodeBrowsers.SetMutedAsync("sound-test", false, CancellationToken.None));
        Assert.True(await nodeBrowsers.SetMutedAsync("sound-test", true, CancellationToken.None));
        Assert.Null(await nodeBrowsers.SetMutedAsync("another-node", false, CancellationToken.None));
        browsers.StopAll();
        Assert.False(nodeBrowsers.HasSoundSwitch("sound-test"));
    }

    [Fact]
    public void Console_lines_read_like_the_browser_console()
    {
        var call = (JsonObject)JsonNode.Parse("""{"type":"warning","args":[{"type":"string","value":"tick"},{"type":"number","value":3},{"type":"object","description":"Object"}]}""")!;
        Assert.Equal("[warning] tick 3 Object", CdpWatcher.ConsoleLine(call));
    }
}
