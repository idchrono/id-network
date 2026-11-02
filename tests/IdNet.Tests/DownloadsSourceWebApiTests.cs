using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Settings;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>GET/PUT /api/downloads/source (plan client-update-sources #38, task 08) over the real web host, wired the way
/// Program.cs wires it: a <see cref="PublicDownloadsSource"/> over the server's <c>&lt;data&gt;/settings.json</c>
/// <see cref="SettingsStore"/> and the mesh downloads root (issue #40). Covers the admin saving the NPM
/// root (normalized, persisted, seen after a restart over the same data dir), clearing it back to the mesh root, bad
/// input (400, nothing stored), no token (401), the deploy-time pin (GET pinned, PUT 409) and downloads off (503).</summary>
public class DownloadsSourceWebApiTests : IAsyncLifetime
{
    private const string Token = "downloads-source-test-token";
    private const string HttpDefault = "http://100.64.0.1:8787/downloads/"; // the mesh root (overlay IP + web port) the source falls back to

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private readonly List<WebServer> _servers = [];
    private readonly List<HttpClient> _https = [];
    private string _dataDir = null!;

    private string SettingsPath => Path.Combine(_dataDir, "settings.json");

    public Task InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-dlsource-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var h in _https)
        {
            h.Dispose();
        }

        foreach (var w in _servers)
        {
            await w.DisposeAsync();
        }

        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    /// <summary>A server process as Program.cs builds it with <c>--dl</c> on: settings.json opened from the data dir, the
    /// source over it, both handed to the web host. <paramref name="pin"/> is the already-resolved deploy-time pin.</summary>
    private (HttpClient Http, PublicDownloadsSource Source) StartServer(string? pin = null)
    {
        var settings = SettingsStore.Open(SettingsPath);
        var source = new PublicDownloadsSource(pin, settings, () => HttpDefault);
        return (Start(new WebOptions(0, Token, _registry, _clients, DownloadsEnabled: true, DownloadsDir: _dataDir, Settings: settings, DownloadsSource: source)), source);
    }

    private HttpClient Start(WebOptions options)
    {
        var web = new WebServer(options);
        _servers.Add(web);
        web.Start();
        var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        _https.Add(http);
        return http;
    }

    // ---- save / restart / clear -------------------------------------------------------------

    [Fact]
    public async Task Saved_Source_Is_Normalized_Persisted_Announced_And_Survives_A_Restart_Then_Clearing_Falls_Back_To_Http()
    {
        var (http, source) = StartServer();
        var changes = 0;
        source.Changed += () => changes++; // Program.cs hangs PushUpdate (update-notify to live members) on this

        // fresh server: nothing stored, clients get the built-in http root
        var (s0, d0) = await Send(http, HttpMethod.Get, "/api/downloads/source");
        Assert.Equal(HttpStatusCode.OK, s0);
        Assert.False(d0.TryGetProperty("publicUrl", out _));
        Assert.Equal(HttpDefault, d0.GetProperty("effectiveBaseUrl").GetString());
        Assert.False(d0.GetProperty("pinned").GetBoolean());

        // the operator pastes the NPM location as typed (scheme/host case, no trailing slash)
        var (s1, d1) = await Send(http, HttpMethod.Put, "/api/downloads/source", new { publicUrl = "HTTPS://VPN.Example.com/downloads" });
        Assert.Equal(HttpStatusCode.OK, s1);
        Assert.Equal("https://vpn.example.com/downloads/", d1.GetProperty("publicUrl").GetString());
        Assert.Equal("https://vpn.example.com/downloads/", d1.GetProperty("effectiveBaseUrl").GetString());
        Assert.False(d1.GetProperty("pinned").GetBoolean());
        Assert.Equal(3, d1.EnumerateObject().Count());
        Assert.Equal(1, changes);

        // the PUT answer is the GET body
        var (_, d2) = await Send(http, HttpMethod.Get, "/api/downloads/source");
        Assert.Equal(d1.GetRawText(), d2.GetRawText());

        // persisted to <data>/settings.json under the well-known key ({ "version": 1, "settings": { … } })
        using (var file = JsonDocument.Parse(File.ReadAllText(SettingsPath)))
        {
            Assert.Equal("https://vpn.example.com/downloads/", file.RootElement.GetProperty("settings").GetProperty(PublicDownloadsSource.SettingsKey).GetString());
        }

        // a restarted server over the same data dir reads it back
        var (http2, _) = StartServer();
        var (s3, d3) = await Send(http2, HttpMethod.Get, "/api/downloads/source");
        Assert.Equal(HttpStatusCode.OK, s3);
        Assert.Equal("https://vpn.example.com/downloads/", d3.GetProperty("publicUrl").GetString());
        Assert.Equal("https://vpn.example.com/downloads/", d3.GetProperty("effectiveBaseUrl").GetString());

        // clearing (explicit null, and an emptied field) reverts the announcement to http://{publicAddress}:{dl}/downloads/
        foreach (var cleared in new object[] { new { publicUrl = (string?)null }, new { publicUrl = "  " } })
        {
            await Send(http2, HttpMethod.Put, "/api/downloads/source", new { publicUrl = "https://vpn.example.com/downloads/" });
            var (s4, d4) = await Send(http2, HttpMethod.Put, "/api/downloads/source", cleared);
            Assert.Equal(HttpStatusCode.OK, s4);
            Assert.False(d4.TryGetProperty("publicUrl", out _));
            Assert.Equal(HttpDefault, d4.GetProperty("effectiveBaseUrl").GetString());
        }

        var (_, d5) = await Send(StartServer().Http, HttpMethod.Get, "/api/downloads/source"); // the clear is persisted too
        Assert.False(d5.TryGetProperty("publicUrl", out _));
        Assert.Equal(HttpDefault, d5.GetProperty("effectiveBaseUrl").GetString());
    }

    // ---- rejections ---------------------------------------------------------------------------

    [Theory]
    [InlineData("{\"publicUrl\":\"ftp://vpn.example.com/downloads/\"}")]
    [InlineData("{\"publicUrl\":\"vpn.example.com/downloads/\"}")]
    [InlineData("{\"publicUrl\":\"https://admin:pw@vpn.example.com/downloads/\"}")]
    [InlineData("{\"publicUrl\":\"https://vpn.example.com/downloads/?v=1\"}")]
    [InlineData("{\"publicUrl\":42}")]
    [InlineData("{}")]
    [InlineData("\"https://vpn.example.com/downloads/\"")]
    [InlineData("not json")]
    [InlineData("")]
    public async Task Invalid_Url_Or_Body_Is_400_And_The_Stored_Value_Is_Kept(string body)
    {
        var (http, source) = StartServer();
        await Send(http, HttpMethod.Put, "/api/downloads/source", new { publicUrl = "https://vpn.example.com/downloads/" });
        var before = File.ReadAllText(SettingsPath);
        var changes = 0;
        source.Changed += () => changes++;

        using var req = Req(HttpMethod.Put, "/api/downloads/source");
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var res = await http.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        using (var err = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            Assert.False(string.IsNullOrEmpty(err.RootElement.GetProperty("error").GetString()));
        }

        Assert.Equal(before, File.ReadAllText(SettingsPath));
        Assert.Equal(0, changes); // nothing pushed to clients
        var (_, d) = await Send(http, HttpMethod.Get, "/api/downloads/source");
        Assert.Equal("https://vpn.example.com/downloads/", d.GetProperty("effectiveBaseUrl").GetString());
    }

    [Theory]
    [InlineData("http://localhost:8787/downloads/", "localhost")]
    [InlineData("http://127.0.0.1:8787/downloads/", "127.0.0.1")]
    [InlineData("http://[::1]:8787/downloads/", "[::1]")]
    public async Task Use_This_Pages_Address_Over_An_Ssh_Tunnel_Is_400_Naming_The_Loopback_Host_And_Nothing_Is_Stored(string url, string host)
    {
        // The admin opened the web ui through `ssh -L 8787:localhost:8787` and pressed "use this page's address": that root
        // would send every client to its own machine, so it is refused instead of announced.
        var (http, source) = StartServer();
        await Send(http, HttpMethod.Put, "/api/downloads/source", new { publicUrl = "https://vpn.example.com/downloads/" });
        var before = File.ReadAllText(SettingsPath);
        var changes = 0;
        source.Changed += () => changes++;

        var (status, err) = await Send(http, HttpMethod.Put, "/api/downloads/source", new { publicUrl = url });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var message = err.GetProperty("error").GetString()!;
        Assert.Contains($"loopback host {host}", message);
        Assert.DoesNotContain("is not an absolute http(s) URL", message); // told apart from a malformed URL
        Assert.Equal(before, File.ReadAllText(SettingsPath));
        Assert.Equal(0, changes); // nothing pushed to clients
        var (_, d) = await Send(http, HttpMethod.Get, "/api/downloads/source");
        Assert.Equal("https://vpn.example.com/downloads/", d.GetProperty("effectiveBaseUrl").GetString());
    }

    [Fact]
    public async Task Without_The_Token_Both_Routes_Are_401()
    {
        var (http, _) = StartServer();
        using var get = await http.GetAsync("/api/downloads/source");
        Assert.Equal(HttpStatusCode.Unauthorized, get.StatusCode);

        using var put = await http.PutAsJsonAsync("/api/downloads/source", new { publicUrl = "https://evil.example.com/downloads/" });
        Assert.Equal(HttpStatusCode.Unauthorized, put.StatusCode);
        Assert.False(File.Exists(SettingsPath) && File.ReadAllText(SettingsPath).Contains("evil", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pinned_Source_Reads_Pinned_And_Refuses_Writes_With_409()
    {
        // a value saved earlier in the web ui, then the server is redeployed with --public-downloads-url
        var (unpinned, _) = StartServer();
        await Send(unpinned, HttpMethod.Put, "/api/downloads/source", new { publicUrl = "https://old.example.com/downloads/" });
        var before = File.ReadAllText(SettingsPath);

        var (pin, _) = PublicDownloadsSource.ResolvePin("https://vpn.example.com/downloads/", null);
        var (http, _) = StartServer(pin);
        var (s0, d0) = await Send(http, HttpMethod.Get, "/api/downloads/source");
        Assert.Equal(HttpStatusCode.OK, s0);
        Assert.True(d0.GetProperty("pinned").GetBoolean());
        Assert.Equal("https://vpn.example.com/downloads/", d0.GetProperty("effectiveBaseUrl").GetString());
        Assert.Equal("https://old.example.com/downloads/", d0.GetProperty("publicUrl").GetString()); // the stored value, overridden

        foreach (var attempt in new object[] { new { publicUrl = "https://new.example.com/downloads/" }, new { publicUrl = (string?)null } })
        {
            var (s1, d1) = await Send(http, HttpMethod.Put, "/api/downloads/source", attempt);
            Assert.Equal(HttpStatusCode.Conflict, s1);
            Assert.Contains(PublicDownloadsSource.Flag, d1.GetProperty("error").GetString());
        }

        Assert.Equal(before, File.ReadAllText(SettingsPath));
    }

    [Fact]
    public async Task Downloads_Disabled_Answers_503_On_Both_Routes()
    {
        // --dl off: Program.cs builds no source (the settings store still exists for the other settings)
        var http = Start(new WebOptions(0, Token, _registry, _clients, DownloadsEnabled: false, Settings: SettingsStore.Open(SettingsPath)));

        var (sGet, dGet) = await Send(http, HttpMethod.Get, "/api/downloads/source");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, sGet);
        Assert.False(string.IsNullOrEmpty(dGet.GetProperty("error").GetString()));

        var (sPut, _) = await Send(http, HttpMethod.Put, "/api/downloads/source", new { publicUrl = "https://vpn.example.com/downloads/" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, sPut);
        Assert.False(File.Exists(SettingsPath) && File.ReadAllText(SettingsPath).Contains(PublicDownloadsSource.SettingsKey, StringComparison.Ordinal));
    }

    // ---- helpers ------------------------------------------------------------------------------

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpClient http, HttpMethod m, string path, object? body = null)
    {
        using var req = Req(m, path);
        if (body is not null)
        {
            req.Content = JsonContent.Create(body);
        }

        using var res = await http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, JsonDocument.Parse(text).RootElement.Clone());
    }

    private static HttpRequestMessage Req(HttpMethod m, string path) =>
        new(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        };

    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
