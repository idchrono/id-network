using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Server;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>--web-trust-proxy / forwarded headers (plan admin-public-exposure-hardening task 04). Two halves: unit pins on
/// the Program.cs collector (<see cref="TrustProxyArg.Entries"/>) and <see cref="ProxyTrust.Parse"/>, plus live HTTP tests
/// in AuthWebApiTests style (real WebServer on port 0 + directly-held SecurityService) proving the lockout-keying effect
/// through Kestrel's real ForwardedHeaders middleware. The loopback-bind wrinkle is designed around by choosing trust
/// lists relative to the TEST peer (always 127.0.0.1): untrusted scenario trusts only 10.9.9.9 so the real peer falls
/// outside the list, trusted scenario trusts the CIDR 127.0.0.0/8 so it matches via KnownIPNetworks. The observable for
/// "which address keys the bucket" is SecurityService.IsLockedOut per key — forged XFF values either appear as locked
/// sources or don't, deterministically, without any log introspection.</summary>
public sealed class TrustProxyTests : IAsyncLifetime
{
    private const string Token = "trust-proxy-test-token";

    private readonly List<Func<Task>> _cleanup = [];
    private string _root = null!;

    public Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"idnet-trustproxy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var f in _cleanup)
        {
            try { await f(); } catch { /* best effort */ }
        }

        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ---- parsing unit pins ------------------------------------------------------------------------

    [Fact]
    public void Entries_Collects_Repeatable_Flag_Comma_Values_And_Env_Fallback()
    {
        Assert.Null(TrustProxyArg.Entries([], null));                                   // unset ⇒ feature off
        Assert.Null(TrustProxyArg.Entries(["--web", "8787"], ""));                       // blank env is no configuration
        Assert.Null(TrustProxyArg.Entries([TrustProxyArg.Flag, "  , ,"], null));         // all-empty entries drop ⇒ still unset

        var one = TrustProxyArg.Entries([TrustProxyArg.Flag, "10.9.9.9"], null);
        Assert.Equal(["10.9.9.9"], one!);

        var repeated = TrustProxyArg.Entries([TrustProxyArg.Flag, "10.9.9.9", "--x", "y", TrustProxyArg.Flag, "fd00::/8"], null);
        Assert.Equal(["10.9.9.9", "fd00::/8"], repeated!);                               // EVERY occurrence, not just the first

        var csv = TrustProxyArg.Entries([TrustProxyArg.Flag, " 203.0.113.7 , 203.0.113.8 "], null);
        Assert.Equal(new[] { "203.0.113.7", "203.0.113.8" }, csv!);                      // env-style commas work on flag values too

        Assert.Equal(new[] { "203.0.113.7" }, TrustProxyArg.Entries([], "203.0.113.7")); // env fallback when no flag at all
        Assert.Equal(new[] { "203.0.113.7", "203.0.113.8" }, TrustProxyArg.Entries([], " 203.0.113.7 , 203.0.113.8 ")); // env splits on commas, trims

        var wins = TrustProxyArg.Entries([TrustProxyArg.Flag, "10.9.9.9"], "203.0.113.7");
        Assert.Equal(new[] { "10.9.9.9" }, wins!);                                       // flags always beat env (repo convention)
    }

    [Fact]
    public void Parse_Splits_Ips_And_Cidrs_And_Rejects_Garbage_Naming_The_Entry()
    {
        var t = ProxyTrust.Parse(["10.9.9.9", "127.0.0.0/8", "::1", "fd00::/8"]);
        Assert.Contains(IPAddress.Parse("10.9.9.9"), t.KnownProxies);                    // plain IPs → KnownProxies
        Assert.Contains(IPAddress.IPv6Loopback, t.KnownProxies);
        Assert.DoesNotContain(t.KnownProxies, p => p.ToString().Contains('/'));          // CIDRs never leak into the proxy list
        Assert.Contains(t.KnownNetworks, n => n.PrefixLength == 8 && n.Contains(IPAddress.Loopback));   // v4 CIDR → networks (/8 covers 127.0.0.1)
        Assert.Contains(t.KnownNetworks, n => n.PrefixLength == 8 && n.Contains(IPAddress.Parse("fd12:3456::1")));

        var mapped = ProxyTrust.Parse(["::ffff:10.0.0.7"]);                              // mapped-v6 collapses like RemoteAddress() does
        Assert.Equal(IPAddress.Parse("10.0.0.7"), Assert.Single(mapped.KnownProxies));
        Assert.Empty(mapped.KnownNetworks);

        foreach (var bad in new[] { "not-an-ip", "10.0.0.0/33", "10.0.0.0/-1", "10.0.0.0/abc", "::1/129", "/8" })
        {
            var ex = Assert.Throws<FormatException>(() => ProxyTrust.Parse([bad]));
            Assert.Contains(bad, ex.Message);                                            // a typo'd trust list must name its entry
        }
    }

    // ---- live HTTP: lockout keying through real ForwardedHeaders middleware -------------------------

    /// <summary>A fresh loopback WebServer + SecurityService (disabled TOTP ⇒ bare-token logins still exercise the same
    /// per-source failure accounting). <paramref name="trust"/> entries are parsed exactly like Program.cs does; null =
    /// flag unset = no forwarded-headers middleware at all.</summary>
    private (SecurityService Svc, HttpClient Http) StartServer(string[]? trust, JoinLinkStore? joinLinks = null, IClientAdmin? clients = null)
    {
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var svc = new SecurityService(Path.Combine(dir, "security.json"));
        var web = new WebServer(new WebOptions(0, Token, new InMemoryNetworkRegistry(), clients ?? new ClientStore(null, new byte[32]),
            joinLinks, Security: svc, TrustProxy: trust is null ? null : ProxyTrust.Parse(trust)));
        web.Start();
        var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(60) };
        _cleanup.Add(() => { http.Dispose(); return Task.CompletedTask; });
        _cleanup.Add(async () => await web.DisposeAsync());
        _cleanup.Add(() => { svc.Dispose(); return Task.CompletedTask; });
        return (svc, http);
    }

    /// <summary>POSTs a login with an optional X-Forwarded-For header and returns the status. Wrong token + TOTP off hits
    /// the uniform failure path (RecordFailureAsync → 1 s delay — tests budget ~5 s per lockout drive).</summary>
    private static async Task<HttpStatusCode> LoginAsync(HttpClient http, string token, string? xff = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { token, code = "000000" }), Encoding.UTF8, "application/json"),
        };
        if (xff is not null)
        {
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", xff);
        }

        using var res = await http.SendAsync(req);
        return res.StatusCode;
    }

    [Fact]
    public async Task Untrusted_Peer_Forged_Xff_Mints_No_Buckets_And_Cannot_Hide_The_Source()
    {
        // Trust list names ONLY 10.9.9.9 — our real peer (loopback) is outside it, so the middleware must drop XFF entirely.
        var (svc, http) = StartServer(["10.9.9.9"]);

        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            var s = await LoginAsync(http, "wrong-token-" + i, xff: $"203.0.113.{i + 1}"); // five DIFFERENT forged client IPs…
            Assert.Equal(HttpStatusCode.Unauthorized, s);
        }

        // …all counted in ONE bucket keyed on the TRUE peer, and no forged value ever became a source of its own.
        Assert.True(svc.IsLockedOut(IPAddress.Loopback.ToString()));
        foreach (var spoofed in new[] { "203.0.113.1", "203.0.113.5" })
        {
            Assert.False(svc.IsLockedOut(spoofed));
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginAsync(http, Token));          // shared bucket ⇒ correct credentials locked out too…
        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginAsync(http, Token, xff: "1.2.3.4")); // …and a fresh forgery cannot escape it
    }

    [Fact]
    public async Task Trusted_Proxy_Cidr_Distinct_Client_Ips_Get_Independent_Lockout_Budgets()
    {
        // Trust the CIDR covering our real peer — exercises KnownIPNetworks matching AND rewrites RemoteIpAddress per XFF.
        var (svc, http) = StartServer(["127.0.0.0/8"]);

        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(http, "wrong-token-" + i, xff: "203.0.113.1"));
        }

        Assert.True(svc.IsLockedOut("203.0.113.1"));                                          // failures followed the FORWARDED address…
        Assert.False(svc.IsLockedOut(IPAddress.Loopback.ToString()));                         // …not the proxy's own socket
        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginAsync(http, Token, xff: "203.0.113.1")); // that client is locked out…
        Assert.Equal(HttpStatusCode.OK, await LoginAsync(http, Token, xff: "203.0.113.2"));   // …while a different forwarded IP keeps its full budget
    }

    [Fact]
    public async Task Forwarded_Probe_Scheme_Reaches_Join_Links_Only_From_Trusted_Peer()
    {
        // X-Forwarded-Proto effect end-to-end: join-link URLs are built from ctx.Request.Scheme + Host (ClientsEndpoints),
        // so behind NPM they must flip to https:// ONLY when the peer is trusted.
        var (_, httpTrusted) = StartServer(["127.0.0.1"], joinLinks: new JoinLinkStore());
        using var reqT = new HttpRequestMessage(HttpMethod.Post, "/api/clients")
        {
            Content = new StringContent("{\"name\":\"phone\"}", Encoding.UTF8, "application/json"),
        };
        reqT.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        reqT.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token);
        using var resT = await httpTrusted.SendAsync(reqT);
        Assert.Equal(HttpStatusCode.Created, resT.StatusCode); // client creation answers 201 like every other suite sees
        var linkT = JsonDocument.Parse(await resT.Content.ReadAsStringAsync()).RootElement.GetProperty("joinLink").GetString()!;
        Assert.StartsWith("https://", linkT); // trusted proxy's proto wins — join links stay https through NPM

        var (_, httpPlain) = StartServer(null, joinLinks: new JoinLinkStore()); // flag unset ⇒ no middleware at all
        using var reqP = new HttpRequestMessage(HttpMethod.Post, "/api/clients")
        {
            Content = new StringContent("{\"name\":\"tablet\"}", Encoding.UTF8, "application/json"),
        };
        reqP.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https"); // spoofable without trust — must be ignored
        reqP.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token);
        using var resP = await httpPlain.SendAsync(reqP);
        Assert.Equal(HttpStatusCode.Created, resP.StatusCode);
        var linkP = JsonDocument.Parse(await resP.Content.ReadAsStringAsync()).RootElement.GetProperty("joinLink").GetString()!;
        Assert.StartsWith("http://", linkP); // byte-for-byte today's behavior when the option is absent
    }

    /// <summary>POSTs /api/clients as NPM would forward it (public <c>Host</c> + <c>X-Forwarded-Proto: https</c>) and
    /// returns the minted join link.</summary>
    private static async Task<string> CreateClientBehindProxyAsync(HttpClient http, string name, string host = "admin.example.com")
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/clients")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { name }), Encoding.UTF8, "application/json"),
        };
        req.Headers.Host = host;
        req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token);
        using var res = await http.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("joinLink").GetString()!;
    }

    [Fact]
    public async Task Trusted_Proxy_Join_Link_Is_Exactly_The_Public_Https_Origin()
    {
        // Behind NPM (issue #13): trusted peer ⇒ forwarded proto + the public Host, no listen port, no WAN IP.
        var (_, http) = StartServer(["127.0.0.1"], joinLinks: new JoinLinkStore());
        var link = await CreateClientBehindProxyAsync(http, "phone");
        var token = link[(link.Length - 22)..];
        Assert.Equal("https://admin.example.com/join/" + token, link);
    }

    [Fact]
    public async Task Untrusted_Peer_Join_Link_Keeps_Http_But_Follows_The_Host()
    {
        // Middleware present, peer (loopback) NOT in the trust list ⇒ X-Forwarded-Proto is ignored; the host always
        // follows the Host header as sent.
        var (_, http) = StartServer(["10.0.0.1"], joinLinks: new JoinLinkStore());
        var link = await CreateClientBehindProxyAsync(http, "tablet");
        var token = link[(link.Length - 22)..];
        Assert.Equal("http://admin.example.com/join/" + token, link);
    }

    // ---- downloadsUrl stamping in minted configs (plan off-mesh-updates #28 task 02) -------------------

    private const string Key32 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task Minted_Config_Carries_DownloadsUrl_At_The_Public_Https_Origin()
    {
        // /api/clients stamps downloadsUrl from the same request origin as linkUrl (#13), and the redeemed
        // /join/<token>/config serves it verbatim — an off-mesh client learns its update base without a session.
        var (_, http) = StartServer(["127.0.0.1"], joinLinks: new JoinLinkStore());
        var link = await CreateClientBehindProxyAsync(http, "phone", host: "id.example.com");
        using var res = await http.GetAsync($"/join/{link[(link.Length - 22)..]}/config");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal("https://id.example.com/downloads/", doc.RootElement.GetProperty("downloadsUrl").GetString());
        }

        Assert.Equal("https://id.example.com/downloads/", ClientConfig.Parse(body).DownloadsUrl); // through the production entry point too
    }

    [Fact]
    public async Task Config_Minted_Without_A_Stamped_Origin_Serves_No_DownloadsUrl()
    {
        // A link whose config came straight from CreateClient (no web mint ⇒ no stamping, e.g. minted before #28):
        // redemption serves an old-shape document — no downloadsUrl key on the wire, parses back to null.
        var links = new JoinLinkStore();
        var clients = new ClientStore(null, new byte[32]);
        var (_, http) = StartServer(["127.0.0.1"], links, clients);
        var (token, _) = links.Create(clients.CreateClient("legacy", "127.0.0.1"), TimeSpan.FromMinutes(5));
        using var res = await http.GetAsync($"/join/{token}/config");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("downloadsUrl", body);
        Assert.Null(ClientConfig.Parse(body).DownloadsUrl);
    }
}
