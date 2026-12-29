using System.Net;
using System.Net.Sockets;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #461 mixed fleets: a server from before this change still stamps <see cref="Registered.Update"/> and
/// <see cref="Registered.UpdateSignPublicHex"/> into the registration and pushes <see cref="UpdateNotify"/> frames. A new
/// client must keep parsing both — the record shapes and the <c>update-notify</c> discriminator stay receive-only — over a
/// real Noise IK control session: a scripted endpoint plays the old server under the fixture server's key.</summary>
public class OldServerFramesTests
{
    private const string OldRoot = "https://srv/downloads/";

    private static UpdateAnnouncement Announcement(string version) => new()
    {
        Version = version,
        BaseUrl = OldRoot,
        Artifacts = new Dictionary<string, string> { ["linux-x64"] = new string('e', 64) },
    };

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Registration_With_Update_Fields_And_A_Later_Update_Notify_Parse_Without_Error()
    {
        await using var fx = MeshServerFixture.Create();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var registered = new Registered
        {
            AssignedIp = "100.64.9.1",
            Subnet = "100.64.0.0/16",
            ServerVersion = "2026.01.01.000000",
            Peers = [],
            DataToken = Convert.ToHexString(new byte[32]),
            Update = Announcement("2099.12.31.235959"),                                      // what an old --dl server announced
            UpdateSignPublicHex = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff", // …and its per-deployment update-signing key
        };

        var session = new TaskCompletionSource<ControlSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        TcpClient? accepted = null;
        _ = Task.Run(async () =>
        {
            try
            {
                accepted = await listener.AcceptTcpClientAsync(cts.Token);
                var incoming = await ControlSession.AcceptAsync(accepted.GetStream(), fx.ServerKey.Private, cts.Token);
                session.TrySetResult(await incoming.CompleteAsync(ControlFraming.Serialize(registered), cts.Token));
            }
            catch (Exception e)
            {
                session.TrySetException(e);
            }
        });

        var (tun, peer) = LoopbackTun.CreatePair();
        using var _peer = peer;
        await using var node = fx.Node(tun, with: o => o with { ServerControlTcp = (IPEndPoint)listener.LocalEndpoint });
        var changes = new List<UpdateAnnouncement?>();
        node.UpdateChanged += a =>
        {
            lock (changes)
            {
                changes.Add(a);
            }
        };

        try
        {
            await node.StartAsync(cts.Token); // the registration with both legacy fields applies like any other
            Assert.Equal("100.64.9.1", node.OverlayIp?.ToString());
            Assert.Equal(OldRoot, node.Update?.BaseUrl); // parsed (and still surfaced on the node — no client consumer acts on it)

            var server = await session.Task.WaitAsync(cts.Token);
            await ControlFraming.WriteAsync(server, new UpdateNotify { Announcement = Announcement("2099.12.31.235960") }, cts.Token); // an old server's runtime push
            await ControlClient.WaitUntilAsync(() => node.Update?.Version == "2099.12.31.235960", cts.Token, 10_000); // the frame parsed on the live stream…
            Assert.Equal("100.64.9.1", node.OverlayIp?.ToString());                                                    // …and the session carried on

            await ControlFraming.WriteAsync(server, new UpdateNotify { Announcement = null }, cts.Token); // a downloads-off push (null announcement)
            await ControlClient.WaitUntilAsync(() => node.Update is null, cts.Token, 10_000);
            lock (changes)
            {
                Assert.Equal(3, changes.Count); // registration seed, push, withdrawal — every frame parsed, none faulted the session
            }
        }
        finally
        {
            accepted?.Dispose();
        }
    }
}
