using System.Net;
using System.Net.Sockets;
using IdNet.Core;

namespace IdNet.Tests;

/// <summary>Raw control/DNS test clients shared by the multi-network and DNS integration tests: no MeshNode involved,
/// so assertions target the protocol (register frames, DNS packets) rather than the agent.</summary>
internal static class ControlClient
{
    public static readonly byte[] PskDefault = System.Text.Encoding.UTF8.GetBytes("default-net-psk-0123456789abcdef");
    public static readonly byte[] PskWork = System.Text.Encoding.UTF8.GetBytes("work-net-psk-fedcba9876543210");

    /// <summary>A server hosting the legacy default network (100.64.0.0/16) plus a fresh "work" network
    /// (100.65.1.0/24, own random PSK) — the standard two-network fixture.</summary>
    public static CoordinationServer TwoNetServer(out NetworkStore store)
    {
        store = new NetworkStore(null, PskDefault);
        store.Create("work");
        var server = new CoordinationServer(store.Snapshot(), tcpPort: 0, udpPort: 0);
        server.Start();
        return server;
    }

    public static byte[] WorkPsk(NetworkStore store) => store.Snapshot().First(n => n.Id == "work").Psk;

    /// <summary>Dials the control port and sends a Register (optionally for a named network, with the matching MAC
    /// form); returns the connection, the reply and the identity that registered.</summary>
    public static async Task<(TcpClient Conn, Registered? Reg, RegisterRejected? Rej, KeyPair Kp)> RegisterAsync(
        CoordinationServer server, byte[] psk, string? network, string hostname, CancellationToken ct, bool legacyMacForm = false)
    {
        var conn = new TcpClient();
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.TcpPort), ct);
        var stream = conn.GetStream();

        var kp = KeyPair.Generate();
        var nodeId = Identity.Display(kp.Id);
        var pub = kp.Public.ToHex();
        // The MAC form must match the Network field: absent field = legacy form, named network = network-bound form.
        var mac = legacyMacForm
            ? Membership.ComputeMac(psk, nodeId, pub).ToHex()
            : (network is null ? Membership.ComputeMac(psk, nodeId, pub) : Membership.ComputeMacForNetwork(psk, network, nodeId, pub)).ToHex();

        await ControlFraming.WriteAsync(stream, new Register { NodeIdHex = nodeId, PubKeyHex = pub, Hostname = hostname, Network = network, AuthMac = mac }, ct);
        var reply = await ControlFraming.ReadAsync(stream, ct);
        return (conn, reply as Registered, reply as RegisterRejected, kp);
    }

    /// <summary>Sends one DNS query to a running DnsServer and returns the parsed response (rcode + A answers).
    /// Throws on timeout — a silent resolver is a test failure, not a null.</summary>
    public static (int Rcode, List<(ushort Type, int Ttl, IPAddress? A)> Answers) DnsQuery(DnsServer dns, string name, ushort qtype = DnsWire.TypeA)
    {
        using var client = new UdpClient();
        const ushort id = 0xBEEF;
        var pkt = DnsWire.BuildQuery(id, name, qtype);
        client.Send(pkt, pkt.Length, new IPEndPoint(IPAddress.Loopback, dns.Port));

        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        UdpReceiveResult recv;
        try { recv = client.ReceiveAsync(wait.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { throw new TimeoutException($"no DNS response for '{name}' within 3 s"); }
        Assert.True(DnsWire.TryParseResponse(recv.Buffer, out var rid, out var rcode, out var answers), $"unparseable DNS response for '{name}'");
        Assert.Equal(id, rid); // query id echoed
        return (rcode, answers);
    }

    public static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline || ct.IsCancellationRequested) throw new TimeoutException("condition not met in time");
            await Task.Delay(20, ct);
        }
    }
}
