using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentFactory.Core.Browser;

/// <summary>
/// The sound switch of a factory browser (owner, 2026-11-22: "Potřeboval bych, abys uměl pouštět hudbu a přehrát
/// video", meaning the node's browser in Průběh). Chrome has no DevTools command that mutes a page, and muting the
/// browser's Windows audio session is remembered by Windows for every <c>chrome.exe</c> (measured 2026-11-22: a session
/// muted that way left the owner's own Chrome muted until it was unmuted again), so the switch is Chrome's own tab
/// muting, done by a tiny extension (<c>Browser/sound/</c>) loaded into the browser's private profile over the
/// DevTools protocol (<c>Extensions.loadUnpacked</c>, which needs <c>--enable-unsafe-extension-debugging</c>). Every tab
/// starts muted, new tabs too; the app turns the sound on and off by calling the extension's service worker.
/// </summary>
public sealed class BrowserSound : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Dictionary<int, TaskCompletionSource<JsonObject>> _pending = [];
    private readonly Lock _lock = new();
    private int _nextId;
    private string? _extensionId;
    private Task? _reader;

    /// <summary>Connects to the browser, loads the extension and makes sure every tab is muted.</summary>
    public async Task StartAsync(string devToolsUrl, HttpClient http, CancellationToken ct)
    {
        if (!CdpWatcher.IsLocalDevTools(devToolsUrl)) throw new ArgumentException("Prohlížeč musí běžet na tomto počítači.", nameof(devToolsUrl));
        var version = JsonNode.Parse(await http.GetStringAsync(devToolsUrl.TrimEnd('/') + "/json/version", ct));
        var socketUrl = version?["webSocketDebuggerUrl"]?.GetValue<string>() ?? throw new InvalidOperationException("Prohlížeč neuvedl adresu DevTools.");
        if (!Uri.TryCreate(socketUrl, UriKind.Absolute, out var socketUri) || socketUri.Host is not ("127.0.0.1" or "localhost"))
            throw new InvalidOperationException("Prohlížeč uvedl adresu mimo tento počítač.");
        await _socket.ConnectAsync(socketUri, ct);
        _reader = Task.Run(() => ReadAsync(_stop.Token), CancellationToken.None);

        var loaded = await CallAsync("Extensions.loadUnpacked", new JsonObject { ["path"] = ExtensionFolder() }, null, ct);
        _extensionId = loaded["id"]?.GetValue<string>() ?? throw new InvalidOperationException("Prohlížeč rozšíření pro zvuk nenačetl.");
        if (!await SetMutedAsync(true, ct)) throw new InvalidOperationException("Karty prohlížeče se nepodařilo ztlumit.");
    }

    /// <summary>Mutes or unmutes every tab; returns the muted state the extension reports afterwards.</summary>
    public async Task<bool> SetMutedAsync(bool muted, CancellationToken ct)
    {
        // The service worker may have been stopped while idle; any tab event starts it again. Look for it a few times.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (await WorkerTargetAsync(ct) is { } worker) return await CallWorkerAsync(worker, muted, ct);
            var tab = await CallAsync("Target.createTarget", new JsonObject { ["url"] = "about:blank" }, null, ct);
            await Task.Delay(300, ct);
            if (tab["targetId"]?.GetValue<string>() is { } id)
                await CallAsync("Target.closeTarget", new JsonObject { ["targetId"] = id }, null, ct);
        }
        throw new InvalidOperationException("Rozšíření pro zvuk v prohlížeči neběží.");
    }

    private async Task<bool> CallWorkerAsync(string worker, bool muted, CancellationToken ct)
    {
        var attached = await CallAsync("Target.attachToTarget", new JsonObject { ["targetId"] = worker, ["flatten"] = true }, null, ct);
        var session = attached["sessionId"]?.GetValue<string>() ?? throw new InvalidOperationException("K rozšíření pro zvuk se nejde připojit.");
        try
        {
            var result = await CallAsync("Runtime.evaluate", new JsonObject
            {
                ["expression"] = muted ? "agentFactorySetMuted(true)" : "agentFactorySetMuted(false)",
                ["awaitPromise"] = true,
                ["returnByValue"] = true,
            }, session, ct);
            return result["result"]?["value"]?.GetValue<bool>() ?? throw new InvalidOperationException("Rozšíření pro zvuk neodpovědělo.");
        }
        finally
        {
            // Detaching is tidying up: its failure must not replace the answer or the original error (agy review M-15).
            try { await CallAsync("Target.detachFromTarget", new JsonObject { ["sessionId"] = session }, null, CancellationToken.None); }
            catch (Exception ex) when (ex is InvalidOperationException or WebSocketException or TimeoutException or OperationCanceledException) { /* the worker or browser is gone */ }
        }
    }

    private async Task<string?> WorkerTargetAsync(CancellationToken ct)
    {
        var targets = await CallAsync("Target.getTargets", null, null, ct);
        var prefix = $"chrome-extension://{_extensionId}/";
        return (targets["targetInfos"] as JsonArray ?? [])
            .Where(t => t?["type"]?.GetValue<string>() == "service_worker"
                        && t["url"]?.GetValue<string>()?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .Select(t => t!["targetId"]?.GetValue<string>())
            .FirstOrDefault();
    }

    /// <summary>The extension's files, written from the assembly into the factory's private temp folder.</summary>
    private static readonly Lock ExtensionLock = new();

    public static string ExtensionFolder()
    {
        // Parallel nodes start browsers at once; one writer at a time (agy code review M-14).
        lock (ExtensionLock) return WriteExtension();
    }

    private static string WriteExtension()
    {
        var folder = Security.PrivateTemp.Folder("browser-sound");
        foreach (var name in (string[])["manifest.json", "sw.js"])
        {
            using var stream = typeof(BrowserSound).Assembly.GetManifestResourceStream("AgentFactory.Core.Browser.sound." + name)
                ?? throw new InvalidOperationException($"Chybí soubor rozšíření {name}.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var content = reader.ReadToEnd();
            var path = Path.Combine(folder, name);
            if (!File.Exists(path) || File.ReadAllText(path, Encoding.UTF8) != content) File.WriteAllText(path, content, Encoding.UTF8);
        }
        return folder;
    }

    private async Task<JsonObject> CallAsync(string method, JsonObject? parameters, string? sessionId, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _pending[id] = reply;
        var message = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() };
        if (sessionId is not null) message["sessionId"] = sessionId;
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        try
        {
            await _sendLock.WaitAsync(ct);
            try { await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
            finally { _sendLock.Release(); }
            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        finally
        {
            lock (_lock) _pending.Remove(id);
        }
    }

    private async Task ReadAsync(CancellationToken ct)
    {
        var buffer = new byte[1 << 16];
        using var message = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                var result = await _socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) break;
                await message.WriteAsync(buffer.AsMemory(0, result.Count), ct);
                if (!result.EndOfMessage) continue;
                var json = JsonNode.Parse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)) as JsonObject;
                message.SetLength(0);
                Answer(json);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or System.Text.Json.JsonException or InvalidOperationException)
        {
            // The browser closed or the run ended: every call still waiting fails below.
        }
        lock (_lock)
            foreach (var reply in _pending.Values) reply.TrySetException(new InvalidOperationException("Prohlížeč se zavřel."));
    }

    private void Answer(JsonObject? json)
    {
        if (json?["id"] is not JsonValue idValue || !idValue.TryGetValue<int>(out var id)) return; // an event, not a reply
        TaskCompletionSource<JsonObject>? reply;
        lock (_lock) _pending.TryGetValue(id, out reply);
        if (reply is null) return;
        if (json["error"] is JsonObject error)
            reply.TrySetException(new InvalidOperationException(error["message"]?.GetValue<string>() ?? "chyba DevTools"));
        else
            reply.TrySetResult(json["result"] as JsonObject ?? []);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            // CloseOutputAsync only sends: a full CloseAsync would also receive, while the reader may still be receiving
            // (agy code review M-12). Whatever happens, the resources below are released.
            if (_socket.State == WebSocketState.Open)
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        }
        catch (Exception ex) when (ex is WebSocketException or TimeoutException or OperationCanceledException or InvalidOperationException) { /* the browser is gone already */ }
        finally
        {
            if (_reader is not null)
            {
                try { await _reader.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None); }
                catch (TimeoutException) { /* the reader ends with the socket */ }
            }
            _socket.Dispose();
            _stop.Dispose();
            _sendLock.Dispose();
        }
    }
}
