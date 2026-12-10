using AgentFactory.Core.Git;
using AgentFactory.Core.Sessions;

namespace AgentFactory.Core.Images;

/// <summary>
/// Every image a run produced, for the Obrázky tab (owner, 2026-11-20: ChatGPT "generoval obrázky a v tabu Obrázky nic
/// není"). The tab used to list only an images node's output, and only once the run ended; agents make images in three
/// more ways, each kept somewhere else:
/// <list type="bullet">
/// <item>files they write into the repository: the image files in the run's diff;</item>
/// <item>Codex's built-in <c>image_gen</c> tool inside any Codex node: <c>$CODEX_HOME/generated_images/&lt;thread id&gt;/</c>
///   (measured 2026-11-20, see <see cref="Codex.CodexImageGenerator"/>);</item>
/// <item>Antigravity's own pictures, browser screenshots of a playtest above all:
///   <c>~/.gemini/antigravity-cli/brain/&lt;conversation id&gt;/</c> (the run of 2026-11-20 21:26 left 22 there).</item>
/// </list>
/// Only sessions the run itself recorded are looked into, by ids checked to be UUID-like.
/// </summary>
public static class RunImages
{
    /// <param name="sessions">Step id → (plugin id, tool session id) of the run's nodes.</param>
    /// <param name="titles">Step id → node title, for the caption.</param>
    public static IReadOnlyList<GeneratedImage> Collect(
        string repoPath, string? diff, IReadOnlyDictionary<string, (string PluginId, string SessionId)> sessions,
        IReadOnlyDictionary<string, string> titles, string home, string? codexHome = null)
    {
        var images = new List<GeneratedImage>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(GeneratedImage image)
        {
            if (seen.Add(image.FullPath)) images.Add(image);
        }

        foreach (var file in DiffFiles.Parse(diff).Where(f => f.IsImage && f.Status != DiffFileStatus.Deleted))
        {
            string full;
            try { full = RepoPaths.ResolveImageInside(repoPath, file.Path); }
            catch (ArgumentException) { continue; }
            if (File.Exists(full))
                Add(new GeneratedImage($"V repozitáři ({(file.Status == DiffFileStatus.Added ? "nový" : "změněný")} soubor)", file.Path, full, "repozitář"));
        }

        codexHome ??= Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } env ? env : Path.Combine(home, ".codex");
        foreach (var (stepId, (pluginId, sessionId)) in sessions)
        {
            if (!ToolSessions.IsSafeId(sessionId)) continue;
            var title = titles.GetValueOrDefault(stepId, stepId);
            var (folder, provider, what) = pluginId switch
            {
                ToolSessions.Codex => (Path.Combine(codexHome, "generated_images", sessionId), "Codex", "vygeneroval Codex"),
                ToolSessions.Antigravity => (Path.Combine(home, ".gemini", "antigravity-cli", "brain", sessionId), "Antigravity", "snímek Antigravity"),
                _ => (null, "", ""),
            };
            // A linked folder or file would show (and open) something outside the tool's own folder (agy code review L-12).
            if (folder is null || !Directory.Exists(folder) || Security.LinkGuard.IsLink(folder)) continue;
            IEnumerable<string> files;
            try
            {
                // Antigravity's session folder also holds the whole Chrome profile of its browser (hundreds of icons,
                // measured 2026-11-20: 746 images, 32 of them the agent's own): only the files the agent saved at the
                // top of the folder and of scratch/ count. Codex keeps nothing but its images there.
                var where = pluginId == ToolSessions.Antigravity
                    ? new[] { folder, Path.Combine(folder, "scratch") }.Where(d => Directory.Exists(d) && !Security.LinkGuard.IsLink(d))
                        .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.TopDirectoryOnly))
                    : Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories);
                files = where
                    .Where(f => RepoPaths.ImageExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase) && !Security.LinkGuard.IsLink(f))
                    .OrderBy(File.GetLastWriteTimeUtc).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files)
                Add(new GeneratedImage($"Uzel „{title}“: {what}", Path.GetRelativePath(folder, file).Replace('\\', '/'), file, provider) { StepId = stepId });
        }
        return images;
    }
}
