namespace AgentFactory.Core;

public static class RepoPaths
{
    /// <summary>Folder inside the target repository that the factory owns (kept out of git via info/exclude).</summary>
    public const string WorkDir = ".agent-factory";

    /// <summary>
    /// Resolves a repository-relative path and refuses anything that would land outside the repository
    /// (absolute paths, <c>..</c> escapes, a symbolic link or junction on the way) or inside <c>.git</c> and the
    /// factory's own folder. Paths come from an agent, so they are untrusted (audit C-04, GEM-05).
    /// </summary>
    public static string ResolveInside(string repoRoot, string relativePath)
    {
        var full = ResolveLexically(repoRoot, relativePath);
        var segments = Path.GetRelativePath(Path.GetFullPath(repoRoot), full).Split(Separators);
        if (segments[0].Equals(WorkDir, StringComparison.OrdinalIgnoreCase) || segments.Any(s => s.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"Do .git ani {WorkDir} se zapisovat nesmí: {relativePath}", nameof(relativePath));
        if (Security.LinkGuard.CrossesLink(repoRoot, full))
            throw new ArgumentException($"Cesta vede přes symbolický odkaz nebo junction: {relativePath}", nameof(relativePath));
        return full;
    }

    /// <summary>Image files only: an agent's image request must not overwrite source or config files.</summary>
    public static string ResolveImageInside(string repoRoot, string relativePath)
    {
        var full = ResolveInside(repoRoot, relativePath);
        if (!ImageExtensions.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Obrázek musí mít příponu {string.Join(", ", ImageExtensions)}: {relativePath}", nameof(relativePath));
        return full;
    }

    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif"];

    private static string ResolveLexically(string repoRoot, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("Cesta k souboru je prázdná.", nameof(relativePath));
        if (Path.IsPathRooted(relativePath))
            throw new ArgumentException($"Cesta musí být relativní k repozitáři: {relativePath}", nameof(relativePath));
        // Windows quietly drops a trailing space or dot of a segment (".git " opens .git) and reads "file:name" as an
        // alternate data stream of "file": both slip past the checks above (agy code review M-4).
        if (relativePath.Contains(':', StringComparison.Ordinal))
            throw new ArgumentException($"Cesta nesmí obsahovat dvojtečku: {relativePath}", nameof(relativePath));
        if (relativePath.Split(Separators).Any(s => s.Length > 0 && s is not ("." or "..") && (s.EndsWith(' ') || s.EndsWith('.'))))
            throw new ArgumentException($"Část cesty nesmí končit mezerou ani tečkou: {relativePath}", nameof(relativePath));

        var root = Path.GetFullPath(repoRoot);
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relativePath));

        // Case-insensitive only where the file system is (Windows, macOS default); Linux is case-sensitive.
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!full.StartsWith(rootWithSep, comparison))
            throw new ArgumentException($"Cesta míří mimo repozitář: {relativePath}", nameof(relativePath));
        return full;
    }

    public static string ToRepoRelative(string repoRoot, string fullPath) =>
        Path.GetRelativePath(repoRoot, fullPath).Replace('\\', '/');
}
