using AgentFactory.Core.Flow;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Tests;

public class SessionTests
{
    private static FlowStep Impl(string id, string plugin = "claude") =>
        new() { Id = id, Kind = StepKind.Implement, PluginId = plugin, Title = "Uzel " + id, Model = "m", Mode = "auto" };

    [Fact]
    public async Task Tasks_are_saved_listed_newest_first_and_deleted()
    {
        using var dir = new TempDir();
        var store = new TaskStore(dir.Path);
        var a = store.Save(new FactoryTask { Name = "A", RepoPath = @"C:\r\a", Flow = [Impl("s1")] });
        await Task.Delay(20); // "newest" is the file time: the second save must be later
        var b = store.Save(new FactoryTask { Name = "B" });

        Assert.Equal(["B", "A"], store.List().Select(t => t.Name));
        Assert.Equal("s1", Assert.Single(store.Get(a.Id)!.Flow).Id);

        await File.WriteAllTextAsync(Path.Combine(dir.Path, "broken.json"), "{ not json");
        Assert.Equal(2, store.List().Count); // a damaged file is skipped, not fatal

        store.Delete(b.Id);
        Assert.Equal(["A"], store.List().Select(t => t.Name));
        Assert.Null(store.Get(@"..\..\evil"));
        Assert.Throws<ArgumentException>(() => store.Save(new FactoryTask { Id = @"..\x" }));
    }

    [Fact]
    public void A_run_keeps_plan_sessions_baseline_log_diff_and_handoffs()
    {
        using var dir = new TempDir();
        var context = Path.Combine(dir.Path, "repo-context");
        Directory.CreateDirectory(context);
        File.WriteAllText(Path.Combine(context, "s2.md"), "# druhý");
        File.WriteAllText(Path.Combine(context, "flow.md"), "# flow");
        var store = new RunStore(Path.Combine(dir.Path, "runs"));
        var task = new FactoryTask { Name = "Todo", TaskText = "Přidej seznam" };
        var plan = new FlowPlan("souhrn", [Impl("s1"), Impl("s2", "agy")]);
        var result = new RunResult(RunStatus.Completed, 0, null, [], "diff", "sess-2", 0.5m, null)
        {
            NodeSessions = new Dictionary<string, string> { ["s1"] = "sess-1", ["s2"] = "sess-2" },
            Baseline = new Git.GitBaseline("tree123", new HashSet<string> { "old.txt" }),
        };

        var record = RunStore.FromResult(task, @"C:\repo", plan, DateTimeOffset.Now.AddMinutes(-3), result, "Hotovo",
            new Dictionary<string, StepState> { ["s1"] = StepState.Done, ["s2"] = StepState.Failed });
        store.Save(record, "log line", "diff text", context);

        var loaded = Assert.Single(store.List(task.Id));
        Assert.Equal(["sess-1", "sess-2"], loaded.Nodes.Select(n => n.SessionId));
        Assert.Equal(StepState.Failed, loaded.Nodes[1].FinalState);
        Assert.Equal(("m", "auto"), (loaded.Nodes[0].Model, loaded.Nodes[0].Mode));
        Assert.Equal("tree123", loaded.Baseline!.TreeIsh);
        Assert.Contains("old.txt", loaded.Baseline.UntrackedFiles);
        Assert.Equal("log line", store.ReadLog(record.Id));
        Assert.Equal("diff text", store.ReadDiff(record.Id));
        Assert.Equal(["flow.md", "s2.md"], store.Handoffs(record.Id).Select(h => h.Name)); // flow.md first
        Assert.Empty(store.List("another-task"));

        store.Update(loaded with { FollowUps = [new FollowUpRecord(DateTimeOffset.Now, "s1", "ještě testy", true, "ok")] });
        Assert.Single(store.Get(record.Id)!.FollowUps);
        store.Delete(record.Id);
        Assert.Empty(store.List());
    }

    [Fact]
    public void A_run_that_never_started_is_recorded_as_failed_without_sessions()
    {
        var record = RunStore.FromResult(new FactoryTask(), "repo", new FlowPlan("", [Impl("s1")]), DateTimeOffset.Now, null, "Zastaveno",
            new Dictionary<string, StepState>(), "zrušeno");
        Assert.Equal(RunStatus.Failed, record.Status);
        Assert.Null(Assert.Single(record.Nodes).SessionId);
        Assert.Null(record.Baseline);
    }

    [Fact]
    public async Task The_runner_reports_each_implement_nodes_session_and_the_baseline()
    {
        using var dir = new TempDir();
        var first = new FakeCodeAgent();
        first.Script.Enqueue(_ => FakeCodeAgent.Ok("sess-a"));
        var second = new FakeCodeAgent();
        second.Script.Enqueue(_ => FakeCodeAgent.Ok("sess-b"));
        var tools = new FakeTools();
        tools.Implementers["claude"] = first;
        tools.Implementers["agy"] = second;
        var git = new FakeGit();
        git.Diffs.Enqueue("d");

        var result = await new FlowRunner(new FlowDependencies(tools, _ => git)).RunAsync(
            new FlowRunOptions { RepoPath = dir.Path, Task = "t", Plan = new FlowPlan("", [Impl("s1"), Impl("s2", "agy") with { DependsOn = ["s1"] }]) },
            _ => { }, null, default);

        Assert.Equal("sess-a", result.NodeSessions["s1"]);
        Assert.Equal("sess-b", result.NodeSessions["s2"]);
        Assert.Equal("abc123", result.Baseline!.TreeIsh);
    }

    [Fact]
    public async Task A_follow_up_continues_the_nodes_own_session_warm()
    {
        var agent = new FakeCodeAgent();
        var node = new NodeSessionRecord("s1", "API", StepKind.Implement, "claude", "opus", "auto", "sess-9", StepState.Done);

        await NodeFollowUp.RunAsync(agent, node, @"C:\repo", "Přidej stránkování.", _ => { }, default);

        var request = Assert.Single(agent.Requests);
        Assert.Equal(("sess-9", "opus", "auto", @"C:\repo"), (request.ResumeSessionId, request.Model, request.Mode, request.WorkingDirectory));
        Assert.Contains("Přidej stránkování.", request.Prompt);
        Assert.Contains(FlowContext.RelativeFile("s1"), request.Prompt);

        Assert.False(NodeFollowUp.CanContinue(node with { SessionDeleted = true }));
        Assert.False(NodeFollowUp.CanContinue(node with { SessionId = null }));
        Assert.False(NodeFollowUp.CanContinue(node with { Kind = StepKind.Review }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NodeFollowUp.RunAsync(agent, node with { SessionId = null }, "r", "x", _ => { }, default));
    }

    [Fact]
    public async Task Tool_sessions_are_found_where_each_tool_keeps_them_and_deleted()
    {
        using var home = new TempDir();
        const string id = "01a1f860-54f7-7473-93de-17281f888835";
        void Write(string relative, int bytes)
        {
            var path = Path.Combine(home.Path, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[bytes]);
        }
        Write($@".claude\projects\C--repo\{id}.jsonl", 100);
        Write($@".claude\projects\C--repo\{id}\subagents\a.jsonl", 10);
        Write($@".codex\sessions\2026\11\20\rollout-2026-11-20T10-53-45-{id}.jsonl", 50);
        Write($@".gemini\antigravity-cli\conversations\{id}.db", 70);
        Write($@".gemini\antigravity-cli\brain\{id}\.system_generated\x", 5);

        var claude = ToolSessions.Locate(ToolSessions.Claude, id, home.Path);
        Assert.Equal((2, 110L), (claude.Paths.Count, claude.Bytes));
        Assert.Equal(75, ToolSessions.Locate(ToolSessions.Antigravity, id, home.Path).Bytes);
        var codex = ToolSessions.Locate(ToolSessions.Codex, id, home.Path);
        Assert.True(codex.Exists);

        Assert.Null(await ToolSessions.DeleteAsync(claude, new UpdateRunner(_ => new ProcessResult(0, "", "")), null, default));
        Assert.False(ToolSessions.Locate(ToolSessions.Claude, id, home.Path).Exists);

        // Codex is deleted through its own command when the exe is known.
        var runner = new UpdateRunner(_ => new ProcessResult(0, "", ""));
        Assert.Null(await ToolSessions.DeleteAsync(codex, runner, @"C:\tools\codex.cmd", default));
        Assert.Equal(["delete", id], Assert.Single(runner.Calls).Arguments);

        // A failed `codex delete` falls back to removing the file.
        Assert.Null(await ToolSessions.DeleteAsync(codex, new UpdateRunner(_ => new ProcessResult(1, "", "no such")), @"C:\tools\codex.cmd", default));
        Assert.False(ToolSessions.Locate(ToolSessions.Codex, id, home.Path).Exists);

        // An id that could escape the folder is never looked up.
        Assert.False(ToolSessions.Locate(ToolSessions.Claude, @"..\..\x", home.Path).Exists);
        Assert.False(ToolSessions.Locate("unknown", id, home.Path).Exists);
    }
}
