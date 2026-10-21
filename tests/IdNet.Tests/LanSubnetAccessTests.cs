using System.Net;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan exit-node-lan-access: mesh devices reach the physical LAN behind an exit node. Covers the shared CIDR
/// policy (<see cref="LanCidr"/>), wire compatibility (the field is optional in both directions — old builds keep their exact
/// shape), the server's authority rules on advertisements, and destination-aware exit selection end to end: a full-tunnel
/// client sends traffic for an advertised subnet and it lands on that gateway's TUN; with two gateways each subnet follows its
/// advertiser (longest prefix wins) while unmapped traffic keeps today's order.</summary>
public class LanSubnetAccessTests
{
    private static readonly byte[] Psk = System.Text.Encoding.UTF8.GetBytes("lan-access-psk-0123456789abcdef");

    /// <summary>A minimal IPv4 header (enough for MeshNode to read the destination) carrying a payload.</summary>
    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5 (no options)
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 8_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20);
        }
    }

    private sealed class EgressCollector // per-gateway egress accounting (the payload markers a gateway's TUN sees)
    {
        private readonly object _gate = new();
        private readonly List<string> _markers = [];

        public void Record(string marker)
        {
            lock (_gate)
            {
                _markers.Add(marker);
            }
        }
        public bool Has(string marker)
        {
            lock (_gate)
            {
                return _markers.Contains(marker);
            }
        }
    }

    // ---- LanCidr: the shared parse/policy/match policy -------------------------------------------------------

    [Fact]
    public void Parse_Masks_Host_Bits_To_The_Canonical_Network()
    {
        Assert.True(LanCidr.TryParse("192.168.50.7/24", out var p)); // a host address is accepted and normalized...
        Assert.Equal("192.168.50.0/24", p.Cidr);                     // ...so ".7/24" and ".0/24" are one subnet everywhere (store, directory, kernel)

        var ip = LanCidr.ToUInt32(IPAddress.Parse("192.168.50.200"));
        Assert.True(LanCidr.Contains(p, ip));
        Assert.False(LanCidr.Contains(p, LanCidr.ToUInt32(IPAddress.Parse("192.168.51.1")))); // the next subnet is outside

        var big = LanCidr.TryParse("10.0.0.0/8", out var p8);
        Assert.True(big);
        Assert.True(LanCidr.Contains(p8, LanCidr.ToUInt32(IPAddress.Parse("10.255.9.9")))); // /8 spans the whole first octet
    }

    [Theory]
    [InlineData("192.168.50")]        // bare IP — no explicit prefix is not an unambiguous CIDR here
    [InlineData("192.168.50./24")]    // malformed address
    [InlineData("300.1.1.1/24")]      // octet out of range
    [InlineData("192.168.50.7/33")]   // prefix out of range
    public void Parse_Rejects_Values_Outside_The_Acceptable_Form(string raw) => Assert.False(LanCidr.TryParse(raw, out _));

    [Fact]
    public void Policy_Floors_At_MinPrefix_And_Rejects_Overlay_Space()
    {
        // /0../7 PARSE fine but are refused by policy: too broad to be a LAN — one exit node must not claim most of the internet.
        Assert.True(LanCidr.TryParse("0.0.0.0/7", out var tooBroad));
        Assert.NotNull(LanCidr.ValidatePolicy(tooBroad));

        // The mesh owns 100.64.0.0/10 — an advertisement claiming any of it would route overlay traffic into a LAN rule.
        Assert.True(LanCidr.TryParse("100.64.0.0/12", out var inSpace));
        Assert.NotNull(LanCidr.ValidatePolicy(inSpace));

        // A /8 that merely CONTAINS part of the space is fine (e.g. 99.x) — only actual overlap is refused...
        Assert.True(LanCidr.TryParse("99.0.0.0/8", out var beside));
        Assert.Null(LanCidr.ValidatePolicy(beside));

        // ...and every normal private range passes.
        foreach (var ok in new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" })
        {
            Assert.True(LanCidr.TryParse(ok, out var p) && LanCidr.ValidatePolicy(p) is null);
        }
    }

    // ---- wire compatibility: the field is optional in both directions ----------------------------------------

    [Fact]
    public void Null_LanSubnets_Serializes_Without_A_Key_And_Old_Shapes_Parse()
    {
        var reg = new Register { NodeIdHex = "aa", PubKeyHex = "bb", Hostname = "h", Network = "default", AuthMac = "cc" };
        var json = System.Text.Json.JsonSerializer.Serialize(reg);
        Assert.DoesNotContain("LanSubnets", json); // an old-build frame shape: the key is absent, not null

        var entryJson = """{"NodeIdHex":"aa","PubKeyHex":"bb","OverlayIp":"100.64.0.5","Hostname":"gw","Gateway":true,"Endpoints":["127.0.0.1:9"]}""";
        // ^ exactly what a pre-feature server sends — no lanSubnets key at all
        var entry = System.Text.Json.JsonSerializer.Deserialize<PeerEntry>(entryJson)!;
        Assert.Null(entry.LanSubnets);

        var withKey = """{"NodeIdHex":"aa","PubKeyHex":"bb","OverlayIp":"100.64.0.5","Hostname":"gw","Gateway":true,"LanSubnets":["192.168.50.0/24"],"Endpoints":[]}""";
        var fresh = System.Text.Json.JsonSerializer.Deserialize<PeerEntry>(withKey)!;
        Assert.Equal(new[] { "192.168.50.0/24" }, fresh.LanSubnets); // and the new shape round-trips for old clients that DO know it

        var regJson = System.Text.Json.JsonSerializer.Serialize(new Register { NodeIdHex = "aa", PubKeyHex = "bb", Hostname = "h", Network = "default", AuthMac = "cc", LanSubnets = ["10.10.0.0/16"] });
        Assert.Contains("\"LanSubnets\":[\"10.10.0.0/16\"]", regJson); // present when advertised — the server and new peers read it back
    }

    // ---- server authority rules on advertisements ------------------------------------------------------------

    [Fact]
    public async Task A_Non_Gateway_Cannot_Advertise_Even_With_A_List()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(Psk);

        // Raw register with a MINTED identity (the server admits per-client records only): gateway=false but a LAN list attached — the server must strip it (the same server-side authority rule that gates gateway advertisement). The connection stays open until AFTER the directory assertion: closing it evicts the member.
        var (cfg, kp) = fx.Mint();
        var nodeId = Identity.Display(kp.Id);
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, nodeId, kp.Public.ToHex(), Convert.FromHexString(cfg.PskHex), cfg.Network, "plain-device", cts.Token, gateway: false, lanSubnets: ["192.168.50.0/24"]);
        Assert.NotNull(reg); // the registration itself succeeds — a stripped list is not an error

        try
        {
            var (tunC, _) = LoopbackTun.CreatePair();
            await using var client = fx.Node(tunC);
            await client.StartAsync(cts.Token);
            await WaitUntilAsync(() => client.GetPeers().Any(p => p.NodeIdHex == nodeId)); // the directory carries the member...

            var peer = client.GetPeers().First(p => p.NodeIdHex == nodeId);
            Assert.False(peer.Gateway);
            Assert.Empty(peer.LanSubnets ?? []); // ...but with no advertisement: a non-exit device never claims LAN reachability
        }
        finally { conn.Dispose(); }
    }

    [Fact]
    public async Task Malformed_Advertisement_Entries_Are_Dropped_Not_Fatal()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(Psk);

        var (cfg, kp) = fx.Mint();
        var nodeId = Identity.Display(kp.Id);
        // One good entry (with host bits), one garbage, one claiming overlay space — the registration must survive and keep only the canonical good one. The connection stays open until AFTER the directory assertion: closing it evicts the member.
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, nodeId, kp.Public.ToHex(), Convert.FromHexString(cfg.PskHex), cfg.Network, "gw-mixed", cts.Token, gateway: true, lanSubnets: ["192.168.50.7/24", "not-a-cidr", "100.64.0.0/10"]);
        Assert.NotNull(reg); // never fatal to the registration

        try
        {
            var (tunC, _) = LoopbackTun.CreatePair();
            await using var client = fx.Node(tunC);
            await client.StartAsync(cts.Token);
            await WaitUntilAsync(() => client.GetPeers().Any(p => p.NodeIdHex == nodeId));

            Assert.Equal(new[] { "192.168.50.0/24" }, client.GetPeers().First(p => p.NodeIdHex == nodeId).LanSubnets); // normalized, deduped, policy-checked
        }
        finally { conn.Dispose(); }
    }

    // ---- end to end: destination-aware exit selection ---------------------------------------------------------

    [Fact]
    public async Task Full_Tunnel_Client_Routes_An_Advertised_Lan_To_Its_Gateway()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fx = MeshServerFixture.Create(Psk);

        // The exit node sits on a home LAN it declares: 192.168.50.0/24 (the NAS, the printer...).
        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        var col = new EgressCollector();
        _ = obsGw.RunAsync((pkt, len, _) => { col.Record(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, Math.Max(0, len - 20)))); return ValueTask.CompletedTask; }, cts.Token);
        await using var gateway = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true, LanSubnets = ["192.168.50.7/24"] }); // host bits on purpose — the node normalizes them at registration
        await gateway.StartAsync(cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true }); // a plain full-tunnel member — no manual routes anywhere
        await client.StartAsync(cts.Token);

        // The directory carries the advertisement (normalized) before any traffic is sent.
        await WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway && (p.LanSubnets ?? []).Contains("192.168.50.0/24")));

        obsC.Write(FakeIpv4(IPAddress.Parse("192.168.50.7"), "lan-nas", src: client.OverlayIp)); // a host inside the declared LAN...
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline && !col.Has("lan-nas"))
        {
            await Task.Delay(50);
        }

        Assert.True(col.Has("lan-nas")); // ...arrives on the gateway's TUN — it is the only node that can reach it

        obsC.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "plain-internet", src: client.OverlayIp)); // unmapped traffic still follows today's order (the single advertised exit)
        deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline && !col.Has("plain-internet"))
        {
            await Task.Delay(50);
        }

        Assert.True(col.Has("plain-internet"));
    }

    [Fact]
    public async Task Two_Gateways_Each_Subnet_Follows_Its_Advertiser_And_Unmapped_Follows_Selection()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(Psk);

        static async Task<(MeshNode Node, EgressCollector Col)> StartGatewayAsync(MeshServerFixture f, string name, IReadOnlyList<string> lans, CancellationToken ct)
        {
            var (tunGw, obsGw) = LoopbackTun.CreatePair();
            var col = new EgressCollector();
            _ = obsGw.RunAsync((pkt, len, _) => { col.Record(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, Math.Max(0, len - 20)))); return ValueTask.CompletedTask; }, ct);
            var node = f.Node(tunGw, with: o => o with { AdvertiseGateway = true, LanSubnets = lans });
            await node.StartAsync(ct);
            return (node, col);
        }

        // gw1 is the user's PREFERRED gateway and owns 192.168.50.0/24; gw2 owns 10.10.0.0/16 with a deeper 10.10.5.0/24 inside it.
        var (gw1, col1) = await StartGatewayAsync(fx, "gw-one", ["192.168.50.0/24"], cts.Token);
        var (gw2, col2) = await StartGatewayAsync(fx, "gw-two", ["10.10.0.0/16", "10.10.5.0/24"], cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true, PreferredGatewayNodeId = gw2.NodeIdHex }); // the selection points at gw-two...
        await client.StartAsync(cts.Token);

        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2 && (client.GetPeers().First(p => p.NodeIdHex == gw1.NodeIdHex).LanSubnets ?? []).Contains("192.168.50.0/24"));

        async Task<bool> AwaitMarkerAsync(EgressCollector col, string marker)
        {
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline) { if (col.Has(marker)) { return true; } await Task.Delay(50); }
            return false;
        }

        obsC.Write(FakeIpv4(IPAddress.Parse("192.168.50.7"), "to-gw-one-lan", src: client.OverlayIp)); // inside gw-ONE's LAN — the advertisement beats the selection...
        Assert.True(await AwaitMarkerAsync(col1, "to-gw-one-lan"));
        obsC.Write(FakeIpv4(IPAddress.Parse("10.10.5.9"), "deep-subnet", src: client.OverlayIp));      // ...and longest prefix wins inside gw-two's own claims (/24 over /16 — same advertiser here)
        Assert.True(await AwaitMarkerAsync(col2, "deep-subnet"));
        obsC.Write(FakeIpv4(IPAddress.Parse("10.10.7.7"), "shallow-subnet", src: client.OverlayIp));   // only gw-two's /16 matches → still its LAN
        Assert.True(await AwaitMarkerAsync(col2, "shallow-subnet"));
        obsC.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "unmapped-internet", src: client.OverlayIp));  // nothing advertised claims it → the selection (gw-two) as before this feature
        Assert.True(await AwaitMarkerAsync(col2, "unmapped-internet"));

        Assert.False(col1.Has("deep-subnet") || col1.Has("shallow-subnet") || col1.Has("unmapped-internet")); // gw-one never wins on a destination it did not advertise
    }

    [Fact]
    public async Task A_Dead_Advertiser_Falls_Through_To_Selection()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(Psk);

        static async Task<(MeshNode Node, EgressCollector Col)> StartGatewayAsync(MeshServerFixture f, string name, IReadOnlyList<string> lans, CancellationToken ct)
        {
            var (tunGw, obsGw) = LoopbackTun.CreatePair();
            var col = new EgressCollector();
            _ = obsGw.RunAsync((pkt, len, _) => { col.Record(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, Math.Max(0, len - 20)))); return ValueTask.CompletedTask; }, ct);
            var node = f.Node(tunGw, with: o => o with { AdvertiseGateway = true, LanSubnets = lans });
            await node.StartAsync(ct);
            return (node, col);
        }

        // gw1 is the selection AND a plain exit; gw2 advertises 10.10.0.0/16 — while it lives, that space follows it.
        var (gw1, col1) = await StartGatewayAsync(fx, "gw-one", [], cts.Token);
        // gw2 is built by hand — the test must dispose it mid-flight to simulate its death.
        var (tunGw2, obsGw2) = LoopbackTun.CreatePair();
        var col2 = new EgressCollector();
        _ = obsGw2.RunAsync((pkt, len, _) => { col2.Record(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, Math.Max(0, len - 20)))); return ValueTask.CompletedTask; }, cts.Token);
        var gw2 = fx.Node(tunGw2, with: o => o with { AdvertiseGateway = true, LanSubnets = ["10.10.0.0/16"] });
        await gw2.StartAsync(cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true, PreferredGatewayNodeId = gw1.NodeIdHex });
        await client.StartAsync(cts.Token);

        async Task<bool> AwaitMarkerAsync(EgressCollector col, string marker)
        {
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline) { if (col.Has(marker)) { return true; } await Task.Delay(50); }
            return false;
        }

        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2 && (client.GetPeers().First(p => p.NodeIdHex == gw2.NodeIdHex).LanSubnets ?? []).Contains("10.10.0.0/16"));
        obsC.Write(FakeIpv4(IPAddress.Parse("10.10.9.9"), "while-alive", src: client.OverlayIp)); // the live advertiser wins over the selection...
        Assert.True(await AwaitMarkerAsync(col2, "while-alive"));

        await gw2.DisposeAsync(); tunGw2.Dispose(); obsGw2.Dispose(); // ...then it dies: its advertisement leaves the directory with it.
        await WaitUntilAsync(() => !client.GetPeers().Any(p => p.NodeIdHex == gw2.NodeIdHex));

        obsC.Write(FakeIpv4(IPAddress.Parse("10.10.9.9"), "after-death", src: client.OverlayIp)); // no live claimant anymore → today's order: the selection
        Assert.True(await AwaitMarkerAsync(col1, "after-death"));
    }
}
