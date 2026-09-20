using System.Collections.Concurrent;
using System.Net;
using System.Text;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>Anti-DPI (stealth) interop: the server has NO stealth switch — it sniffs each control connection's
/// mode from its first frame (plain JSON starts with '{', a sealed envelope never can) and dual-parses every UDP
/// datagram (plain magic or the network's stealth box), so a client that turns stealth ON works against a plain
/// server and plain peers as-is. Covers the operator scenario "the server was created without anti-DPI, the
/// client enables it" — including multi-exit domain routing, where the zone rules must still steer sealed traffic.</summary>
public class StealthInteropTests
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

    /// <summary>Wait until the expected payload is delivered to the node's TUN, skipping side traffic; rethrows on
    /// timeout with the node diagnostics attached — a silent path is a test failure that must show its reasoning.</summary>
    private static async Task NextPayloadOrFailAsync(
        System.Threading.Channels.Channel<byte[]> chan, string expected, string step,
        System.Collections.Concurrent.ConcurrentQueue<string> diags, int timeoutMs = 15_000)
    {
        using var to = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        while (true)
        {
            byte[] pkt;
            try { pkt = await chan.Reader.ReadAsync(to.Token); }
            catch (OperationCanceledException)
            {
                var tail = string.Join("\n", diags.ToArray()[^Math.Min(25, diags.Count)..]);
                throw new TimeoutException($"step '{step}': payload '{expected}' never arrived.\n{tail}");
            }
            if (pkt.Length >= 20 && Encoding.UTF8.GetString(pkt[20..]) == expected) return;
        }
    }

    [Fact]
    public async Task Stealth_Client_Works_Against_Plain_Server_And_Plain_Peer()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;
        var serverDiag = new ConcurrentQueue<string>();
        await using var fx = MeshServerFixture.Create(serverDiag: serverDiag.Enqueue); // the server has no stealth setting at all

        var diags = new ConcurrentQueue<string>();
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        var gotA = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        var gotB = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        _ = obsA.RunAsync((pkt, len, _) => { gotA.Writer.TryWrite(pkt[..len]); return ValueTask.CompletedTask; }, ct);
        _ = obsB.RunAsync((pkt, len, _) => { gotB.Writer.TryWrite(pkt[..len]); return ValueTask.CompletedTask; }, ct);

        await using var a = fx.Node(tunA, with: o => o with { Stealth = true, Diag = m => diags.Enqueue($"[a] {m}") }); // the client enables anti-DPI
        await using var b = fx.Node(tunB, with: o => o with { Diag = m => diags.Enqueue($"[b] {m}") });                // a plain peer, stealth off
        await a.StartAsync(ct);
        await b.StartAsync(ct);

        await WaitUntilAsync(() => a.OverlayIp is not null && b.OverlayIp is not null, 15_000);

        // The server sniffed EACH connection from its first frame: A's sealed Register authenticated with the
        // network PSK (sealed both ways), B's plain JSON started with '{'.
        await WaitUntilAsync(() =>
                serverDiag.Any(l => l.Contains("sniffed STEALTH envelope — sealed both ways")) &&
                serverDiag.Any(l => l.Contains("sniffed PLAIN json")), 10_000);

        await WaitUntilAsync(() => a.GetEndpointsFor(b.NodeIdHex).Count > 0 && b.GetEndpointsFor(a.NodeIdHex).Count > 0, 8_000);

        // The plain peer initiates first: its plain HsInit is accepted by the stealth node, which mirrors the
        // peer's mode — a stealth-off node only parses boxes, it never seals, so its replies stay plain.
        obsB.Write(FakeIpv4(a.OverlayIp, "plain-to-stealth"));
        await NextPayloadOrFailAsync(gotA, "plain-to-stealth", "plain peer -> stealth peer", diags);

        // The stealth peer's reply rides the established session in the mirrored (plain) mode and arrives too.
        obsA.Write(FakeIpv4(b.OverlayIp, "stealth-to-plain"));
        await NextPayloadOrFailAsync(gotB, "stealth-to-plain", "stealth peer -> plain peer", diags);
    }

    [Fact]
    public async Task Domain_Routing_Steers_Zones_With_Stealth_On_All_Nodes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = cts.Token;
        var serverDiag = new ConcurrentQueue<string>();
        await using var fx = MeshServerFixture.Create(serverDiag: serverDiag.Enqueue); // plain server — no anti-DPI config exists on it

        var diags = new ConcurrentQueue<string>();
        var (tunRu, obsRu) = LoopbackTun.CreatePair();
        var (tunEu, obsEu) = LoopbackTun.CreatePair();
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var ru = fx.Node(tunRu, name: "gw-ru", with: o => o with { AdvertiseGateway = true, Stealth = true, Diag = m => diags.Enqueue($"[gw-ru] {m}") });
        await using var eu = fx.Node(tunEu, name: "gw-eu", with: o => o with { AdvertiseGateway = true, Stealth = true, Diag = m => diags.Enqueue($"[gw-eu] {m}") });
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true, Stealth = true, Diag = m => diags.Enqueue($"[client] {m}") });

        var ruPackets = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        var euPackets = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        _ = obsRu.RunAsync((pkt, len, _) => { ruPackets.Writer.TryWrite(pkt[..len]); return ValueTask.CompletedTask; }, ct);
        _ = obsEu.RunAsync((pkt, len, _) => { euPackets.Writer.TryWrite(pkt[..len]); return ValueTask.CompletedTask; }, ct);

        await ru.StartAsync(ct);
        await eu.StartAsync(ct);
        await client.StartAsync(ct);

        // All three control connections were sniffed as stealth (sealed from byte one on the client side).
        await WaitUntilAsync(() => serverDiag.Count(l => l.Contains("sniffed STEALTH envelope — sealed both ways")) >= 3, 15_000);

        // Both exits usable: the proactive gateway handshakes (sealed HsInit, opened by the exits' PSK boxes) landed.
        await WaitUntilAsync(() => client.GetExits().Count(e => e.Usable) == 2, 30_000);
        Assert.Equal(2, client.GetExits().Count);

        // Policy: .ru leaves via gw-ru, .com via gw-eu — each zone on its own exit node.
        fx.Server.UpdateRouting("default", new RoutingPolicy
        {
            Rules =
            [
                new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "gw-ru" },
                new RoutingRule { Kind = RoutingRule.KindZone, Match = "com", Exit = "gw-eu" },
            ],
        });
        await WaitUntilAsync(() => client.Routing is { Rules.Count: 2 }); // the RoutingUpdated broadcast arrived sealed and was applied

        // Ride both resolver exchanges through the client's TUN: DNS is plaintext there — the observer learns the
        // IP -> domain map BEFORE any sealing happens (stealth is a wire concern, routing is a local decision).
        var resolver = IPAddress.Parse("8.8.8.8");
        var app = IPAddress.Parse("10.0.0.1");
        var ruIp = IPAddress.Parse("193.106.48.188");  // yandex.ru
        var comIp = IPAddress.Parse("93.184.215.14");  // example.com
        obsC.Write(UdpDatagram(app, 40000, resolver, 53, DnsWire.BuildQuery(0x1111, "yandex.ru", DnsWire.TypeA)));
        obsC.Write(UdpDatagram(resolver, 53, app, 40000, DnsAnswer("yandex.ru", ruIp)));
        obsC.Write(UdpDatagram(app, 40001, resolver, 53, DnsWire.BuildQuery(0x2222, "example.com", DnsWire.TypeA)));
        obsC.Write(UdpDatagram(resolver, 53, app, 40001, DnsAnswer("example.com", comIp)));

        // .ru traffic leaves the mesh via gw-ru...
        obsC.Write(FakeIpv4(ruIp, "ru-traffic"));
        await NextPayloadOrFailAsync(ruPackets, "ru-traffic", ".ru steered to gw-ru", diags);
        // ...and .com via gw-eu — the zone rules steer the sealed UDP as if it were plain.
        obsC.Write(FakeIpv4(comIp, "com-traffic"));
        await NextPayloadOrFailAsync(euPackets, "com-traffic", ".com steered to gw-eu", diags);
    }
}
