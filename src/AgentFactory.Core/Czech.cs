namespace AgentFactory.Core;

/// <summary>Czech text helpers for the UI and the run log.</summary>
public static class Czech
{
    /// <summary>Picks the Czech noun form for a count: 1 uzel, 2–4 uzly, 0 and 5+ uzlů (negative counts as their absolute value).</summary>
    public static string Plural(int count, string one, string few, string many) => Math.Abs(count) switch
    {
        1 => one,
        >= 2 and <= 4 => few,
        _ => many,
    };

    /// <summary>"3 uzly", "5 uzlů".</summary>
    public static string Count(int count, string one, string few, string many) => $"{count} {Plural(count, one, few, many)}";
}
