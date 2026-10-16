using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using IdNet.Client.Storage;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto; // Identity + ToHex (the minted keypairs' wire form)
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan gateway-doh-dns: the DNS capability bit on the wire (Register/PeerEntry, tolerant both directions) and
/// its propagation through the server's directory to other members.</summary>
public class GatewayDohProtocolTests : IAsyncDisposable
{
    [Fact]
    public void Register_Dns_Serializes_And_A_Missing_Field_Reads_False() // old clients omit it — new servers must read false, not fail
    {
        var reg = new Register
        {
            NodeIdHex = "aa",
            PubKeyHex = "bb",
            Hostname = "gw",
            Network = "default",
            AuthMac = "cc",
            Gateway = true,
            Dns = true,
        };
        Assert.Contains("\"Dns\":true", System.Text.Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(reg, ControlFraming.Json)));

        var oldFrame = """{"NodeIdHex":"aa","PubKeyHex":"bb","Hostname":"gw","Network":"default","AuthMac":"cc"}"""; // a pre-feature frame: no Dns key at all
        Assert.False(JsonSerializer.Deserialize<Register>(oldFrame, ControlFraming.Json)!.Dns);
    }

    [Fact]
    public void PeerEntry_Dns_RoundTrips_And_A_Missing_Field_Reads_False() // old peers omit it — new clients must read false (no steering at them)
    {
        var entry = new PeerEntry { NodeIdHex = "aa", PubKeyHex = "bb", OverlayIp = "100.64.9.7", Gateway = true, Dns = true };
        Assert.True(JsonSerializer.Deserialize<PeerEntry>(System.Text.Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(entry, ControlFraming.Json)), ControlFraming.Json)!.Dns);

        var oldFrame = """{"NodeIdHex":"aa","PubKeyHex":"bb","OverlayIp":"100.64.9.7","Gateway":true}""";
        Assert.False(JsonSerializer.Deserialize<PeerEntry>(oldFrame, ControlFraming.Json)!.Dns);
    }

    [Fact]
    public async Task Server_Propagates_The_Dns_Capability_To_Other_Members() // the bit must reach peers via PeerJoined AND be in a late joiner's snapshot
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (_, kpA) = fx.Mint(name: "client-a"); // minted into the default network — its record exists, so admission passes
        var (connA, regA, _) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kpA.Id), kpA.Public.ToHex(),
            ControlClient.PskDefault, NetworkInfo.DefaultNetworkId, "client-a", cts.Token);
        Assert.NotNull(regA);

        // A gateway joins WITH the capability — member A must see it in a PeerJoined broadcast…
        var (_, kpB) = fx.Mint(name: "gw-b");
        await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kpB.Id), kpB.Public.ToHex(),
            ControlClient.PskDefault, NetworkInfo.DefaultNetworkId, "gw-b", cts.Token, gateway: true, dns: true);

        var frame = await ControlFraming.ReadAsync(connA.GetStream(), cts.Token);
        Assert.True(frame is PeerJoined { Peer.Gateway: true, Peer.Dns: true }, $"expected a PeerJoined carrying the capability, got {frame?.GetType().Name}");

        // …and a late joiner's directory snapshot must carry it too.
        var (_, kpC) = fx.Mint(name: "client-c");
        var (connC, regC, _) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kpC.Id), kpC.Public.ToHex(),
            ControlClient.PskDefault, NetworkInfo.DefaultNetworkId, "client-c", cts.Token);
        Assert.NotNull(regC);
        var bEntry = Assert.Single(regC!.Peers, p => p.NodeIdHex == Identity.Display(kpB.Id));
        Assert.True(bEntry.Gateway && bEntry.Dns);

        connA.Dispose(); // the raw connections are ours to close (the fixture disposes only the server)
        connC.Dispose();
    }

    public async ValueTask DisposeAsync() => await Task.CompletedTask;
}

/// <summary>Plan gateway-doh-dns, the core steering rule in OnTunPacketAsync: a full-tunnel client's UDP :53 query is
/// rewritten toward the selected gateway when it advertises the capability (and counted), and takes today's NAT path
/// byte-for-byte otherwise. Split mode never steers; queries already addressed to the gateway are left alone.</summary>
public class GatewaySteeringTests : IAsyncDisposable
{
    private static async Task<(MeshNode Gw, ITun ObsGw, List<byte[]> Seen)> StartGatewayAsync(MeshServerFixture fx, bool serveDns, CancellationToken ct)
    {
        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        var seen = new List<byte[]>();
        _ = obsGw.RunAsync((pkt, len, _) => { lock (seen) { seen.Add(pkt.AsSpan(0, len).ToArray()); } return ValueTask.CompletedTask; }, ct);
        var gw = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true, ServeDns = serveDns }); // plan gateway-doh-dns capability bit
        await gw.StartAsync(ct);
        return (gw, obsGw, seen);
    }

    private static byte[] DnsQueryPacket(IPAddress src, IPAddress dst) =>
        UdpOverIpv4.Build(src, dst, 53001, 53, DnsWire.BuildQuery(0x1234, "steer.example", DnsWire.TypeA));

    [Fact]
    public async Task Full_Tunnel_Client_Steers_Dns_To_A_Capable_Gateway() // acceptance: :53 leaves toward the selected gateway's overlay IP, payload intact
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var fx = MeshServerFixture.Create();

        var (gw, _, seen) = await StartGatewayAsync(fx, serveDns: true, cts.Token);
        Assert.NotNull(gw.OverlayIp); // registered before any steering can target it

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true });
        await client.StartAsync(cts.Token);
        await ControlClient.WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), cts.Token, 8_000); // the directory (with the capability) is in

        obsC.Write(DnsQueryPacket(client.OverlayIp!, IPAddress.Parse("8.8.8.8")));
        var deadline = DateTime.UtcNow.AddSeconds(10); // wait for the gateway's TUN to see it (handshake + send)
        byte[]? arrived = null;
        while (arrived is null && DateTime.UtcNow < deadline)
        {
            lock (seen)
            {
                if (seen.Count > 0)
                {
                    arrived = seen[0];
                }
            }

            await Task.Delay(50).WaitAsync(cts.Token);
        }

        Assert.NotNull(arrived);
        Assert.True(UdpOverIpv4.TryParse(arrived!, out _, out var srcPort, out var dstPort, out var payload), "the gateway must receive a well-formed UDP datagram");
        Assert.Equal(gw.OverlayIp, new IPAddress(arrived.AsSpan(16, 4))); // destination REWRITTEN to the gateway's overlay IP…
        Assert.Equal(53001, srcPort);                                    // …source port preserved (the reply must match the resolver socket)
        Assert.Equal(53, dstPort);                                       // no port rewriting — the gateway answers on 53
        Assert.True(DnsWire.TryParseQuery(payload, out _, out var name, out _, out _), "the DNS payload survives the rewrite");
        Assert.Equal("steer.example", name);

        await ControlClient.WaitUntilAsync(() => client.GetTrafficStats().DnsSteered >= 1, cts.Token, 5_000); // counted for stats (acceptance: per-gateway counters)
    }

    [Fact]
    public async Task Full_Tunnel_Client_Falls_Back_To_Legacy_Egress_Without_The_Capability() // acceptance #4: old gateway → today's NAT path byte-for-byte
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var fx = MeshServerFixture.Create();

        var (gw, _, seen) = await StartGatewayAsync(fx, serveDns: false, cts.Token); // advertises exit but NOT DNS (an old build)

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true });
        await client.StartAsync(cts.Token);
        await ControlClient.WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), cts.Token, 8_000);

        obsC.Write(DnsQueryPacket(client.OverlayIp!, IPAddress.Parse("8.8.8.8")));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        byte[]? arrived = null;
        while (arrived is null && DateTime.UtcNow < deadline)
        {
            lock (seen)
            {
                if (seen.Count > 0)
                {
                    arrived = seen[0];
                }
            }

            await Task.Delay(50).WaitAsync(cts.Token);
        }

        Assert.NotNull(arrived); // it still leaves through the gateway…
        Assert.Equal(IPAddress.Parse("8.8.8.8"), new IPAddress(arrived!.AsSpan(16, 4))); // …with its ORIGINAL destination (plaintext NAT egress)
        Assert.Equal(0, client.GetTrafficStats().DnsSteered);                            // and nothing was rewritten
    }

    [Fact]
    public async Task Full_Tunnel_Client_With_SteerDns_Off_Does_Not_Steer_Even_To_A_Capable_Gateway() // plan client-dns-system-mode
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var fx = MeshServerFixture.Create();

        var (gw, _, seen) = await StartGatewayAsync(fx, serveDns: true, cts.Token); // the gateway DOES serve DNS…
        Assert.NotNull(gw.OverlayIp);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true, SteerDns = false }); // …but the client opted out
        await client.StartAsync(cts.Token);
        await ControlClient.WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), cts.Token, 8_000); // the directory (with the capability) is in

        obsC.Write(DnsQueryPacket(client.OverlayIp!, IPAddress.Parse("8.8.8.8")));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        byte[]? arrived = null;
        while (arrived is null && DateTime.UtcNow < deadline)
        {
            lock (seen)
            {
                if (seen.Count > 0)
                {
                    arrived = seen[0];
                }
            }

            await Task.Delay(50).WaitAsync(cts.Token);
        }

        Assert.NotNull(arrived); // it rides the tunnel to the exit peer like any full-tunnel packet…
        Assert.Equal(IPAddress.Parse("8.8.8.8"), new IPAddress(arrived!.AsSpan(16, 4))); // …with its ORIGINAL destination
        Assert.Equal(0, client.GetTrafficStats().DnsSteered);                            // and the steering counter did not move
    }

    [Fact]
    public async Task Split_Mode_Dns_Is_Not_Steered() // split mode: :53 never enters the TUN path — foreign destinations are dropped by design
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var fx = MeshServerFixture.Create();

        var (_, _, seen) = await StartGatewayAsync(fx, serveDns: true, cts.Token);
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC); // FullTunnel defaults to false — split mode
        await client.StartAsync(cts.Token);

        obsC.Write(DnsQueryPacket(IPAddress.Parse("192.0.2.5"), IPAddress.Parse("8.8.8.8")));
        await Task.Delay(750).WaitAsync(cts.Token); // generous settle window: a steered packet would arrive in milliseconds

        lock (seen)
        {
            Assert.Empty(seen);                       // nothing reached the gateway…
        }

        Assert.True(client.GetTrafficStats().DropUnroutable >= 1); // …the query was dropped as unroutable foreign traffic, exactly like today
    }

    [Fact]
    public async Task Queries_Already_Addressed_To_The_Gateway_Are_Not_Rewritten() // a resolver pinned at <gw>:53 is a direct peer hit — no double processing
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var fx = MeshServerFixture.Create();

        var (gw, _, seen) = await StartGatewayAsync(fx, serveDns: true, cts.Token);
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true });
        await client.StartAsync(cts.Token);
        await ControlClient.WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), cts.Token, 8_000);

        obsC.Write(DnsQueryPacket(client.OverlayIp!, gw.OverlayIp!)); // already addressed at the gateway (the DnsPolicy endpoint)
        var deadline = DateTime.UtcNow.AddSeconds(10);
        byte[]? arrived = null;
        while (arrived is null && DateTime.UtcNow < deadline)
        {
            lock (seen)
            {
                if (seen.Count > 0)
                {
                    arrived = seen[0];
                }
            }

            await Task.Delay(50).WaitAsync(cts.Token);
        }

        Assert.NotNull(arrived); // it still arrives…
        Assert.Equal(gw.OverlayIp, new IPAddress(arrived!.AsSpan(16, 4))); // …unchanged (direct peer hit, not a rewrite)
        Assert.Equal(0, client.GetTrafficStats().DnsSteered);              // and the steering counter did not move
    }

    public async ValueTask DisposeAsync() => await Task.CompletedTask;
}

/// <summary>Plan gateway-doh-dns: the GatewayDns component — a real listener on an ephemeral loopback port (no root),
/// answering *.idnet from its directory view and forwarding foreign names through an injected scripted DoH provider.</summary>
public class GatewayDnsComponentTests : IAsyncDisposable
{
    private static readonly IPAddress ProviderAnswer = IPAddress.Parse("93.184.216.34");

    /// <summary>A scripted DoH provider: NOERROR/A for every query, with the requests recorded (the forwarding evidence).</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public List<byte[]> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            lock (Bodies)
            {
                Bodies.Add(body);
            }

            if (DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out _))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, true, 45, ProviderAnswer))
                    { Headers = { ContentType = new MediaTypeHeaderValue("application/dns-message") } },
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        }
    }

    private static (GatewayDns Gw, ScriptedHandler Handler) Build(int port)
    {
        var handler = new ScriptedHandler();
        // The internal ctor: ephemeral loopback bind + the scripted provider standing in for a real DoH endpoint.
        var gw = new GatewayDns("https://doh.test/dns-query", () => [new MeshPeer("aa11", "alice", "100.65.1.10")], port, dohFactory: (url, diag) =>
            new DohClient(url, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag, handler));
        return (gw, handler);
    }

    private static async Task<(int Rcode, List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> Answers)> QueryAsync(int port, string name)
    {
        using var udp = new System.Net.Sockets.UdpClient();
        const ushort id = 0xBEEF;
        await udp.SendAsync(DnsWire.BuildQuery(id, name, DnsWire.TypeA), new IPEndPoint(IPAddress.Loopback, port));
        var recv = await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(DnsWire.TryParseResponse(recv.Buffer, out _, out var rcode, out _, out var answers), $"unparseable DNS response for '{name}'");
        return (rcode, answers);
    }

    [Fact]
    public async Task Serves_The_Zone_And_Forwards_Foreign_Names_Via_Doh() // acceptance: *.idnet local, foreign names over DoH only
    {
        var port = TakeFreeUdpPort();
        var (gw, handler) = Build(port);
        await using var _gw = gw;
        gw.Start(IPAddress.Loopback);

        Assert.True(gw.Running);
        Assert.Equal($"127.0.0.1:{port}", $"{gw.BindAddress}:{gw.Port}"); // the endpoint clients steer :53 toward (the UI status block)

        var (zoneRc, zoneAnswers) = await QueryAsync(port, "alice.work.idnet");   // a mesh device name…
        Assert.Equal(DnsWire.RcodeNoError, zoneRc);
        Assert.Equal(IPAddress.Parse("100.65.1.10"), Assert.Single(zoneAnswers).A);

        var (foreignRc, foreignAnswers) = await QueryAsync(port, "www.example.com"); // …and a foreign one
        Assert.Equal(DnsWire.RcodeNoError, foreignRc);
        Assert.Equal(ProviderAnswer, Assert.Single(foreignAnswers).A);

        lock (handler.Bodies)
        {
            Assert.Single(handler.Bodies); // exactly ONE provider round-trip — the zone answer never touched it
        }
    }

    [Fact]
    public async Task Stop_Releases_The_Port_And_A_Restart_Binds_Again() // overlay-IP reassignment re-binds through Start again
    {
        var port = TakeFreeUdpPort();
        var (gw, _) = Build(port);
        await using var _gw = gw;

        gw.Start(IPAddress.Loopback);
        Assert.True(gw.Running);
        gw.Stop();
        Assert.False(gw.Running);
        Assert.Equal(0, gw.Port); // no listener left behind to answer (or steal) the port

        gw.Start(IPAddress.Loopback); // a re-bind must succeed — the previous listener released cleanly
        Assert.True(gw.Running);
    }

    [Fact]
    public async Task Answers_Own_Name_From_The_Live_Self_Provider() // plan resolver-self-name-nxdomain: self is ABSENT from the peer list — the live provider answers its own name, tracks a reassignment without any rebuild, and stays silent before registration (AC2/AC3)
    {
        var port = TakeFreeUdpPort();
        IPAddress? ownIp = null; // unregistered at Start — no self answer to lie about yet
        const string selfName = "gw-self";
        Func<(string Name, IPAddress? OverlayIp)?> selfProvider = () => ownIp is { } ip ? (name: selfName, ip) : null; // live read of the CURRENT value at query time — a construction-time capture would go stale on reassignment
        var handler = new ScriptedHandler();
        var gw = new GatewayDns("https://doh.test/dns-query", () => [new MeshPeer("aa11", "alice", "100.65.1.10")], port, dohFactory: (url, diag) =>
            new DohClient(url, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag, handler), self: selfProvider); // the peer list deliberately does NOT contain gw-self
        await using var _gw = gw;

        gw.Start(IPAddress.Loopback);
        Assert.True(gw.Running);

        var (preRc, _) = await QueryAsync(port, "gw-self.work.idnet");
        Assert.Equal(DnsWire.RcodeNxDomain, preRc); // AC3: before registration completes there is no self answer…

        ownIp = IPAddress.Parse("100.65.9.20"); // …registration assigns an overlay IP — the SAME listener now answers it (no rebuild)
        var (rc, answers) = await QueryAsync(port, "gw-self.work.idnet");
        Assert.Equal(DnsWire.RcodeNoError, rc);
        Assert.Equal(ownIp, Assert.Single(answers).A);

        ownIp = IPAddress.Parse("100.65.9.21"); // overlay-IP reassignment: the answer tracks it live (AC2) — no stale entry, no rebind
        var (rc2, answers2) = await QueryAsync(port, "gw-self.work.idnet");
        Assert.Equal(DnsWire.RcodeNoError, rc2);
        Assert.Equal(IPAddress.Parse("100.65.9.21"), Assert.Single(answers2).A);

        var (zoneRc, zoneAnswers) = await QueryAsync(port, "alice.work.idnet"); // foreign peer resolution is unchanged — still from the live directory view…
        Assert.Equal(DnsWire.RcodeNoError, zoneRc);
        Assert.Equal(IPAddress.Parse("100.65.1.10"), Assert.Single(zoneAnswers).A);

        lock (handler.Bodies) { Assert.Empty(handler.Bodies); } // …and every answer above was local — the provider never saw a *.idnet query
    }

    private static int TakeFreeUdpPort()
    {
        using var probe = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!)!.Port; // released here — the component binds it moments later (test-only race window)
    }

    public async ValueTask DisposeAsync() => await Task.CompletedTask;
}

/// <summary>Plan gateway-doh-dns: the machine-local dns.json store — defaults, preset resolution, persistence and reseed.</summary>
public class GatewayDnsSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"idnet-gw-dns-{Guid.NewGuid():N}");

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ } }

    [Fact]
    public void A_Fresh_Machine_Reads_The_Defaults() // on by default with Cloudflare (plan decision 4)
    {
        var s = new GatewayDnsSettings(Path.Combine(_dir, "fresh.json"));
        Assert.True(s.Enabled);
        Assert.Equal(GatewayDnsSettings.CloudflareUrl, s.ProviderUrl);
    }

    [Theory]
    [InlineData("cloudflare", GatewayDnsSettings.CloudflareUrl)]
    [InlineData("google", GatewayDnsSettings.GoogleUrl)]
    [InlineData("adguard", GatewayDnsSettings.AdGuardUnfilteredUrl)] // the UNFILTERED endpoint — filtered ones would eat mesh domains
    public void Presets_Resolve_To_Their_Endpoints(string preset, string expected) => Assert.Equal(expected, GatewayDnsSettings.Resolve(preset));

    [Fact]
    public void A_Custom_Https_Passses_Through_And_Garbage_Is_Rejected()
    {
        var custom = "https://doh.example.net:8443/query";
        Assert.Equal(custom, GatewayDnsSettings.Resolve(custom)); // a self-hosted provider (the plan's privacy escape hatch)
        Assert.Null(GatewayDnsSettings.Resolve("not-a-url"));
        Assert.Null(GatewayDnsSettings.Resolve("ftp://nope.example/"));
    }

    [Fact]
    public void Edits_Persist_And_Survive_A_Reload() // same store conventions as routing.json: atomic write, memory authoritative on read-back
    {
        var path = Path.Combine(_dir, "dns.json");
        {
            var s = new GatewayDnsSettings(path);
            s.SetEnabled(false);      // --no-dns equivalent in the file…
            s.SetProviderUrl("google"); // …and a preset by name
        }

        var reloaded = new GatewayDnsSettings(path);
        Assert.False(reloaded.Enabled);
        Assert.Equal(GatewayDnsSettings.GoogleUrl, reloaded.ProviderUrl);
    }

    [Fact]
    public void A_Corrupt_File_Reseeds_The_Defaults_Rather_Than_Failing() // the ProfileStore convention: a bad file never crashes start-up
    {
        Directory.CreateDirectory(_dir); // the settings ctor would create it too — but this test writes first (a pre-existing corrupt file)
        var path = Path.Combine(_dir, "dns.json");
        File.WriteAllText(path, "{ not json at all");

        var s = new GatewayDnsSettings(path);
        Assert.True(s.Enabled);
        Assert.Equal(GatewayDnsSettings.CloudflareUrl, s.ProviderUrl);
    }
}

/// <summary>Plan gateway-doh-dns: the CLI overrides — --no-dns and --doh-url (validated at start-up, not mid-session).</summary>
public class GatewayDohCliTests
{
    private const string Usage = "usage";

    [Fact]
    public void No_Dns_Flips_The_Flag() // exit role without mesh DNS — clients fall back to legacy :53 egress through its NAT
    {
        var (opts, err) = IdNet.Client.Cli.CliOptions.Parse(["--exit-node", "--no-dns"], Usage);
        Assert.Null(err);
        Assert.True(opts!.NoDns);
        Assert.False(opts.DohUrl is not null);
    }

    [Fact]
    public void Doh_Accepts_A_Preset_Name_Or_A_Custom_Url()
    {
        var (preset, err1) = IdNet.Client.Cli.CliOptions.Parse(["--exit-node", "--doh-url", "google"], Usage);
        Assert.Null(err1);
        Assert.Equal("google", preset!.DohUrl);

        var (custom, err2) = IdNet.Client.Cli.CliOptions.Parse(["--exit-node", "--doh-url", "https://doh.example.net/query"], Usage);
        Assert.Null(err2);
        Assert.Equal("https://doh.example.net/query", custom!.DohUrl);
    }

    [Fact]
    public void Doh_Rejects_A_Value_That_Is_Neither_Preset_Nor_Url() // a typo fails at start-up with an actionable message, not mid-session
    {
        var (opts, err) = IdNet.Client.Cli.CliOptions.Parse(["--exit-node", "--doh-url", "bogus-provider"], Usage);
        Assert.Null(opts);
        Assert.Contains("cloudflare, google, adguard", err!);
    }

    [Fact]
    public void Doh_Without_A_Value_Is_An_Error()
    {
        var (opts, err) = IdNet.Client.Cli.CliOptions.Parse(["--exit-node", "--doh-url"], Usage);
        Assert.Null(opts);
        Assert.Contains("--doh-url needs a PROVIDER argument", err!);
    }
}
