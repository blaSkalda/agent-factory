namespace AgentFactory.Core.Processes;

/// <summary>
/// Runs a one-line command in the platform's own shell, without opening a window: Windows PowerShell on
/// Windows, bash (or sh) elsewhere. Output is streamed back to the app, stdin is closed, so a command that would
/// wait for typed input gets end-of-input instead of hanging. Used for installers and browser-based sign-ins.
/// </summary>
public static class SystemShell
{
    public static ProcessSpec Build(string command, string workingDirectory, IReadOnlyDictionary<string, string?>? environment = null) =>
        Build(command, workingDirectory, environment, OperatingSystem.IsWindows(), File.Exists("/bin/bash"));

    public static ProcessSpec Build(
        string command,
        string workingDirectory,
        IReadOnlyDictionary<string, string?>? environment,
        bool windows,
        bool hasBash) =>
        windows
            ? new ProcessSpec(PowerShellPath,
                // No "-ExecutionPolicy Bypass": a -Command string is not a script file, so the policy does not apply,
                // and Bypass in an unsigned exe is one of the patterns that got it quarantined (2026-11-20).
                ["-NoProfile", "-NonInteractive", "-Command", command],
                workingDirectory, null, environment)
            : new ProcessSpec(UnixShell(hasBash), ["-lc", command], workingDirectory, null, environment);

    private static string UnixShell(bool hasBash) => hasBash ? "/bin/bash" : "/bin/sh";

    /// <summary>Full path, so a powershell.exe in the working directory or early on PATH is never picked up (GEM-14).</summary>
    public static string PowerShellPath =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
            : "powershell.exe";

    /// <summary>A command line that runs <paramref name="executable"/> with <paramref name="arguments"/> in this OS's shell.</summary>
    public static string Invoke(string executable, string arguments) => Invoke(executable, arguments, OperatingSystem.IsWindows());

    public static string Invoke(string executable, string arguments, bool windows) =>
        windows
            ? $"& '{PowerShellQuoted(executable)}' {arguments}".TrimEnd()
            : $"'{executable.Replace("'", "'\\''")}' {arguments}".TrimEnd();

    /// <summary>
    /// The inside of a PowerShell single-quoted string: PowerShell also ends such a string at the typographic quotes
    /// U+2018–U+201B, so each of them is doubled like the plain apostrophe (agy code review M-9).
    /// </summary>
    public static string PowerShellQuoted(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length + 4);
        foreach (var c in text)
        {
            sb.Append(c);
            if (c is '\'' or '‘' or '’' or '‚' or '‛') sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Picks the Windows or the Unix flavour of a command for the current OS.</summary>
    public static string ForThisOs(string windows, string unix) => OperatingSystem.IsWindows() ? windows : unix;
}
