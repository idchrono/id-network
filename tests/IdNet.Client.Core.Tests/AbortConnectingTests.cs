using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>
/// Plan #196 task 02: the abort path the UI toggle newly exposes — pressing Disconnect while a connect attempt is in
/// flight (state Connecting) must be a full, graceful return to the baseline. The session dials a HANGING loopback
/// listener (the golden State_Connecting trick: the dial lands in the backlog, the listener never Accept()s, so the
/// attempt parks in Connecting). Pinned through a real DesktopApp + Engine: an explicit RequestDisconnect settles
/// Idle with the plain "disconnected" status (never an "error: …"), fires no ConnectFailed, restores plain internet
/// (the guard's Remove — an explicit abort IS the intent, plan leak-guard-desktop), clears the persisted desire and
/// creates no second session (no supervisor retry against the user's stop).
/// </summary>
public sealed class AbortConnectingTests
{
    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly DesktopApp App;
        public readonly GuardPlatform Platform;

        public Fixture()
        {
            Dir = Directory.CreateTempSubdirectory("idnet-abort-connecting-").FullName;
            Platform = new GuardPlatform();
            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), Platform,
                Path.Combine(Dir, "update-settings.json"), Path.Combine(Dir, "connection-state.json"),
                desiredReconnectBackoff: _ => TimeSpan.FromHours(1)); // a background retry firing mid-test would blur the no-retry pin

            App.Engine.DohProviderRoutesStatePath = Path.Combine(Dir, "doh-routes.json");
            App.Engine.LocalExitStatePath = Path.Combine(Dir, "local-exit.json");
            App.Engine.ProviderHostResolver = _ => []; // no real DNS: every DoH host drops, the session degrades to system DNS
            App.Routing.SetLeakGuard(true); // issue #490: the guard is opt-in — this abort test pins the ARMED press
        }

        /// <summary>The LeakGuardLifecycleTests seam twin: a profile that passes every validation; the port names the hanging listener.</summary>
        public Profile AddProfile(string name, int port) => App.AddProfile(new Profile
        {
            Name = name,
            Host = "127.0.0.1",
            TcpPort = port,
            UdpPort = port,
            ServerPubHex = ControlClient.ServerPubHexPlaceholder,
            NodeKeyHex = new string('b', 64),
            Network = "default",
        });

        public bool LeakGuardFlag() => JsonSerializer.SerializeToElement(App.GetState()).GetProperty("leakGuard").GetBoolean();
        public string Status() => JsonSerializer.SerializeToElement(App.GetState()).GetProperty("status").GetString()!;

        public void Dispose()
        {
            App.Engine.Shutdown();
            App.Dispose();
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    /// <summary>Recording seam: loopback TUNs so sessions start; the guard is two counters (the abort path pins the Remove).</summary>
    private sealed class GuardPlatform : IClientPlatform, ILeakGuard
    {
        public int TunCreations;
        public int Installs;
        public int Removes;

        public string Name => "guarded-fake";
        public ITun CreateTun() { TunCreations++; return LoopbackTun.CreatePair().A; }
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

        public void Install(GuardPolicy policy) { Installs++; }
        public bool Remove() { Removes++; return true; }
        public bool GuardInstalled => Installs > Removes;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disconnect_While_Connecting_Returns_Everything_To_The_Idle_Baseline()
    {
        using var fx = new Fixture();
        var connectFailures = 0;
        fx.App.Engine.ConnectFailed += _ => connectFailures++;

        using var parked = new TcpListener(IPAddress.Loopback, 0); // never Accept()ed — the attempt parks in Connecting
        parked.Start();
        var p = fx.AddProfile("tunnel", ((IPEndPoint)parked.LocalEndpoint).Port);

        Assert.Null(fx.App.RequestConnect(p));
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Connecting, CancellationToken.None, 10_000);
        Assert.Equal(1, fx.Platform.Installs);                     // the press armed the guard (full tunnel)…
        Assert.True(fx.App.ConnectionState.ConnectOnStart);        // …and the desire stands while the attempt is in flight

        fx.App.RequestDisconnect();                                // the #196 press mid-Connecting
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle && fx.Status() == "disconnected", CancellationToken.None, 10_000);

        Assert.Equal(0, connectFailures);                          // graceful cancellation — the pump's finally never goes through FailConnectAsync
        Assert.False(fx.App.ConnectionState.ConnectOnStart);       // "no longer wanted": neither the start-up restore nor the supervisor may retry
        Assert.Equal(1, fx.Platform.TunCreations);                 // exactly one session ever existed — no retry raced the user's stop
        Assert.True(fx.Platform.Removes >= 1);                     // an explicit abort IS the intent — plain internet is restored (leak-guard-desktop)
        Assert.False(fx.LeakGuardFlag());                          // /api/state carries the lifted guard
        Assert.DoesNotContain("error", fx.Status());               // the baseline status is the plain word, not an error: line
    }
}
