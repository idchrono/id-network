using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Settings;
using IdNet.Server;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>IDNET_WEB_TRUST_PROXY / forwarded headers (plan admin-public-exposure-hardening task 04; the repeatable
/// --web-trust-proxy flag was slimmed away by spec #236; task 02 moved the live list to settings.json + the Web UI card —
/// the env var is now the boot HARD override). Two halves: unit pins on the Program.cs collector
/// (<see cref="TrustProxyArg.Entries"/>) and <see cref="ProxyTrust.Parse"/>, plus live HTTP tests
/// in AuthWebApiTests style (real WebServer on port 0 + directly-held SecurityService) proving the lockout-keying effect
/// through the live trust snapshot. The loopback-bind wrinkle is designed around by choosing trust
/// lists relative to the TEST peer (always 127.0.0.1): untrusted scenario trusts only 10.9.9.9 so the real peer falls
/// outside the list, trusted scenario trusts the CIDR 127.0.0.0/8 so it matches via KnownIPNetworks. The observable for
/// "which address keys the bucket" is whether SecurityService.TryBeginLogin refuses a key — forged XFF values either appear as locked
/// sources or don't, deterministically, without any log introspection. Plus one end-to-end live-swap case: a saved list
/// rekeys the bucket on the very NEXT request.</summary>
[Collection("web-env")] // the snapshot is process-wide and the env override is read live — serialized against ServerSettingsWebApiTests' env window (spec #236).
public sealed class TrustProxyTests : IAsyncLifetime
{
    private const string Token = "trust-proxy-test-token";

    private readonly List<Func<Task>> _cleanup = [];
    private string _root = null!;

    public ValueTask InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"idnet-trustproxy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var f in _cleanup)
        {
            try { await f(); } catch { /* best effort */ }
        }

        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ---- parsing unit pins ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Entries_Reads_The_Comma_Separated_Env_List()
    {
        Assert.Null(TrustProxyArg.Entries(null));       // unset ⇒ feature off, no middleware
        Assert.Null(TrustProxyArg.Entries(""));         // blank env is no configuration
        Assert.Null(TrustProxyArg.Entries("  , , "));   // all-empty entries drop ⇒ still unset
        Assert.Null(TrustProxyArg.Entries("   "));

        Assert.Equal(["10.9.9.9"], TrustProxyArg.Entries("10.9.9.9"));
        Assert.Equal(["10.9.9.9", "fd00::/8"], TrustProxyArg.Entries("10.9.9.9,fd00::/8"));                                  // a unit install renders exactly this CSV
        Assert.Equal(new[] { "203.0.113.7", "203.0.113.8" }, TrustProxyArg.Entries(" 203.0.113.7 , 203.0.113.8 "));          // splits on commas, trims
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
    /// flag unset = no forwarded-headers middleware at all. Spec #236 task 02: the boot-frozen ProxyTrust became the live
    /// <see cref="ProxyTrustState"/> — the same snapshot the PUT /api/settings/trust-proxy endpoint swaps (a
    /// <paramref name="settings"/> store enables that channel, mirroring the real server).</summary>
    private (SecurityService Svc, HttpClient Http, ProxyTrustState? State) StartServer(string[]? trust, JoinLinkStore? joinLinks = null, IClientAdmin? clients = null, SettingsStore? settings = null)
    {
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var svc = new SecurityService(Path.Combine(dir, "security.json"));
        var state = trust is null ? null : new ProxyTrustState(ProxyTrust.Parse(trust));
        var web = new WebServer(new WebOptions(0, Token, new InMemoryNetworkRegistry(), clients ?? new ClientStore(null, new byte[32]),
            joinLinks, Security: svc, TrustProxy: state, Settings: settings));
        web.Start();
        var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(60) };
        _cleanup.Add(() => { http.Dispose(); return Task.CompletedTask; });
        _cleanup.Add(async () => await web.DisposeAsync());
        _cleanup.Add(() => { svc.Dispose(); return Task.CompletedTask; });
        return (svc, http, state);
    }

    /// <summary>POSTs a login with an optional X-Forwarded-For header and returns the status. Wrong token + TOTP off hits
    /// the uniform failure path (EndLoginFailedAsync → 1 s delay — tests budget ~5 s per lockout drive).</summary>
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

    /// <summary>Whether the lockout bucket keyed <paramref name="source"/> refuses a login right now, probed through the
    /// atomic admission API. An admitted probe is released as a success, which wipes that key's history — so each key is
    /// probed only once its history no longer matters to the test.</summary>
    private static bool IsRefused(SecurityService svc, string source)
    {
        if (!svc.TryBeginLogin(source))
        {
            return true;
        }

        svc.EndLogin(source, success: true);
        return false;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Untrusted_Peer_Forged_Xff_Mints_No_Buckets_And_Cannot_Hide_The_Source()
    {
        // Trust list names ONLY 10.9.9.9 — our real peer (loopback) is outside it, so the middleware must drop XFF entirely.
        var (svc, http, _) = StartServer(["10.9.9.9"]);

        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            var s = await LoginAsync(http, "wrong-token-" + i, xff: $"203.0.113.{i + 1}"); // five DIFFERENT forged client IPs…
            Assert.Equal(HttpStatusCode.Unauthorized, s);
        }

        // …all counted in ONE bucket keyed on the TRUE peer, and no forged value ever became a source of its own.
        Assert.True(IsRefused(svc, IPAddress.Loopback.ToString()));
        foreach (var spoofed in new[] { "203.0.113.1", "203.0.113.5" })
        {
            Assert.False(IsRefused(svc, spoofed));
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginAsync(http, Token));          // shared bucket ⇒ correct credentials locked out too…
        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginAsync(http, Token, xff: "1.2.3.4")); // …and a fresh forgery cannot escape it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Trusted_Proxy_Cidr_Distinct_Client_Ips_Get_Independent_Lockout_Budgets()
    {
        // Trust the CIDR covering our real peer — exercises KnownIPNetworks matching AND rewrites RemoteIpAddress per XFF.
        var (svc, http, _) = StartServer(["127.0.0.0/8"]);

        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(http, "wrong-token-" + i, xff: "203.0.113.1"));
        }

        Assert.True(IsRefused(svc, "203.0.113.1"));                                          // failures followed the FORWARDED address…
        Assert.False(IsRefused(svc, IPAddress.Loopback.ToString()));                         // …not the proxy's own socket
        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginAsync(http, Token, xff: "203.0.113.1")); // that client is locked out…
        Assert.Equal(HttpStatusCode.OK, await LoginAsync(http, Token, xff: "203.0.113.2"));   // …while a different forwarded IP keeps its full budget
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Forwarded_Probe_Scheme_Reaches_Join_Links_Only_From_Trusted_Peer()
    {
        // X-Forwarded-Proto effect end-to-end: join-link URLs are built from ctx.Request.Scheme + Host (ClientsEndpoints),
        // so behind NPM they must flip to https:// ONLY when the peer is trusted.
        var (_, httpTrusted, _) = StartServer(["127.0.0.1"], joinLinks: new JoinLinkStore());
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

        var (_, httpPlain, _) = StartServer(null, joinLinks: new JoinLinkStore()); // flag unset ⇒ no middleware at all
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Trusted_Proxy_Join_Link_Is_Exactly_The_Public_Https_Origin()
    {
        // Behind NPM (issue #13): trusted peer ⇒ forwarded proto + the public Host, no listen port, no WAN IP.
        var (_, http, _) = StartServer(["127.0.0.1"], joinLinks: new JoinLinkStore());
        var link = await CreateClientBehindProxyAsync(http, "phone");
        var token = link[(link.Length - 22)..];
        Assert.Equal("https://admin.example.com/join/" + token, link);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Untrusted_Peer_Join_Link_Keeps_Http_But_Follows_The_Host()
    {
        // Middleware present, peer (loopback) NOT in the trust list ⇒ X-Forwarded-Proto is ignored; the host always
        // follows the Host header as sent.
        var (_, http, _) = StartServer(["10.0.0.1"], joinLinks: new JoinLinkStore());
        var link = await CreateClientBehindProxyAsync(http, "tablet");
        var token = link[(link.Length - 22)..];
        Assert.Equal("http://admin.example.com/join/" + token, link);
    }

    // ---- no downloadsUrl in minted configs (plan #38: the update origin is the client's source list) -------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Minted_Config_Carries_No_DownloadsUrl()
    {
        // The redeemed /join/<token>/config of a device minted through POST /api/clients behind the public https origin:
        // the update origin no longer rides the config — the client learns its source from the server's announcement.
        var (_, http, _) = StartServer(["127.0.0.1"], joinLinks: new JoinLinkStore());
        var link = await CreateClientBehindProxyAsync(http, "phone", host: "id.example.com");
        using var res = await http.GetAsync($"/join/{link[(link.Length - 22)..]}/config");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("downloadsUrl", body);
        Assert.Equal("phone", ClientConfig.Parse(body).Name); // still a complete, importable config
    }

    // ---- live list swap (spec #236 task 02): effective on the NEXT request --------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Saved_Trust_List_Rekeys_The_Lockout_Bucket_On_The_Next_Request()
    {
        // Boot trust names ONLY 10.9.9.9 — our loopback peer is outside it: X-Forwarded-For stays untrusted noise…
        var settingsPath = Path.Combine(_root, "live-settings.json");
        var settings = SettingsStore.Open(settingsPath);
        var (svc, http, state) = StartServer(["10.9.9.9"], settings: settings);
        Assert.NotNull(state);

        Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(http, "wrong", xff: "203.0.113.66"));
        Assert.False(IsRefused(svc, "203.0.113.66")); // the forged value was stripped, nothing keyed on it

        // …PUT /api/settings/trust-proxy saves ["127.0.0.0/8"] and swaps the shared snapshot (no restart, no rebind)…
        using var put = new HttpRequestMessage(HttpMethod.Put, "/api/settings/trust-proxy")
        {
            Content = new StringContent("""["127.0.0.0/8"]""", Encoding.UTF8, "application/json"),
        };
        put.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token);
        using var resPut = await http.SendAsync(put);
        Assert.Equal(HttpStatusCode.OK, resPut.StatusCode);
        Assert.Equal(["127.0.0.0/8"], settings.Get<string[]?>(SettingsStore.TrustProxyKey, null)!); // persisted for the next boot

        // …and the VERY NEXT request behaves as if the server had booted with that list:
        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(http, "wrong-token-" + i, xff: "203.0.113.77"));
        }

        Assert.True(IsRefused(svc, "203.0.113.77"));                    // forwarded address now owns the bucket…
        Assert.False(IsRefused(svc, IPAddress.Loopback.ToString()));    // …not the proxy's own socket
    }
}
