using System.Net;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Server;
using IdNet.Server.Proxy;
using Xunit;

namespace IdNet.Tests;

/// <summary>Join-link replacement wiring (#197): the store's rotation event is wired — exactly as Program does — to
/// session eviction and to the proxy allow-list migration, against a REAL server, store and proxy. The old identity's
/// session drops at once and can never register again; the new config registers on the SAME overlay IP; selected-mode
/// proxy access follows the new node id.</summary>
public class ClientIdentityRotationTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Rotation_Evicts_The_Old_Session_And_Registers_The_New_Identity_On_The_Same_Ip()
    {
        using var cts = new CancellationTokenSource(Budget);
        await using var fx = MeshServerFixture.Create();
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-rotation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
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

            await using var proxy = new ProxyService(dir, fx.Server.SnapshotMembers, fx.Clients);
            proxy.UpdateConfig(allowMode: ProxyAllowMode.Selected, allowedDevices: [oldNodeId]);

            // Exactly the call Program makes — the seam under test.
            ClientIdentityRotation.Wire(fx.Clients, id => fx.Server.EvictMember(id), proxy);

            var rotated = fx.Clients.RotateClientIdentity(cfg.ClientId!, "vps.example.com");
            var newNodeId = Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(rotated.NodeKeyHex!)).Id);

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

            // And the selected-mode allow-list followed the identity.
            Assert.Equal(new[] { newNodeId }, proxy.Config.AllowedDevices);
            var peer = proxy.AuthorizeSource(IPAddress.Parse(oldIp));
            Assert.NotNull(peer);
            Assert.Equal((newNodeId, "phone"), (peer!.DeviceId, peer.Name));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }
}
