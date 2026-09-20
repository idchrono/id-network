using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>Multi exit node end to end: two advertised exits + a full-tunnel client on one network verify the
/// user-facing contract — zone rules steer traffic to the named exit, the default exit carries the rest, a down
/// exit fails over to the default, and policy edits applied via the server re-route live without re-registration.
/// Plus the mixed-version guard: unknown control discriminators are skipped, never fatal.</summary>
public class MultiExitRoutingTests
{
    private static byte[] FakeIpv4(IPAddress dst, string payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    /// <summary>IPv4/UDP datagram (IHL 5) between two endpoints — used to ride DNS through the TUN observer.</summary>
    private static byte[] UdpDatagram(IPAddress src, ushort srcPort, IPAddress dst, ushort dstPort, byte[] payload)
    {
        var pkt = new byte[20 + 8 + payload.Length];
        pkt[0] = 0x45;
        pkt[9] = 17;
        src.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
        var len = (ushort)(8 + payload.Length);
        pkt[24] = (byte)(len >> 8); pkt[25] = (byte)len;
        payload.CopyTo(pkt.AsSpan(28));
        return pkt;
    }

    private static byte[] DnsAnswer(string name, IPAddress a) =>
        DnsWire.BuildResponse(0x7777, name, DnsWire.TypeA, DnsWire.RcodeNoError, true, 300, a);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met in time");
            await Task.Delay(20);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required CoordinationServer Server { get; init; }
        public required MeshNode Ru { get; init; }      // exit node "gw-ru"
        public required MeshNode Eu { get; init; }      // exit node "gw-eu"
        public required KeyPair RuKey { get; init; }    // gw-ru's identity (a restart reuses it, like a real service)
        public required LoopbackTun ObsClient { get; init; } // injection side of the full-tunnel client's TUN
        public required MeshNode Client { get; init; }  // full-tunnel device doing the routing
        public required System.Threading.Channels.Channel<byte[]> RuPackets { get; init; }
        public required System.Threading.Channels.Channel<byte[]> EuPackets { get; init; }
        public required System.Collections.Concurrent.ConcurrentQueue<string> Diags { get; init; }

        public string DiagTail(int lines = 25)
        {
            var all = Diags.ToArray();
            return string.Join("\n", all[^Math.Min(lines, all.Length)..]);
        }

        public static MeshNode.Options Opts(CoordinationServer server, string name, bool gateway, bool fullTunnel, Action<string>? diag = null) => new(
            ServerControlTcp: new IPEndPoint(IPAddress.Loopback, server.TcpPort),
            ServerUdp: new IPEndPoint(IPAddress.Loopback, server.UdpPort),
            AdvertiseGateway: gateway, FullTunnel: fullTunnel, Name: name, NetworkId: NetworkInfo.DefaultNetworkId,
            Diag: diag is null ? null : m => diag($"[{name}] {m}"));

        public static async Task<Fixture> StartAsync(CancellationToken ct)
        {
            var store = new NetworkStore(null, ControlClient.PskDefault);
            var clients = new ClientStore(null, 7443, 7443, _ => ControlClient.PskDefault);
            var server = new CoordinationServer(store.Snapshot(), tcpPort: 0, udpPort: 0, clients.FindByNodeId);
            server.Start();

            var diags = new System.Collections.Concurrent.ConcurrentQueue<string>();
            MeshNode.Options Opts(string name, bool gateway, bool fullTunnel) =>
                Fixture.Opts(server, name, gateway, fullTunnel, m => diags.Enqueue($"[{name}] {m}"));

            var (tunRu, obsRu) = LoopbackTun.CreatePair();
            var (tunEu, obsEu) = LoopbackTun.CreatePair();
            var (tunC, obsC) = LoopbackTun.CreatePair();
            // Every device is a per-client record: register each keypair before it joins (idempotent on restart).
            var ruKp = KeyPair.Generate();
            var euKp = KeyPair.Generate();
            var cKp = KeyPair.Generate();
            clients.EnsureClient(NetworkInfo.DefaultNetworkId, "gw-ru", Identity.Display(ruKp.Id), ruKp.Public.ToHex());
            clients.EnsureClient(NetworkInfo.DefaultNetworkId, "gw-eu", Identity.Display(euKp.Id), euKp.Public.ToHex());
            clients.EnsureClient(NetworkInfo.DefaultNetworkId, "client", Identity.Display(cKp.Id), cKp.Public.ToHex());
            var ru = new MeshNode(ruKp, ControlClient.PskDefault, tunRu, Opts("gw-ru", true, false));
            var eu = new MeshNode(euKp, ControlClient.PskDefault, tunEu, Opts("gw-eu", true, false));
            var client = new MeshNode(cKp, ControlClient.PskDefault, tunC, Opts("client", false, true));

            var ruPackets = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
            var euPackets = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
            _ = obsRu.RunAsync((pkt, len, _) => { ruPackets.Writer.TryWrite(pkt[..len]); return ValueTask.CompletedTask; }, ct);
            _ = obsEu.RunAsync((pkt, len, _) => { euPackets.Writer.TryWrite(pkt[..len]); return ValueTask.CompletedTask; }, ct);

            await ru.StartAsync(ct);
            await eu.StartAsync(ct);
            await client.StartAsync(ct);
            return new Fixture { Server = server, Ru = ru, Eu = eu, RuKey = ruKp, ObsClient = obsC, Client = client, RuPackets = ruPackets, EuPackets = euPackets, Diags = diags };
        }

        /// <summary>Wait until the full-tunnel client sees at least <paramref name="count"/> usable exit nodes.</summary>
        public async Task WaitForUsableExitsAsync(int count) =>
            await WaitUntilAsync(() => Client.GetExits().Count(e => e.Usable) >= count, 30_000);

        /// <summary>Reads from a gateway's TUN until the expected payload arrives, skipping side traffic (the
        /// resolver exchange rides the same exit path). Times out loud instead of hanging the run.</summary>
        public async Task NextPayloadAsync(System.Threading.Channels.Channel<byte[]> chan, string expected, int timeoutMs = 15_000)
        {
            using var to = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
            while (true)
            {
                var pkt = await chan.Reader.ReadAsync(to.Token);
                if (pkt.Length >= 20 && Encoding.UTF8.GetString(pkt[20..]) == expected) return;
            }
        }

        /// <summary>Like <see cref="NextPayloadAsync"/>, but on timeout rethrows with the node diagnostics attached —
        /// a silent exit is a test failure that must show its reasoning.</summary>
        public async Task NextPayloadOrFailAsync(System.Threading.Channels.Channel<byte[]> chan, string expected, string step, int timeoutMs = 15_000)
        {
            try { await NextPayloadAsync(chan, expected, timeoutMs); }
            catch (OperationCanceledException)
            { throw new TimeoutException($"step '{step}': payload '{expected}' never arrived.\n{DiagTail()}"); }
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Ru.DisposeAsync(); // idempotent when the test already disposed it (the failover step)
            await Eu.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    [Fact]
    public async Task Zone_Rules_Steer_Traffic_Default_Carries_The_Rest_Failover_Is_Live()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = cts.Token;
        await using var f = await Fixture.StartAsync(ct);

        await f.WaitForUsableExitsAsync(2);
        Assert.Equal(2, f.Client.GetExits().Count);

        // (1) The server applies a policy; the client receives it live (RoutingUpdated) — no re-registration.
        f.Server.UpdateRouting("default", new RoutingPolicy
        {
            DefaultExit = "gw-eu",
            Rules = [new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "gw-ru" }],
        });
        await WaitUntilAsync(() => f.Client.Routing is { } rp && rp.DefaultExit == "gw-eu" && rp.Rules.Count == 1);

        // (2) Ride DNS through the client's TUN: the observer learns yandex.ru -> 1.1.1.1 from the answer's
        // question section. The query (dst port 53) and the answer (src port 53) must both be seen.
        var resolver = IPAddress.Parse("8.8.8.8");
        var app = IPAddress.Parse("10.0.0.1");
        f.ObsClient.Write(UdpDatagram(app, 40000, resolver, 53, DnsWire.BuildQuery(0x7777, "yandex.ru", DnsWire.TypeA)));
        f.ObsClient.Write(UdpDatagram(resolver, 53, app, 40000, DnsAnswer("yandex.ru", IPAddress.Parse("1.1.1.1"))));

        // (3) The zone rule steers: traffic to the learned IP leaves via gw-ru.
        f.ObsClient.Write(FakeIpv4(IPAddress.Parse("1.1.1.1"), "ru-traffic"));
        await f.NextPayloadOrFailAsync(f.RuPackets, "ru-traffic", "zone rule steers to gw-ru");

        // (4) No rule for 9.9.9.9 -> the default exit carries it.
        f.ObsClient.Write(FakeIpv4(IPAddress.Parse("9.9.9.9"), "eu-traffic"));
        await f.NextPayloadOrFailAsync(f.EuPackets, "eu-traffic", "default exit carries the rest");

        // (5) Live policy update: a second rule (com -> gw-ru) lands without re-registration.
        f.Server.UpdateRouting("default", new RoutingPolicy
        {
            DefaultExit = "gw-eu",
            Rules =
            [
                new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "gw-ru" },
                new RoutingRule { Kind = RoutingRule.KindZone, Match = "com", Exit = "gw-ru" },
            ],
        });
        await WaitUntilAsync(() => f.Client.Routing?.Rules.Count == 2);
        f.ObsClient.Write(UdpDatagram(resolver, 53, app, 40001, DnsAnswer("example.com", IPAddress.Parse("2.2.2.2"))));
        f.ObsClient.Write(FakeIpv4(IPAddress.Parse("2.2.2.2"), "com-traffic"));
        await f.NextPayloadOrFailAsync(f.RuPackets, "com-traffic", "live-updated rule steers to gw-ru");

        // (6) Failover: gw-ru leaves the mesh (control drop -> PeerLeft). The zone rule still names it, so the
        // client falls back to the default exit from the very next packet.
        await f.Ru.DisposeAsync();
        await WaitUntilAsync(() => f.Client.GetExits().All(e => e.Name != "gw-ru"));
        f.ObsClient.Write(FakeIpv4(IPAddress.Parse("1.1.1.1"), "failover-traffic"));
        await f.NextPayloadOrFailAsync(f.EuPackets, "failover-traffic", "failover to default exit");

        // (7) Self-heal: the exit service RESTARTS (same identity, fresh sockets — like a VPS agent coming back).
        // The server's IP lease hands it the same overlay address, the client re-handshakes, and the rule steers
        // traffic back to it — no operator action.
        var (tunRu2, obsRu2) = LoopbackTun.CreatePair();
        var ruPackets2 = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        _ = obsRu2.RunAsync((pkt, len, _) => { ruPackets2.Writer.TryWrite(pkt[..len]); return ValueTask.CompletedTask; }, ct);
        await using var ru2 = new MeshNode(f.RuKey, ControlClient.PskDefault, tunRu2,
            Fixture.Opts(f.Server, "gw-ru", true, false, m => f.Diags.Enqueue($"[gw-ru/restart] {m}")));
        await ru2.StartAsync(ct);
        await WaitUntilAsync(() => f.Client.GetExits().Any(e => e.Name == "gw-ru" && e.Usable), 30_000);
        f.ObsClient.Write(FakeIpv4(IPAddress.Parse("1.1.1.1"), "healed-traffic"));
        using var to2 = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var pkt = await ruPackets2.Reader.ReadAsync(to2.Token);
            if (pkt.Length >= 20 && Encoding.UTF8.GetString(pkt[20..]) == "healed-traffic") break;
        }
    }

    [Fact]
    public async Task Zone_Rules_Send_Ru_Traffic_To_One_Exit_And_Com_To_The_Other()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;
        await using var f = await Fixture.StartAsync(ct);

        await f.WaitForUsableExitsAsync(2);
        Assert.Equal(2, f.Client.GetExits().Count);

        // Policy with two exits, each claiming its own zone: .ru leaves via gw-ru, .com via gw-eu.
        f.Server.UpdateRouting("default", new RoutingPolicy
        {
            Rules =
            [
                new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "gw-ru" },
                new RoutingRule { Kind = RoutingRule.KindZone, Match = "com", Exit = "gw-eu" },
            ],
        });
        await WaitUntilAsync(() => f.Client.Routing is { Rules.Count: 2 });

        // Ride both resolver exchanges through the client's TUN so the observer learns the IP -> domain map
        // (query dst 53, answer src 53 — both directions are observed).
        var resolver = IPAddress.Parse("8.8.8.8");
        var app = IPAddress.Parse("10.0.0.1");
        var ruIp = IPAddress.Parse("193.106.48.188");  // yandex.ru
        var comIp = IPAddress.Parse("93.184.215.14");  // example.com
        f.ObsClient.Write(UdpDatagram(app, 40000, resolver, 53, DnsWire.BuildQuery(0x1111, "yandex.ru", DnsWire.TypeA)));
        f.ObsClient.Write(UdpDatagram(resolver, 53, app, 40000, DnsAnswer("yandex.ru", ruIp)));
        f.ObsClient.Write(UdpDatagram(app, 40001, resolver, 53, DnsWire.BuildQuery(0x2222, "example.com", DnsWire.TypeA)));
        f.ObsClient.Write(UdpDatagram(resolver, 53, app, 40001, DnsAnswer("example.com", comIp)));

        // .ru traffic leaves the mesh via gw-ru...
        f.ObsClient.Write(FakeIpv4(ruIp, "ru-traffic"));
        await f.NextPayloadOrFailAsync(f.RuPackets, "ru-traffic", ".ru steered to gw-ru");
        // ...and .com traffic via gw-eu: each zone on its own exit node.
        f.ObsClient.Write(FakeIpv4(comIp, "com-traffic"));
        await f.NextPayloadOrFailAsync(f.EuPackets, "com-traffic", ".com steered to gw-eu");
    }

    [Fact]
    public async Task Stored_Policy_Rides_The_Registered_Frame_And_Single_Exit_Still_Works()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;
        var store = new NetworkStore(null, ControlClient.PskDefault);
        store.SetRouting("default", new RoutingPolicy { DefaultExit = "gw-1" }); // persisted BEFORE the server starts
        var clients = new ClientStore(null, 7443, 7443, _ => ControlClient.PskDefault);
        var server = new CoordinationServer(store.Snapshot(), tcpPort: 0, udpPort: 0, clients.FindByNodeId);
        server.Start();

        MeshNode.Options Opts(string name, bool gateway, bool fullTunnel) => new(
            ServerControlTcp: new IPEndPoint(IPAddress.Loopback, server.TcpPort),
            ServerUdp: new IPEndPoint(IPAddress.Loopback, server.UdpPort),
            AdvertiseGateway: gateway, FullTunnel: fullTunnel, Name: name, NetworkId: NetworkInfo.DefaultNetworkId);

        var (tunG, obsG) = LoopbackTun.CreatePair();
        var (tunC, obsC) = LoopbackTun.CreatePair();
        // Per-client records: every device is registered before it joins.
        var gwKp = KeyPair.Generate();
        var cKp = KeyPair.Generate();
        clients.EnsureClient(NetworkInfo.DefaultNetworkId, "gw-1", Identity.Display(gwKp.Id), gwKp.Public.ToHex());
        clients.EnsureClient(NetworkInfo.DefaultNetworkId, "client", Identity.Display(cKp.Id), cKp.Public.ToHex());
        await using var gw = new MeshNode(gwKp, ControlClient.PskDefault, tunG, Opts("gw-1", true, false));
        await using var client = new MeshNode(cKp, ControlClient.PskDefault, tunC, Opts("client", false, true));

        var chan = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        _ = obsG.RunAsync((pkt, len, _) => { chan.Writer.TryWrite(pkt[..len]); return ValueTask.CompletedTask; }, ct);

        await gw.StartAsync(ct);
        await client.StartAsync(ct);

        // The policy rides the Registered frame itself (the server already had it at snapshot time).
        Assert.Equal("gw-1", client.Routing?.DefaultExit);

        await WaitUntilAsync(() => client.GetExits().Count(e => e.Usable) == 1);
        Assert.True(client.GetExits().Single().IsDefault); // the policy's named default is the only exit

        // Internet traffic leaves through the single exit — the policy's default and the legacy anchor agree.
        obsC.Write(FakeIpv4(IPAddress.Parse("5.5.5.5"), "legacy-traffic"));
        using var to = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pkt = await chan.Reader.ReadAsync(to.Token);
        Assert.Equal("legacy-traffic", Encoding.UTF8.GetString(pkt[20..]));

        await server.DisposeAsync();
    }

    [Fact]
    public async Task Unknown_Control_Discriminator_Is_Skipped_Not_Fatal()
    {
        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, new ControlPing(), CancellationToken.None);

        // A frame from a future build: discriminator this code does not know, arbitrary payload.
        var unknown = Encoding.UTF8.GetBytes("{\"t\":\"totally-new-thing\",\"x\":42}");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, unknown.Length);
        ms.Write(header);
        ms.Write(unknown);

        // A malformed frame (truncated JSON) is equally non-fatal.
        var broken = Encoding.UTF8.GetBytes("{\"t\":");
        BinaryPrimitives.WriteInt32BigEndian(header, broken.Length);
        ms.Write(header);
        ms.Write(broken);

        ms.Position = 0;
        Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(ms, CancellationToken.None));
        Assert.Equal("totally-new-thing", Assert.IsType<ControlUnknown>(await ControlFraming.ReadAsync(ms, CancellationToken.None)).Type);
        Assert.Equal("", Assert.IsType<ControlUnknown>(await ControlFraming.ReadAsync(ms, CancellationToken.None)).Type);

        // The link survives: the next known frame reads normally.
        var pongStart = ms.Length;
        await ControlFraming.WriteAsync(ms, new ControlPong(), CancellationToken.None);
        ms.Position = pongStart;
        Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(ms, CancellationToken.None));
    }

    [Fact]
    public async Task Relay_Via_Primary_Client_Sends_All_Traffic_To_Default_Exit()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = cts.Token;
        await using var f = await Fixture.StartAsync(ct);

        await f.WaitForUsableExitsAsync(2);

        f.Server.UpdateRouting("default", new RoutingPolicy
        {
            DefaultExit = "gw-eu",
            RelayViaPrimary = true,
            Rules = [new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "gw-ru" }],
        });
        await WaitUntilAsync(() => f.Client.Routing is { RelayViaPrimary: true });

        var resolver = IPAddress.Parse("8.8.8.8");
        var app = IPAddress.Parse("10.0.0.1");
        f.ObsClient.Write(UdpDatagram(app, 40000, resolver, 53, DnsWire.BuildQuery(0x7777, "yandex.ru", DnsWire.TypeA)));
        f.ObsClient.Write(UdpDatagram(resolver, 53, app, 40000, DnsAnswer("yandex.ru", IPAddress.Parse("1.1.1.1"))));

        f.ObsClient.Write(FakeIpv4(IPAddress.Parse("1.1.1.1"), "relay-ru-traffic"));
        await f.NextPayloadOrFailAsync(f.RuPackets, "relay-ru-traffic", "primary relays .ru traffic to gw-ru");

        f.ObsClient.Write(FakeIpv4(IPAddress.Parse("9.9.9.9"), "relay-default-traffic"));
        await f.NextPayloadOrFailAsync(f.EuPackets, "relay-default-traffic", "primary releases default traffic directly");
    }

    [Fact]
    public async Task Relay_Via_Primary_Fallback_When_Secondary_Down()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = cts.Token;
        await using var f = await Fixture.StartAsync(ct);

        await f.WaitForUsableExitsAsync(2);

        f.Server.UpdateRouting("default", new RoutingPolicy
        {
            DefaultExit = "gw-eu",
            RelayViaPrimary = true,
            Rules = [new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "gw-ru" }],
        });
        await WaitUntilAsync(() => f.Client.Routing is { RelayViaPrimary: true });

        await f.Ru.DisposeAsync();
        await WaitUntilAsync(() => f.Client.GetExits().All(e => e.Name != "gw-ru"));

        var resolver = IPAddress.Parse("8.8.8.8");
        var app = IPAddress.Parse("10.0.0.1");
        f.ObsClient.Write(UdpDatagram(app, 40000, resolver, 53, DnsWire.BuildQuery(0x7777, "yandex.ru", DnsWire.TypeA)));
        f.ObsClient.Write(UdpDatagram(resolver, 53, app, 40000, DnsAnswer("yandex.ru", IPAddress.Parse("1.1.1.1"))));

        f.ObsClient.Write(FakeIpv4(IPAddress.Parse("1.1.1.1"), "fallback-traffic"));
        await f.NextPayloadOrFailAsync(f.EuPackets, "fallback-traffic", "primary falls back when secondary is down");
    }

    [Fact]
    public void RelayViaPrimary_Serializes_And_Deserializes()
    {
        var policy = new RoutingPolicy
        {
            DefaultExit = "gw-eu",
            RelayViaPrimary = true,
            Rules = [new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "gw-ru" }],
        };
        var json = System.Text.Json.JsonSerializer.Serialize(policy);
        Assert.Contains("\"RelayViaPrimary\":true", json);

        var deserialized = System.Text.Json.JsonSerializer.Deserialize<RoutingPolicy>(json);
        Assert.NotNull(deserialized);
        Assert.True(deserialized!.RelayViaPrimary);
        Assert.Equal("gw-eu", deserialized.DefaultExit);
        Assert.Single(deserialized.Rules);

        var noRelay = new RoutingPolicy { DefaultExit = "gw-eu" };
        var jsonNoRelay = System.Text.Json.JsonSerializer.Serialize(noRelay);
        Assert.DoesNotContain("RelayViaPrimary", jsonNoRelay);
    }
}
