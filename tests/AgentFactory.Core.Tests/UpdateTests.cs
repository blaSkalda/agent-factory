using System.Net;
using System.Text;
using AgentFactory.Core;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Updates;

namespace AgentFactory.Core.Tests;

/// <summary>Answers each process call from a script; records every call.</summary>
internal sealed class UpdateRunner(Func<ProcessSpec, ProcessResult> answer) : IProcessRunner
{
    public List<ProcessSpec> Calls { get; } = [];

    public Task<ProcessResult> RunAsync(ProcessSpec spec, Action<string>? onStdOutLine, Action<string>? onStdErrLine, CancellationToken ct)
    {
        Calls.Add(spec);
        return Task.FromResult(answer(spec));
    }
}

internal sealed class UpdatablePlugin(string id, Func<ToolUpdateResult?> update) : IPlugin
{
    public int Updates { get; private set; }
    public PluginInfo Info { get; } = new(id, id, "test", "", "", [Capability.Implement], []);
    public Task<PluginStatus> ProbeAsync(CancellationToken ct) => Task.FromResult(new PluginStatus(ConnectionState.Ready, ""));
    public IReadOnlyList<ConnectAction> ConnectActions(PluginStatus status) => [];

    public async Task<ToolUpdateResult?> UpdateAsync(Action<string>? output, CancellationToken ct)
    {
        Updates++;
        await Task.Yield();
        return update();
    }
}

public class ToolUpdateTests
{
    private static readonly string Tooold =
        "API Error: 400 Claude Code 2.1.239 does not support this model; version 2.1.280 or newer is required. Run 'claude update', or update the Claude desktop app, then try again.";

    [Fact]
    public void Npm_installs_update_through_npm_everything_else_through_the_tool()
    {
        var npm = @"C:\nodejs\npm.cmd";
        var nativeBehindShim = Path.Combine(@"C:\nodejs", "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");

        var viaNpm = CliUpdate.Command(nativeBehindShim, "@anthropic-ai/claude-code", npm, "wd");
        Assert.Equal(npm, viaNpm.FileName);
        Assert.Equal(["install", "-g", "@anthropic-ai/claude-code@latest"], viaNpm.Arguments);

        var agy = CliUpdate.Command(@"C:\Users\me\AppData\Local\agy\bin\agy.exe", null, npm, "wd");
        Assert.Equal(["update"], agy.Arguments);
        // No npm on PATH: the tool's own update is the only option left.
        Assert.Equal(["update"], CliUpdate.Command(nativeBehindShim, "@anthropic-ai/claude-code", null, "wd").Arguments);
    }

    [Fact]
    public void A_js_shim_counts_as_npm_when_its_package_sits_next_to_it()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var shim = Path.Combine(dir, "codex.cmd");
            Assert.False(CliUpdate.IsNpmInstall(shim, "@openai/codex"));
            Directory.CreateDirectory(Path.Combine(dir, "node_modules", "@openai", "codex"));
            File.WriteAllText(Path.Combine(dir, "node_modules", "@openai", "codex", "package.json"), "{}");
            Assert.True(CliUpdate.IsNpmInstall(shim, "@openai/codex"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Versions_and_outdated_messages_are_recognised()
    {
        Assert.Equal("2.1.239", CliUpdate.ParseVersion("2.1.239 (Claude Code)"));
        Assert.Equal("0.170.0", CliUpdate.ParseVersion("codex-cli 0.170.0"));
        Assert.Null(CliUpdate.ParseVersion("no version"));

        Assert.True(CliUpdate.IsOutdatedMessage(Tooold));
        Assert.False(CliUpdate.IsOutdatedMessage("Rate limit reached, try again later."));
        Assert.False(CliUpdate.IsOutdatedMessage(null));
    }

    [Fact]
    public async Task Update_reports_the_version_change()
    {
        var versions = new Queue<string>(["2.1.239 (Claude Code)", "2.1.329 (Claude Code)"]);
        var runner = new UpdateRunner(spec => spec.Arguments.SequenceEqual(["--version"])
            ? new ProcessResult(0, versions.Dequeue(), "")
            : new ProcessResult(0, "changed 1 package", ""));

        var result = await CliUpdate.RunAsync(runner, "claude.exe", null, null, null, default);

        Assert.True(result.Changed);
        Assert.Equal("2.1.239 → 2.1.329", result.Detail);
        Assert.Equal(["update"], runner.Calls[1].Arguments);
    }

    [Fact]
    public async Task A_failed_update_says_why_and_changes_nothing()
    {
        var runner = new UpdateRunner(spec => spec.Arguments.SequenceEqual(["--version"])
            ? new ProcessResult(0, "1.5.12", "")
            : new ProcessResult(1, "", "npm error code EBUSY\nnpm error resource busy or locked"));

        var result = await CliUpdate.RunAsync(runner, "agy.exe", null, null, null, default);

        Assert.False(result.Succeeded);
        Assert.False(result.Changed);
        Assert.Contains("resource busy", result.Detail);

        var same = await CliUpdate.RunAsync(new UpdateRunner(_ => new ProcessResult(0, "1.5.12", "")), "agy.exe", null, null, null, default);
        Assert.Equal("aktuální (1.5.12)", same.Detail);
        Assert.False(same.Changed);
    }

    [Fact]
    public async Task Retry_updates_share_one_run_within_the_window_but_update_all_always_runs()
    {
        var plugin = new UpdatablePlugin("claude-code", () => new ToolUpdateResult(true, "1", "2", "1 → 2"));
        var updater = new ToolUpdater([plugin, new UpdatablePlugin("images", () => null)]);

        var refused = DateTimeOffset.UtcNow; // two parallel nodes refused at the same time
        Assert.True(await updater.UpdateForRetryAsync("claude-code", null, default, refused));
        Assert.True(await updater.UpdateForRetryAsync("claude-code", null, default, refused)); // the second shares it
        Assert.Equal(1, plugin.Updates);
        Assert.False(await updater.UpdateForRetryAsync("unknown", null, default));

        var all = await updater.UpdateAllAsync(null, default);
        Assert.NotNull(all);
        Assert.Single(all); // the plugin with nothing to update is left out
        Assert.Equal(2, plugin.Updates);
        Assert.False(updater.IsBusy);
        await updater.WaitIdleAsync(default);

        Assert.True(ToolUpdater.IsDue(null, DateTimeOffset.Now));
        Assert.False(ToolUpdater.IsDue(DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now));
        Assert.True(ToolUpdater.IsDue(DateTimeOffset.Now.AddHours(-13), DateTimeOffset.Now));
    }

    [Fact]
    public async Task A_refusal_after_an_update_updates_again_and_failed_updates_are_not_reused()
    {
        var results = new Queue<ToolUpdateResult>([
            new(true, "1", "2", "1 → 2"),           // the periodic update, before the refusal
            new(false, "2", "2", "EBUSY"),          // the retry's update fails transiently
            new(true, "2", "3", "2 → 3"),           // and the next retry gets through
        ]);
        var plugin = new UpdatablePlugin("claude-code", () => results.Dequeue());
        var updater = new ToolUpdater([plugin]);

        Assert.NotNull(await updater.UpdateAllAsync(null, default));
        // The CLI refused a call after that update: the cached "changed" must not fake a fresh update.
        Assert.False(await updater.UpdateForRetryAsync("claude-code", null, default, DateTimeOffset.UtcNow.AddSeconds(1)));
        Assert.Equal(2, plugin.Updates);
        Assert.True(await updater.UpdateForRetryAsync("claude-code", null, default)); // the failure was not cached
        Assert.Equal(3, plugin.Updates);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task A_shared_retry_update_expires_after_the_recent_window()
    {
        var t0 = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
        var clock = new ManualClock(t0);
        var plugin = new UpdatablePlugin("claude-code", () => new ToolUpdateResult(true, "1", "2", "1 → 2"));
        var updater = new ToolUpdater([plugin], clock);

        Assert.True(await updater.UpdateForRetryAsync("claude-code", null, default, t0));
        clock.Now = t0 + ToolUpdater.RecentWindow - TimeSpan.FromMinutes(1);
        Assert.True(await updater.UpdateForRetryAsync("claude-code", null, default, t0)); // still shared
        Assert.Equal(1, plugin.Updates);

        clock.Now = t0 + ToolUpdater.RecentWindow + TimeSpan.FromMinutes(1);
        Assert.True(await updater.UpdateForRetryAsync("claude-code", null, default, t0)); // window over: updates again
        Assert.Equal(2, plugin.Updates);
    }

    private sealed class BlockingPlugin(string id) : IPlugin
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PluginInfo Info { get; } = new(id, id, "test", "", "", [Capability.Implement], []);
        public Task<PluginStatus> ProbeAsync(CancellationToken ct) => Task.FromResult(new PluginStatus(ConnectionState.Ready, ""));
        public IReadOnlyList<ConnectAction> ConnectActions(PluginStatus status) => [];

        public async Task<ToolUpdateResult?> UpdateAsync(Action<string>? output, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new ToolUpdateResult(true, "1", "1", "aktuální");
        }
    }

    [Fact]
    public async Task A_run_waits_for_the_whole_batch_and_a_batch_never_starts_while_a_run_uses_the_tools()
    {
        var first = new BlockingPlugin("a");
        var second = new BlockingPlugin("b");
        var updater = new ToolUpdater([first, second]);

        var batch = updater.UpdateAllAsync(null, default);
        await first.Entered.Task;
        var use = updater.UseAsync(default);
        first.Release.SetResult();
        await second.Entered.Task;
        // Between the two tools the batch still counts as running: the run must not start yet.
        Assert.True(updater.IsBusy);
        Assert.False(use.IsCompleted);
        var idle = updater.WaitIdleAsync(default);
        Assert.False(idle.IsCompleted);

        second.Release.SetResult();
        Assert.NotNull(await batch);
        using (await use)
        {
            await idle;
            Assert.True(updater.InUse);
            Assert.Null(await updater.UpdateAllAsync(null, default)); // in use: no batch, try later
        }
        Assert.False(updater.InUse);
        var again = new ToolUpdater([new UpdatablePlugin("c", () => null)]);
        Assert.NotNull(await again.UpdateAllAsync(null, default));
    }

    [Fact]
    public async Task An_outdated_refusal_updates_the_tool_and_retries_once()
    {
        var agent = new FakeCodeAgent();
        agent.Script.Enqueue(_ => new CodeAgentResult(false, null, "", 0, Tooold));
        agent.Script.Enqueue(_ => FakeCodeAgent.Ok());
        var updates = 0;
        var log = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>(); // nodes log from their own threads
        var wrapped = UpdateRetry.Wrap(agent, (_, _) => { updates++; return Task.FromResult(true); });

        var result = await wrapped.RunAsync(new CodeAgentRequest("wd", "p", null, null, null), log.Enqueue, default);

        Assert.True(result.Success);
        Assert.Equal(1, updates);
        Assert.Equal(2, agent.Requests.Count);
        Assert.Contains(log, e => e.Text.Contains("Aktualizuji"));
    }

    [Fact]
    public async Task Without_a_new_version_the_original_failure_stands()
    {
        var agent = new FakeCodeAgent();
        agent.Script.Enqueue(_ => new CodeAgentResult(false, null, "", 0, Tooold));
        var wrapped = UpdateRetry.Wrap(agent, (_, _) => Task.FromResult(false));
        var result = await wrapped.RunAsync(new CodeAgentRequest("wd", "p", null, null, null), _ => { }, default);
        Assert.False(result.Success);
        Assert.Single(agent.Requests);

        // Any other failure never triggers an update.
        var other = new FakeCodeAgent();
        other.Script.Enqueue(_ => new CodeAgentResult(false, null, "", 0, "Rate limit"));
        var called = false;
        await UpdateRetry.Wrap(other, (_, _) => { called = true; return Task.FromResult(true); })
            .RunAsync(new CodeAgentRequest("wd", "p", null, null, null), _ => { }, default);
        Assert.False(called);
    }

    private sealed class ThrowOnceJsonAgent(string error) : IJsonAgent
    {
        public int Calls { get; private set; }
        public string Name => "json";

        public Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct) =>
            ++Calls == 1 ? throw new InvalidOperationException(error) : Task.FromResult("{}");
    }

    private sealed class ThrowOnceReviewer(string error) : IReviewer
    {
        public int Calls { get; private set; }
        public string Name => "review";

        public Task<ReviewResult> ReviewAsync(ReviewRequest request, Action<AgentEvent> log, CancellationToken ct) =>
            ++Calls == 1 ? throw new InvalidOperationException(error) : Task.FromResult(new ReviewResult(ReviewVerdict.Approve, "ok", []));
    }

    [Fact]
    public async Task Planners_and_reviewers_retry_after_an_update_too()
    {
        var json = new ThrowOnceJsonAgent(Tooold);
        Assert.Equal("{}", await UpdateRetry.Wrap(json, (_, _) => Task.FromResult(true)).AskAsync(new JsonRequest("wd", "p", "{}", null), _ => { }, default));
        Assert.Equal(2, json.Calls);

        var reviewer = new ThrowOnceReviewer(Tooold);
        var verdict = await UpdateRetry.Wrap(reviewer, (_, _) => Task.FromResult(true))
            .ReviewAsync(new ReviewRequest("wd", "t", "diff", 1, null), _ => { }, default);
        Assert.Equal(ReviewVerdict.Approve, verdict.Verdict);

        var stays = new ThrowOnceJsonAgent(Tooold);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpdateRetry.Wrap(stays, (_, _) => Task.FromResult(false)).AskAsync(new JsonRequest("wd", "p", "{}", null), _ => { }, default));
    }

    [Fact]
    public async Task Cli_plugins_update_and_image_plugins_have_nothing_to_update()
    {
        var claudeExe = Path.Combine(@"C:\nodejs", "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
        var runner = new UpdateRunner(_ => new ProcessResult(0, "2.1.329", ""));
        var context = new PluginContext(runner, new HttpClient(), _ => null,
            (name, _) => name switch { "claude" => claudeExe, "npm" => @"C:\nodejs\npm.cmd", _ => null });

        var result = await new ClaudeCodePlugin(context).UpdateAsync(null, default);

        Assert.NotNull(result);
        Assert.Contains(runner.Calls, c => c.FileName.EndsWith("npm.cmd", StringComparison.Ordinal) && c.Arguments.Contains("@anthropic-ai/claude-code@latest"));
        Assert.Null(await ((IPlugin)new GeminiImagesPlugin(context)).UpdateAsync(null, default));
        Assert.Null(await new CodexPlugin(context).UpdateAsync(null, default)); // not installed
    }

    [Fact]
    public async Task Cli_plugin_updates_use_the_dedicated_update_runner_when_provided()
    {
        var claudeExe = Path.Combine(@"C:\nodejs", "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
        var mainRunner = new UpdateRunner(_ => new ProcessResult(0, "2.1.329", ""));
        var updateRunner = new UpdateRunner(_ => new ProcessResult(0, "2.1.329", ""));
        var context = new PluginContext(mainRunner, new HttpClient(), _ => null,
            (name, _) => name switch { "claude" => claudeExe, "npm" => @"C:\nodejs\npm.cmd", _ => null },
            updateRunner);

        var result = await new ClaudeCodePlugin(context).UpdateAsync(null, default);

        Assert.NotNull(result);
        Assert.Empty(mainRunner.Calls);
        Assert.NotEmpty(updateRunner.Calls);
    }

    [Fact]
    public async Task Retry_update_waits_for_sibling_calls_on_the_same_plugin_before_updating()
    {
        var plugin = new UpdatablePlugin("claude-code", () => new ToolUpdateResult(true, "1", "2", "1 → 2"));
        var updater = new ToolUpdater([plugin]);
        var output = new List<string>();

        var sibling = await updater.UseToolAsync("claude-code", default);
        var retry = updater.UpdateForRetryAsync("claude-code", output.Add, default);
        var waiter = updater.UseToolAsync("claude-code", default);

        await Task.Delay(50);
        Assert.Equal(0, plugin.Updates);
        Assert.False(retry.IsCompleted);
        Assert.False(waiter.IsCompleted);
        Assert.Contains(output, line => line.Contains("Čekám"));

        sibling.Dispose();

        Assert.True(await retry.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, plugin.Updates);
        (await waiter.WaitAsync(TimeSpan.FromSeconds(5))).Dispose(); // the waiter got the tools: release them at once
    }
}

public class AppUpdateTests
{
    private const string ReleaseJson = """
        {"assets":[
          {"name":"notes.txt","digest":"sha256:00"},
          {"name":"AgentFactory-0.0.4.msi","digest":"sha256:DIGEST","size":10}
        ],"tagName":"v0.0.4"}
        """;

    private static string Json(string digest) => ReleaseJson.Replace("DIGEST", digest);

    [Fact]
    public void The_release_json_gives_version_msi_and_digest()
    {
        var release = AppUpdater.ParseRelease(Json("ABC"));
        Assert.NotNull(release);
        Assert.Equal(new Version(0, 0, 4), release.Version);
        Assert.Equal("v0.0.4", release.Tag);
        Assert.Equal("AgentFactory-0.0.4.msi", release.AssetName);
        Assert.Equal("abc", release.Sha256);

        Assert.Null(AppUpdater.ParseRelease("""{"tagName":"v1.0.0","assets":[{"name":"x.zip"}]}"""));
        Assert.Null(AppUpdater.ParseRelease("not json"));
        Assert.Equal(new Version(1, 2, 3), AppUpdater.ParseTag("1.2.3"));
        Assert.Null(AppUpdater.ParseTag("latest"));
    }

    private static (UpdateRunner Runner, string Folder) Gh(string viewJson, byte[] payload, int viewExit = 0, string viewErr = "")
    {
        var folder = Path.Combine(Path.GetTempPath(), "af-update-test-" + Guid.NewGuid().ToString("N"));
        var runner = new UpdateRunner(spec =>
        {
            if (spec.Arguments[1] == "view") return new ProcessResult(viewExit, viewExit == 0 ? viewJson : "", viewErr);
            var dir = spec.Arguments[spec.Arguments.ToList().IndexOf("--dir") + 1];
            var name = spec.Arguments[spec.Arguments.ToList().IndexOf("--pattern") + 1];
            File.WriteAllBytes(Path.Combine(dir, name), payload);
            return new ProcessResult(0, "", "");
        });
        return (runner, folder);
    }

    [Fact]
    public async Task A_newer_release_is_downloaded_verified_and_ready()
    {
        var payload = Encoding.UTF8.GetBytes("msi bytes");
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload));
        var (runner, folder) = Gh(Json(sha), payload);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(folder).FullName, "AgentFactory-0.0.2.msi"), "old");
            var updater = new AppUpdater(runner, "gh.exe", new Version(0, 0, 3), folder);

            var check = await updater.CheckAsync(default);

            Assert.Equal(AppUpdateState.Ready, check.State);
            Assert.Equal(Path.Combine(folder, "AgentFactory-0.0.4.msi"), check.InstallerPath);
            Assert.False(File.Exists(Path.Combine(folder, "AgentFactory-0.0.2.msi"))); // older downloads are cleaned up
            Assert.Equal("1", runner.Calls[0].Environment!["GH_PROMPT_DISABLED"]);

            // Already downloaded and still matching: no second download.
            var again = await updater.CheckAsync(default);
            Assert.Equal(AppUpdateState.Ready, again.State);
            Assert.Equal(3, runner.Calls.Count);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task A_download_that_does_not_match_the_digest_is_deleted()
    {
        var (runner, folder) = Gh(Json(new string('0', 64)), Encoding.UTF8.GetBytes("tampered"));
        try
        {
            var check = await new AppUpdater(runner, "gh.exe", new Version(0, 0, 3), folder).CheckAsync(default);
            Assert.Equal(AppUpdateState.Failed, check.State);
            Assert.False(File.Exists(Path.Combine(folder, "AgentFactory-0.0.4.msi")));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task A_release_without_a_digest_is_refused_and_leaves_nothing_to_install()
    {
        // Size from the same metadata proves nothing: without GitHub's sha256 the app does not update (C-02, GEM-03).
        const string noDigestJson = """
            {"assets":[{"name":"AgentFactory-0.0.4.msi","size":9}],"tagName":"v0.0.4"}
            """;
        var (runner, folder) = Gh(noDigestJson, Encoding.UTF8.GetBytes("msi bytes"));
        try
        {
            var check = await new AppUpdater(runner, "gh.exe", new Version(0, 0, 3), folder).CheckAsync(default);
            Assert.Equal(AppUpdateState.Failed, check.State);
            Assert.Contains("kontrolní součet", check.Detail);
            Assert.False(File.Exists(Path.Combine(folder, "AgentFactory-0.0.4.msi")));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Same_version_no_release_no_gh_and_no_login_are_reported_plainly()
    {
        var (same, f1) = Gh(Json("x"), []);
        Assert.Equal(AppUpdateState.UpToDate, (await new AppUpdater(same, "gh", new Version(0, 0, 4), f1).CheckAsync(default)).State);
        Assert.Single(same.Calls);

        var (none, f2) = Gh("", [], 1, "release not found");
        Assert.Equal(AppUpdateState.UpToDate, (await new AppUpdater(none, "gh", new Version(0, 0, 3), f2).CheckAsync(default)).State);

        var (signedOut, f3) = Gh("", [], 4, "To get started with GitHub CLI, please run:  gh auth login");
        var login = await new AppUpdater(signedOut, "gh", new Version(0, 0, 3), f3).CheckAsync(default);
        Assert.Equal(AppUpdateState.Failed, login.State);
        Assert.Contains("gh auth login", login.Detail);

        var noGh = await new AppUpdater(new UpdateRunner(_ => throw new InvalidOperationException()), null, new Version(0, 0, 3), f3).CheckAsync(default);
        Assert.Equal(AppUpdateState.Failed, noGh.State);
    }

    [Fact]
    public void Only_the_installed_copy_updates_itself()
    {
        var local = @"C:\Users\me\AppData\Local";
        Assert.True(AppInstall.IsInstalledCopy(@"C:\Users\me\AppData\Local\Programs\AgentFactory\AgentFactory.exe", local));
        Assert.False(AppInstall.IsInstalledCopy(@"C:\repos\agent-factory\src\AgentFactory.App\bin\Debug\net10.0\AgentFactory.exe", local));
        Assert.False(AppInstall.IsInstalledCopy(null, local));
    }

    [Fact]
    public void Msiexec_runs_directly_with_a_progress_window_a_log_and_relaunches_only_on_request()
    {
        var args = AppInstall.MsiexecArguments(@"C:\Users\o'neil x\AgentFactory-0.0.6.msi", @"C:\u", relaunch: true);
        Assert.Equal(["/i", @"C:\Users\o'neil x\AgentFactory-0.0.6.msi", "/qb!-", "/norestart", "MSIRMSHUTDOWN=1", "/l*v", @"C:\u\install.log", "RELAUNCH=1"], args);
        Assert.DoesNotContain("RELAUNCH=1", AppInstall.MsiexecArguments("a.msi", @"C:\u", relaunch: false));
    }

    [Fact]
    public void A_slow_install_is_reported_with_its_duration()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // The owner's real log, 2026-11-20: 3 min 9 s, nearly all of it in InstallValidate.
            AppInstall.RecordAttempt(folder, new Version(0, 0, 10));
            File.WriteAllText(Path.Combine(folder, AppInstall.LogFile), string.Join("\r\n",
                "=== Verbose logging started: 11/20/2026  13:12:48  Build type: SHIP UNICODE 5.00.10011.00 ===",
                "MSI (s) (30:28) [13:15:57:000]: MainEngineThread is returning 0",
                "=== Verbose logging stopped: 11/20/2026  13:15:57 ==="), System.Text.Encoding.Unicode);
            Assert.Equal(TimeSpan.FromSeconds(189), AppInstall.DurationFromLog(Path.Combine(folder, AppInstall.LogFile)));
            var outcome = AppInstall.ReadOutcome(folder, new Version(0, 0, 10));
            Assert.Contains("aktualizována na verzi 0.0.10", outcome);
            Assert.Contains("trvala 3 min 9 s", outcome);

            // Another locale's date, across midnight, fast: no note.
            AppInstall.RecordAttempt(folder, new Version(0, 0, 11));
            File.WriteAllText(Path.Combine(folder, AppInstall.LogFile), string.Join("\r\n",
                "=== Verbose logging started: 20.11.2026  23:59:58  Build ===",
                "=== Verbose logging stopped: 21.11.2026  0:00:01 ==="));
            Assert.Equal(TimeSpan.FromSeconds(3), AppInstall.DurationFromLog(Path.Combine(folder, AppInstall.LogFile)));
            Assert.DoesNotContain("trvala", AppInstall.ReadOutcome(folder, new Version(0, 0, 11)));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void The_next_launch_reports_how_the_install_went_once()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Assert.Null(AppInstall.ReadOutcome(folder, new Version(0, 0, 3)));

            AppInstall.RecordAttempt(folder, new Version(0, 0, 4));
            Assert.Contains("aktualizována na verzi 0.0.4", AppInstall.ReadOutcome(folder, new Version(0, 0, 4)));
            Assert.Null(AppInstall.ReadOutcome(folder, new Version(0, 0, 4)));

            AppInstall.RecordAttempt(folder, new Version(0, 0, 4));
            File.WriteAllText(Path.Combine(folder, AppInstall.LogFile),
                "MSI (c) (AC:B0) [10:00:00:000]: MainEngineThread is returning 1603\r\n=== Verbose logging stopped ===");
            Assert.Contains("msiexec 1603", AppInstall.ReadOutcome(folder, new Version(0, 0, 3)));

            // A log left from an earlier attempt never speaks for this one.
            AppInstall.RecordAttempt(folder, new Version(0, 0, 5));
            Assert.False(File.Exists(Path.Combine(folder, AppInstall.LogFile)));
            Assert.Contains("msiexec nedoběhl", AppInstall.ReadOutcome(folder, new Version(0, 0, 4)));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
