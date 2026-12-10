using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Plugins;

/// <summary>
/// Installs Claude Code and Antigravity the way their official Windows scripts do, but natively: the app downloads
/// the vendor's manifest, then the binary, checks it against the manifest's hash, and runs the binary's own
/// <c>install</c>. Replaced <c>irm https://… | iex</c> on 2026-11-20: a shell pipe that downloads and executes a
/// script, compiled into an unsigned exe, is what got AgentFactory.exe quarantined by Bitdefender. Steps
/// mirror the vendors' install.ps1 as read that day; on macOS/Linux the plugins link to the vendors' guides instead.
/// </summary>
public static partial class NativeInstall
{
    public const string TaskId = "install";
    public const string ClaudeBaseUrl = "https://downloads.claude.ai/claude-code-releases";
    public const string AgyBaseUrl = "https://antigravity-cli-auto-updater-974169037036.us-central1.run.app";

    /// <summary>
    /// Downloads of vendor binaries (redirects allowed, unlike the API client that carries keys). Plugins use it;
    /// tests pass their own client.
    /// </summary>
    public static readonly HttpClient DownloadClient = new() { Timeout = TimeSpan.FromMinutes(15) };

    /// <summary>Hosts agy's manifest may send the binary from (it was storage.googleapis.com on 2026-11-20; audit GEM-07).</summary>
    public static bool IsGoogleHost(string host) =>
        host.Equals("storage.googleapis.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".googleusercontent.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase);

    public static bool Supported => OperatingSystem.IsWindows();

    private static bool Arm64 => RuntimeInformation.OSArchitecture == Architecture.Arm64;

    /// <summary>
    /// Claude Code: <c>{base}/latest</c> gives the version, <c>{base}/{v}/manifest.json</c> the sha256 per platform,
    /// <c>{base}/{v}/{platform}/claude.exe</c> the binary, then <c>claude.exe install latest</c> sets up the launcher
    /// in <c>~/.local/bin</c>. Returns null on success, otherwise the reason.
    /// </summary>
    public static async Task<string?> ClaudeAsync(
        HttpClient http, IProcessRunner runner, string downloadDirectory, Action<string> output, CancellationToken ct,
        string baseUrl = ClaudeBaseUrl, bool? arm64 = null, Func<string, string?>? verifySigner = null)
    {
        var platform = arm64 ?? Arm64 ? "win32-arm64" : "win32-x64";
        try
        {
            var version = (await http.GetStringAsync($"{baseUrl}/latest", ct)).Trim();
            if (!VersionRegex().IsMatch(version))
                return "Server Claude Code nevrátil platnou verzi (nedostupný, nebo nepodporovaná oblast).";
            output($"Claude Code {version} ({platform}): stahuji manifest…");

            using var manifest = JsonDocument.Parse(await http.GetStringAsync($"{baseUrl}/{version}/manifest.json", ct));
            var checksum = manifest.RootElement.TryGetProperty("platforms", out var platforms)
                           && platforms.TryGetProperty(platform, out var entry)
                           && entry.TryGetProperty("checksum", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString()!
                : null;
            if (checksum is null) return $"Manifest Claude Code neobsahuje platformu {platform}.";

            Directory.CreateDirectory(downloadDirectory);
            var binary = Path.Combine(downloadDirectory, $"claude-{version}-{platform}.exe");
            output("Stahuji claude.exe…");
            var error = await DownloadVerifiedAsync(http, $"{baseUrl}/{version}/{platform}/claude.exe", binary, checksum, HashAlgorithmName.SHA256, ct);
            if (error is not null) return error;
            // The hash comes from the same server as the binary: the vendor's signature is the independent check.
            if ((verifySigner ?? (p => Security.Authenticode.VerifyPublisher(p, "Anthropic, PBC")))(binary) is { } signatureError)
            {
                TryDelete(binary);
                return signatureError;
            }
            output("Kontrolní součet i podpis Anthropicu sedí. Spouštím claude install…");
            try
            {
                // The same cleaned environment as every Claude run: no other tool's keys, no parent Claude Code session
                // (agy code review M-6; agy's install already had its own).
                var environment = Security.AgentEnvironment.Merge(Claude.ClaudeCli.EnvironmentOverrides(Environment.GetEnvironmentVariables().Keys.Cast<string>()));
                var result = await runner.RunAsync(new ProcessSpec(binary, ["install", "latest"], downloadDirectory, null, environment), output, output, ct);
                return result.ExitCode == 0 ? null : $"claude install skončil s kódem {result.ExitCode}.";
            }
            finally
            {
                TryDelete(binary);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception or InvalidOperationException
                                       or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return $"Instalace Claude Code se nepovedla: {ex.Message}";
        }
    }

    /// <summary>
    /// Antigravity: <c>{base}/manifests/{platform}.json</c> gives <c>url</c> and <c>sha512</c>; the binary goes to
    /// <c>%LOCALAPPDATA%\agy\bin\agy.exe</c>, then <c>agy install</c> sets up PATH (its failure is only a warning,
    /// as in the official script). An existing agy is left alone: it updates itself.
    /// </summary>
    public static async Task<string?> AgyAsync(
        HttpClient http, IProcessRunner runner, string targetDirectory, string stagingDirectory, Action<string> output,
        CancellationToken ct, string baseUrl = AgyBaseUrl, bool? arm64 = null, Func<string, string?>? verifySigner = null)
    {
        var platform = arm64 ?? Arm64 ? "windows_arm64" : "windows_amd64";
        var target = Path.Combine(targetDirectory, "agy.exe");
        if (File.Exists(target))
        {
            output($"agy už je nainstalované v {target}.");
            return null;
        }
        try
        {
            output($"Antigravity CLI ({platform}): stahuji manifest…");
            using var manifest = JsonDocument.Parse(await http.GetStringAsync($"{baseUrl}/manifests/{platform}.json", ct));
            var root = manifest.RootElement;
            string? Str(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v)
                                        && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var url = Str("url");
            var sha512 = Str("sha512");
            if (url is null || sha512 is null || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return "Manifest Antigravity CLI je neúplný (chybí https adresa nebo sha512).";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsGoogleHost(uri.Host))
                return $"Manifest Antigravity CLI odkazuje mimo Google ({(uri?.Host ?? url)}); nic se nestáhlo.";

            Directory.CreateDirectory(stagingDirectory);
            var staged = Path.Combine(stagingDirectory, "agy.exe");
            output($"Stahuji agy {Str("version") ?? ""}…".Replace("  ", " "));
            var error = await DownloadVerifiedAsync(http, url, staged, sha512, HashAlgorithmName.SHA512, ct);
            if (error is not null) return error;

            Directory.CreateDirectory(targetDirectory);
            if ((verifySigner ?? (p => Security.Authenticode.VerifyPublisher(p, "Google LLC")))(staged) is { } signatureError)
            {
                TryDelete(staged);
                return signatureError;
            }
            File.Copy(staged, target, overwrite: true);
            TryDelete(staged);
            output($"Kontrolní součet sedí, agy je v {target}. Spouštím agy install…");
            try
            {
                var result = await runner.RunAsync(new ProcessSpec(target, ["install"], targetDirectory, null, Security.AgentEnvironment.ForOtherTool()), output, output, ct);
                if (result.ExitCode != 0) output($"agy install skončil s kódem {result.ExitCode}; agy samotné je nainstalované.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                output($"agy install se nespustil ({ex.Message}); agy samotné je nainstalované.");
            }
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException
                                       or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return $"Instalace Antigravity CLI se nepovedla: {ex.Message}";
        }
    }

    /// <summary>
    /// Downloads into a temporary file next to <paramref name="path"/> and moves it there only when its hash
    /// matches; an interrupted or failed download never leaves a file behind (audit GEM-07).
    /// </summary>
    /// <summary>The largest binary the app downloads (agy.exe was 225 MB on 2026-11-20).</summary>
    public const long MaxDownloadBytes = 1024L * 1024 * 1024;

    public static async Task<string?> DownloadVerifiedAsync(
        HttpClient http, string url, string path, string expectedHex, HashAlgorithmName algorithm, CancellationToken ct)
    {
        var part = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!response.IsSuccessStatusCode) return $"Stažení {url} selhalo: HTTP {(int)response.StatusCode}.";
                if (response.Content.Headers.ContentLength > MaxDownloadBytes)
                    return $"Soubor z {url} je větší než {MaxDownloadBytes / (1024 * 1024)} MB; nic se nestáhlo.";
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var file = File.Create(part);
                // Bounded even when the server sends no length (agy code review M-7; agy.exe was 225 MB).
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > MaxDownloadBytes) return $"Soubor z {url} je větší než {MaxDownloadBytes / (1024 * 1024)} MB; stahování přerušeno.";
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            string actual;
            await using (var stream = File.OpenRead(part))
                actual = Convert.ToHexStringLower(algorithm == HashAlgorithmName.SHA512
                    ? await SHA512.HashDataAsync(stream, ct)
                    : await SHA256.HashDataAsync(stream, ct));
            if (!string.Equals(actual, expectedHex.Trim(), StringComparison.OrdinalIgnoreCase))
                return "Kontrolní součet staženého souboru nesedí s manifestem; soubor smazán, nic se neinstalovalo.";
            File.Move(part, path, overwrite: true);
            return null;
        }
        finally
        {
            TryDelete(part);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the temp download is in the private folder; it is overwritten next time */ }
    }

    /// <summary>A whole version and nothing after it: the value becomes part of a URL and a file name (C-06, GEM-02).</summary>
    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.]+)?$")]
    private static partial Regex VersionRegex();
}
