using System.Diagnostics;
using System.Globalization;

namespace AgentFactory.Core.Browser;

/// <summary>
/// Browsers the factory starts for nodes that need one (owner, 2026-11-21: a Claude playtest node started its own
/// headless Chrome with sound on; music played, the owner could neither see that browser nor turn it off). The node gets
/// the address of a browser the factory owns: muted until the user turns the sound on in the app (<see cref="BrowserSound"/>,
/// 2026-11-22), and reachable for the app's live view and console over the Chrome DevTools Protocol. One per node, kept
/// until the run ends so fix rounds can use it too.
/// </summary>
public interface INodeBrowsers
{
    /// <summary>The DevTools address (http://127.0.0.1:port) of the node's browser, started on first use; null when no browser could start.</summary>
    Task<string?> StartAsync(string stepId, CancellationToken ct);

    /// <summary>Ends every browser of the run.</summary>
    void StopAll();

    /// <summary>Whether the node's browser can be unmuted (false: it runs with <c>--mute-audio</c>, or there is none).</summary>
    bool HasSoundSwitch(string stepId) => false;

    /// <summary>Turns the node's sound off or on; the muted state the browser reports, or null when it cannot be switched.</summary>
    Task<bool?> SetMutedAsync(string stepId, bool muted, CancellationToken ct) => Task.FromResult<bool?>(null);
}

/// <summary>
/// Headless Chrome (or Edge) with a private profile and a DevTools port chosen by the browser. Its tabs start muted and the
/// app can turn the sound on (<see cref="BrowserSound"/>); a browser where that switch cannot be loaded is started again
/// with <c>--mute-audio</c>, so a failure never means sound nobody can turn off.
/// </summary>
public sealed class ChromeBrowsers(string? executable = null) : INodeBrowsers, IDisposable
{
    private sealed record Running(Process Process, string Url, string Profile, BrowserSound? Sound);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Running> _running = [];
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly SemaphoreSlim _starting = new(1, 1);
    private bool _stopped;

    public static string? FindBrowser() => Candidates().FirstOrDefault(File.Exists);

    private static string[] Candidates()
    {
        if (OperatingSystem.IsMacOS())
            return ["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"];
        if (!OperatingSystem.IsWindows())
            return ["/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser", "/usr/bin/microsoft-edge"];
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return
        [
            Path.Combine(programFiles, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(programFilesX86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(programFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(programFiles, "Microsoft", "Edge", "Application", "msedge.exe"),
        ];
    }

    /// <summary>
    /// The browser's own arguments: no window, a private profile, a free DevTools port on localhost only. With the sound
    /// switch: extensions may be loaded over DevTools (only the factory's sound extension is; the agent could do as much
    /// through DevTools anyway) and pages may play media without a click, so a game's music and a video start as they
    /// would for a player. Without it: <c>--mute-audio</c>, no sound at all.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string profile, bool soundSwitch = true) =>
    [
        "--headless=new",
        .. soundSwitch ? (string[])["--enable-unsafe-extension-debugging", "--autoplay-policy=no-user-gesture-required"] : ["--mute-audio"],
        "--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0",
        $"--user-data-dir={profile}", "--no-first-run", "--no-default-browser-check", "--hide-scrollbars", "about:blank",
    ];

    /// <summary>The port the browser chose, from the first line of its <c>DevToolsActivePort</c> file.</summary>
    public static int? PortFrom(string? activePortFile)
    {
        var first = activePortFile?.Split('\n', 2)[0].Trim();
        return int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536 ? port : null;
    }

    public async Task<string?> StartAsync(string stepId, CancellationToken ct)
    {
        // One start at a time: two calls for one node would otherwise both launch a browser, and the second would
        // replace the first without stopping it (agy code review M-13).
        await _starting.WaitAsync(ct);
        try { return await StartLockedAsync(stepId, ct); }
        finally { _starting.Release(); }
    }

    private async Task<string?> StartLockedAsync(string stepId, CancellationToken ct)
    {
        Running? crashed = null;
        lock (_lock)
        {
            if (_running.TryGetValue(stepId, out var known))
            {
                if (!known.Process.HasExited) return known.Url;
                _running.Remove(stepId);
                crashed = known;
            }
        }
        if (crashed is not null) Stop(crashed); // its profile folder and sound connection go with it
        var exe = executable ?? FindBrowser();
        if (exe is null || !Flow.FlowContext.IsSafeId(stepId)) return null;

        if (await LaunchAsync(exe, stepId, soundSwitch: true, ct) is { } started)
        {
            var sound = new BrowserSound();
            try
            {
                await sound.StartAsync(started.Url, _http, ct);
                return Keep(stepId, started with { Sound = sound });
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or System.Net.WebSockets.WebSocketException
                                           or IOException or TaskCanceledException or TimeoutException or System.Text.Json.JsonException)
            {
                // No sound switch (an older Chrome or an Edge without Extensions.loadUnpacked): start it muted for good.
                await sound.DisposeAsync();
                Stop(started);
                ct.ThrowIfCancellationRequested();
            }
        }
        return await LaunchAsync(exe, stepId, soundSwitch: false, ct) is { } muted ? Keep(stepId, muted) : null;
    }

    private string? Keep(string stepId, Running running)
    {
        lock (_lock)
        {
            if (!_stopped)
            {
                _running[stepId] = running;
                return running.Url;
            }
        }
        Stop(running); // the run ended while this browser started: nobody would stop it later
        return null;
    }

    private static async Task<Running?> LaunchAsync(string exe, string stepId, bool soundSwitch, CancellationToken ct)
    {
        var profile = Path.Combine(Security.PrivateTemp.Folder("browsers"), $"{stepId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(profile);
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in Arguments(profile, soundSwitch)) psi.ArgumentList.Add(arg);
        var process = Process.Start(psi);
        if (process is null) return null;

        var portFile = Path.Combine(profile, "DevToolsActivePort");
        try
        {
            for (var i = 0; i < 100 && !process.HasExited; i++)
            {
                string? text = null;
                try { if (File.Exists(portFile)) text = await File.ReadAllTextAsync(portFile, ct); }
                catch (IOException) { /* the browser is still writing it */ }
                if (PortFrom(text) is { } port)
                    return new Running(process, $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}", profile, null);
                await Task.Delay(100, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Canceled while the browser started: it must not stay behind with its profile (agy code review H-12).
            Stop(new Running(process, "", profile, null));
            throw;
        }
        Stop(new Running(process, "", profile, null));
        return null;
    }

    public bool HasSoundSwitch(string stepId)
    {
        lock (_lock) return _running.TryGetValue(stepId, out var running) && running.Sound is not null && !running.Process.HasExited;
    }

    public async Task<bool?> SetMutedAsync(string stepId, bool muted, CancellationToken ct)
    {
        BrowserSound? sound;
        lock (_lock) sound = _running.TryGetValue(stepId, out var running) && !running.Process.HasExited ? running.Sound : null;
        return sound is null ? null : await sound.SetMutedAsync(muted, ct);
    }

    public void StopAll()
    {
        List<Running> all;
        lock (_lock)
        {
            _stopped = true;
            all = [.. _running.Values];
            _running.Clear();
        }
        foreach (var running in all) Stop(running);
    }

    public void Dispose()
    {
        StopAll();
        _http.Dispose();
        _starting.Dispose();
    }

    private static void Stop(Running running)
    {
        var (process, _, profile, sound) = running;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* already gone */ }
        try { process.WaitForExit(3000); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* already gone */ }
        process.Dispose();
        // Its socket closed with the browser; disposing off this thread never blocks the caller (often the UI thread).
        if (sound is not null) _ = Task.Run(async () => await sound.DisposeAsync());
        try { Directory.Delete(profile, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a profile left in the private temp folder is harmless */ }
    }
}
