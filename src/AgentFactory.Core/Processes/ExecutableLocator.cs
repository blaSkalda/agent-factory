using System.Text.RegularExpressions;

namespace AgentFactory.Core.Processes;

/// <summary>
/// Finds CLI tools on PATH. npm installs tools as <c>.cmd</c> shims; when a shim just forwards to a native
/// <c>.exe</c> (Claude Code does), we run that exe directly so arguments never pass through cmd.exe quoting.
/// </summary>
public static partial class ExecutableLocator
{
    public static string? Find(string name, IEnumerable<string>? extraDirectories = null)
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.Trim('"')) // Windows allows quoted entries (agy code review L-15)
            .Where(d => d.Length > 0)
            .Concat(extraDirectories ?? []);
        var extensions = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat" } : new[] { "" };

        foreach (var dir in dirs)
        {
            foreach (var ext in extensions)
            {
                string candidate;
                try { candidate = Path.Combine(dir, name + ext); }
                catch (ArgumentException) { continue; }
                if (!File.Exists(candidate)) continue;

                if (ext is ".cmd" or ".bat")
                {
                    string content;
                    try { content = File.ReadAllText(candidate); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return candidate; // locked (an npm install running) or unreadable: the shim itself still runs
                    }
                    var target = ResolveShimTarget(candidate, content);
                    if (target is not null && File.Exists(target)) return target;
                }
                return candidate;
            }
        }
        return null;
    }

    /// <summary>
    /// Extracts the forwarded exe from an npm-style shim (<c>"%dp0%\...\tool.exe" %*</c>), or null. Only an exe
    /// with the shim's own name counts: an ordinary npm shim for a JavaScript tool also mentions
    /// <c>"%dp0%\node.exe"</c>, and running that with the tool's arguments starts Node instead of the tool
    /// (seen 2026-11-19: <c>codex login status</c> became <c>node login status</c>, "cjs/loader" error).
    /// </summary>
    public static string? ResolveShimTarget(string shimPath, string shimContent)
    {
        var toolName = Path.GetFileNameWithoutExtension(shimPath);
        var dir = Path.GetDirectoryName(shimPath) ?? "";
        foreach (Match match in ShimExeRegex().Matches(shimContent))
        {
            var relative = match.Groups["rel"].Value.TrimStart('\\', '/');
            if (!string.Equals(Path.GetFileNameWithoutExtension(relative), toolName, StringComparison.OrdinalIgnoreCase)) continue;
            try { return Path.GetFullPath(Path.Combine(dir, relative)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; } // a broken shim (agy review L-15)
        }
        return null;
    }

    [GeneratedRegex(@"""%(?:~)?dp0%?(?<rel>[^""]+?\.exe)""", RegexOptions.IgnoreCase)]
    private static partial Regex ShimExeRegex();
}
