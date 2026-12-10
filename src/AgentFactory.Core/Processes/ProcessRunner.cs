using AgentFactory.Core.Security;
using System.Diagnostics;
using System.Text;

namespace AgentFactory.Core.Processes;

/// <param name="Environment">Overrides for the child environment; a <c>null</c> value removes the variable.</param>
public sealed record ProcessSpec(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string? StdIn = null,
    IReadOnlyDictionary<string, string?>? Environment = null);

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(
        ProcessSpec spec,
        Action<string>? onStdOutLine,
        Action<string>? onStdErrLine,
        CancellationToken ct);
}

public sealed class ProcessRunner(TimeSpan? pipeDrainTimeout = null) : IProcessRunner
{
    public static readonly TimeSpan DefaultPipeDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(2);

    private readonly TimeSpan _pipeDrainTimeout = pipeDrainTimeout ?? DefaultPipeDrainTimeout;
    private readonly HashSet<Process> _live = [];

    /// <summary>
    /// Kills every process this runner started that is still running, with its whole tree. For the app closing:
    /// cancelling a token kills too, but only once the awaiting code resumes, and a closing app may be gone by then.
    /// </summary>
    public void KillAll()
    {
        List<Process> live;
        lock (_live) live = _live.ToList();
        foreach (var process in live) TryKill(process);
    }

    public async Task<ProcessResult> RunAsync(
        ProcessSpec spec,
        Action<string>? onStdOutLine,
        Action<string>? onStdErrLine,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(spec.FileName)
        {
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        // A .cmd/.bat runs through cmd.exe, which interprets & | < > ^ % even in quoted arguments ("BatBadBut",
        // audit C-03/GEM-01): refuse such an argument instead of letting it start a second command.
        if (Path.GetExtension(spec.FileName) is var ext && (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            && spec.Arguments.FirstOrDefault(CliArgs.HasCmdMetacharacters) is { } unsafeArg)
            // Seen with an old JavaScript npm install of Claude Code, whose claude.cmd runs node (the schema of a review
            // has quotes): the native install puts an exe behind the shim, which ExecutableLocator calls directly
            // (agy code review H-9).
            throw new InvalidOperationException($"Argument pro {Path.GetFileName(spec.FileName)} obsahuje znak, který by cmd.exe vykonal: „{(unsafeArg.Length > 40 ? unsafeArg[..40] + "…" : unsafeArg)}“. "
                + "Nástroj je nainstalovaný jako skript .cmd; nainstaluj ho nativně (Pluginy → Nainstalovat), pak ho továrna spustí přímo.");
        foreach (var arg in spec.Arguments)
            psi.ArgumentList.Add(arg);
        if (spec.Environment is not null)
        {
            foreach (var (key, value) in spec.Environment)
            {
                if (value is null) psi.Environment.Remove(key);
                else psi.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"Nepodařilo se spustit {spec.FileName}.");
        lock (_live) _live.Add(process);

        var sinkLock = new object();
        var sinkClosed = false;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var drainCts = new CancellationTokenSource();
        var stdoutTask = PumpAsync(process.StandardOutput, stdout, onStdOutLine, sinkLock, () => sinkClosed, drainCts.Token);
        var stderrTask = PumpAsync(process.StandardError, stderr, onStdErrLine, sinkLock, () => sinkClosed, drainCts.Token);
        var drain = Task.WhenAll(stdoutTask, stderrTask);

        try
        {
            try
            {
                if (spec.StdIn is not null)
                    await process.StandardInput.WriteAsync(spec.StdIn.AsMemory(), ct);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The process exited (or closed stdin) before reading all of it: a broken pipe. Its exit code and
                // stderr say why, which is what the caller needs (an outdated-CLI refusal, a sign-in error).
            }

            await process.WaitForExitAsync(ct);
            try
            {
                // A detached grandchild on Windows can inherit stdout/stderr handles and keep the pipe open after the
                // child exits; wait boundedly and cancellably so a node or shutdown never hangs forever on EOF.
                await drain.WaitAsync(_pipeDrainTimeout, ct);
            }
            catch (TimeoutException)
            {
                const string warning = "AgentFactory: výstupní roury zůstaly otevřené po skončení procesu (pravděpodobně potomkem na pozadí); pokračuji bez čekání na EOF.";
                lock (sinkLock) sinkClosed = true;
                await drainCts.CancelAsync();
                onStdErrLine?.Invoke(warning);
                _ = drain.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        catch (OperationCanceledException)
        {
            lock (sinkLock) sinkClosed = true;
            await drainCts.CancelAsync();
            TryKill(process);
            _ = drain.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            // Killing is asynchronous on Windows: wait briefly so "stopped" means the agent no longer writes files.
            // Not ct: it is the token that was just canceled; this wait is bounded by KillWait instead.
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(KillWait, CancellationToken.None); }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Still exiting or already gone: the caller is told "canceled" either way.
            }
            throw;
        }
        finally
        {
            lock (sinkLock) sinkClosed = true;
            lock (_live) _live.Remove(process);
        }

        string outText, errText;
        lock (sinkLock)
        {
            outText = stdout.ToString();
            errText = stderr.ToString();
        }
        return new ProcessResult(process.ExitCode, outText, errText);
    }

    /// <summary>Characters of stdout/stderr kept for the result (callbacks still get everything).</summary>
    public const int MaxBuffered = 8 * 1024 * 1024;

    private static async Task PumpAsync(
        StreamReader reader,
        StringBuilder sink,
        Action<string>? onLine,
        object sinkLock,
        Func<bool> isClosed,
        CancellationToken ct)
    {
        try
        {
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                // The callback runs under the lock too: once RunAsync closes the sink (timeout, cancel, return), no
                // line can reach the caller's log afterwards.
                lock (sinkLock)
                {
                    if (isClosed()) return;
                    // Callbacks see every line; the buffered copy stops at MaxBuffered so a looping tool cannot
                    // exhaust memory (audit GEM-18).
                    if (sink.Length < MaxBuffered) sink.AppendLine(line);
                    // A line the caller cannot handle (a tool's new JSON shape) must not stop the reading: a pump that
                    // gives up leaves the child blocked on a full pipe forever (agy code review H-7).
                    try { onLine?.Invoke(line); }
                    catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException
                                                   or KeyNotFoundException or InvalidCastException or System.Text.Json.JsonException
                                                   or NullReferenceException or IndexOutOfRangeException) { /* skip that line */ }
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Pipe closed or drain timed out / canceled after the child exited.
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Already gone, or exiting while being killed (Win32: access denied on a terminating process).
        }
    }
}
