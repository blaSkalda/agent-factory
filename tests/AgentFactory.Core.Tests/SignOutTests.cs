using System.Net;
using AgentFactory.Core.Codex;
using AgentFactory.Core.Grok;

using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Updates;

namespace AgentFactory.Core.Tests;

/// <summary>Owner, 2026-11-23: "všechny pluginy by měly umět odhlášení a disable".</summary>
public class SignOutTests
{
    private static PluginContext Context(Dictionary<string, string>? executables = null) =>
        new(new FakeProcessRunner(), new HttpClient(new StubHttp(HttpStatusCode.OK, "{}")), _ => null,
            (name, _) => executables is not null && executables.TryGetValue(name, out var p) ? p : null);

    private static readonly PluginStatus Ready = new(ConnectionState.Ready, "");

    [Fact]
    public void Every_signed_in_tool_offers_a_sign_out_that_asks_first()
    {
        var exes = new Dictionary<string, string>
        {
            ["claude"] = @"C:\tools\claude.exe", ["codex"] = @"C:\tools\codex.exe", ["grok"] = @"C:\tools\grok.exe",
        };
        foreach (var plugin in PluginCatalog.Create(Context(exes)))
        {
            if (plugin is AntigravityPlugin && !OperatingSystem.IsWindows()) continue; // no logout command, no keyring entry known there
            var actions = plugin.ConnectActions(Ready);
            var signOut = actions.Where(a => a.Label is "Odhlásit" or "Odebrat klíč" or "Odebrat klíč xAI").ToList();
            Assert.True(signOut.Count > 0, $"{plugin.Info.Id} has no sign-out");
            Assert.All(signOut, a => Assert.False(string.IsNullOrWhiteSpace(a.Confirm)));
        }
    }

    [Fact]
    public void Sign_out_runs_each_tools_own_command()
    {
        var exes = new Dictionary<string, string>
        {
            ["claude"] = @"C:\tools\claude.exe", ["codex"] = @"C:\tools\codex.exe", ["grok"] = @"C:\tools\grok.exe",
        };
        string SignOut(IPlugin plugin) => plugin.ConnectActions(Ready).Single(a => a.Label == "Odhlásit").Value;

        Assert.Equal(SystemShell.Invoke(exes["claude"], "auth logout"), SignOut(new ClaudeCodePlugin(Context(exes))));
        Assert.Equal(SystemShell.Invoke(exes["codex"], "logout"), SignOut(new CodexPlugin(Context(exes))));
        Assert.Equal(SystemShell.Invoke(exes["grok"], "logout"), SignOut(new GrokPlugin(Context(exes))));

        var forget = new GrokPlugin(Context(exes)).ConnectActions(Ready).Single(a => a.Kind == ConnectActionKind.ForgetSecret);
        Assert.Equal(GrokPlugin.ApiKeyName, forget.Value);
    }

    [Fact]
    public void A_key_plugin_offers_to_forget_its_key_only_while_one_is_there()
    {
        var plugin = new GeminiImagesPlugin(Context());
        var forget = Assert.Single(plugin.ConnectActions(Ready), a => a.Kind == ConnectActionKind.ForgetSecret);
        Assert.Equal("GEMINI_API_KEY", forget.Value);
        Assert.DoesNotContain(plugin.ConnectActions(new PluginStatus(ConnectionState.NotConnected, "")),
            a => a.Kind == ConnectActionKind.ForgetSecret);
    }

    [Fact]
    public async Task The_update_batch_leaves_a_switched_off_plugin_alone()
    {
        var on = new UpdatablePlugin("claude-code", () => new ToolUpdateResult(true, "1", "2", "1 → 2"));
        var off = new UpdatablePlugin("grok", () => new ToolUpdateResult(true, "1", "2", "1 → 2"));
        using var updater = new ToolUpdater([on, off]) { IsEnabled = p => p.Info.Id != "grok" };
        var all = await updater.UpdateAllAsync(null, default);
        Assert.NotNull(all);
        Assert.Equal(1, on.Updates);
        Assert.Equal(0, off.Updates);
    }
}
