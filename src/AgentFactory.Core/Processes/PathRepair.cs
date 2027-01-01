namespace AgentFactory.Core.Processes;

/// <summary>
/// Rebuilds PATH the way a normal Windows sign-in would: the machine part, then the user part, every
/// <c>%VAR%</c> expanded, then anything the parent added, without duplicates. Needed because the app relaunched by
/// the MSI after an update (custom action inside the Windows Installer service) got a PATH with the machine part
/// only and its <c>%NVM_SYMLINK%</c> entries unexpanded, so it found no <c>npm</c>, <c>codex</c> or <c>claude</c>
/// (owner, 2026-11-20: "npm.cmd is not recognized", measured from the process's own environment block).
/// </summary>
public static class PathRepair
{
    public static string Merge(string? current, string? machine, string? user, Func<string, string> expand)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? list)
        {
            foreach (var raw in (list ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var entry = expand(raw).Trim();
                if (entry.Length == 0 || entry.Contains('%')) continue; // a variable nobody defines is no directory
                if (seen.Add(entry.TrimEnd('\\', '/'))) result.Add(entry);
            }
        }
        Add(machine);
        Add(user);
        Add(current);
        return string.Join(';', result);
    }

    /// <summary>
    /// The PATH an app started from Finder or the Dock should have on macOS. Such an app gets only launchd's
    /// <c>/usr/bin:/bin:/usr/sbin:/sbin</c>, so it found no <c>claude</c>, <c>npm</c>, <c>codex</c> or <c>agy</c>,
    /// which the user's own terminal finds through the login shell's profile (Homebrew, nvm, <c>~/.local/bin</c>).
    /// The login shell's PATH first, then the usual install folders, then what the process had, without duplicates.
    /// </summary>
    public static string MergeUnix(string? current, string? loginShell, string home)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(IEnumerable<string> entries)
        {
            foreach (var raw in entries)
            {
                var entry = raw.Trim();
                if (entry.Length == 0 || !entry.StartsWith('/')) continue; // a relative entry would search the working folder
                if (seen.Add(entry.TrimEnd('/'))) result.Add(entry);
            }
        }
        Add((loginShell ?? "").Split(':'));
        Add(["/opt/homebrew/bin", "/usr/local/bin", home.TrimEnd('/') + "/.local/bin", home.TrimEnd('/') + "/.npm-global/bin"]);
        Add((current ?? "").Split(':'));
        return string.Join(':', result);
    }

    private const string PathStart = "__AGENTFACTORY_PATH__", PathEnd = "__AGENTFACTORY_END__";

    /// <summary>The PATH between the markers in a login shell's output; profiles may print anything around it.</summary>
    public static string? FromShellOutput(string output)
    {
        var start = output.LastIndexOf(PathStart, StringComparison.Ordinal);
        if (start < 0) return null;
        start += PathStart.Length;
        var end = output.IndexOf(PathEnd, start, StringComparison.Ordinal);
        return end < 0 ? null : output[start..end];
    }

    /// <summary>Asks the user's login shell (interactive, so <c>.zshrc</c> counts too) for its PATH; null when it does not answer in 5 s.</summary>
    private static string? LoginShellPath()
    {
        var shell = Environment.GetEnvironmentVariable("SHELL");
        if (string.IsNullOrEmpty(shell) || !shell.StartsWith('/') || !File.Exists(shell)) shell = OperatingSystem.IsMacOS() ? "/bin/zsh" : "/bin/bash";
        var start = new System.Diagnostics.ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-ilc", $"printf '{PathStart}%s{PathEnd}' \"$PATH\"" }) start.ArgumentList.Add(arg);
        try
        {
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return null;
            process.StandardInput.Close();
            _ = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* it ended meanwhile */ }
                return null;
            }
            return output.Wait(1000) ? FromShellOutput(output.Result) : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Applies <see cref="Merge"/> (Windows) or <see cref="MergeUnix"/> (macOS, Linux) to this process; children started afterwards inherit it.</summary>
    public static void ApplyToThisProcess()
    {
        // Linux too: an app started from the desktop menu gets the session's PATH, without what .bashrc adds (nvm, ~/.local/bin).
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            var merged = MergeUnix(Environment.GetEnvironmentVariable("PATH"), LoginShellPath(),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            if (merged.Length > 0) Environment.SetEnvironmentVariable("PATH", merged);
            return;
        }
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var merged = Merge(
                Environment.GetEnvironmentVariable("PATH"),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
                Environment.ExpandEnvironmentVariables);
            if (merged.Length > 0) Environment.SetEnvironmentVariable("PATH", merged);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            // Keep the inherited PATH; the plugin probes will say what is missing.
        }
    }
}
