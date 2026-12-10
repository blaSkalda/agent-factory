using System.Text.Json;
using AgentFactory.Core.Antigravity;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Tests;

public class SystemShellTests
{
    [Fact]
    public void Windows_uses_powershell_without_profile_or_prompts()
    {
        var spec = SystemShell.Build("npm.cmd i -g x", @"C:\Users\me", null, windows: true, hasBash: false);
        Assert.EndsWith(Path.Combine("WindowsPowerShell", "v1.0", "powershell.exe"), spec.FileName); // full path (GEM-14)
        Assert.Equal(["-NoProfile", "-NonInteractive", "-Command", "npm.cmd i -g x"], spec.Arguments);
        Assert.Null(spec.StdIn); // stdin is closed: a prompt gets end-of-input instead of hanging
    }

    [Fact]
    public void Unix_uses_bash_or_falls_back_to_sh()
    {
        var env = new Dictionary<string, string?> { ["CLAUDECODE"] = null };
        var bash = SystemShell.Build("curl x | bash", "/home/me", env, windows: false, hasBash: true);
        Assert.Equal(("/bin/bash", "-lc", "curl x | bash"), (bash.FileName, bash.Arguments[0], bash.Arguments[1]));
        Assert.Same(env, bash.Environment);
        Assert.Equal("/bin/sh", SystemShell.Build("x", "/", null, windows: false, hasBash: false).FileName);
    }

    [Fact]
    public void Invoke_quotes_paths_per_shell()
    {
        Assert.Equal(@"& 'C:\Program Files\it''s\claude.exe' auth login", SystemShell.Invoke(@"C:\Program Files\it's\claude.exe", "auth login", windows: true));
        Assert.Equal(@"'/opt/it'\''s/claude' auth login", SystemShell.Invoke("/opt/it's/claude", "auth login", windows: false));
        Assert.Equal("& 'codex'", SystemShell.Invoke("codex", "", windows: true));
    }

    [Fact]
    public async Task Runs_for_real_in_this_os_shell()
    {
        var command = OperatingSystem.IsWindows() ? "Write-Output 'ahoj'; exit 3" : "echo ahoj; exit 3";
        var lines = new List<string>();
        var result = await new ProcessRunner().RunAsync(SystemShell.Build(command, Path.GetTempPath()), lines.Add, lines.Add, default);
        Assert.Equal(3, result.ExitCode);
        Assert.Contains("ahoj", lines);
    }

    [Fact]
    public async Task Process_runner_does_not_hang_when_a_detached_grandchild_holds_stdout()
    {
        var spec = OperatingSystem.IsWindows()
            ? new ProcessSpec("cmd.exe", ["/c", "echo hotovo & start /b ping -n 5 127.0.0.1"], Path.GetTempPath())
            : new ProcessSpec("/bin/sh", ["-c", "echo hotovo; (sleep 3) &"], Path.GetTempPath());
        var stderrLines = new List<string>();
        var runner = new ProcessRunner(pipeDrainTimeout: TimeSpan.FromMilliseconds(300));

        var result = await runner.RunAsync(spec, null, stderrLines.Add, default).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hotovo", result.StdOut);
        Assert.Contains(stderrLines, l => l.Contains("roury zůstaly otevřené"));
    }

    [Fact]
    public async Task Process_runner_kills_a_real_process_on_cancel_and_reports_no_line_afterwards()
    {
        var spec = OperatingSystem.IsWindows()
            ? new ProcessSpec("ping.exe", ["-n", "30", "127.0.0.1"], Path.GetTempPath())
            : new ProcessSpec("/bin/sh", ["-c", "while true; do echo tik; sleep 0.1; done"], Path.GetTempPath());
        var lines = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var started = DateTime.UtcNow;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new ProcessRunner().RunAsync(spec, _ => Interlocked.Increment(ref lines), null, cts.Token).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(8), "cancel must not wait for the process to finish on its own");
        var afterReturn = Volatile.Read(ref lines);
        await Task.Delay(300);
        Assert.Equal(afterReturn, Volatile.Read(ref lines)); // the sink is closed: no line reaches the caller late
    }

    [Fact]
    public async Task Process_runner_removes_a_variable_set_to_null()
    {
        const string name = "AGENT_FACTORY_TEST_REMOVED";
        Environment.SetEnvironmentVariable(name, "zdedeno");
        try
        {
            var env = new Dictionary<string, string?> { [name] = null, ["AGENT_FACTORY_TEST_SET"] = "nastaveno" };
            var spec = OperatingSystem.IsWindows()
                ? new ProcessSpec("cmd.exe", ["/c", $"echo [%{name}%] [%AGENT_FACTORY_TEST_SET%]"], Path.GetTempPath(), Environment: env)
                : new ProcessSpec("/bin/sh", ["-c", $"echo [${name}] [$AGENT_FACTORY_TEST_SET]"], Path.GetTempPath(), Environment: env);

            var result = await new ProcessRunner().RunAsync(spec, null, null, default);

            Assert.DoesNotContain("zdedeno", result.StdOut);
            Assert.Contains("[nastaveno]", result.StdOut);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }
}

public class AgyAcpTests
{
    [Fact]
    public void Requests_are_json_rpc()
    {
        using var init = JsonDocument.Parse(AgyAcp.InitializeRequest(1));
        Assert.Equal("2.0", init.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Equal("initialize", init.RootElement.GetProperty("method").GetString());
        Assert.Equal(1, init.RootElement.GetProperty("params").GetProperty("protocolVersion").GetInt32());

        using var auth = JsonDocument.Parse(AgyAcp.AuthenticateRequest(2, AgyAcp.GoogleSignIn));
        Assert.Equal("authenticate", auth.RootElement.GetProperty("method").GetString());
        Assert.Equal("oauth-personal", auth.RootElement.GetProperty("params").GetProperty("methodId").GetString());
    }

    [Fact]
    public void Initialize_reply_lists_auth_methods()
    {
        // Trimmed from the real agy 1.5.12 reply (2026-11-19).
        const string line = """{"jsonrpc":"2.0","result":{"protocolVersion":1,"agentInfo":{"name":"Antigravity ACP Server","version":"1.5.12"},"authMethods":[{"id":"oauth-personal","name":"Log in with Google"},{"id":"gemini-api-key","name":"Gemini API key"}]},"id":1}""";
        var response = AgyAcp.TryParseResponse(line, 1);
        Assert.NotNull(response);
        Assert.Null(response.Value.Error);
        Assert.Equal(["oauth-personal", "gemini-api-key"], AgyAcp.AuthMethodIds(response.Value.Result));
    }

    [Fact]
    public void Other_ids_notifications_and_errors_are_told_apart()
    {
        Assert.Null(AgyAcp.TryParseResponse("""{"jsonrpc":"2.0","result":{},"id":7}""", 2));
        Assert.Null(AgyAcp.TryParseResponse("""{"jsonrpc":"2.0","method":"session/update","params":{}}""", 2));
        Assert.Null(AgyAcp.TryParseResponse("not json", 2));
        var error = AgyAcp.TryParseResponse("""{"jsonrpc":"2.0","error":{"code":-32000,"message":"login cancelled"},"id":2}""", 2);
        Assert.Equal("login cancelled", error!.Value.Error);
        Assert.Empty(AgyAcp.AuthMethodIds(null));
    }
}

public class PathRepairTests
{
    private static string Expand(string s) => s.Replace("%NVM_SYMLINK%", @"C:\nvm4w\nodejs").Replace("%SystemRoot%", @"C:\WINDOWS");

    [Fact]
    public void The_installer_relaunch_path_gets_the_user_part_and_expanded_variables_back()
    {
        // What the relaunched app had (measured 2026-11-20): machine part only, %NVM_SYMLINK% unexpanded.
        var broken = @"C:\WINDOWS\system32;%NVM_HOME%;%NVM_SYMLINK%";
        var machine = @"%SystemRoot%\system32;%NVM_HOME%;%NVM_SYMLINK%";
        var user = @"C:\Users\me\.dotnet\tools;C:\nvm4w\nodejs\";

        var merged = PathRepair.Merge(broken, machine, user, Expand).Split(';');

        Assert.Equal([@"C:\WINDOWS\system32", @"C:\nvm4w\nodejs", @"C:\Users\me\.dotnet\tools"], merged);
        Assert.DoesNotContain(merged, e => e.Contains('%')); // %NVM_HOME% is defined nowhere: dropped
    }

    [Fact]
    public void A_normal_path_keeps_its_order_and_extra_entries_from_the_parent()
    {
        var merged = PathRepair.Merge(@"C:\a;C:\extra", @"C:\a", @"C:\b", s => s);
        Assert.Equal(@"C:\a;C:\b;C:\extra", merged);
        Assert.Equal(@"C:\a", PathRepair.Merge(null, @"C:\a;;  ", null, s => s));
    }

    [Fact]
    public void MacOS_path_takes_the_login_shell_first_then_install_folders_then_what_launchd_gave()
    {
        var merged = PathRepair.MergeUnix("/usr/bin:/bin:relative", "/Users/a/.nvm/versions/node/v22/bin:/opt/homebrew/bin:/usr/bin", "/Users/a").Split(':');
        Assert.Equal(["/Users/a/.nvm/versions/node/v22/bin", "/opt/homebrew/bin", "/usr/bin", "/usr/local/bin",
            "/Users/a/.local/bin", "/Users/a/.npm-global/bin", "/bin"], merged);
        Assert.Contains("/opt/homebrew/bin", PathRepair.MergeUnix("/usr/bin", null, "/Users/a").Split(':'));
    }

    [Fact]
    public void Login_shell_PATH_is_read_between_the_markers_whatever_the_profile_prints()
    {
        Assert.Equal("/a:/b", PathRepair.FromShellOutput("Welcome!\n__AGENTFACTORY_PATH__/a:/b__AGENTFACTORY_END__\n"));
        Assert.Null(PathRepair.FromShellOutput("no markers"));
        Assert.Null(PathRepair.FromShellOutput("__AGENTFACTORY_PATH__/a"));
    }
}
