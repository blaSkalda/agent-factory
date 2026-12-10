using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using AgentFactory.Core.Remote;

namespace AgentFactory.Core.Tests;

public sealed class RemoteServerTests : IAsyncLifetime, IDisposable
{
    private const string Token = "test-token-0123456789abcdefghijklmnopqrstuv";
    private readonly FakeHost _host = new();
    private RemoteServer? _server;
    private HttpClient _client = new();

    public async Task InitializeAsync()
    {
        _server = await RemoteServer.StartAsync(_host, Token, [IPAddress.Loopback], 0);
        _client = new HttpClient { BaseAddress = _server.Urls[0] };
    }

    public void Dispose() => _client.Dispose();

    public async Task DisposeAsync()
    {
        _client.Dispose();
        if (_server is not null) await _server.DisposeAsync();
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string? token = Token)
    {
        var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    [Fact]
    public async Task The_page_is_served_without_a_token_with_a_strict_content_policy()
    {
        using var response = await _client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Agent Factory", await response.Content.ReadAsStringAsync());
        Assert.Contains("script-src 'self'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var script = await _client.GetAsync("/app.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong")]
    [InlineData("")]
    public async Task The_api_refuses_a_missing_or_wrong_token(string? token)
    {
        using var response = await _client.SendAsync(Request(HttpMethod.Get, "/api/state", token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, _host.Snapshots);
    }

    [Fact]
    public async Task Too_many_wrong_tokens_lock_the_address_out_for_a_minute()
    {
        for (var i = 0; i < RemoteServer.MaxFailuresPerMinute; i++)
            (await _client.SendAsync(Request(HttpMethod.Get, "/api/state", "wrong"))).Dispose();
        using var response = await _client.SendAsync(Request(HttpMethod.Get, "/api/state"));
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task The_state_comes_from_the_host()
    {
        using var response = await _client.SendAsync(Request(HttpMethod.Get, "/api/state"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var state = await response.Content.ReadFromJsonAsync<RemoteState>();
        Assert.Equal("Moderni Era", state!.TaskName);
        Assert.Equal("s1", state.Approval!.NodeId);
        Assert.Single(state.Nodes);
    }

    [Fact]
    public async Task A_decision_reaches_the_host_with_the_note()
    {
        using var request = Request(HttpMethod.Post, "/api/decision");
        request.Content = JsonContent.Create(new RemoteDecision("s1", true, "odpovědi: 1) ano"));
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(("s1", true, "odpovědi: 1) ano"), _host.Decided);
    }

    [Fact]
    public async Task A_decision_the_host_refuses_is_a_conflict_with_the_reason()
    {
        using var request = Request(HttpMethod.Post, "/api/decision");
        request.Content = JsonContent.Create(new RemoteDecision("s9", false, null));
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("nečeká", (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("{\"nodeId\":\"../x\",\"approve\":true}", "application/json", HttpStatusCode.BadRequest)]
    [InlineData("{not json", "application/json", HttpStatusCode.BadRequest)]
    [InlineData("nodeId=s1&approve=true", "application/x-www-form-urlencoded", HttpStatusCode.UnsupportedMediaType)]
    public async Task A_malformed_decision_never_reaches_the_host(string body, string contentType, HttpStatusCode expected)
    {
        using var request = Request(HttpMethod.Post, "/api/decision");
        request.Content = new StringContent(body, Encoding.UTF8, contentType);
        using var response = await _client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
        Assert.Null(_host.Decided);
    }

    [Fact]
    public async Task A_handoff_is_returned_and_a_bad_id_is_refused()
    {
        using var ok = await _client.SendAsync(Request(HttpMethod.Get, "/api/handoff/s1"));
        Assert.Contains("Shrnutí", (await ok.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("text").GetString());
        using var missing = await _client.SendAsync(Request(HttpMethod.Get, "/api/handoff/zz"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var bad = await _client.SendAsync(Request(HttpMethod.Get, "/api/handoff/a.b"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Stop_reaches_the_host()
    {
        using var response = await _client.SendAsync(Request(HttpMethod.Post, "/api/stop"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(_host.Stopped);
    }

    [Fact]
    public void Tokens_are_random_and_compared_exactly()
    {
        var a = RemoteToken.New();
        Assert.NotEqual(a, RemoteToken.New());
        Assert.True(a.Length >= 43);
        Assert.True(RemoteToken.Matches(a, a));
        Assert.False(RemoteToken.Matches(a, a[..^1]));
        Assert.False(RemoteToken.Matches(a, null));
        Assert.Equal("abc", RemoteToken.FromHeader("Bearer abc"));
        Assert.Null(RemoteToken.FromHeader("Basic abc"));
    }

    [Fact]
    public void The_server_listens_on_loopback_and_tailscale_and_on_the_home_network_only_when_allowed()
    {
        IPAddress[] local = [IPAddress.Parse("100.101.102.103"), IPAddress.Parse("192.168.1.20"), IPAddress.Parse("8.8.8.8"), IPAddress.Parse("100.200.1.1")];
        Assert.Equal([IPAddress.Loopback, IPAddress.Parse("100.101.102.103")], RemoteNetwork.ListenAddresses(local, allowLan: false));
        Assert.Equal([IPAddress.Loopback, IPAddress.Parse("100.101.102.103"), IPAddress.Parse("192.168.1.20")], RemoteNetwork.ListenAddresses(local, allowLan: true));
        Assert.True(RemoteNetwork.IsPrivateLan(IPAddress.Parse("172.20.0.5")));
        Assert.False(RemoteNetwork.IsPrivateLan(IPAddress.Parse("172.32.0.5")));
    }

    private sealed class FakeHost : IRemoteHost
    {
        public int Snapshots;
        public (string, bool, string)? Decided;
        public bool Stopped;

        public Task<RemoteState> SnapshotAsync()
        {
            Snapshots++;
            return Task.FromResult(new RemoteState("0.0.31", "Moderni Era", "bubududu-game", true, false, "Čeká na tvoje schválení", "",
                [new RemoteNode("s1", "Odpovědi majitele", "Schválení", "Ty", "waiting", "čeká na tebe", "", [])],
                new RemoteApproval("s1", "Odpovědi majitele", "Schválíš?", "Schválit", "Neschválit (nepokračovat)"),
                [new RemoteLogLine("12:00:00", "Továrna", "info", "Běží")]));
        }

        public Task<string?> HandoffAsync(string nodeId) => Task.FromResult(nodeId == "s1" ? "# s1\n**Shrnutí:** hotovo" : null);

        public Task<string?> DecideAsync(string nodeId, bool approve, string note)
        {
            if (nodeId != "s1") return Task.FromResult<string?>("Uzel s9 teď na rozhodnutí nečeká.");
            Decided = (nodeId, approve, note);
            return Task.FromResult<string?>(null);
        }

        public Task<string?> StopAsync()
        {
            Stopped = true;
            return Task.FromResult<string?>(null);
        }
    }
}
