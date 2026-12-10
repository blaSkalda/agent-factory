using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Updates;

/// <param name="Sha256">Lower-case hex digest GitHub computed for the asset; null on releases too old to have one.</param>
/// <param name="Size">Expected asset size in bytes from GitHub's release metadata, when reported.</param>
public sealed record AppRelease(Version Version, string Tag, string AssetName, string? Sha256, long? Size = null);

public enum AppUpdateState
{
    /// <summary>Not an installed copy (running from source), or switched off.</summary>
    Disabled,
    UpToDate,
    /// <summary>A newer MSI is downloaded and verified; it installs when the app closes.</summary>
    Ready,
    Failed,
}

public sealed record AppUpdateCheck(AppUpdateState State, string Detail, AppRelease? Release = null, string? InstallerPath = null);

/// <summary>
/// Finds and downloads a newer Agent Factory MSI from the GitHub Releases of the (private) repository. Goes through
/// the user's signed-in <c>gh</c>, so the app never holds a GitHub token. <c>installer/release.ps1</c> publishes.
/// </summary>
public sealed class AppUpdater(IProcessRunner runner, string? gh, Version current, string downloadDirectory, string repository = AppUpdater.Repository)
{
    public const string Repository = "blaSkalda/agent-factory";
    public static readonly TimeSpan Interval = TimeSpan.FromHours(4);

    /// <summary>Never throws for a file-system problem (locked or inaccessible download folder): that is a failed check.</summary>
    public async Task<AppUpdateCheck> CheckAsync(CancellationToken ct)
    {
        try
        {
            return await CheckCoreAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(AppUpdateState.Failed, $"aktualizace aplikace: {ex.Message}");
        }
    }

    private async Task<AppUpdateCheck> CheckCoreAsync(CancellationToken ct)
    {
        if (gh is null) return new(AppUpdateState.Failed, "GitHub CLI (gh) není nainstalované, aktualizace aplikace nejde stáhnout.");

        var view = await RunGhAsync(["release", "view", "--repo", repository, "--json", "tagName,assets"], ct);
        if (view.ExitCode != 0)
        {
            var error = (view.StdErr + view.StdOut).Trim();
            if (error.Contains("release not found", StringComparison.OrdinalIgnoreCase))
                return new(AppUpdateState.UpToDate, $"verze {current} (na GitHubu zatím není žádné vydání)");
            if (error.Contains("auth login", StringComparison.OrdinalIgnoreCase))
                return new(AppUpdateState.Failed, "gh není přihlášené (gh auth login).");
            return new(AppUpdateState.Failed, "gh: " + FirstLine(error));
        }

        if (ParseRelease(view.StdOut) is not { } release)
            return new(AppUpdateState.Failed, "poslední vydání na GitHubu nemá MSI.");
        if (release.Version <= current)
            return new(AppUpdateState.UpToDate, $"verze {current} je nejnovější");

        Directory.CreateDirectory(downloadDirectory);
        var path = Path.Combine(downloadDirectory, release.AssetName);
        if (!CanReuse(path, release))
        {
            // Stage into a dedicated temp directory so an interrupted download never leaves a truncated MSI at path.
            var staging = Path.Combine(downloadDirectory, ".download-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                var staged = Path.Combine(staging, release.AssetName);
                var download = await RunGhAsync(
                    ["release", "download", release.Tag, "--repo", repository, "--pattern", release.AssetName, "--dir", staging, "--clobber"], ct);
                if (download.ExitCode != 0 || !File.Exists(staged))
                    return new(AppUpdateState.Failed, $"stažení verze {release.Version} se nepovedlo: {FirstLine(download.StdErr + download.StdOut)}", release);
                if (VerifyDownloaded(staged, release) is { } verifyError)
                    return new(AppUpdateState.Failed, verifyError, release);
                File.Move(staged, path, overwrite: true);
            }
            finally
            {
                TryDeleteDirectory(staging);
            }
        }

        foreach (var old in Directory.EnumerateFiles(downloadDirectory, "*.msi").Where(f => !string.Equals(f, path, StringComparison.OrdinalIgnoreCase)))
            TryDelete(old);
        return new(AppUpdateState.Ready, $"verze {release.Version} je stažená a nainstaluje se při zavření aplikace", release, path);
    }

    /// <summary>The newest release's version and MSI asset from <c>gh release view --json tagName,assets</c>.</summary>
    public static AppRelease? ParseRelease(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Str(root, "tagName") is not { } tag || ParseTag(tag) is not { } version) return null;
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object) continue;
                var name = Str(asset, "name");
                // A plain file name of our own shape: it becomes a path and a gh --pattern glob (audit GEM-06).
                if (name is null || !IsAssetName(name)) continue;
                var digest = Str(asset, "digest"); // null on releases too old to have one
                var sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                    ? digest["sha256:".Length..].ToLowerInvariant()
                    : null;
                long? size = asset.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetInt64(out var bytes) && bytes > 0
                    ? bytes
                    : null;
                return new AppRelease(version, tag, name, sha, size);
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>"v0.0.4" or "0.0.4" → 0.0.4; anything else (spaces, "vv1.2", text) → null: the tag goes to gh (agy code review M-5).</summary>
    public static Version? ParseTag(string? tag) =>
        tag is not null && System.Text.RegularExpressions.Regex.IsMatch(tag, @"^[vV]?\d+(\.\d+){1,3}$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1))
        && Version.TryParse(tag.TrimStart('v', 'V'), out var v) ? v : null;

    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>An already downloaded MSI is reused only when it has a digest and matches it; without a digest we always re-download.</summary>
    private static bool CanReuse(string path, AppRelease release) =>
        release.Sha256 is not null && File.Exists(path) && Sha256(path) == release.Sha256;

    /// <summary>
    /// The download must match GitHub's sha256 digest. A release without a digest is refused instead of trusting
    /// the size from the same metadata: the MSI installs silently, so "looks complete" is not enough (C-02, GEM-03).
    /// </summary>
    private static string? VerifyDownloaded(string path, AppRelease release)
    {
        if (new FileInfo(path).Length == 0)
            return $"stažená verze {release.Version} je prázdná, smazáno.";
        if (release.Sha256 is null)
            return $"vydání {release.Version} nemá na GitHubu kontrolní součet; bez něj se aplikace neaktualizuje.";
        if (Sha256(path) != release.Sha256) return $"stažená verze {release.Version} nesedí s kontrolním součtem z GitHubu, smazáno.";
        return SamePublisher(path) ? null : $"stažená verze {release.Version} není podepsaná stejným vydavatelem jako tahle aplikace; neinstaluje se.";
    }

    /// <summary>
    /// A signed app installs only an MSI signed by the same publisher: GitHub's digest is computed from whatever was
    /// uploaded, so it proves an intact download, not who built it (agy code review H-11, open since C-02). While the
    /// running app is unsigned there is nothing to compare and the digest alone decides, as before.
    /// </summary>
    public static bool SamePublisher(string msiPath, string? runningExe = null)
    {
        var reference = runningExe ?? Environment.ProcessPath;
        // Only the app's own exe is the reference (a test host or `dotnet` is signed by Microsoft, not by us).
        if (!string.Equals(Path.GetFileNameWithoutExtension(reference), "AgentFactory", StringComparison.OrdinalIgnoreCase)) return true;
        var mine = Security.Authenticode.PublisherOf(reference);
        return mine is null || Security.Authenticode.PublisherOf(msiPath) == mine;
    }

    /// <summary>True when the file still matches the release right before it is installed (C-14, GEM-03).</summary>
    public static bool StillMatches(string path, AppRelease release)
    {
        try { return release.Sha256 is not null && File.Exists(path) && Sha256(path) == release.Sha256 && SamePublisher(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static bool IsAssetName(string name) =>
        name.Length <= 100 && name.StartsWith("AgentFactory-", StringComparison.Ordinal)
        && name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') && !name.Contains("..");

    private async Task<ProcessResult> RunGhAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            // GH_PROMPT_DISABLED: never wait for typed input; the app has no console.
            return await runner.RunAsync(
                new ProcessSpec(gh!, arguments, AgentFactory.Core.Security.PrivateTemp.Folder("probe"), null, new Dictionary<string, string?> { ["GH_PROMPT_DISABLED"] = "1" }),
                null, null, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProcessResult(-1, "", "gh nedoběhlo do 10 minut");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new ProcessResult(-1, "", ex.Message);
        }
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "neznámá chyba";

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort cleanup of a downloaded installer */ }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort cleanup of an old download folder */ }
    }
}

/// <summary>
/// Installs a downloaded MSI when the app closes: the app starts a silent per-user <c>msiexec</c> directly (the MSI's
/// MajorUpgrade replaces the old version, no admin prompt), and the MSI starts the new version on request. The next
/// launch reads the outcome from the attempt file and the installer's own log next to the MSI.
/// </summary>
public static partial class AppInstall
{
    public const string AttemptFile = "install-attempt.txt";
    public const string LogFile = "install.log";

    /// <summary>Self-update only touches the copy the MSI installed, never a build run from source.</summary>
    public static bool IsInstalledCopy(string? processPath, string localAppData)
    {
        if (string.IsNullOrEmpty(processPath)) return false;
        var installDir = Path.TrimEndingDirectorySeparator(Path.Combine(localAppData, "Programs", "AgentFactory"));
        var dir = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(processPath)) ?? "");
        return string.Equals(dir, installDir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Arguments for <c>msiexec.exe</c>, started directly by the closing app (no script host in between): a per-user
    /// install with a verbose log and Windows Installer's own small progress window (<c>/qb!-</c>: basic UI, no
    /// cancel button, no closing dialog). Until 0.0.10 it was fully silent (<c>/qn</c>); on 2026-11-20 one update sat
    /// 3 minutes in InstallValidate on the owner's PC with nothing on screen, so "Restartovat" looked broken. The same
    /// update reproduced on a test product took 2-3 s either way. <c>MSIRMSHUTDOWN=1</c> lets Restart Manager close this app if it
    /// is still finishing when the installer reaches the exe; <c>RELAUNCH=1</c> makes the MSI start the new version
    /// itself when it is done (custom action in installer/Package.wxs). Replaced a hidden PowerShell with
    /// <c>-EncodedCommand</c> on 2026-11-20, a pattern antivirus heuristics treat as malicious.
    /// </summary>
    public static IReadOnlyList<string> MsiexecArguments(string msiPath, string folder, bool relaunch)
    {
        var args = new List<string> { "/i", msiPath, "/qb!-", "/norestart", "MSIRMSHUTDOWN=1", "/l*v", Path.Combine(folder, LogFile) };
        if (relaunch) args.Add("RELAUNCH=1");
        return args;
    }

    /// <summary>The installer's own result from its verbose log ("MainEngineThread is returning 1603"); null if absent.</summary>
    public static int? ExitCodeFromLog(string logPath)
    {
        try
        {
            if (!File.Exists(logPath)) return null;
            var matches = ReturningRegex().Matches(File.ReadAllText(logPath));
            return matches.Count > 0 && int.TryParse(matches[^1].Groups[1].Value, out var code) ? code : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"MainEngineThread is returning (\d+)")]
    private static partial System.Text.RegularExpressions.Regex ReturningRegex();

    /// <summary>
    /// How long the install took, from the log's "Verbose logging started/stopped" lines (times only: the date's
    /// format follows the user's locale); null when either is missing.
    /// </summary>
    public static TimeSpan? DurationFromLog(string logPath)
    {
        try
        {
            if (!File.Exists(logPath)) return null;
            var text = File.ReadAllText(logPath);
            var started = LoggingRegex().Matches(text).FirstOrDefault(m => m.Groups[1].Value == "started");
            var stopped = LoggingRegex().Matches(text).LastOrDefault(m => m.Groups[1].Value == "stopped");
            if (started is null || stopped is null
                || !TimeSpan.TryParse(started.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture, out var from)
                || !TimeSpan.TryParse(stopped.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture, out var to))
                return null;
            var duration = to - from;
            return duration < TimeSpan.Zero ? duration + TimeSpan.FromDays(1) : duration; // across midnight
        }
        catch (IOException)
        {
            return null;
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"=== Verbose logging (started|stopped): \S+\s+(\d{1,2}:\d{2}:\d{2})")]
    private static partial System.Text.RegularExpressions.Regex LoggingRegex();

    /// <summary>Longer than this and the next launch says so: a normal update takes seconds.</summary>
    public static readonly TimeSpan SlowInstall = TimeSpan.FromSeconds(60);

    /// <summary>Remembers which version is being installed, so the next launch can say whether it worked.</summary>
    public static void RecordAttempt(string folder, Version version)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, AttemptFile), version.ToString());
        var log = Path.Combine(folder, LogFile);
        if (File.Exists(log)) File.Delete(log); // the outcome must come from this attempt's log
    }

    /// <summary>
    /// What happened to the last automatic install, for the status line; null when none was attempted. Clears the
    /// record, so each outcome is reported once.
    /// </summary>
    public static string? ReadOutcome(string folder, Version current)
    {
        var attempt = Path.Combine(folder, AttemptFile);
        if (!File.Exists(attempt)) return null;
        try
        {
            var attempted = Version.TryParse(File.ReadAllText(attempt).Trim(), out var v) ? v : null;
            var log = Path.Combine(folder, LogFile);
            var exitCode = ExitCodeFromLog(log)?.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var duration = DurationFromLog(log);
            File.Delete(attempt);
            if (attempted is null) return null;
            var slow = duration is { } d && d > SlowInstall
                ? $" Instalace trvala {(int)d.TotalMinutes} min {d.Seconds} s: Windows Installer čekal při kontrole souborů (log: {log})."
                : "";
            return current >= attempted
                ? $"Agent Factory aktualizována na verzi {current}.{slow}"
                : $"Automatická instalace verze {attempted} se nepovedla (msiexec {exitCode ?? "nedoběhl"}; log: {log}).";
        }
        catch (IOException)
        {
            return null;
        }
    }
}
