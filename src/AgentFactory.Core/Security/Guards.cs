using System.Text.RegularExpressions;

namespace AgentFactory.Core.Security;

/// <summary>
/// Values that end up as command-line arguments of the agent CLIs (model, mode, session id). They come from a plan
/// an AI proposed, from saved files or from a tool's own output, so they are untrusted. Security audit 2026-11-20
/// (Claude C-03, Gemini GEM-01): a <c>.cmd</c> shim runs through <c>cmd.exe</c>, where <c>&amp;</c> in a model
/// name would start a second command, and a value starting with <c>-</c> would be read as an option.
/// </summary>
public static partial class CliArgs
{
    /// <summary>Letters, digits and <c>. _ : / @ + -</c>, not starting with <c>-</c>, at most 128 characters.</summary>
    public static bool IsSafe(string? value) => value is not null && SafeRegex().IsMatch(value);

    /// <summary>The value itself when safe; otherwise the call fails before any process starts.</summary>
    public static string Value(string value, string what) =>
        IsSafe(value) ? value : throw new InvalidOperationException($"Neplatná hodnota pro {what}: „{Shorten(value)}“ (povolená jsou písmena, číslice a . _ : / @ + -).");

    /// <summary>Characters <c>cmd.exe</c> interprets even inside quotes (the "BatBadBut" class).</summary>
    public static bool HasCmdMetacharacters(string value) => value.AsSpan().IndexOfAny(CmdMeta) >= 0;

    private static readonly System.Buffers.SearchValues<char> CmdMeta = System.Buffers.SearchValues.Create("&|<>^%\"\r\n!");

    private static string Shorten(string value) => value.Length <= 40 ? value : value[..40] + "…";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:/@+\-]{0,127}$")]
    private static partial Regex SafeRegex();
}

/// <summary>
/// The environment agents start with. They inherit the app's environment, and with it API keys and tokens they do not
/// need; anything they run in the repository (a build, an npm script) could read them (audit C-08, GEM-09). Each key
/// is removed for the child only; the app keeps it.
/// </summary>
public static class AgentEnvironment
{
    /// <summary>Never needed by any agent.</summary>
    public static readonly string[] Always =
    [
        "OPENAI_API_KEY", "CODEX_API_KEY", "GEMINI_API_KEY", "GOOGLE_API_KEY", "GH_TOKEN", "GITHUB_TOKEN", "NPM_TOKEN",
        "XAI_API_KEY", // Grok's: set again for grok alone when the user gave one (GrokCli.Environment)
        "AGENTFACTORY_SIGN_PFX", "AGENTFACTORY_SIGN_PFX_PASSWORD",
    ];

    /// <summary>Claude's own credentials: removed for every tool except Claude Code (whose overrides handle them).</summary>
    public static readonly string[] AnthropicOnly = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN"];

    /// <summary>Overrides for a non-Claude agent (agy, Codex): every sensitive variable removed.</summary>
    public static Dictionary<string, string?> ForOtherTool() =>
        Always.Concat(AnthropicOnly).ToDictionary(name => name, _ => (string?)null);

    /// <summary>Adds the removals to an existing override set (Claude's), without touching what it sets itself.</summary>
    public static Dictionary<string, string?> Merge(Dictionary<string, string?> overrides)
    {
        foreach (var name in Always) overrides.TryAdd(name, null);
        return overrides;
    }
}

/// <summary>Removes what looks like an API key or token from text that gets stored (run logs), audit GEM-09.</summary>
public static partial class SecretRedactor
{
    public static string Redact(string text) => string.IsNullOrEmpty(text) ? text : SecretRegex().Replace(text, "[skryto]");

    [GeneratedRegex(@"(sk-(?:ant-|proj-|live-)?[A-Za-z0-9_\-]{16,}|AIza[0-9A-Za-z_\-]{30,}|gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,}|(?<=Bearer\s)[A-Za-z0-9._\-]{20,})")]
    private static partial Regex SecretRegex();
}

/// <summary>Folders and links the factory must not follow (audit C-04, GEM-05).</summary>
public static class LinkGuard
{
    /// <summary>
    /// True for an absolute http(s) address, the only kind the app hands to the shell: with UseShellExecute a file
    /// path or another scheme would start a program (GEM-14). Links in agent-written markdown pass through here too.
    /// </summary>
    public static bool IsWebLink(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";

    /// <summary>
    /// True when <paramref name="fullPath"/> or any existing folder between it and <paramref name="root"/> is a
    /// symbolic link or junction: a lexical "inside the repository" check says nothing about where it really leads.
    /// </summary>
    public static bool CrossesLink(string root, string fullPath)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var current = Path.GetFullPath(fullPath);
        while (current.Length > rootFull.Length)
        {
            if (IsLink(current)) return true;
            current = Path.GetDirectoryName(current) ?? rootFull;
        }
        return false;
    }

    public static bool IsLink(string path)
    {
        try
        {
            // The attributes of the entry itself: a link whose target is gone (a dangling junction) still has them,
            // while Directory.Exists and FileInfo.Exists both said "nothing here" (agy code review M-3).
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return true;
            var info = Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
            return info.LinkTarget is not null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false; // nothing at all there
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // cannot tell: treat as unsafe
        }
    }
}

/// <summary>
/// A temp folder only this user can use: under %LOCALAPPDATA% (and mode 0700 elsewhere), not the shared
/// <c>/tmp/agent-factory</c> another local user could prepare in advance (audit GEM-12).
/// </summary>
public static class PrivateTemp
{
    public static string Folder(string name)
    {
        // Callers pass constants; a name with a separator or ".." would leave the private folder (agy code review L-17).
        if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException($"Neplatné jméno dočasné složky: {name}", nameof(name));
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentFactory", "tmp");
        var path = Path.Combine(root, name);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
