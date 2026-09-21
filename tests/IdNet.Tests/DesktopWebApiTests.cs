using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Core;
using IdNet.Desktop;
using IdNet.Desktop.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The desktop client's embedded web control plane over real HTTP (the same pattern the server's admin UI
/// is tested with): auth, camelCase, the profile CRUD + one-time config import, and the /api/state shape.
/// No TUN is created in these tests — connect validation is exercised up to (and including) the PSK check.</summary>
public class DesktopWebApiTests : IAsyncLifetime
{
    private const string Token = "test-client-token";

    private readonly string _profilesPath;
    private readonly DesktopApp _app;
    private ClientWebServer _web = null!;
    private HttpClient _http = null!;

    private static readonly string PskHex = Convert.ToHexString(new byte[32]).ToLowerInvariant();
    private static readonly string NodeKeyHex = Convert.ToHexString(new byte[32]).ToLowerInvariant();

    public DesktopWebApiTests()
    {
        _profilesPath = Path.Combine(Path.GetTempPath(), "idnet-test-" + Guid.NewGuid().ToString("N") + ".json");
        _app = new DesktopApp(_profilesPath);
    }

    public Task InitializeAsync()
    {
        _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, _app));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        try { File.Delete(_profilesPath); } catch { /* temp cleanup */ }
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod m, string path, object? body = null, string? rawBody = null)
    {
        var req = new HttpRequestMessage(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        };
        if (body is not null)
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        else if (rawBody is not null)
            req.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
        return _http.SendAsync(req);
    }

    private Task<HttpResponseMessage> UnauthAsync(HttpMethod m, string path)
    {
        var req = new HttpRequestMessage(m, path);
        return _http.SendAsync(req);
    }

    // ---- auth ---------------------------------------------------------------------------

    [Fact]
    public async Task Missing_Token_Gets_401_Json()
    {
        var res = await UnauthAsync(HttpMethod.Get, "/api/state");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Wrong_Token_Gets_401()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/profiles")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "nope") },
        };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Query_Token_Works_For_Sse_Which_Cannot_Set_Headers()
    {
        var res = await _http.GetAsync("/api/state?token=" + Token);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    // ---- state ---------------------------------------------------------------------------

    [Fact]
    public async Task State_Idle_Has_The_Documented_Shape()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/state");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal("idle", root.GetProperty("state").GetString());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("appVersion").GetString()));
        Assert.Equal(0, root.GetProperty("peers").GetArrayLength());
        Assert.False(root.TryGetProperty("overlayIp", out _)); // null properties are omitted
        Assert.False(root.TryGetProperty("profile", out _));
        Assert.False(root.GetProperty("proxyMode").GetBoolean()); // proxy mode off by default
        Assert.False(root.TryGetProperty("proxyPort", out _));    // no live proxy -> the port is omitted
    }

    [Fact]
    public async Task Logs_Endpoint_Returns_The_Ring()
    {
        AppLog.Add("desktop test line " + Guid.NewGuid().ToString("N")[..8]);
        var res = await SendAsync(HttpMethod.Get, "/api/logs");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("desktop test line", await res.Content.ReadAsStringAsync());
    }

    // ---- stats -------------------------------------------------------------------------------

    [Fact]
    public async Task Stats_Idle_Has_The_Documented_Shape()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/stats");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal(0, root.GetProperty("txBps").GetInt64());
        Assert.Equal(0, root.GetProperty("rxBps").GetInt64());
        Assert.False(root.TryGetProperty("session", out _)); // null session is omitted
        var cum = root.GetProperty("cumulative");
        Assert.Equal(0, cum.GetProperty("txBytes").GetInt64());
        Assert.Equal(0, cum.GetProperty("controlDrops").GetInt64());
        Assert.Equal(0, cum.GetProperty("sessions").GetInt64());
        Assert.Equal(0, cum.GetProperty("drops").GetProperty("noPeer").GetInt64());
        Assert.Equal(0, root.GetProperty("drops").GetArrayLength());
        Assert.Equal(0, root.GetProperty("sessions").GetArrayLength());
    }

    [Fact]
    public async Task Stats_Without_A_Token_Gets_401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await UnauthAsync(HttpMethod.Get, "/api/stats")).StatusCode);
    }

    [Fact]
    public async Task Stats_Events_Arrive_Over_Sse_With_A_Stats_Frame()
    {
        // the SSE stream must open with an initial stats snapshot (the UI renders it before any 1 Hz push)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stream = await _http.GetStreamAsync("/api/events?token=" + Token, cts.Token);
        using var reader = new StreamReader(stream);
        var text = "";
        while (!cts.IsCancellationRequested && text.Contains("event: stats") == false)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null) break;
            text += line + "\n";
        }
        Assert.Contains("event: stats", text);
    }

    // ---- dns stats (plan dns-over-https) -----------------------------------------------------

    [Fact]
    public async Task DnsStats_Idle_Has_The_Documented_Shape()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/dns/stats");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.False(root.GetProperty("enabled").GetBoolean()); // no profile here has DoH on
        Assert.Equal("direct", root.GetProperty("route").GetString());
        Assert.False(root.TryGetProperty("url", out _));           // empty URL is omitted
        Assert.False(root.TryGetProperty("resolverPort", out _));  // no session -> resolver not running
        Assert.False(root.TryGetProperty("lastErrorAtUtc", out _));
        Assert.Equal(0, root.GetProperty("errorCount").GetInt64());
        Assert.False(root.TryGetProperty("lastErrorMessage", out _));
    }

    [Fact]
    public async Task DnsStats_Without_A_Token_Gets_401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await UnauthAsync(HttpMethod.Get, "/api/dns/stats")).StatusCode);
    }

    [Fact]
    public async Task Profile_DoH_Fields_Persist_And_A_Bad_Route_Is_400()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/profiles", new { name = "doh", host = "192.0.2.10", pskHex = PskHex });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        string id;
        using (var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
            id = doc.RootElement.GetProperty("profile").GetProperty("id").GetString()!;

        var updated = await SendAsync(HttpMethod.Put, "/api/profiles/" + id,
            new { name = "doh", host = "192.0.2.10", pskHex = PskHex, dohEnabled = true, dohUrl = "https://dns.adguard-dns.com/dns-query", dohRoute = "tunnel" });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        using (var doc = JsonDocument.Parse(await updated.Content.ReadAsStringAsync()))
        {
            var p = doc.RootElement.GetProperty("profile");
            Assert.True(p.GetProperty("dohEnabled").GetBoolean());
            Assert.Equal("https://dns.adguard-dns.com/dns-query", p.GetProperty("dohUrl").GetString());
            Assert.Equal("tunnel", p.GetProperty("dohRoute").GetString());
        }

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using (var ldoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
        {
            var stored = ldoc.RootElement.GetProperty("profiles").EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
            Assert.True(stored.GetProperty("dohEnabled").GetBoolean()); // the field survived the save
            Assert.Equal("tunnel", stored.GetProperty("dohRoute").GetString());
        }

        var bad = await SendAsync(HttpMethod.Put, "/api/profiles/" + id,
            new { name = "doh", host = "192.0.2.10", pskHex = PskHex, dohEnabled = true, dohUrl = "https://x.example/dns-query", dohRoute = "over-the-rainbow" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("dohRoute", await bad.Content.ReadAsStringAsync());
    }

    // ---- profiles CRUD --------------------------------------------------------------------

    [Fact]
    public async Task Fresh_Store_Has_One_Empty_Default_Profile()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/profiles");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(1, doc.RootElement.GetProperty("profiles").GetArrayLength());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("activeId").GetString()));
    }

    [Fact]
    public async Task Create_Update_Delete_Profile_Roundtrip()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/profiles",
            new { name = "office", host = "192.0.2.10", tcpPort = 7443, udpPort = 7444, pskHex = PskHex, fullTunnel = false, stealth = true, dns = new[] { "9.9.9.9" } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        string id;
        using (var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
        {
            var p = doc.RootElement.GetProperty("profile");
            Assert.Equal("office", p.GetProperty("name").GetString());
            Assert.True(p.GetProperty("stealth").GetBoolean());
            id = p.GetProperty("id").GetString()!;
        }

        // a second profile with the same display name gets a unique suffix
        var dup = await SendAsync(HttpMethod.Post, "/api/profiles", new { name = "office", host = "192.0.2.11", pskHex = PskHex });
        Assert.Equal(HttpStatusCode.Created, dup.StatusCode);
        using (var doc = JsonDocument.Parse(await dup.Content.ReadAsStringAsync()))
            Assert.Equal("office-2", doc.RootElement.GetProperty("profile").GetProperty("name").GetString());

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using (var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
            Assert.Equal(3, doc.RootElement.GetProperty("profiles").GetArrayLength()); // default + office + office-2

        var updated = await SendAsync(HttpMethod.Put, "/api/profiles/" + id, new { name = "office", host = "192.0.2.99", pskHex = PskHex });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        using (var doc = JsonDocument.Parse(await updated.Content.ReadAsStringAsync()))
            Assert.Equal("192.0.2.99", doc.RootElement.GetProperty("profile").GetProperty("host").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/api/profiles/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, "/api/profiles/" + id)).StatusCode);
    }

    // ---- one-time config import (the web UI's Add-device JSON is the credential) ---------

    private static string ConfigJson(string name, string clientId) =>
        JsonSerializer.Serialize(new
        {
            server = "192.0.2.50",
            tcpPort = 7443,
            udpPort = 7443,
            pskHex = PskHex,
            stealth = true,
            name,
            dns = new[] { "9.9.9.9" },
            network = "work",
            clientId,
            nodeKeyHex = NodeKeyHex,
        });

    [Fact]
    public async Task Import_Creates_A_Profile_With_Identity_And_Makes_It_Active()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/import", rawBody: ConfigJson("office-pc", "client-1"));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        string id;
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var p = doc.RootElement.GetProperty("profile");
            Assert.Equal("office-pc", p.GetProperty("name").GetString());
            Assert.Equal("192.0.2.50", p.GetProperty("host").GetString());
            Assert.Equal(NodeKeyHex, p.GetProperty("nodeKeyHex").GetString());
            Assert.Equal("work", p.GetProperty("network").GetString());
            id = p.GetProperty("id").GetString()!;
        }

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var ldoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(id, ldoc.RootElement.GetProperty("activeId").GetString());
    }

    [Fact]
    public async Task Reimport_The_Same_Device_Updates_Instead_Of_Duplicating()
    {
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, "/api/import", rawBody: ConfigJson("office-pc", "client-1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, "/api/import", rawBody: ConfigJson("office-pc-rename", "client-1"))).StatusCode);

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var profiles = doc.RootElement.GetProperty("profiles").EnumerateArray().ToList();
        Assert.Equal(2, profiles.Count); // default + the one re-imported device
        Assert.Equal("office-pc-rename", profiles.Single(x => x.GetProperty("clientId").GetString() == "client-1").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Import_Rejects_Garbage_With_400()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/import", rawBody: "{ not json");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    // ---- one-time join link import (plan join-links) ------------------------------------------

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Loopback HttpListener with a path-driven handler — stands in for the server's /join/… endpoints.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private readonly System.Net.HttpListener _listener = new();
        private readonly Func<string, (int Status, string Body)> _handler;

        public string Prefix { get; }

        public LoopbackServer(Func<string, (int Status, string Body)> handler)
        {
            _handler = handler;
            Prefix = $"http://127.0.0.1:{FreePort()}/";
            _listener.Prefixes.Add(Prefix);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    System.Net.HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; } // Stop() mid-wait
                    var (status, body) = _handler(ctx.Request.Url!.AbsolutePath);
                    var bytes = Encoding.UTF8.GetBytes(body);
                    ctx.Response.StatusCode = status;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            });
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { /* already stopped */ }
            try { _listener.Close(); } catch { /* already closed */ }
        }
    }

    [Fact]
    public async Task Import_Link_Fetches_The_Config_And_Creates_A_Profile()
    {
        // the stub serves the config at the /config endpoint (what the server's redemption endpoint would do)
        using var s = new LoopbackServer(p => p == $"/join/{JoinToken}/config" ? (200, ConfigJson("link-pc", "client-9")) : (404, "{}"));
        var res = await SendAsync(HttpMethod.Post, "/api/import-link", new { url = s.Prefix + "join/" + JoinToken }); // bare page link: /config is appended client-side
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        string id;
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var p = doc.RootElement.GetProperty("profile");
            Assert.Equal("link-pc", p.GetProperty("name").GetString());
            Assert.Equal("192.0.2.50", p.GetProperty("host").GetString());
            Assert.Equal(NodeKeyHex, p.GetProperty("nodeKeyHex").GetString()); // the key arrived through the link
            Assert.Equal("client-9", p.GetProperty("clientId").GetString());
            id = p.GetProperty("id").GetString()!;
        }

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var ldoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(id, ldoc.RootElement.GetProperty("activeId").GetString()); // the imported profile is the active one
    }

    private const string JoinToken = "AbCdef1234567890123456";

    [Fact]
    public async Task Import_Link_404_Maps_To_The_Expired_Or_Used_Error()
    {
        using var s = new LoopbackServer(_ => (404, """{"error":"the join link has expired"}"""));
        var res = await SendAsync(HttpMethod.Post, "/api/import-link", new { url = s.Prefix + "join/" + JoinToken });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("expired", body);
        Assert.Contains("generate a new one", body);
    }

    [Fact]
    public async Task Import_Link_Requires_A_Url()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/import-link", new { url = "" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    // ---- connect validation (no TUN needed for these paths) --------------------------------

    [Fact]
    public async Task Connect_With_Bad_Psk_Is_409_Before_Touching_The_Kernel()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/profiles", new { name = "nopsk", host = "192.0.2.10", pskHex = "" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("profile").GetProperty("id").GetString();

        var res = await SendAsync(HttpMethod.Post, "/api/connect", new { profileId = id });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("PSK", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Connect_With_Unknown_Profile_Is_409()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/connect", new { profileId = "does-not-exist" });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
    }

    [Fact]
    public async Task Connect_With_Proxy_Mode_Is_Accepted_And_Validates_Before_The_Kernel()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/profiles", new { name = "proxynopsk", host = "192.0.2.10", pskHex = "" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("profile").GetProperty("id").GetString();

        var res = await SendAsync(HttpMethod.Post, "/api/connect", new { profileId = id, proxyMode = true });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode); // rejected on the PSK check, never touching a TUN
        Assert.Contains("PSK", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Profile_ProxyPort_Roundtrips_Through_The_Store()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/profiles", new { name = "proxyport", host = "192.0.2.10", pskHex = PskHex, proxyPort = 12345 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("profile").GetProperty("id").GetString();
        Assert.Equal(12345, doc.RootElement.GetProperty("profile").GetProperty("proxyPort").GetInt32());

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var ldoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var stored = ldoc.RootElement.GetProperty("profiles").EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
        Assert.Equal(12345, stored.GetProperty("proxyPort").GetInt32());
    }

    // ---- static UI ---------------------------------------------------------------------------

    [Fact]
    public async Task Index_And_Assets_Are_Served_From_The_Binary()
    {
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("style.css")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("app.js")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("nope.js")).StatusCode);
    }

    // ---- SSE: the stream opens and delivers the initial state frame ---------------------------

    [Fact]
    public async Task Events_Stream_Opens_With_A_State_Frame()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var resp = await _http.GetAsync("/api/events?token=" + Token, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/event-stream", resp.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(cts.Token));
        var buffer = "";
        for (var i = 0; i < 30 && !buffer.Contains("\"idle\""); i++)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null) break;
            buffer += line + "\n";
        }
        Assert.Contains("event: state", buffer);
        Assert.Contains("\"idle\"", buffer);
    }
}
