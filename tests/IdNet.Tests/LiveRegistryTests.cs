using System.Net;
using System.Net.Sockets;
using System.Text;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>SingleNetworkRegistry (the track-B bridge from the legacy single-PSK CoordinationServer to the T0
/// management contracts) against a REAL server, speaking the raw control protocol — no TUN needed.</summary>
public class LiveRegistryTests
{
    private static readonly byte[] Psk = Encoding.UTF8.GetBytes("live-registry-test-psk");

    private static async Task<ControlMessage> ConnectAndRegisterAsync(CoordinationServer server, TcpClient client, string hostname,
        byte[]? pskOverride = null, string clientVersion = "v-test")
    {
        await client.ConnectAsync(IPAddress.Loopback, server.TcpPort);
        var kp = KeyPair.Generate();
        var nodeIdHex = Identity.Display(kp.Id);
        var pubHex = kp.Public.ToHex();
        var mac = Membership.ComputeMac(pskOverride ?? Psk, nodeIdHex, pubHex).ToHex();
        var stream = client.GetStream();
        await ControlFraming.WriteAsync(stream, new Register
        {
            NodeIdHex = nodeIdHex, PubKeyHex = pubHex, Hostname = hostname, AuthMac = mac, Gateway = true, ClientVersion = clientVersion,
        }, CancellationToken.None);
        var reply = await ControlFraming.ReadAsync(stream, CancellationToken.None); // Registered, or RegisterRejected on a bad MAC
        return reply ?? throw new InvalidOperationException("control channel closed before the register reply");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met in time");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Registered_Node_Appears_Leaves_With_Event_And_Resolves_By_Name()
    {
        await using var server = new CoordinationServer(Psk, 0, 0);
        using var registry = new SingleNetworkRegistry(server);
        var events = new List<DeviceEvent>();
        registry.PresenceChanged += e => { lock (events) events.Add(e); };
        server.Start();

        using var client = new TcpClient();
        var reg = (Registered)await ConnectAndRegisterAsync(server, client, "alice-laptop");

        await WaitUntilAsync(() => registry.GetDevices(NetworkInfo.DefaultNetworkId).Count == 1);
        var d = registry.GetDevices(NetworkInfo.DefaultNetworkId)[0];
        Assert.Equal("alice-laptop", d.Name);
        Assert.Equal(reg.AssignedIp, d.OverlayIp);
        Assert.True(d.Online);
        Assert.True(d.Gateway);
        Assert.Equal("v-test", d.ClientVersion);

        // DNS directory: case-insensitive name lookup, only admitted members resolve
        Assert.True(registry.TryResolve(NetworkInfo.DefaultNetworkId, "Alice-Laptop", out var ip));
        Assert.Equal(reg.AssignedIp, ip);

        // join event carried the labels for toasts
        var joined = (await WaitUntilFirstAsync(events, e => e.Joined));
        Assert.Equal(("default", "alice-laptop", reg.AssignedIp), (joined.NetworkId, joined.Name, joined.OverlayIp));

        // leaving drops the member and fires exactly one departure with the last known labels
        client.Dispose();
        await WaitUntilAsync(() => registry.GetDevices(NetworkInfo.DefaultNetworkId).Count == 0);
        var left = (await WaitUntilFirstAsync(events, e => !e.Joined));
        Assert.Equal(("alice-laptop", reg.AssignedIp), (left.Name, left.OverlayIp));
        Assert.False(registry.TryResolve(NetworkInfo.DefaultNetworkId, "alice-laptop", out _)); // offline = NXDOMAIN
        lock (events) Assert.Equal(2, events.Count);
    }

    [Fact]
    public async Task Bad_Mac_Is_Refused_And_Never_Reaches_The_Registry()
    {
        await using var server = new CoordinationServer(Psk, 0, 0);
        using var registry = new SingleNetworkRegistry(server);
        server.Start();

        using var client = new TcpClient();
        var reply = await ConnectAndRegisterAsync(server, client, "intruder", pskOverride: Encoding.UTF8.GetBytes("wrong-psk"));
        Assert.IsType<RegisterRejected>(reply); // answered, not left hanging
        Assert.Empty(registry.GetDevices(NetworkInfo.DefaultNetworkId));
        Assert.False(registry.TryResolve(NetworkInfo.DefaultNetworkId, "intruder", out _));
    }

    [Fact]
    public async Task Invite_Builds_ClientConfig_From_Live_Server_State()
    {
        await using var server = new CoordinationServer(Psk, tcpPort: 0, udpPort: 0);
        using var registry = new SingleNetworkRegistry(server);

        var cfg = registry.CreateDeviceConfig("default", "phone", stealth: true, serverHost: "vps.example.com");
        Assert.Equal("vps.example.com", cfg.Server);
        Assert.Equal(server.TcpPort, cfg.TcpPort);
        Assert.Equal(server.UdpPort, cfg.UdpPort);
        Assert.Equal(server.PskHex, cfg.PskHex); // the LIVE server key, lowercase
        Assert.True(cfg.Stealth);
        Assert.Equal("phone", cfg.Name);
        Assert.Equal("127.0.0.1", registry.CreateDeviceConfig("default", "phone").Server); // null host -> loopback fallback

        Assert.Throws<KeyNotFoundException>(() => registry.CreateDeviceConfig("nope", "phone"));
        Assert.Throws<ArgumentException>(() => registry.CreateDeviceConfig("default", "Bad Name"));
        Assert.Throws<NotSupportedException>(() => registry.Create("x"));   // T2
        Assert.Throws<NotSupportedException>(() => registry.Rename("default", "y"));
        Assert.Throws<NotSupportedException>(() => registry.Delete("default"));
    }

    private static async Task<DeviceEvent> WaitUntilFirstAsync(List<DeviceEvent> events, Func<DeviceEvent, bool> match, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            lock (events)
            {
                var hit = events.FirstOrDefault(match);
                if (hit is not null) return hit;
            }
            if (DateTime.UtcNow > deadline) throw new TimeoutException("event not seen in time");
            await Task.Delay(20);
        }
    }
}
