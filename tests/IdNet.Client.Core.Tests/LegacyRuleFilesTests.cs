using System.Collections.Concurrent;
using System.Net;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Logging;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>#361 — the per-peer access rules and the port forwards left end to end, pinned here at the two layers
/// that remain: the engine (an IPv4 packet addressed to a connected peer's overlay IP is ALWAYS sent — there is no
/// access policy left to consult and no DropAccessBlocked counter left to count into; the member's absence is a
/// compile fact — the whole suite builds without it) and the disk (an old access-rules.json / port-forwards.json
/// is inert: a client started with those files on disk and connected never reads them, never applies them, starts
/// no relay and logs no "port-forward:" line). The API-side half — the retired routes answering the host's
/// unknown-route answer — is pinned in DesktopWebApiTests; the stores and the PortForwarder relay type themselves
/// no longer exist, so there is nothing left to load, start or stop.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class LegacyRuleFilesTests
{
    // A 20-byte IPv4 header (IHL=5) with the destination at offset 16; payload starts at byte 20.
    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    // A TCP/UDP packet with a destination port: proto at byte 9, ports in the transport header (bytes 20-23 for IHL=5),
    // then an identifying payload from byte 24 on.
    private static byte[] FakeTransport(IPAddress dst, int proto, ushort srcPort, ushort dstPort, string payload, IPAddress? src = null)
    {
        var pkt = new byte[24 + payload.Length];
        pkt[0] = 0x45;
        pkt[9] = (byte)proto;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(24));
        return pkt;
    }

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    // ---- AC 5: a packet addressed to a peer is always sent ------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Packet_To_A_Peer_Overlay_Ip_Is_Always_Sent_On_Every_Port()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB);

        var receivedByB = new ConcurrentQueue<string>();
        _ = obsB.RunAsync((pkt, len, _) =>
        {
            if (len >= 20)
            {
                receivedByB.Enqueue(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, len - 20)));
            }

            return ValueTask.CompletedTask;
        }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => fx.RelayReady(a, b));

        // The portless packet and the TCP-with-port packet, both addressed to B's overlay IP: both are sent and
        // both arrive. The pre-#361 engine consulted the shared PeerAccessPolicy here (and IpV4.DstPort for the
        // transport packet) and could drop them silently — the policy, the drop block and the counter are gone,
        // so the peer-addressed branch sends unconditionally: every port, every packet.
        obsA.Write(FakeIpv4(b.OverlayIp!, "always-sent", src: a.OverlayIp));
        await WaitUntilAsync(() => receivedByB.TryDequeue(out var got) && got == "always-sent");

        obsA.Write(FakeTransport(b.OverlayIp!, proto: 6, srcPort: 50000, dstPort: 443, payload: "tcp-443", src: a.OverlayIp));
        // The transport packet's own payload starts at byte 24 (bytes 20-23 are its port header), so the decode
        // from byte 20 carries those four header bytes ahead of the payload — the arrival is what is asserted.
        await WaitUntilAsync(() => receivedByB.TryDequeue(out var got2) && got2!.EndsWith("tcp-443", StringComparison.Ordinal));

        var stats = a.GetTrafficStats();
        Assert.Equal(0, stats.DropNoPeer);  // both packets found their peer — nothing was dropped on the way out
        Assert.Equal(0, stats.DropNoExit);
        // DropAccessBlocked is not merely zero here: the member left TrafficStats with the feature, so this test
        // project does not compile against it (the old enforcement suite counted it into; nothing can any more).
    }

    // ---- AC 8: the old JSON files on disk are inert -----------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Client_Connected_With_Legacy_Rule_Files_On_Disk_Applies_Nothing_And_Logs_No_Relay_Lines()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-legacy-rules-").FullName;
        try
        {
            // The two files a pre-#361 client left behind, in the exact JSON shape the retired stores wrote:
            // a block-everything access rule and one port forward.
            var rulesPath = Path.Combine(dir, "access-rules.json");
            var forwardsPath = Path.Combine(dir, "port-forwards.json");
            const string RulesJson = """[{"Id":"r1","NodeId":"*","Action":1,"Ports":null}]"""; // Allow = 0, Block = 1
            const string ForwardsJson = """[{"Id":"f1","ListenPort":8080,"TargetIp":"192.168.1.20","TargetPort":80}]""";
            File.WriteAllText(rulesPath, RulesJson);
            File.WriteAllText(forwardsPath, ForwardsJson);

            await using var fx = MeshServerFixture.Create();
            var (cfg, _) = fx.Mint("legacy-files");
            var profile = ProfileStore.FromClientConfig(cfg with { TcpPort = fx.Server.TcpPort, UdpPort = fx.Server.UdpPort });
            var profilesPath = Path.Combine(dir, "profiles.json");
            ProfileStore.Save([profile], profile.Id, profilesPath);

            // A client constructed the post-#361 way: the ctor takes no accessRulesPath / portForwardsPath any
            // more and no code reads the two file names, so the files sit exactly where the old client looked
            // for them and are never touched — the session comes up with nothing applied from them.
            var app = TestClientApp.Create(profilesPath, Path.Combine(dir, "stats.json"), Path.Combine(dir, "routing.json"),
                new LoopbackPlatform(), updateSettingsPath: Path.Combine(dir, "update-settings.json"),
                connectionStatePath: Path.Combine(dir, "connection-state.json"), updateCheckInterval: TimeSpan.FromHours(6)); // no timer fires inside a test
            app.Engine.DohProviderRoutesStatePath = Path.Combine(dir, "doh-routes.json"); // never the real client state dir
            app.Engine.LocalExitStatePath = Path.Combine(dir, "local-exit.json");

            try
            {
                Assert.Null(app.RequestConnect());
                await ControlClient.WaitUntilAsync(() => app.Engine.State == TunnelState.Connected, CancellationToken.None, 20_000);

                // Inert: both files still exist, byte-for-byte what the pre-#361 client wrote — never read into
                // anything, never rewritten, never cleaned up (the #189/#352 precedent: orphans stay in place).
                Assert.Equal(RulesJson, File.ReadAllText(rulesPath));
                Assert.Equal(ForwardsJson, File.ReadAllText(forwardsPath));

                // No relay: the connected session logged no "port-forward:" line — the PortForwarder type and the
                // Engine's relay lifecycle (start / overlay-rebind / teardown) are gone, so no code path exists
                // that could emit one, whatever the files on disk say.
                Assert.DoesNotContain(AppLog.Entries(), e => e.Message.StartsWith("port-forward:", StringComparison.Ordinal));
            }
            finally
            {
                app.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* temp cleanup */ }
        }
    }

    /// <summary>The platform the connected-session test runs on: loopback TUN, every kernel-facing member a no-op
    /// (the same stand-in the other DesktopApp connect tests use — nothing OS-facing is touched).</summary>
    private sealed class LoopbackPlatform : IClientPlatform
    {
        public string Name => "loopback";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => null;
        public void SetupExitNodeNat() { }
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { }
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) { }
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) { }
        public void AddTunnelRoute(IPAddress d) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void AddTunnelPrefixRoute(string cidr) { }
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
