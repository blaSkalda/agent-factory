using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AgentFactory.Core.Remote;

/// <summary>
/// Remote control (owner, 2026-11-22: "Pusť se do remote controlu"): a small web server inside the app, so the phone
/// can watch a run and decide approvals. Kestrel, explicit addresses only (<see cref="RemoteNetwork"/>), a bearer token
/// on every API call (<see cref="RemoteToken"/>), the page and its script served from embedded resources.
/// </summary>
public sealed partial class RemoteServer : IAsyncDisposable
{
    /// <summary>Failed authentications from one address within a minute before it gets 429.</summary>
    public const int MaxFailuresPerMinute = 20;
    public const int MaxNoteLength = 20_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<IPAddress, Queue<DateTimeOffset>> _failures = new();

    private RemoteServer(WebApplication app) => _app = app;

    /// <summary>The addresses actually bound (port 0 becomes the port the OS picked).</summary>
    public IReadOnlyList<Uri> Urls { get; private set; } = [];

    /// <summary>
    /// Starts listening. Throws <see cref="IOException"/> when an address cannot be bound (port in use, address gone).
    /// </summary>
    public static async Task<RemoteServer> StartAsync(IRemoteHost host, string token, IReadOnlyList<IPAddress> addresses, int port, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        if (addresses.Count == 0) throw new ArgumentException("Žádná adresa k naslouchání.", nameof(addresses));

        // Content root in the app's own folder: a slim builder would otherwise look for appsettings.json in whatever
        // the current directory is.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory, Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 64 * 1024;
            options.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            foreach (var address in addresses) options.Listen(address, port);
        });
        var app = builder.Build();
        var server = new RemoteServer(app);
        server.Map(host, token);
        try
        {
            await app.StartAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            await app.DisposeAsync();
            throw new IOException($"Server vzdáleného ovládání se nespustil: {ex.Message}", ex);
        }
        catch
        {
            await app.DisposeAsync(); // any other failure must not leave a half-started host behind (agy code review L-17)
            throw;
        }
        var bound = app.Services.GetService(typeof(Microsoft.AspNetCore.Hosting.Server.IServer)) as Microsoft.AspNetCore.Hosting.Server.IServer;
        server.Urls = [.. (bound?.Features.Get<IServerAddressesFeature>()?.Addresses ?? []).Select(a => new Uri(a))];
        return server;
    }

    private void Map(IRemoteHost host, string token)
    {
        _app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers.CacheControl = "no-store";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            if (context.Request.Path.StartsWithSegments("/api") && !Authorized(context, token)) return;
            await next(context);
        });

        _app.MapGet("/", () => Asset("index.html", "text/html; charset=utf-8"));
        _app.MapGet("/app.js", () => Asset("app.js", "text/javascript; charset=utf-8"));
        _app.MapGet("/app.css", () => Asset("app.css", "text/css; charset=utf-8"));
        _app.MapGet("/icon.svg", () => Asset("icon.svg", "image/svg+xml"));

        _app.MapGet("/api/state", async () => Results.Json(await host.SnapshotAsync(), Json));
        _app.MapGet("/api/handoff/{id}", async (string id) =>
        {
            if (!NodeId().IsMatch(id)) return Results.BadRequest();
            var text = await host.HandoffAsync(id);
            return text is null ? Results.NotFound() : Results.Json(new { id, text }, Json);
        });
        _app.MapPost("/api/decision", async (HttpRequest request) =>
        {
            if (!request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            RemoteDecision? decision;
            try { decision = await request.ReadFromJsonAsync<RemoteDecision>(Json); }
            catch (JsonException) { return Results.BadRequest(); }
            if (decision is null || !NodeId().IsMatch(decision.NodeId ?? "")) return Results.BadRequest();
            var note = decision.Note ?? "";
            if (note.Length > MaxNoteLength) return Results.BadRequest();
            var error = await host.DecideAsync(decision.NodeId!, decision.Approve, note);
            return error is null ? Results.Json(new { ok = true }, Json) : Results.Json(new { error }, Json, statusCode: StatusCodes.Status409Conflict);
        });
        _app.MapPost("/api/stop", async () =>
        {
            var error = await host.StopAsync();
            return error is null ? Results.Json(new { ok = true }, Json) : Results.Json(new { error }, Json, statusCode: StatusCodes.Status409Conflict);
        });
    }

    /// <summary>Checks the bearer token; on failure writes 401 (or 429 after too many failures from that address).</summary>
    private bool Authorized(HttpContext context, string token)
    {
        var from = context.Connection.RemoteIpAddress ?? IPAddress.None;
        var now = DateTimeOffset.UtcNow;
        // Addresses whose failures have all expired are forgotten now and then, so the map stays small (agy review L-17).
        if (_failures.Count > 256)
            foreach (var (address, queue) in _failures)
                lock (queue)
                    if (queue.Count == 0 || now - queue.Last() > TimeSpan.FromMinutes(1)) _failures.TryRemove(address, out _);
        var failures = _failures.GetOrAdd(from, _ => new Queue<DateTimeOffset>());
        lock (failures)
        {
            while (failures.Count > 0 && now - failures.Peek() > TimeSpan.FromMinutes(1)) failures.Dequeue();
            if (failures.Count >= MaxFailuresPerMinute)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return false;
            }
            if (RemoteToken.Matches(token, RemoteToken.FromHeader(context.Request.Headers.Authorization))) return true;
            failures.Enqueue(now);
        }
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return false;
    }

    private static IResult Asset(string name, string contentType)
    {
        var stream = typeof(RemoteServer).Assembly.GetManifestResourceStream($"AgentFactory.Core.Remote.www.{name}");
        return stream is null ? Results.NotFound() : Results.Stream(stream, contentType);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex NodeId();

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await _app.StopAsync(timeout.Token); }
        catch (OperationCanceledException) { /* stopping anyway */ }
        await _app.DisposeAsync();
    }
}
