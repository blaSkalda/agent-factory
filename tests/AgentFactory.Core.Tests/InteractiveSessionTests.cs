using AgentFactory.Core.Plugins;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Tests;

public class InteractiveSessionTests
{
    private const string Id = "0f9c2a4e-1b7d-4c8e-9a51-3d2e6f708b19";

    private static PluginContext Context(string exe) =>
        new(new FakeProcessRunner(), new HttpClient(), _ => null, (name, _) => exe.Contains(name, StringComparison.Ordinal) ? exe : null);

    [Fact]
    public void Each_tool_resumes_its_own_session_interactively_with_the_nodes_model()
    {
        Assert.Equal(["--model", "opus", "--resume", Id], InteractiveSessions.ClaudeArguments(Id, "opus"));
        Assert.Equal(["resume", "--model", "gpt-5.5", Id], InteractiveSessions.CodexArguments(Id, "gpt-5.5"));
        Assert.Equal(["--conversation", Id], InteractiveSessions.AntigravityArguments(Id, null));
    }

    [Theory]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("abc def ghi")]
    [InlineData("../../x")]
    public void A_session_id_that_is_not_an_id_never_reaches_the_command_line(string id)
    {
        Assert.Throws<InvalidOperationException>(() => InteractiveSessions.ClaudeArguments(id, null));
    }

    [Fact]
    public void An_unsafe_model_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => InteractiveSessions.CodexArguments(Id, "-c sandbox=danger"));
    }

    [Fact]
    public void Plugins_build_the_command_with_the_environment_their_runs_use()
    {
        IPlugin claude = new ClaudeCodePlugin(Context(@"C:\tools\claude.exe"));
        var command = claude.InteractiveSession(Id, null)!;
        Assert.Equal(@"C:\tools\claude.exe", command.Executable);
        Assert.Equal(["--resume", Id], command.Arguments);
        // Billing through the Max plan: the API key never reaches an interactive Claude either.
        Assert.True(command.Environment.ContainsKey("ANTHROPIC_API_KEY"));
        Assert.Null(command.Environment["ANTHROPIC_API_KEY"]);

        IPlugin agy = new AntigravityPlugin(Context(@"C:\tools\agy.exe"));
        Assert.Null(agy.InteractiveSession(Id, null)!.Environment["GEMINI_API_KEY"]);

        IPlugin codex = new CodexPlugin(Context(@"C:\nodejs\codex.cmd"));
        Assert.Equal(["resume", Id], codex.InteractiveSession(Id, null)!.Arguments);
    }

    [Fact]
    public void A_tool_that_is_not_installed_or_keeps_no_sessions_has_no_command()
    {
        Assert.Null(((IPlugin)new ClaudeCodePlugin(Context(@"C:\none\nothing.exe"))).InteractiveSession(Id, null));
        Assert.Null(((IPlugin)new GeminiImagesPlugin(Context(@"C:\none\nothing.exe"))).InteractiveSession(Id, null));
    }

    [Fact]
    public void A_missing_repository_or_a_cmd_metacharacter_starts_nothing()
    {
        using var open = new OpenSessions();
        var missing = open.Open(Id, new InteractiveCommand("cmd.exe", [], new Dictionary<string, string?>()), @"C:\does\not\exist\anywhere");
        Assert.NotNull(missing);
        if (OperatingSystem.IsWindows())
        {
            var meta = open.Open(Id, new InteractiveCommand(@"C:\x\codex.cmd", ["resume", "a&calc"], new Dictionary<string, string?>()), Path.GetTempPath());
            Assert.Contains("cmd.exe", meta);
        }
        Assert.False(open.IsOpen(Id));
    }
}
