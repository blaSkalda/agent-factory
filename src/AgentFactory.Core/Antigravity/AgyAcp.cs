using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentFactory.Core.Antigravity;

/// <summary>
/// Signs agy in without a terminal. agy has no login subcommand and its interactive sign-in is a full-screen
/// TUI, but <c>agy acp</c> speaks the Agent Client Protocol (JSON-RPC over stdio) and lists auth methods in its
/// <c>initialize</c> reply (measured 2026-11-19, agy 1.5.12: <c>oauth-personal</c> = "Log in with Google").
/// Calling <c>authenticate</c> with that method starts the browser sign-in; the reply comes when it finishes.
/// </summary>
public static class AgyAcp
{
    public const string GoogleSignIn = "oauth-personal";

    public static string InitializeRequest(int id) => JsonSerializer.Serialize(new
    {
        jsonrpc = "2.0",
        id,
        method = "initialize",
        @params = new
        {
            protocolVersion = 1,
            clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false },
            clientInfo = new { name = "agent-factory", version = "1" },
        },
    });

    public static string AuthenticateRequest(int id, string methodId) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method = "authenticate", @params = new { methodId } });

    /// <summary>A JSON-RPC response to request <paramref name="id"/>; null for notifications and other ids.</summary>
    public static (JsonNode? Result, string? Error)? TryParseResponse(string line, int id)
    {
        line = line?.TrimStart() ?? ""; // leading whitespace is still a JSON line (agy code review L-13)
        if (line.Length == 0 || line[0] != '{') return null;
        JsonNode? node;
        try { node = JsonNode.Parse(line); }
        catch (JsonException) { return null; }
        if (node is not JsonObject obj) return null;
        if (obj["id"] is not JsonValue idValue || !idValue.TryGetValue<int>(out var gotId) || gotId != id) return null;
        // An "error" that is not an object (a plain string) must not throw from the indexer (agy code review M-26).
        if (obj["error"] is { } error)
            return (null, error is JsonObject e && e["message"] is JsonValue m && m.TryGetValue<string>(out var message) ? message : error.ToJsonString());
        return (obj["result"], null);
    }

    public static IReadOnlyList<string> AuthMethodIds(JsonNode? initializeResult) =>
        initializeResult?["authMethods"] is JsonArray methods
            ? methods.Select(m => m?["id"] is JsonValue v && v.TryGetValue<string>(out var id) ? id : null).OfType<string>().ToList()
            : [];

    /// <summary>Runs initialize + authenticate. Returns null on success, otherwise the reason.</summary>
    public static async Task<string?> SignInAsync(
        string agyExecutable, string methodId, Action<string> output, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(agyExecutable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Security.PrivateTemp.Folder("agy-acp"), // not the shared %TEMP%: nothing else may plant files where agy starts
        };
        foreach (var (name, value) in Security.AgentEnvironment.ForOtherTool())
            if (value is null) psi.Environment.Remove(name);
        psi.ArgumentList.Add("acp");

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("agy acp se nepodařilo spustit.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        var stderrTask = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                    if (line.Trim().Length > 0) output(line.Trim());
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The process was disposed after the bounded wait in finally: nothing left to read.
            }
        }, CancellationToken.None);

        try
        {
            await process.StandardInput.WriteLineAsync(InitializeRequest(1).AsMemory(), linked.Token);
            await process.StandardInput.FlushAsync(linked.Token);
            var init = await ReadResponseAsync(process, 1, linked.Token);
            if (init.Error is not null) return $"agy acp initialize: {init.Error}";

            var methods = AuthMethodIds(init.Result);
            if (!methods.Contains(methodId))
                return $"agy nenabízí přihlášení „{methodId}“ (nabízí: {string.Join(", ", methods)}).";

            output("Otevírám prohlížeč pro přihlášení Googlem… Dokonči přihlášení tam.");
            await process.StandardInput.WriteLineAsync(AuthenticateRequest(2, methodId).AsMemory(), linked.Token);
            await process.StandardInput.FlushAsync(linked.Token);
            var auth = await ReadResponseAsync(process, 2, linked.Token);
            return auth.Error is null ? null : $"Přihlášení selhalo: {auth.Error}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"Přihlášení nedoběhlo do {timeout.TotalMinutes:0} minut.";
        }
        finally
        {
            try { process.StandardInput.Close(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* agy already closed its input */ }
            // Awaited, not a blocking WaitForExit on a pool thread (agy code review M-26).
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None); }
            catch (TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* the process already ended */ }
            }
            // The stderr reader ends once the process is gone; wait for it (briefly) before the process is disposed.
            try { await stderrTask.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None); }
            catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or InvalidOperationException) { /* stderr is only for the error message; the sign-in result is already known */ }
        }
    }

    private static async Task<(JsonNode? Result, string? Error)> ReadResponseAsync(Process process, int id, CancellationToken ct)
    {
        while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            if (TryParseResponse(line, id) is { } response) return response;
        }
        return (null, "agy acp skončil bez odpovědi");
    }
}
