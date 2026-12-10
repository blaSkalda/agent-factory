namespace AgentFactory.Core.Git;

public enum DiffFileStatus { Modified, Added, Deleted, Renamed }

public enum DiffLineKind { Context, Added, Removed, Hunk, Meta }

public sealed record DiffLine(string Text, DiffLineKind Kind);

/// <summary>One file of a unified diff: its path after the change (before it, for a deleted file) and its lines.</summary>
public sealed record DiffFile(string Path, DiffFileStatus Status, bool IsBinary, IReadOnlyList<DiffLine> Lines)
{
    public int AddedCount => Lines.Count(l => l.Kind == DiffLineKind.Added);
    public int RemovedCount => Lines.Count(l => l.Kind == DiffLineKind.Removed);
    public bool IsMarkdown => Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || Path.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase);
    public bool IsImage => RepoPaths.ImageExtensions.Contains(System.IO.Path.GetExtension(Path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A new text file's whole content, rebuilt from its added lines (the diff holds all of it). Null for any other
    /// file: a modified file's diff only has the changed hunks.
    /// </summary>
    public string? NewFileContent => Status == DiffFileStatus.Added && !IsBinary
        ? string.Join("\n", Lines.Where(l => l.Kind == DiffLineKind.Added).Select(l => l.Text.Length > 0 ? l.Text[1..] : ""))
        : null;
}

/// <summary>Splits the run's unified diff (<c>git diff</c> output, binary files included as one line) into files.</summary>
public static class DiffFiles
{
    public static IReadOnlyList<DiffFile> Parse(string? diff)
    {
        var files = new List<DiffFile>();
        if (string.IsNullOrWhiteSpace(diff)) return files;

        string? path = null;
        string? oldPath = null;
        var status = DiffFileStatus.Modified;
        var binary = false;
        var lines = new List<DiffLine>();
        var inHunk = false;

        void Flush()
        {
            if (path is null && oldPath is null) return;
            files.Add(new DiffFile(path ?? oldPath!, status, binary, lines));
        }

        foreach (var raw in diff.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                Flush();
                (path, oldPath, status, binary, lines, inHunk) = (HeaderPath(raw), null, DiffFileStatus.Modified, false, [], false);
                continue;
            }
            if (path is null && oldPath is null) continue; // text before the first file
            if (!inHunk)
            {
                if (raw.StartsWith("new file mode", StringComparison.Ordinal)) status = DiffFileStatus.Added;
                else if (raw.StartsWith("deleted file mode", StringComparison.Ordinal)) status = DiffFileStatus.Deleted;
                else if (raw.StartsWith("rename to ", StringComparison.Ordinal)) { status = DiffFileStatus.Renamed; path = raw["rename to ".Length..]; }
                else if (raw.StartsWith("Binary files ", StringComparison.Ordinal) || raw.StartsWith("GIT binary patch", StringComparison.Ordinal)) binary = true;
                else if (raw.StartsWith("--- ", StringComparison.Ordinal)) { oldPath = Strip(raw[4..]) ?? oldPath; continue; }
                else if (raw.StartsWith("+++ ", StringComparison.Ordinal))
                {
                    var after = Strip(raw[4..]);
                    if (after is null) { status = DiffFileStatus.Deleted; path = oldPath ?? path; }
                    else path = after;
                    continue;
                }
            }
            if (raw.StartsWith("@@", StringComparison.Ordinal)) { inHunk = true; lines.Add(new DiffLine(raw, DiffLineKind.Hunk)); continue; }
            if (!inHunk)
            {
                if (raw.Length > 0) lines.Add(new DiffLine(raw, DiffLineKind.Meta));
                continue;
            }
            lines.Add(new DiffLine(raw, raw.Length == 0 ? DiffLineKind.Context : raw[0] switch
            {
                '+' => DiffLineKind.Added,
                '-' => DiffLineKind.Removed,
                '\\' => DiffLineKind.Meta,
                _ => DiffLineKind.Context,
            }));
        }
        Flush();
        // A trailing empty context line is only the diff's final newline.
        return files.Select(f => f.Lines.Count > 0 && f.Lines[^1] is { Kind: DiffLineKind.Context, Text: "" }
            ? f with { Lines = f.Lines.Take(f.Lines.Count - 1).ToList() } : f).ToList();
    }

    /// <summary><c>diff --git a/x b/x</c> → <c>x</c> (the b side; paths with spaces keep them).</summary>
    private static string? HeaderPath(string header)
    {
        var rest = header["diff --git ".Length..];
        // Not a rename: "a/P b/P", both sides the same, so P is found by length even when it contains " b/" itself
        // (agy code review L-7). A rename falls back to the last " b/"; its "rename to" line corrects it anyway.
        if (rest.StartsWith("a/", StringComparison.Ordinal) && (rest.Length - 5) % 2 == 0)
        {
            var length = (rest.Length - 5) / 2;
            var aSide = rest.Substring(2, length);
            if (rest.Substring(2 + length, 3) == " b/" && rest[(5 + length)..] == aSide) return aSide;
        }
        var b = rest.LastIndexOf(" b/", StringComparison.Ordinal);
        return b >= 0 ? rest[(b + 3)..].Trim('"') : null;
    }

    private static string? Strip(string side)
    {
        side = side.Trim().Trim('"');
        if (side == "/dev/null") return null;
        return side.StartsWith("a/", StringComparison.Ordinal) || side.StartsWith("b/", StringComparison.Ordinal) ? side[2..] : side;
    }
}
