using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #339 defect 2, end to end: a live session whose CONTROL link dies still reports Connected, so before the fix the
/// card froze — the hero kept saying "connected — 100.64.x.x" for minutes (measured: 121 s with ZERO state frames) while the client's
/// own log already knew the link was gone. Driven through a real DesktopApp + Engine + in-process server that is killed and comes back
/// on the same ports, like the container repro: the loss must overlay <c>status</c> with the attempt number and really emit a frame,
/// every later redial must re-render it, and the restore must clear the overlay with its own re-baselining frame.</summary>
[Collection("engine-shared")] // rides the journal readers' lane, NOT for a static it touches but for the EMISSION it cannot avoid: this class's engine drives a control-link loss, so it writes the very journal lines ReconnectFailureJournalTests orders over the shared AppLog ring ("control link lost / attempt #N failed / link restored"). Left in engine-session it ran in PARALLEL with that reader and, under load, its flaps landed inside the reader's window and broke its first-match ordering (#639) — so it serializes with the readers (EngineSessionCollectionTests.LinkJournalEmitters)
public sealed class ControlLinkLossOverlayTests
{
    /// <summary>AC: link lost in a live session ⇒ the next <c>GET /api/state</c> says "control link lost — reconnecting (attempt 1)…",
    /// a state frame goes out on the loss, each later redial emits another frame with the increased N — and the server coming back
    /// returns the hero to "connected — &lt;ip&gt;" with a frame of its own (no stuck overlay, no frozen card).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Control_Link_Loss_Overlays_Status_Renders_Every_Redial_And_Restore_Clears_It()
    {
        using var fx = new Fixture();
        var (p, networks, clients, serverKey, tcp, udp) = fx.MintStandingIdentity();
        var server = MeshServerFixture.Create(networks, clients, serverKey, tcp, udp); // the server the incident found healthy — killed and re-bound below, like the container repro

        try
        {
            Assert.Null(fx.App.RequestConnect(p));
            await Wait.UntilAsync(() => fx.App.Engine.State == TunnelState.Connected, TimingBudget.Beat(1500));
            Assert.StartsWith("connected — ", fx.Status()); // the honest line BEFORE the flap

            int frames = 0;
            fx.App.StateChanged += () => Interlocked.Increment(ref frames); // the SSE "state" frame source (EventStreams subscribes to exactly this)

            await server.DisposeAsync(); // THE incident: the server dies inside the live session (clean EOF on the control socket)
            server = null;

            await Wait.UntilAsync(() => fx.Status().Contains("control link lost — reconnecting (attempt 1)", StringComparison.Ordinal), TimingBudget.Beat(1000));
            Assert.Equal("connected", JsonSerializer.SerializeToElement(fx.App.GetState()).GetProperty("state").GetString()); // the session itself still stands — that is exactly why the overlay, not a state change, is the honest answer
            Assert.True(frames >= 1, $"the loss emitted no state frame (frames: {frames}) — the frozen hero is the bug this fixes");

            int framesAtFirstAttempt = frames;
            // The card opens at attempt 1 right at the loss; the loop announces its first dial only when it starts it (after the 1 s wait).
            await Wait.UntilAsync(() => fx.App.Engine.ControlLinkReconnectAttempt == 1, TimingBudget.Beat(1000));

            await Wait.UntilAsync(() => fx.Status().Contains("attempt 2)", StringComparison.Ordinal), TimingBudget.Beat(1000)); // the second redial of the still-dead port (1 s, then 2 s backoff)
            Assert.True(frames > framesAtFirstAttempt, "a later redial did not re-render the card");
            Assert.Equal(2, fx.App.Engine.ControlLinkReconnectAttempt); // AC: each ReconnectAttempt raises the visible attempt number

            server = MeshServerFixture.Create(networks, clients, serverKey, tcp, udp); // the environment heals; the standing redial ladder walks into it
            await Wait.UntilAsync(() => fx.App.Engine.ControlLinkReconnectAttempt == 0 && fx.Status().StartsWith("connected — ", StringComparison.Ordinal), TimingBudget.Beat(1500));
            Assert.Equal("connected", JsonSerializer.SerializeToElement(fx.App.GetState()).GetProperty("state").GetString()); // the silent return the user approved: no stuck overlay, the hero tells the truth again
            Assert.True(frames > framesAtFirstAttempt, "the restore emitted no re-baselining state frame");
        }
        finally
        {
            if (server is not null)
            {
                await server.DisposeAsync();
            }
        }
    }

    /// <summary>The link loop numbers its redials across the node's life; the card numbers them per OUTAGE — otherwise the second flap
    /// of a session would open at "attempt 3" and its ladder would look like a storm already in progress.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Second_Flap_In_The_Same_Session_Numbers_Its_Redials_From_One_Again()
    {
        using var fx = new Fixture();
        var (p, networks, clients, serverKey, tcp, udp) = fx.MintStandingIdentity();
        var server = MeshServerFixture.Create(networks, clients, serverKey, tcp, udp);

        try
        {
            Assert.Null(fx.App.RequestConnect(p));
            await Wait.UntilAsync(() => fx.App.Engine.State == TunnelState.Connected, TimingBudget.Beat(1500));

            await server.DisposeAsync(); // flap one runs deep enough that the loop's own counter climbs past 1
            await Wait.UntilAsync(() => fx.App.Engine.ControlLinkReconnectAttempt >= 2, TimingBudget.Beat(1000));

            server = MeshServerFixture.Create(networks, clients, serverKey, tcp, udp); // it recovers — the loop's counter is NOT reset by a restore
            await Wait.UntilAsync(() => fx.App.Engine.ControlLinkReconnectAttempt == 0, TimingBudget.Beat(1500));

            await server.DisposeAsync(); // flap two: the loop resumes its lifetime numbering, the card must restart at 1
            await Wait.UntilAsync(() => fx.Status().Contains("control link lost — reconnecting (attempt 1)", StringComparison.Ordinal), TimingBudget.Beat(1000));
            Assert.DoesNotContain("attempt 3", fx.Status()); // …and it is never the loop's lifetime number shown to a human
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>The review finding this pins: the overlay flag is cleared by <c>LinkRestored</c>, and a session torn down WHILE its link
    /// is down never gets one — the redial loop leaves by cancellation and the next session's first registration is "a fresh start, not
    /// a restore" (<c>ControlPlaneLink</c>). So the hero's always-clickable Disconnect (#196) pressed during a flap used to leave a
    /// frozen false "control link lost — reconnecting (attempt N)…" on the NEXT, perfectly healthy session — the same lying-hero class
    /// as the original incident. The overlay belongs to its session: a new connect installs over a cleared one.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disconnect_During_A_Flap_Leaves_No_Overlay_On_The_Next_Session()
    {
        using var fx = new Fixture();
        var (p, networks, clients, serverKey, tcp, udp) = fx.MintStandingIdentity();
        var server = MeshServerFixture.Create(networks, clients, serverKey, tcp, udp);

        try
        {
            Assert.Null(fx.App.RequestConnect(p));
            await Wait.UntilAsync(() => fx.App.Engine.State == TunnelState.Connected, TimingBudget.Beat(1500));

            await server.DisposeAsync(); // the flap: the card starts lying… correctly
            server = null;
            await Wait.UntilAsync(() => fx.Status().Contains("control link lost — reconnecting (attempt 1)", StringComparison.Ordinal), TimingBudget.Beat(1000));

            fx.App.RequestDisconnect(); // the user acts on the honest card: Disconnect WHILE the link is down — no LinkRestored will ever fire for this session
            await Wait.UntilAsync(() => fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1500));

            server = MeshServerFixture.Create(networks, clients, serverKey, tcp, udp); // the environment heals; a fresh session is expected to be exactly as healthy as the first
            Assert.Null(fx.App.RequestConnect(p));
            await Wait.UntilAsync(() => fx.App.Engine.State == TunnelState.Connected, TimingBudget.Beat(1500));

            Assert.DoesNotContain("control link lost", fx.Status()); // …the fresh session must NOT inherit the old outage
            Assert.StartsWith("connected — ", fx.Status());
            Assert.Equal(0, fx.App.Engine.ControlLinkReconnectAttempt); // the scalar has the same cross-session hole — it goes with its session too
        }
        finally
        {
            if (server is not null)
            {
                await server.DisposeAsync();
            }
        }
    }

    /// <summary>One DesktopApp per test on isolated files, its supervisor backoff parked far out so only the link loop's redials move
    /// the card during these scenarios.</summary>
    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly DesktopApp App;

        public Fixture()
        {
            Dir = Directory.CreateTempSubdirectory("idnet-link-loss-").FullName;
            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), new RecordingPlatform(),
                Path.Combine(Dir, "update-settings.json"), Path.Combine(Dir, "connection-state.json"),
                desiredReconnectBackoff: _ => TimeSpan.FromHours(1)); // this class pins the LINK's ladder, never the desired-state supervisor's

            App.Engine.DohProviderRoutesStatePath = Path.Combine(Dir, "doh-routes.json");
            App.Engine.LocalExitStatePath = Path.Combine(Dir, "local-exit.json");
            App.Engine.ProviderHostResolver = _ => [];
        }

        /// <summary>An identity + a port pair that OUTLIVE the server: the record is minted from stores the test keeps (clients.json on
        /// disk) and the ports are reserved then released so the restarted server binds the very same ones the profile points at.</summary>
        public (Profile Profile, NetworkStore Networks, ClientStore Clients, KeyPair ServerKey, int Tcp, int Udp) MintStandingIdentity()
        {
            var networks = new NetworkStore(null);
            var serverKey = KeyPair.Generate();
            var clients = new ClientStore(null, serverKey.Public);
            var cfg = clients.CreateClient("flapper", serverHost: "127.0.0.1");
            int tcp = FreeLoopbackPort(), udp = FreeLoopbackPort();
            var profile = App.AddProfile(new Profile
            {
                Name = "flap",
                Host = "127.0.0.1",
                TcpPort = tcp,
                UdpPort = udp,
                ServerPubHex = cfg.ServerPubHex,
                NodeKeyHex = cfg.NodeKeyHex,
                Network = cfg.Network,
            });
            return (profile, networks, clients, serverKey, tcp, udp);
        }

        /// <summary>The <c>status</c> string exactly as /api/state serializes it.</summary>
        public string Status() => JsonSerializer.SerializeToElement(App.GetState()).GetProperty("status").GetString()!;

        public void Dispose()
        {
            App.Engine.Shutdown();
            App.Dispose();
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    /// <summary>Records kernel-facing calls minimally (the supervisor suite's pattern): a loopback TUN pair so sessions start, everything else no-op.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        public string Name => "recording";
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

    /// <summary>Reserves an ephemeral loopback port and releases it: the profile points at it while the server is down, and the
    /// restarted server binds exactly it again (the supervisor suite's convention for "the server came back on its own port").</summary>
    private static int FreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint!).Port;
    }
}
