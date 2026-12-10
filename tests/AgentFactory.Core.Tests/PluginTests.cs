using System.Net;
using AgentFactory.Core.Antigravity;
using AgentFactory.Core.Claude;
using AgentFactory.Core.Codex;
using AgentFactory.Core.Images;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Tests;

public class PluginTests
{
    private static PluginContext Context(
        IProcessRunner? runner = null,
        HttpMessageHandler? http = null,
        Dictionary<string, string>? secrets = null,
        Dictionary<string, string>? executables = null) =>
        new(
            runner ?? new FakeProcessRunner(),
            new HttpClient(http ?? new StubHttp(HttpStatusCode.OK, "{}")),
            name => secrets is not null && secrets.TryGetValue(name, out var v) ? v : null,
            (name, _) => executables is not null && executables.TryGetValue(name, out var p) ? p : null);

    [Fact]
    public void Catalog_lists_every_capability_and_unique_ids()
    {
        var plugins = PluginCatalog.Create(Context());
        Assert.Equal(plugins.Count, plugins.Select(p => p.Info.Id).Distinct().Count());
        foreach (var capability in Enum.GetValues<Capability>())
            Assert.Contains(plugins, p => p.Info.Can(capability));
        Assert.All(plugins.Where(p => p.Info.Can(Capability.Implement)), p => Assert.NotEmpty(p.Info.ImplementModes));
    }

    [Fact]
    public async Task Missing_executables_report_not_installed_with_an_install_action()
    {
        foreach (var plugin in PluginCatalog.Create(Context()).Where(p => p.Info.Can(Capability.Implement)))
        {
            var status = await plugin.ProbeAsync(default);
            Assert.Equal(ConnectionState.NotInstalled, status.State);
            // Claude and agy install natively (a plugin task) on Windows; Codex through npm.
            Assert.Contains(plugin.ConnectActions(status), a =>
                a.Kind is ConnectActionKind.RunCommand or ConnectActionKind.PluginTask && a.Label == "Nainstalovat"
                || !OperatingSystem.IsWindows() && a.Kind == ConnectActionKind.OpenUrl);
            Assert.Throws<InvalidOperationException>(() => plugin.CreateImplementer());
        }
    }

    [Fact]
    public async Task Claude_signed_out_offers_login_and_signed_in_creates_both_roles()
    {
        var exes = new Dictionary<string, string> { ["claude"] = @"C:\tools\claude.exe" };
        var signedOut = new ClaudeCodePlugin(Context(new FakeProcessRunner("""{"loggedIn": false}"""), executables: exes));
        var status = await signedOut.ProbeAsync(default);
        Assert.Equal(ConnectionState.NotConnected, status.State);
        var login = Assert.Single(signedOut.ConnectActions(status));
        Assert.Equal(ConnectActionKind.RunCommand, login.Kind);
        Assert.Equal(SystemShell.Invoke(exes["claude"], "auth login --claudeai"), login.Value);

        var signedIn = new ClaudeCodePlugin(Context(new FakeProcessRunner("""{"loggedIn": true}"""), executables: exes));
        var ready = await signedIn.ProbeAsync(default);
        Assert.True(ready.IsReady);
        // New models need a new CLI (2.1.239 refused claude-opus-5-5 on 2026-11-19); the app updates it (ToolUpdater).
        var tooOld = new Claude.ClaudeCli.Outcome(
            new Claude.ClaudeResult(true, "API Error: 400 Claude Code 2.1.239 does not support this model; version 2.1.280 or newer is required. Run 'claude update', or update the Claude desktop app, then try again.", null, null, null, "error"),
            null, new ProcessResult(1, "", ""));
        Assert.EndsWith("ručně: Pluginy → Aktualizovat nástroje.)", Claude.ClaudeCli.FailureReason(tooOld));
        Assert.True(Updates.CliUpdate.IsOutdatedMessage(Claude.ClaudeCli.FailureReason(tooOld)));
        Assert.IsType<ClaudeCodeAgent>(signedIn.CreateImplementer());
        Assert.IsType<ClaudeCodeReviewer>(signedIn.CreateReviewer());
        Assert.Throws<NotSupportedException>(() => ((IPlugin)signedIn).CreateImageGenerator(null));
    }

    [Theory]
    [InlineData(0, "uzlů")]
    [InlineData(1, "uzel")]
    [InlineData(2, "uzly")]
    [InlineData(4, "uzly")]
    [InlineData(5, "uzlů")]
    [InlineData(22, "uzlů")] // only 2–4 take the "few" form; "22 uzlů" is the accepted form for compound numbers
    public void Czech_plural_picks_the_form_for_the_count(int count, string expected) =>
        Assert.Equal(expected, Czech.Plural(count, "uzel", "uzly", "uzlů"));

    [Fact]
    public async Task Antigravity_readiness_comes_from_the_model_list()
    {
        var exes = new Dictionary<string, string> { ["agy"] = @"C:\agy\agy.exe" };
        var ready = new AntigravityPlugin(Context(new FakeProcessRunner("Fetching available models...", "gemini-4-neon-high\tGemini 4 Neon"), executables: exes));
        var status = await ready.ProbeAsync(default);
        Assert.True(status.IsReady);
        Assert.Contains("1 model", status.Detail);
        Assert.DoesNotContain("modelů", status.Detail);
        Assert.IsType<AntigravityCodeAgent>(ready.CreateImplementer());
        Assert.IsType<AntigravityReviewer>(ready.CreateReviewer());

        var notSignedIn = new AntigravityPlugin(Context(new FakeProcessRunner { ExitCode = 1, StdErr = "authentication required" }, executables: exes));
        var notReady = await notSignedIn.ProbeAsync(default);
        Assert.Equal(ConnectionState.NotConnected, notReady.State);
        // Sign-in goes through ACP inside the app, not through agy's full-screen TUI in a terminal.
        var signIn = Assert.Single(notSignedIn.ConnectActions(notReady));
        Assert.Equal((ConnectActionKind.PluginTask, AntigravityPlugin.SignInTask), (signIn.Kind, signIn.Value));
        // Signed in: only "Odhlásit" (Windows: deletes agy's entry in the Credential Manager), behind a question.
        Assert.All(ready.ConnectActions(status), a => Assert.Equal(("Odhlásit", "cmdkey /delete:gemini:antigravity"), (a.Label, a.Value)));
        await Assert.ThrowsAsync<NotSupportedException>(() => ready.RunTaskAsync("unknown", _ => { }, default));
    }

    [Fact]
    public async Task Every_plugin_lists_its_models_through_the_interface()
    {
        // Called through IPlugin on purpose: a method on a derived class does not implement an interface member
        // its base class declared, and the default (empty) list would win silently.
        var exes = new Dictionary<string, string> { ["claude"] = "c", ["agy"] = "a" };
        var runner = new FakeProcessRunner("Fetching available models...", "gemini-4-neon-high\tGemini 4 Neon (High)", "gemini-3.8-flash-high\tGemini 3.8 Flash (High)");
        var plugins = PluginCatalog.Create(Context(runner, executables: exes)).ToDictionary(p => p.Info.Id);

        async Task<IEnumerable<string>> Ids(string id, Capability role) =>
            (await plugins[id].ListModelsAsync(role, default)).Select(m => m.Id);

        var claude = await Ids(ClaudeCodePlugin.Id, Capability.Implement);
        Assert.Equal(ClaudeCodePlugin.Models.Select(m => m.Id), claude);
        Assert.Contains("claude-opus-5-5", claude);
        Assert.Contains("opus", claude);
        Assert.Equal(["gemini-4-neon-high", "gemini-3.8-flash-high"], await Ids(AntigravityPlugin.Id, Capability.Review));
        Assert.Empty(await Ids(CodexPlugin.Id, Capability.Implement));
        Assert.Equal([GeminiImageGenerator.DefaultModel, GeminiImageGenerator.DefaultFallbackModel], await Ids(GeminiImagesPlugin.Id, Capability.Images));
        Assert.Equal([OpenAiImageGenerator.DefaultModel], await Ids(OpenAiImagesPlugin.Id, Capability.Images));
    }

    [Fact]
    public void Every_code_plugin_can_plan_and_creates_its_planner()
    {
        var exes = new Dictionary<string, string> { ["claude"] = "c", ["agy"] = "a", ["codex"] = "x", ["grok"] = "g.exe" };
        var planners = PluginCatalog.Create(Context(executables: exes)).Where(p => p.Info.Can(Capability.Plan)).ToList();
        Assert.Equal([ClaudeCodePlugin.Id, AntigravityPlugin.Id, CodexPlugin.Id, Grok.GrokPlugin.Id], planners.Select(p => p.Info.Id));
        Assert.All(planners, p => Assert.NotNull(p.CreatePlanner()));
        Assert.Throws<NotSupportedException>(() => PluginCatalog.Create(Context()).Single(p => p.Info.Id == GeminiImagesPlugin.Id).CreatePlanner());
    }

    [Fact]
    public async Task Antigravity_without_install_lists_no_models()
    {
        IPlugin plugin = new AntigravityPlugin(Context());
        Assert.Empty(await plugin.ListModelsAsync(Capability.Implement, default));
    }

    [Fact]
    public void No_connect_action_opens_an_external_terminal_any_more()
    {
        var plugins = PluginCatalog.Create(Context(executables: new() { ["claude"] = "c", ["agy"] = "a", ["codex"] = "x" }));
        var states = new[] { ConnectionState.NotInstalled, ConnectionState.NotConnected, ConnectionState.Ready };
        foreach (var plugin in plugins)
            foreach (var state in states)
                Assert.All(plugin.ConnectActions(new PluginStatus(state, "")), a =>
                    Assert.Contains(a.Kind, new[] { ConnectActionKind.RunCommand, ConnectActionKind.PluginTask, ConnectActionKind.EnterSecret, ConnectActionKind.OpenUrl, ConnectActionKind.ForgetSecret }));
    }

    [Fact]
    public void Installs_run_as_app_code_not_as_piped_scripts()
    {
        // `irm … | iex` compiled into the unsigned exe got it quarantined by Bitdefender (2026-11-20).
        var plugins = PluginCatalog.Create(Context());
        foreach (var plugin in plugins)
        {
            var actions = plugin.ConnectActions(new PluginStatus(ConnectionState.NotInstalled, ""));
            Assert.All(actions, a => Assert.DoesNotContain("| iex", a.Value));
            Assert.All(actions, a => Assert.DoesNotContain("| bash", a.Value));
        }
        var claude = new ClaudeCodePlugin(Context()).ConnectActions(new PluginStatus(ConnectionState.NotInstalled, ""));
        var agy = new AntigravityPlugin(Context()).ConnectActions(new PluginStatus(ConnectionState.NotInstalled, ""));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal((ConnectActionKind.PluginTask, NativeInstall.TaskId), (claude[0].Kind, claude[0].Value));
            Assert.Equal((ConnectActionKind.PluginTask, NativeInstall.TaskId), (agy[0].Kind, agy[0].Value));
            Assert.Equal("npm.cmd i -g @openai/codex", CodexPlugin.InstallCommand);
        }
        else
        {
            Assert.Equal(ConnectActionKind.OpenUrl, Assert.Single(claude).Kind);
            Assert.Equal(ConnectActionKind.OpenUrl, Assert.Single(agy).Kind);
        }
    }

    [Fact]
    public void Antigravity_offers_measured_modes_with_default_first()
    {
        var info = new AntigravityPlugin(Context()).Info;
        Assert.Equal(["default", "skip-permissions", "accept-edits", "auto"], info.ImplementModes);
        Assert.Contains("accept-edits = jen úpravy", info.Description);
    }

    [Fact]
    public async Task Antigravity_looks_in_the_installer_directory_for_this_platform()
    {
        IEnumerable<string>? searched = null;
        var context = new PluginContext(
            new FakeProcessRunner(), new HttpClient(new StubHttp(HttpStatusCode.OK, "{}")), _ => null,
            (name, dirs) =>
            {
                if (name == "agy") searched = dirs?.ToList();
                return null;
            });

        await new AntigravityPlugin(context).ProbeAsync(default);

        var expected = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        Assert.Equal([expected], searched);
        Assert.Equal([expected], AntigravityPlugin.InstallDirectories());
    }

    [Fact]
    public async Task Codex_uses_login_status_and_creates_codex_agents()
    {
        var exes = new Dictionary<string, string> { ["codex"] = @"C:\npm\codex.cmd" };
        var plugin = new CodexPlugin(Context(new FakeProcessRunner("Logged in using ChatGPT"), executables: exes));
        Assert.True((await plugin.ProbeAsync(default)).IsReady);
        Assert.IsType<CodexCodeAgent>(plugin.CreateImplementer());
        Assert.IsType<CodexReviewer>(plugin.CreateReviewer());
    }

    [Fact]
    public async Task Image_plugins_need_a_key_and_validate_it()
    {
        var noKey = new GeminiImagesPlugin(Context());
        var missing = await noKey.ProbeAsync(default);
        Assert.Equal(ConnectionState.NotConnected, missing.State);
        Assert.Contains(noKey.ConnectActions(missing), a => a is { Kind: ConnectActionKind.EnterSecret, Value: "GEMINI_API_KEY" });
        Assert.Throws<ImageGenerationException>(() => noKey.CreateImageGenerator(null));

        var http = new StubHttp(HttpStatusCode.OK, "{}");
        var valid = new GeminiImagesPlugin(Context(http: http, secrets: new() { ["GOOGLE_API_KEY"] = "k1" }));
        Assert.True((await valid.ProbeAsync(default)).IsReady);
        Assert.Equal("k1", http.LastRequest!.Headers.GetValues("x-goog-api-key").Single());
        Assert.IsType<GeminiImageGenerator>(valid.CreateImageGenerator("gemini-x"));

        var rejected = new OpenAiImagesPlugin(Context(
            http: new StubHttp(HttpStatusCode.Unauthorized, """{"error":{"message":"Incorrect API key"}}"""),
            secrets: new() { ["OPENAI_API_KEY"] = "bad" }));
        var status = await rejected.ProbeAsync(default);
        Assert.Equal(ConnectionState.NotConnected, status.State);
        Assert.Contains("Incorrect API key", status.Detail);
    }

    [Fact]
    public async Task Network_failure_is_an_error_not_a_crash()
    {
        var plugin = new OpenAiImagesPlugin(Context(http: new StubHttp(new HttpRequestException("DNS")), secrets: new() { ["OPENAI_API_KEY"] = "k" }));
        var status = await plugin.ProbeAsync(default);
        Assert.Equal(ConnectionState.Error, status.State);
        Assert.Contains("DNS", status.Detail);
        Assert.IsType<OpenAiImageGenerator>(plugin.CreateImageGenerator(null));
    }

    [Fact]
    public async Task Model_selection_preserves_saved_model_across_overlapping_reloads_and_during_loading()
    {
        var selection = new ModelSelection();
        var first = new TaskCompletionSource<IReadOnlyList<ModelOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<IReadOnlyList<ModelOption>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var load1 = selection.LoadAsync(() => first.Task, "gemini-4", a => a());
        // While the initial load is still running, Value already reports the saved model (for SaveSettings / RunAsync / Reload).
        Assert.Equal("gemini-4", selection.Value);

        // An overlapping reload starts before load1 finishes, passing null (or Value); it must not drop the saved model.
        var load2 = selection.LoadAsync(() => second.Task, null, a => a());
        Assert.Equal("gemini-4", selection.Value);

        // The older load finishes first (or late) and must be ignored.
        first.SetResult([new ModelOption("other", "Other")]);
        await load1;
        Assert.Equal("gemini-4", selection.Value);

        // The newer load finishes and selects the preserved model.
        second.SetResult([new ModelOption("gemini-4", "Gemini 4"), new ModelOption("gemini-3", "Gemini 3")]);
        await load2;
        Assert.Equal("gemini-4", selection.Value);
        Assert.Equal("gemini-4", selection.Selected.Id);

        // Switching to a different plugin calls Reset(), which clears the previous model cleanly.
        selection.Reset();
        await selection.LoadAsync(() => Task.FromResult<IReadOnlyList<ModelOption>>([new("claude-opus-5-5", "Opus")]), null, a => a());
        Assert.Null(selection.Value);
        Assert.Equal("", selection.Selected.Id);
    }
}

internal sealed class StubHttp : HttpMessageHandler
{
    private readonly HttpStatusCode _status;
    private readonly string _body = "";
    private readonly Exception? _throw;

    public StubHttp(HttpStatusCode status, string body) { _status = status; _body = body; }
    public StubHttp(Exception toThrow) { _throw = toThrow; }

    public HttpRequestMessage? LastRequest { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastRequest = request;
        if (_throw is not null) throw _throw;
        return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body) });
    }
}

/// <summary>Returns a different canned result per call (stdout split into lines for the callback).</summary>
internal sealed class ScriptedRunner(params ProcessResult[] results) : IProcessRunner
{
    private readonly Queue<ProcessResult> _results = new(results);
    public List<ProcessSpec> Calls { get; } = [];

    public Task<ProcessResult> RunAsync(ProcessSpec spec, Action<string>? onStdOutLine, Action<string>? onStdErrLine, CancellationToken ct)
    {
        Calls.Add(spec);
        var result = _results.Dequeue();
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            onStdOutLine?.Invoke(line.Trim());
        return Task.FromResult(result);
    }
}
