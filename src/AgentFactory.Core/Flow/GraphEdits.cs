namespace AgentFactory.Core.Flow;

/// <summary>
/// Editing the graph by hand (2026-11-22, "Úpravy grafu"): a dependency dragged from one node to another, kept free of
/// cycles, and the node order kept so every dependency points to an earlier node (what the inspector, the layout and the
/// runner expect).
/// </summary>
public static class GraphEdits
{
    /// <summary>
    /// <paramref name="to"/> waits for <paramref name="from"/>, or stops waiting when it already did (a second drag
    /// removes the arrow). Null when the new arrow would close a cycle (<paramref name="from"/> already waits for
    /// <paramref name="to"/>, directly or through other nodes) or links a node to itself.
    /// </summary>
    public static IReadOnlyList<string>? ToggleDependency(IReadOnlyDictionary<string, IReadOnlyList<string>> dependsOn, string from, string to)
    {
        if (from == to || !dependsOn.ContainsKey(from) || !dependsOn.TryGetValue(to, out var current)) return null;
        if (current.Contains(from)) return [.. current.Where(d => d != from)];
        if (WaitsFor(dependsOn, from, to)) return null;
        return [.. current, from];
    }

    /// <summary>Whether <paramref name="node"/> waits for <paramref name="target"/>, directly or through other nodes.</summary>
    public static bool WaitsFor(IReadOnlyDictionary<string, IReadOnlyList<string>> dependsOn, string node, string target)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>([node]);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!seen.Add(id) || !dependsOn.TryGetValue(id, out var deps)) continue;
            foreach (var dep in deps)
            {
                if (dep == target) return true;
                stack.Push(dep);
            }
        }
        return false;
    }

    /// <summary>
    /// The ids in an order where every dependency comes first, as close to <paramref name="order"/> as that allows (a
    /// node moves only when it has to). Dependencies on unknown ids are ignored; a cycle keeps the rest of the order.
    /// </summary>
    public static IReadOnlyList<string> Order(IReadOnlyList<string> order, IReadOnlyDictionary<string, IReadOnlyList<string>> dependsOn)
    {
        var placed = new HashSet<string>();
        var result = new List<string>();
        var pending = order.ToList();
        while (pending.Count > 0)
        {
            var next = pending.FirstOrDefault(id => !dependsOn.TryGetValue(id, out var deps) || deps.All(d => placed.Contains(d) || !order.Contains(d)));
            next ??= pending[0]; // a cycle: keep going rather than lose nodes
            pending.Remove(next);
            placed.Add(next);
            result.Add(next);
        }
        return result;
    }
}
