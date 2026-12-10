using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentFactory.Core.Browser;

/// <summary>
/// Watches a node's browser over the Chrome DevTools Protocol for the app: a live picture of the page the agent works in
/// (<c>Page.startScreencast</c>) and its console. A second client next to the agent's own; it only reads, except for the
/// frame acknowledgements the screencast needs. It follows the newest page, so a tab the agent opens comes into view.
/// The address is the factory's own browser on 127.0.0.1 (<see cref="INodeBrowsers"/>), never one an agent names.
/// </summary>
public sealed class CdpWatcher : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _nextId;
    private string? _sessionId;
    private string? _targetId;
    private Task? _reader;

    /// <summary>A JPEG of the watched page.</summary>
    public event Action<byte[]>? Frame;
    /// <summary>A console message or uncaught exception of the watched page, already formatted.</summary>
    public event Action<string>? Console;
    /// <summary>The watched page's address changed (navigation or another tab).</summary>
    public event Action<string>? PageChanged;
    /// <summary>The browser went away (the run ended or it crashed).</summary>
    public event Action? Closed;

    private const int MaxMessageBytes = 32 * 1024 * 1024;

    public static bool IsLocalDevTools(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "http" && uri.Host is "127.0.0.1" or "localhost";

    /// <summary>Connects to the browser behind <paramref name="devToolsUrl"/> and starts watching its newest page.</summary>
    public async Task StartAsync(string devToolsUrl, HttpClient http, CancellationToken ct)
    {
        if (!IsLocalDevTools(devToolsUrl)) throw new ArgumentException("Prohlížeč musí běžet na tomto počítači (127.0.0.1).", nameof(devToolsUrl));
        var version = JsonNode.Parse(await http.GetStringAsync(devToolsUrl.TrimEnd('/') + "/json/version", ct));
        var socketUrl = version?["webSocketDebuggerUrl"]?.GetValue<string>() ?? throw new InvalidOperationException("Prohlížeč neuvedl adresu DevTools.");
        if (!Uri.TryCreate(socketUrl, UriKind.Absolute, out var socketUri) || socketUri.Host is not ("127.0.0.1" or "localhost"))
            throw new InvalidOperationException("Prohlížeč uvedl adresu mimo tento počítač.");
        await _socket.ConnectAsync(socketUri, ct);
        _reader = Task.Run(() => ReadAsync(_stop.Token), CancellationToken.None);
        await SendAsync("Target.setDiscoverTargets", new JsonObject { ["discover"] = true }, null, ct);
        var targets = await GetTargetsAsync(http, devToolsUrl, ct);
        if (PickPage(targets) is { } page) await AttachAsync(page, ct);
    }

    private static async Task<List<(string Id, string Url)>> GetTargetsAsync(HttpClient http, string devToolsUrl, CancellationToken ct)
    {
        var list = JsonNode.Parse(await http.GetStringAsync(devToolsUrl.TrimEnd('/') + "/json/list", ct)) as JsonArray ?? [];
        return list.Where(t => t?["type"]?.GetValue<string>() == "page")
            .Select(t => (t!["id"]!.GetValue<string>(), t["url"]?.GetValue<string>() ?? "")).ToList();
    }

    /// <summary>
    /// The page to show when the view opens: Chrome lists the most recently used page first, and a page with content
    /// beats the empty tab the browser started with (the agent may have opened its own tab before the view connected).
    /// </summary>
    public static string? PickPage(IReadOnlyList<(string Id, string Url)> pages) =>
        pages.FirstOrDefault(p => p.Url is not ("" or "about:blank")).Id ?? (pages.Count > 0 ? pages[0].Id : null);

    private async Task AttachAsync(string targetId, CancellationToken ct)
    {
        if (_targetId == targetId) return;
        if (_sessionId is { } old)
        {
            try { await SendAsync("Target.detachFromTarget", new JsonObject { ["sessionId"] = old }, null, ct); }
            catch (Exception ex) when (ex is WebSocketException or InvalidOperationException) { /* the old page is already gone */ }
        }
        _targetId = targetId;
        _sessionId = null;
        await SendAsync("Target.attachToTarget", new JsonObject { ["targetId"] = targetId, ["flatten"] = true }, null, ct);
    }

    private async Task OnAttachedAsync(string sessionId, CancellationToken ct)
    {
        _sessionId = sessionId;
        await SendAsync("Runtime.enable", null, sessionId, ct);
        await SendAsync("Page.enable", null, sessionId, ct);
        await SendAsync("Page.startScreencast", new JsonObject { ["format"] = "jpeg", ["quality"] = 60, ["maxWidth"] = 1280, ["maxHeight"] = 1280, ["everyNthFrame"] = 1 }, sessionId, ct);
    }

    private async Task SendAsync(string method, JsonObject? parameters, string? sessionId, CancellationToken ct)
    {
        var message = new JsonObject { ["id"] = Interlocked.Increment(ref _nextId), ["method"] = method, ["params"] = parameters ?? new JsonObject() };
        if (sessionId is not null) message["sessionId"] = sessionId;
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await _sendLock.WaitAsync(ct);
        try { await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
        finally { _sendLock.Release(); }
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
                // A screencast frame is well under a megabyte; a message past the cap is not one to keep (agy review M-16).
                if (message.Length > MaxMessageBytes) throw new InvalidOperationException("Zpráva z prohlížeče je příliš velká.");
                if (!result.EndOfMessage) continue;
                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                await HandleAsync(text, ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or JsonException or InvalidOperationException)
        {
            // The browser closed, the run ended, or a message could not be read: the live view stops.
        }
        Closed?.Invoke();
    }

    private async Task HandleAsync(string text, CancellationToken ct)
    {
        if (JsonNode.Parse(text) is not JsonObject json) return;
        var method = json["method"]?.GetValue<string>();
        var parameters = json["params"] as JsonObject ?? [];
        var fromWatched = _sessionId is not null && json["sessionId"]?.GetValue<string>() == _sessionId;
        var info = parameters["targetInfo"] as JsonObject;
        var targetId = info?["targetId"]?.GetValue<string>();

        if (method == "Target.attachedToTarget" && targetId == _targetId && parameters["sessionId"]?.GetValue<string>() is { } session)
        {
            await OnAttachedAsync(session, ct);
            PageChanged?.Invoke(info?["url"]?.GetValue<string>() ?? "");
        }
        else if (method == "Target.targetCreated" && info?["type"]?.GetValue<string>() == "page" && targetId is not null)
        {
            await AttachAsync(targetId, ct); // the agent opened a tab: watch it
        }
        else if (method == "Target.targetInfoChanged" && targetId == _targetId)
        {
            PageChanged?.Invoke(info?["url"]?.GetValue<string>() ?? "");
        }
        else if (method == "Page.screencastFrame" && fromWatched)
        {
            var ack = parameters["sessionId"]?.GetValue<int>() ?? 0;
            await SendAsync("Page.screencastFrameAck", new JsonObject { ["sessionId"] = ack }, _sessionId, ct);
            if (parameters["data"]?.GetValue<string>() is { } data)
            {
                byte[] bytes;
                try { bytes = Convert.FromBase64String(data); }
                catch (FormatException) { return; } // one broken frame is skipped, the view goes on (agy review M-16)
                Frame?.Invoke(bytes);
            }
        }
        else if (method == "Runtime.consoleAPICalled" && fromWatched)
        {
            Console?.Invoke(ConsoleLine(parameters));
        }
        else if (method == "Runtime.exceptionThrown" && fromWatched && parameters["exceptionDetails"] is JsonObject details)
        {
            Console?.Invoke("[výjimka] " + (details["exception"]?["description"]?.GetValue<string>() ?? details["text"]?.GetValue<string>() ?? ""));
        }
    }

    /// <summary>"[warning] text 42": the type, then each argument's value or description.</summary>
    public static string ConsoleLine(JsonObject parameters)
    {
        var type = parameters["type"]?.GetValue<string>() ?? "log";
        var parts = (parameters["args"] as JsonArray ?? []).Select(ArgumentText);
        var text = string.Join(" ", parts);
        if (text.Length > 2000) text = text[..2000] + "…";
        return string.Create(CultureInfo.InvariantCulture, $"[{type}] {text}");
    }

    private static string ArgumentText(JsonNode? argument)
    {
        if (argument?["value"] is not JsonNode value)
            return argument?["description"]?.GetValue<string>() ?? argument?["type"]?.GetValue<string>() ?? "";
        return value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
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
