using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #639 AC 1: a device registering with the server receives a v4 AND a v6 overlay address; the
/// directory entry and the management projections (the web API's device list reads these) carry both; the network's
/// random UULA /48 persists in networks.json and is stable across a restart — never re-minted.</summary>
public class DualStackRegistrationTests
{
    /// <summary>True when <paramref name="addr"/> falls inside the /48 named by <paramref name="cidr"/> (the first
    /// six address bytes match — the prefix the whole network allocates from).</summary>
    private static bool InSubnet48(IPAddress addr, string cidr)
    {
        var a = addr.GetAddressBytes();
        var n = IPAddress.Parse(cidr.Split('/')[0]).GetAddressBytes();
        for (var i = 0; i < 6; i++)
        {
            if (a[i] != n[i])
            {
                return false;
            }
        }

        return true;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Registration_Hands_Out_Both_Families_And_The_Projections_Carry_Them()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        // Two devices: the first's Registered proves the assignment, the second's snapshot proves the DIRECTORY entry
        // (PeerEntry) carries the first member's v6 half beside its v4 address.
        var (connA, regA, rejA, _) = await ControlClient.RegisterAsync(fx, "dual-a", cts.Token);
        using var _a = connA;
        Assert.Null(rejA);
        Assert.NotNull(regA);
        Assert.Equal("100.64.0.1", regA.AssignedIp); // the v4 sequence, unchanged
        Assert.NotNull(regA.AssignedIpv6);           // spec #639: the /128 beside it
        Assert.NotNull(regA.SubnetIpv6);
        Assert.Matches("^fd[0-9a-f]", regA.SubnetIpv6); // the network's random UULA /48 (fd top byte — groups may render short, so no fixed-width regex)
        Assert.EndsWith("/48", regA.SubnetIpv6);
        var v6A = IPAddress.Parse(regA.AssignedIpv6);
        Assert.Equal(AddressFamily.InterNetworkV6, v6A.AddressFamily);
        Assert.True(InSubnet48(v6A, regA.SubnetIpv6), $"{regA.AssignedIpv6} is not inside {regA.SubnetIpv6}");

        var (connB, regB, rejB, _) = await ControlClient.RegisterAsync(fx, "dual-b", cts.Token);
        using var _b = connB;
        Assert.Null(rejB);
        Assert.NotNull(regB);
        Assert.NotEqual(regA.AssignedIpv6, regB.AssignedIpv6); // sequential in the /48's low-order bits — no two members share a /128
        Assert.True(InSubnet48(IPAddress.Parse(regB.AssignedIpv6!), regB.SubnetIpv6));

        var entry = Assert.Single(regB.Peers); // B's directory snapshot of A
        Assert.Equal("dual-a", entry.Hostname);
        Assert.NotNull(entry.OverlayIpv6);     // the directory entry carries the v6 half
        Assert.Equal(regA.AssignedIpv6, entry.OverlayIpv6);

        // The management projections the web API device list reads: both families on every member.
        var status = Assert.Single(fx.Server.GetDevices().Where(d => d.Name == "dual-a"));
        Assert.Equal("100.64.0.1", status.OverlayIp);
        Assert.Equal(regA.AssignedIpv6, status.OverlayIpv6);
        var snapshot = Assert.Single(fx.Server.SnapshotMembers().Where(m => m.Name == "dual-a"));
        Assert.Equal(regA.AssignedIpv6, snapshot.OverlayIpv6);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_V48_Persists_And_Is_Stable_Across_A_Server_Restart()
    {
        // AC 1: the /48 persists in networks.json and survives a restart — a re-mint would move every device's v6
        // address across the restart, so the persisted value wins forever (the server-key.json pattern). The SAME device
        // (its node key) re-registers after the restart: its v4 stays the persisted one (#432) and the same /48 answers;
        // its v6 is re-allocated fresh inside that /48 — the directory re-confirms it.
        var dir = TestTempDir.Create("dualstack-restart");
        var networksPath = Path.Combine(dir, "networks.json");
        var clientsPath = Path.Combine(dir, "clients.json");
        var serverKey = KeyPair.Generate();
        string v48, v4A, nodeKeyHex;

        await using (var fx = MeshServerFixture.Create(new NetworkStore(networksPath), new ClientStore(clientsPath, serverKey.Public), serverKey))
        {
            var (cfg, kp) = fx.Mint("restart-a");
            var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "restart-a", CancellationToken.None);
            using var _c = conn;
            Assert.Null(rej);
            v48 = reg!.SubnetIpv6!;
            v4A = reg.AssignedIp;
            nodeKeyHex = cfg.NodeKeyHex;
        } // the server stops; the stores hold the files

        await using (var fx = MeshServerFixture.Create(new NetworkStore(networksPath), new ClientStore(clientsPath, serverKey.Public), serverKey)) // a restart: fresh stores over the same files
        {
            Assert.Equal(v48, fx.Networks.Snapshot().Ipv6Subnet); // the /48 read back — never re-minted
            Assert.True(File.ReadAllText(networksPath).Contains(v48));

            var kp = KeyPair.FromPrivate(Convert.FromHexString(nodeKeyHex)); // the SAME device
            var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(serverKey.Public.ToHex()), NetworkInfo.DefaultNetworkId, "restart-a", CancellationToken.None);
            using var _c = conn;
            Assert.Null(rej);
            Assert.Equal(v4A, reg!.AssignedIp);   // the v4 is the persisted one (#432)
            Assert.Equal(v48, reg.SubnetIpv6);    // …and the same /48 answers
            Assert.True(InSubnet48(IPAddress.Parse(reg.AssignedIpv6!), reg.SubnetIpv6!));
        }
    }
}
