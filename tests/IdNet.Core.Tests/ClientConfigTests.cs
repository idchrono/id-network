using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Net;
using System.Text;
using Xunit;

namespace IdNet.Tests;

public class ClientConfigTests
{
    private const string Key32 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"; // 32 bytes hex
    private const string ServerPub = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210"; // the server's 32-byte static public key, hex

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Round_Trip_Preserves_All_Fields()
    {
        var cfg = new ClientConfig
        {
            Server = "vps.example",
            TcpPort = 7443,
            UdpPort = 7444,
            ServerPubHex = ServerPub,
            Name = "home",
            Network = "default",
            ClientId = "c-abc123",
            NodeKeyHex = Key32,
        };
        var back = ClientConfig.Parse(cfg.ToJson());
        Assert.Equal("vps.example", back.Server);
        Assert.Equal((7443, 7444), (back.TcpPort, back.UdpPort));
        Assert.Equal(ServerPub, back.ServerPubHex);
        Assert.Equal("home", back.Name);
        Assert.Equal("default", back.Network);
        Assert.Equal("c-abc123", back.ClientId);
        Assert.Equal(Key32, back.NodeKeyHex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Per_Client_Node_Key_Round_Trips_And_Rebuilds_Identity()
    {
        // The Android import (plan SPLIT T8) does exactly this: ClientConfig.Parse -> NodeKeyHex -> KeyPair.FromPrivate.
        // The rebuilt key must reproduce the same node id + public key, or the server's per-client record won't match.
        var kp = KeyPair.Generate();
        var cfg = new ClientConfig
        {
            Server = "vps.example",
            ServerPubHex = ServerPub,
            Name = "alice-phone",
            Network = "work",
            ClientId = "c-abc123",
            NodeKeyHex = Convert.ToHexString(kp.Private).ToLowerInvariant(),
        };
        var back = ClientConfig.Parse(cfg.ToJson());
        Assert.Equal(Convert.ToHexString(kp.Private).ToLowerInvariant(), back.NodeKeyHex);
        var rebuilt = KeyPair.FromPrivate(Convert.FromHexString(back.NodeKeyHex));
        Assert.Equal(Identity.Display(kp.Id), Identity.Display(rebuilt.Id));      // same node id -> record lookup matches
        Assert.Equal(kp.Public.ToHex(), rebuilt.Public.ToHex());                 // same pubkey -> the session handshake proves the record's key
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void KeyPair_Save_Is_Atomic_Round_Trips_And_Leaves_No_Tmp()
    {
        // Plan container-deploy (backups prerequisite): the exit gateway's key lives in the data dir — a crash
        // mid-save must not leave a torn file, so Save writes tmp + rename like the other stores.
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-kp-{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "gateway-key.json");
        try
        {
            var kp = KeyPair.Generate();
            kp.Save(path);
            var loaded = KeyPair.Load(path);
            Assert.Equal(kp.Private.ToHex(), loaded.Private.ToHex());
            Assert.Equal(kp.Public.ToHex(), loaded.Public.ToHex());
            Assert.Empty(Directory.GetFiles(dir, "*.tmp")); // #532: the writer's temp carries a random suffix (#442), so the "no temp left behind" property is pinned by the glob, not the old fixed `<path>.tmp` name
            kp.Save(path); // overwrite path (re-save on an existing file)
            Assert.Equal(Identity.Display(kp.Id), Identity.Display(KeyPair.Load(path).Id));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void KeyPair_Save_Is_0600_And_Load_Rejects_Wrong_Length_Or_Mismatched_Halves()
    {
        // #270: the gateway identity is a secret file — 0600 from birth (secrets-at-rest.md), and a corrupt file must
        // refuse to load instead of minting a node id from garbage key material.
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-kp-{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "gateway-key.json");
        try
        {
            var kp = KeyPair.Generate();
            kp.Save(path);
            if (!OperatingSystem.IsWindows()) // modes do not exist on Windows — the same guard as the other secret-file tests
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            }

            var priv31 = new string('a', 62); // 62 hex chars = 31 bytes — valid hex, wrong key
            File.WriteAllText(path, $$"""{"PrivateHex":"{{priv31}}","PublicHex":"{{kp.Public.ToHex()}}"}""");
            Assert.Throws<InvalidDataException>(() => KeyPair.Load(path));

            var mismatched = System.Text.Json.JsonSerializer.Serialize(new { PrivateHex = kp.Private.ToHex(), PublicHex = new string('b', 64) });
            File.WriteAllText(path, mismatched);
            Assert.Throws<InvalidDataException>(() => KeyPair.Load(path)); // 32-byte public half that does not derive from the private half

            kp.Save(path); // the honest round-trip still works after the tampering
            Assert.Equal(kp.Private.ToHex(), KeyPair.Load(path).Private.ToHex());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Defaults_Applied_When_Omitted_And_Unknown_Fields_Ignored() // older clients must read newer server output
    {
        var back = ClientConfig.Parse("""{"server":"h","serverPubHex":"fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210","nodeKeyHex":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","clientId":"c-1","network":"default","futureField":42}""");
        Assert.Equal((7443, 7443), (back.TcpPort, back.UdpPort));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Legacy_PskHex_Is_Ignored_On_Parse_And_Never_Emitted()
    {
        // Plan per-client-keys #17: the network PSK is gone. A pre-#17 config still carrying "pskHex" parses (the field is
        // ignored like any unknown one) but cannot connect without serverPubHex; a valid one never re-emits the field.
        var back = ClientConfig.Parse($$"""{"server":"h","pskHex":"aa","serverPubHex":"{{ServerPub}}","nodeKeyHex":"{{Key32}}","clientId":"c-1","network":"default"}""");
        Assert.Equal(ServerPub, back.ServerPubHex);
        Assert.DoesNotContain("psk", back.ToJson(), StringComparison.OrdinalIgnoreCase);
        Assert.ThrowsAny<Exception>(() => ClientConfig.Parse($$"""{"server":"h","pskHex":"aa","nodeKeyHex":"{{Key32}}","clientId":"c-1","network":"default"}"""));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Old_Dns_Field_Is_Ignored_On_Parse_And_Never_Emitted()
    {
        // Plan server-controlled-dns: the config carries no DNS settings anymore. Old configs that still carry
        // "dns" (and old UIs that still send it) must parse cleanly — unknown fields are ignored — and new output
        // never emits the field, so a config round-trips through an old client without breakage either way.
        var back = ClientConfig.Parse("""{"server":"h","serverPubHex":"fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210","nodeKeyHex":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","clientId":"c-1","network":"default","dns":["100.64.0.1","1.1.1.1"]}""");
        Assert.Equal("c-1", back.ClientId);
        Assert.DoesNotContain("dns", back.ToJson());
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("{}")]                    // no server
    [InlineData("""{"server":"h","serverPubHex":"fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210","nodeKeyHex":"zz","clientId":"c-1","network":"default"}""")] // garbage hex must fail at parse time, not connect time
    [InlineData("""{"server":"h","serverPubHex":"fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210","clientId":"c-1","network":"default"}""")] // no nodeKeyHex
    [InlineData("""{"server":"h","serverPubHex":"fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210","nodeKeyHex":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","clientId":"c-1"}""")] // no network
    [InlineData("""{"server":"h","serverPubHex":"fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210","nodeKeyHex":"ab","clientId":"c-1","network":"default"}""")] // nodeKeyHex not 32 bytes
    public void Invalid_Input_Throws(string json) => Assert.ThrowsAny<Exception>(() => ClientConfig.Parse(json));

    // Plan per-client-keys #17: serverPubHex is the remote static of the session handshake — a config without a valid
    // 32-byte key could never connect, so it is refused at import time with a readable reason.
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(null)]                                                                   // missing
    [InlineData("")]                                                                     // empty
    [InlineData("zz")]                                                                   // not hex
    [InlineData("fedcba9876543210")]                                                     // hex, but 8 bytes
    [InlineData("fedcba9876543210fedcba9876543210fedcba9876543210fedcba987654321")]      // 63 chars (odd)
    [InlineData("fedcba9876543210fedcba9876543210fedcba9876543210fedcba987654321000")]   // 33 bytes
    [InlineData("gedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210")]     // 64 chars, one non-hex
    public void Missing_Or_Malformed_ServerPubHex_Is_Rejected(string? serverPubHex)
    {
        var field = serverPubHex is null ? "" : $",\"serverPubHex\":\"{serverPubHex}\"";
        var json = $$"""{"server":"h"{{field}},"nodeKeyHex":"{{Key32}}","clientId":"c-1","network":"default"}""";
        var ex = Assert.ThrowsAny<Exception>(() => ClientConfig.Parse(json));
        if (serverPubHex is not null)
        {
            Assert.Contains("serverPubHex", ex.Message); // present-but-bad: the reason names the field
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Valid_ServerPubHex_Round_Trips_On_The_Wire()
    {
        var json = new ClientConfig { Server = "h", ServerPubHex = ServerPub, Network = "default", ClientId = "c-1", NodeKeyHex = Key32 }.ToJson();
        Assert.Contains($"\"serverPubHex\":\"{ServerPub}\"", json); // the wire name the server UI and every client agree on
        Assert.Equal(ServerPub, ClientConfig.Parse(json).ServerPubHex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Compact_Output_Is_Single_Line() // pasted into the Android dialog / QR codes — no newlines allowed
        => Assert.DoesNotContain('\n', new ClientConfig { Server = "h", ServerPubHex = ServerPub, Network = "default", ClientId = "c-1", NodeKeyHex = Key32 }.ToJson());

    // ---- downloadsUrl removed (plan #38): v1 configs minted by a #28 server still carry it ------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void V1_Config_With_DownloadsUrl_Parses_And_The_Field_Is_Dropped()
    {
        var back = ClientConfig.Parse($$"""{"server":"h","serverPubHex":"{{ServerPub}}","name":"home","downloadsUrl":"https://id.example.com/downloads/","nodeKeyHex":"{{Key32}}","clientId":"c-1","network":"default"}""");
        Assert.Equal(("h", "home", "c-1"), (back.Server, back.Name, back.ClientId));
        Assert.DoesNotContain("downloadsUrl", back.ToJson()); // nothing carries it forward
    }

    // ---- updateSignPublicHex (spec #210, retired by spec #461): an old server's key is ignored, never emitted ------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Old_Servers_UpdateSignPublicHex_Parses_And_Is_Never_Emitted()
    {
        const string Hex = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
        var back = ClientConfig.Parse($$"""{"server":"h","serverPubHex":"{{ServerPub}}","name":"home","nodeKeyHex":"{{Key32}}","clientId":"c-1","network":"default","updateSignPublicHex":"{{Hex}}"}""");
        Assert.Equal("home", back.Name);                                                        // the old shape still imports…
        Assert.DoesNotContain("updateSignPublicHex", back.ToJson(), StringComparison.Ordinal);  // …and nothing carries the key forward
    }

    // ---- FetchAsync (plan join-links): URL normalization + error mapping over a local HttpListener ----

    private const string FetchMessage_404 = "join link is expired, already used, or unknown — generate a new one in the server web ui";

    private static string JoinCfgJson() => new ClientConfig
    {
        Server = "203.0.113.7",
        ServerPubHex = ServerPub,
        Name = "phone",
        Network = "default",
        ClientId = "c-abc123",
        NodeKeyHex = Key32,
    }.ToJson();

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Loopback HttpListener with a path-driven handler; records the request paths for assertions.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Func<string, (int Status, string Body)> _handler;

        public string Prefix { get; }
        public List<string> RequestPaths { get; } = new();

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
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; } // Stop() mid-wait
                    var (status, body) = _handler(ctx.Request.Url!.AbsolutePath);
                    lock (RequestPaths)
                    {
                        RequestPaths.Add(ctx.Request.Url!.AbsolutePath);
                    }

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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Absolute_Config_Url_Parses_The_Body()
    {
        using var s = new LoopbackServer(_ => (200, JoinCfgJson()));
        var cfg = await ClientConfig.FetchAsync(s.Prefix + "cfg.json");
        Assert.Equal("203.0.113.7", cfg.Server);
        Assert.Equal("c-abc123", cfg.ClientId);
        Assert.Contains("/cfg.json", s.RequestPaths);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Bare_Join_Page_Link_Appends_Config()
    {
        using var s = new LoopbackServer(p => p == "/join/AbCdef1234567890123456/config" ? (200, JoinCfgJson()) : (404, "{}"));
        var cfg = await ClientConfig.FetchAsync(s.Prefix + "join/AbCdef1234567890123456"); // bare page link
        Assert.Equal("c-abc123", cfg.ClientId);
        Assert.Contains("/join/AbCdef1234567890123456/config", s.RequestPaths); // the /config suffix was added client-side
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_404_Maps_To_The_Link_Gone_Message()
    {
        using var s = new LoopbackServer(_ => (404, """{"error":"the join link has expired"}"""));
        var ex = await Assert.ThrowsAsync<Exception>(() => ClientConfig.FetchAsync(s.Prefix + "join/deadbeef"));
        Assert.Equal(FetchMessage_404, ex.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Other_Non200_Gets_A_Readable_Error()
    {
        using var s = new LoopbackServer(_ => (500, "boom"));
        var ex = await Assert.ThrowsAsync<Exception>(() => ClientConfig.FetchAsync(s.Prefix + "join/x"));
        Assert.Contains("HTTP 500", ex.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Rejects_A_Malformed_Body()
    {
        using var s = new LoopbackServer(_ => (200, "{ not json"));
        await Assert.ThrowsAsync<ArgumentException>(() => ClientConfig.FetchAsync(s.Prefix + "join/x"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Times_Out_When_The_Server_Hangs()
    {
        using var s = new LoopbackServer(_ => { Thread.Sleep(800); return (200, JoinCfgJson()); });
        var ex = await Assert.ThrowsAsync<Exception>(() =>
            ClientConfig.FetchAsync(s.Prefix + "join/x", timeout: TimeSpan.FromMilliseconds(200)));
        Assert.Contains("timed out", ex.Message);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("http://h:8787/join/abc", "http://h:8787/join/abc/config")]       // bare join page -> its config endpoint
    [InlineData("http://h:8787/join/abc/", "http://h:8787/join/abc/config")]       // trailing slash is harmless
    [InlineData("http://h:8787/join/abc/config", "http://h:8787/join/abc/config")] // direct config url passes through
    [InlineData("http://h:8787/cfg.json", "http://h:8787/cfg.json")]               // non-join urls pass through
    public void NormalizeJoinUrl_Rewrites_Bare_Join_Pages(string url, string expected)
        => Assert.Equal(expected, ClientConfig.NormalizeJoinUrl(url).ToString());

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("")]
    [InlineData("ftp://h/x")]
    [InlineData("localhost:8787/join/abc")] // no scheme — the dispatch happens in the CLI, not here
    [InlineData("not a url")]
    public void NormalizeJoinUrl_Rejects_Non_Http_Urls(string url)
        => Assert.Throws<ArgumentException>(() => ClientConfig.NormalizeJoinUrl(url));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Other_Non200_Redacts_The_Join_Token()
    {
        const string token = "AbCdef1234567890123456"; // #211: a fetch failure may name the host, never the token
        using var s = new LoopbackServer(_ => (500, "boom"));
        var ex = await Assert.ThrowsAsync<Exception>(() => ClientConfig.FetchAsync(s.Prefix + "join/" + token + "/config"));
        Assert.Contains("HTTP 500", ex.Message);
        Assert.Contains("/join/<redacted>/config", ex.Message); // the message keeps the shape that explains the failure…
        Assert.DoesNotContain(token, ex.Message); // …without re-leaking the credential it failed on
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Timeout_Redacts_The_Join_Token()
    {
        const string token = "AbCdef1234567890123456";
        using var s = new LoopbackServer(_ => { Thread.Sleep(800); return (200, JoinCfgJson()); });
        var ex = await Assert.ThrowsAsync<Exception>(() =>
            ClientConfig.FetchAsync(s.Prefix + "join/" + token, timeout: TimeSpan.FromMilliseconds(200)));
        Assert.Contains("timed out", ex.Message);
        Assert.Contains("/join/<redacted>/config", ex.Message);
        Assert.DoesNotContain(token, ex.Message);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("http://h:8787/join/abc/config", "http://h:8787/join/<redacted>/config")] // the normalized join config url
    [InlineData("http://h:8787/join/abc", "http://h:8787/join/<redacted>")]               // bare page link (never sent, same helper)
    [InlineData("http://h:8787/cfg.json", "http://h:8787/cfg.json")]                       // non-join urls pass through
    public void RedactJoinToken_Covers_The_Token_Segment(string url, string expected)
        => Assert.Equal(expected, ClientConfig.RedactJoinToken(new Uri(url)));

    // ---- #220 transport guard: plain http only to a private destination (IpPrivacy matrix + FetchAsync refusal) ----

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.9.9.9", true)]                                                       // the whole /8, not just .1
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]                                                  // 172.16.0.0/12 upper edge
    [InlineData("192.168.1.5", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.127.255.255", true)]                                                 // CGNAT 100.64.0.0/10 upper edge — the mesh overlay
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]                                                           // Uri.Host spells IPv6 in brackets
    [InlineData("::ffff:192.168.1.5", true)]                                              // IPv4-mapped judged as the v4 it carries
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST", true)]
    [InlineData("172.15.0.1", false)]                                                     // one below 172.16/12
    [InlineData("172.32.0.1", false)]                                                     // one above it
    [InlineData("100.128.0.1", false)]                                                    // one above the overlay space
    [InlineData("169.253.0.1", false)]
    [InlineData("193.168.0.1", false)]
    [InlineData("203.0.113.10", false)]                                                   // TEST-NET-3 — a public literal
    [InlineData("8.8.8.8", false)]
    [InlineData("[2001:db8::1]", false)]
    [InlineData("::ffff:203.0.113.10", false)]
    [InlineData("public.example.com", false)]                                             // hostnames are never private (no DNS at validation)
    [InlineData("localhost.localdomain", false)]                                          // only the literal name localhost counts
    [InlineData("", false)]
    public void IpPrivacy_Matrix(string host, bool expected)
        => Assert.Equal(expected, IpPrivacy.IsPrivateHost(host));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Plain_Http_To_Public_Ip_Is_Refused_Before_Any_Request()
    {
        const string token = "AbCdef1234567890123456";
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => ClientConfig.FetchAsync($"http://203.0.113.10:8787/join/{token}/config"));
        Assert.StartsWith(ClientConfig.InsecureHttpPrefix, ex.Message, StringComparison.Ordinal);
        Assert.Contains("https://", ex.Message);              // the sentence names the fix…
        Assert.Contains("--allow-insecure-config-url", ex.Message); // …and the escape hatch
        Assert.DoesNotContain(token, ex.Message);             // #211 rule: it may name the host, never the token
        // the ArgumentException is the proof no request was attempted: a sent request can only fail as a connect error.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Plain_Http_Hostname_Is_Refused_Without_Dns()
    {
        // the guard consults only the literal: the outcome is its own sentence, not a name-resolution error —
        // even a hostname that resolves nowhere rejects identically (AC3).
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => ClientConfig.FetchAsync("http://public.example.com/join/tok"));
        Assert.StartsWith(ClientConfig.InsecureHttpPrefix, ex.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Scheme_Case_Does_Not_Leak_Past_The_Guard()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => ClientConfig.FetchAsync("HTTP://203.0.113.10:8787/join/tok/config"));
        Assert.StartsWith(ClientConfig.InsecureHttpPrefix, ex.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Private_Http_And_The_Override_Keep_Working_As_Today()
    {
        using var s = new LoopbackServer(_ => (200, JoinCfgJson()));
        // Issue #628: an explicit 60 s budget — this test's claim is the GUARD's behaviour (loopback http fetches
        // without the override, the override fetches anyway), not the product's 20 s default; under a full-suite
        // run's thread-pool contention the in-process loopback server's answer can lag past that default (observed:
        // "fetching the config timed out after 20s"). The budget only bounds how long a real defect takes to surface.
        Assert.Equal("c-abc123", (await ClientConfig.FetchAsync(s.Prefix + "cfg.json", timeout: TimeSpan.FromSeconds(60))).ClientId); // loopback http: unchanged
        Assert.Equal("c-abc123", (await ClientConfig.FetchAsync(s.Prefix + "cfg.json", timeout: TimeSpan.FromSeconds(60), allowInsecureHttp: true)).ClientId); // override: fetches anyway
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fetch_Https_Skips_The_Guard_And_Reaches_The_Network()
    {
        // closed loopback port under https://: the request IS built — a connect error, never the guard sentence (AC6).
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ClientConfig.FetchAsync($"https://127.0.0.1:{FreePort()}/cfg.json"));
        Assert.DoesNotContain(ClientConfig.InsecureHttpPrefix, ex.Message, StringComparison.Ordinal);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("/etc/idnet/config.json", false)]     // a file path is not a url at all
    [InlineData("https://203.0.113.10/join/tok", false)] // https never warns
    [InlineData("http://100.64.0.1:8787/join/tok", false)] // overlay http is allowed — nothing to warn about
    [InlineData("http://203.0.113.10:8787/join/tok", true)] // the refused shape — what the CLI Warn gates on
    [InlineData("not a url", false)]
    public void IsInsecureConfigUrl_Gates_The_Warn_Without_Throwing(string url, bool expected)
        => Assert.Equal(expected, ClientConfig.IsInsecureConfigUrl(url));
}
