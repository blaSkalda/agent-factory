using AgentFactory.Core.Flow;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Tests;

/// <summary>Managing flows (2026-11-22): export, import, copy, and editing the graph by dragging arrows.</summary>
public class FlowManagementTests
{
    private static FactoryTask Sample() => new()
    {
        Name = "Moderni Era",
        RepoPath = @"C:\repos\hra",
        TaskText = "Postav etapu 0",
        DefaultToolId = "claude-code",
        DefaultModel = "claude-opus-5-5",
        FlowSummary = "dva kroky",
        Flow =
        [
            new FlowStep { Id = "s1", Kind = StepKind.Implement, PluginId = "claude-code", Title = "Kód", Instruction = "napiš to" },
            new FlowStep { Id = "s2", Kind = StepKind.Approval, Title = "Schválení", DependsOn = ["s1"], LoopTo = "s1" },
        ],
    };

    [Fact]
    public void An_exported_flow_imports_as_a_new_task_in_the_chosen_repository()
    {
        var json = FlowFiles.Export(Sample());
        Assert.DoesNotContain(@"C:\\repos\\hra", json); // a template: no repository path
        Assert.Contains(FlowFiles.FormatName, json);

        var imported = FlowFiles.Import(json, @"D:\jiny", ["Moderni Era"]);
        Assert.Equal("Moderni Era 2", imported.Name);
        Assert.Equal(@"D:\jiny", imported.RepoPath);
        Assert.Equal("Postav etapu 0", imported.TaskText);
        Assert.Equal("claude-opus-5-5", imported.DefaultModel);
        Assert.Equal(["s1", "s2"], imported.Flow.Select(s => s.Id));
        Assert.Equal("s1", imported.Flow[1].LoopTo);
        Assert.NotEqual(Sample().Id, imported.Id);
    }

    [Theory]
    [InlineData("není json")]
    [InlineData("""{"format":"něco-jiného","flow":[]}""")]
    [InlineData("""{"format":"agent-factory-flow","version":9,"flow":[]}""")]
    [InlineData("""{"format":"agent-factory-flow","flow":[{"Id":"../x","Kind":0}]}""")]
    public void A_foreign_or_damaged_file_is_refused(string json) =>
        Assert.Throws<InvalidDataException>(() => FlowFiles.Import(json, "", []));

    [Fact]
    public void A_copy_gets_a_new_id_and_a_free_name()
    {
        var task = Sample();
        var copy = FlowFiles.Duplicate(task, ["Moderni Era", "Moderni Era – kopie"]);
        Assert.NotEqual(task.Id, copy.Id);
        Assert.Equal("Moderni Era – kopie 2", copy.Name);
        Assert.Equal(task.Flow.Count, copy.Flow.Count);
        Assert.Equal(task.RepoPath, copy.RepoPath);
        Assert.Equal("Moderni Era.flow.json", FlowFiles.FileName("Moderni Era"));
        Assert.Equal("a-b.flow.json", FlowFiles.FileName("a/b"));
        Assert.Equal("flow.flow.json", FlowFiles.FileName("  "));
    }

    [Fact]
    public void Dragging_an_arrow_adds_or_removes_a_dependency_and_never_closes_a_cycle()
    {
        var deps = new Dictionary<string, IReadOnlyList<string>> { ["a"] = [], ["b"] = ["a"], ["c"] = ["b"] };
        Assert.Equal(["a"], GraphEdits.ToggleDependency(deps, "a", "c")!.Except(["b"]));
        Assert.Equal([], GraphEdits.ToggleDependency(deps, "a", "b")!); // the arrow existed: removed
        Assert.Null(GraphEdits.ToggleDependency(deps, "c", "a")); // a waits for nothing, but c waits for a through b
        Assert.Null(GraphEdits.ToggleDependency(deps, "b", "b"));
        Assert.Null(GraphEdits.ToggleDependency(deps, "x", "a"));
    }

    [Fact]
    public void The_order_moves_a_node_only_when_a_dependency_needs_it_earlier()
    {
        var deps = new Dictionary<string, IReadOnlyList<string>> { ["a"] = ["c"], ["b"] = [], ["c"] = [] };
        Assert.Equal(["b", "c", "a"], GraphEdits.Order(["a", "b", "c"], deps));
        Assert.Equal(["a", "b", "c"], GraphEdits.Order(["a", "b", "c"], new Dictionary<string, IReadOnlyList<string>>()));
        var cycle = new Dictionary<string, IReadOnlyList<string>> { ["a"] = ["b"], ["b"] = ["a"] };
        Assert.Equal(2, GraphEdits.Order(["a", "b"], cycle).Count);
    }
}
