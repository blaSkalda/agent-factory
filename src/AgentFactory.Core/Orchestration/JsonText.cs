namespace AgentFactory.Core.Orchestration;

/// <summary>
/// Where a JSON object may sit in a model's free-text answer, best guesses first (agy code review M-22): the whole text,
/// each fenced <c>```json</c> block, each balanced <c>{…}</c> object (strings and escapes respected), and last the span
/// from the first <c>{</c> to the last <c>}</c>, which is all the parsers used to try: one brace in the surrounding prose
/// broke it. Callers parse each candidate and take the first that has the shape they need.
/// </summary>
public static class JsonText
{
    /// <summary>At most this many balanced objects are offered; an answer is not a JSON stream.</summary>
    private const int MaxObjects = 20;

    public static IEnumerable<string> Candidates(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        var trimmed = text.Trim();
        yield return trimmed;

        foreach (var block in FencedBlocks(trimmed)) yield return block;

        var count = 0;
        for (var i = trimmed.IndexOf('{'); i >= 0 && count < MaxObjects; i = trimmed.IndexOf('{', i + 1))
        {
            if (BalancedEnd(trimmed, i) is not { } end) continue;
            count++;
            yield return trimmed[i..(end + 1)];
        }

        var first = trimmed.IndexOf('{');
        var last = trimmed.LastIndexOf('}');
        if (first >= 0 && last > first) yield return trimmed[first..(last + 1)];
    }

    private static IEnumerable<string> FencedBlocks(string text)
    {
        var at = 0;
        while ((at = text.IndexOf("```", at, StringComparison.Ordinal)) >= 0)
        {
            var lineEnd = text.IndexOf('\n', at);
            if (lineEnd < 0) yield break;
            var close = text.IndexOf("```", lineEnd, StringComparison.Ordinal);
            if (close < 0) yield break;
            var body = text[(lineEnd + 1)..close].Trim();
            if (body.StartsWith('{')) yield return body;
            at = close + 3;
        }
    }

    /// <summary>The index of the brace closing the object that opens at <paramref name="start"/>, or null.</summary>
    private static int? BalancedEnd(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            switch (c)
            {
                case '"': inString = true; break;
                case '{': depth++; break;
                case '}' when --depth == 0: return i;
            }
        }
        return null;
    }
}
