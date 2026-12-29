using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Server;
using Xunit;

namespace IdNet.Tests;

/// <summary>Join-link replacement wiring (#197): the store's rotation event is wired — exactly as Program does — to
/// session eviction, against a REAL server and store. The old identity's session drops at once and can never register
/// again; the new config registers on the SAME overlay IP.</summary>
public class ClientIdentityRotationTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Rotation_Evicts_The_Old_Session_And_Registers_The_New_Identity_On_The_Same_Ip()
    {
        using var cts = new CancellationTokenSource(Budget);
        await using var fx = MeshServerFixture.Create();
        var cfg = fx.Clients.CreateClient("phone", serverHost: "vps.example.com");
        var kpOld = KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex!));
        var serverPub = Convert.FromHexString(cfg.ServerPubHex);
        var oldNodeId = Identity.Display(kpOld.Id);
        var (connOld, regOld, rejOld) = await ControlClient.RawRegisterAsync(fx.Server, kpOld, serverPub, cfg.Network, "phone", cts.Token);
        using var _old = connOld;
        Assert.Null(rejOld);
        Assert.NotNull(regOld);
        var oldIp = Assert.Single(fx.Server.SnapshotMembers(), m => m.NodeIdHex == oldNodeId).OverlayIp;
        Assert.StartsWith("100.64.", oldIp);

        // Exactly the call Program makes — the seam under test.
        ClientIdentityRotation.Wire(fx.Clients, id => fx.Server.EvictMember(id));

        var rotated = fx.Clients.RotateClientIdentity(cfg.ClientId!, "vps.example.com");
        var newNodeId = Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(rotated.NodeKeyHex!)).Id);
        Assert.NotEqual(oldNodeId, newNodeId); // the rotation really produced a new node id

        Assert.DoesNotContain(fx.Server.SnapshotMembers(), m => m.NodeIdHex == oldNodeId); // evicted immediately
        Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(connOld.Tcp));            // its socket observed the eviction

        // The old config is refused exactly like an unknown client: the rotation cannot leave it usable.
        var (connOldAgain, _, rejAgain) = await ControlClient.RawRegisterAsync(fx.Server, kpOld, serverPub, cfg.Network, "phone", cts.Token);
        using var _again = connOldAgain;
        Assert.NotNull(rejAgain);
        Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(connOldAgain.Tcp));

        // The rotated config registers on the SAME overlay IP — the device stays where rules expect it.
        var kpNew = KeyPair.FromPrivate(Convert.FromHexString(rotated.NodeKeyHex!));
        var (connNew, regNew, rejNew) = await ControlClient.RawRegisterAsync(fx.Server, kpNew, serverPub, cfg.Network, "phone", cts.Token);
        using var _new = connNew;
        Assert.Null(rejNew);
        Assert.Equal(oldIp, regNew!.AssignedIp);
    }
}
