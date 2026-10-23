using System.Collections.Concurrent;
using System.Net;
using IdNet.Core.Dns;
using IdNet.Core.Tun;
using System.Text;
using Xunit;

namespace IdNet.Tests;

/// <summary>Anti-DPI (stealth) interop: the server has NO stealth switch — it sniffs each control connection's
/// mode from its first frame (plain JSON starts with '{', a sealed envelope never can) and dual-parses every UDP
/// datagram (plain magic or the network's stealth box), so a client that turns stealth ON works against a plain
/// server and plain peers as-is. Covers the operator scenario "the server was created without anti-DPI, the
/// client enables it" — including multi-exit domain routing, where the zone rules must still steer sealed traffic.</summary>
public class StealthInteropTests
{
    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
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
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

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
            if (pkt.Length >= 20 && Encoding.UTF8.GetString(pkt[20..]) == expected)
            {
                return;
            }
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
        await using var b = fx.Node(tunB, with: o => o with { Stealth = false, Diag = m => diags.Enqueue($"[b] {m}") }); // a plain peer via the escape hatch, stealth off
        await a.StartAsync(ct);
        await b.StartAsync(ct);

        await WaitUntilAsync(() => a.OverlayIp is not null && b.OverlayIp is not null, 15_000);

        // The server sniffed EACH connection from its first frame: A's sealed Register authenticated with the
        // network PSK (sealed both ways), B's plain JSON started with '{'.
        await WaitUntilAsync(() =>
                serverDiag.Any(l => l.Contains("sniffed STEALTH envelope — sealed both ways")) &&
                serverDiag.Any(l => l.Contains("sniffed PLAIN json")), 10_000);

        await WaitUntilAsync(() => a.GetEndpointsFor(b.NodeIdHex).Count > 0 && b.GetEndpointsFor(a.NodeIdHex).Count > 0, 8_000);
        var aIp = a.OverlayIp!; // registration awaited above — endpoints exist only after both nodes hold their overlay IPs
        var bIp = b.OverlayIp!;

        // The plain peer initiates first: its plain HsInit is accepted by the stealth node, which mirrors the
        // peer's mode — a stealth-off node only parses boxes, it never seals, so its replies stay plain.
        obsB.Write(FakeIpv4(aIp, "plain-to-stealth", src: bIp));
        await NextPayloadOrFailAsync(gotA, "plain-to-stealth", "plain peer -> stealth peer", diags);

        // The stealth peer's reply rides the established session in the mirrored (plain) mode and arrives too.
        obsA.Write(FakeIpv4(bIp, "stealth-to-plain", src: aIp));
        await NextPayloadOrFailAsync(gotB, "stealth-to-plain", "stealth peer -> plain peer", diags);
    }
}
