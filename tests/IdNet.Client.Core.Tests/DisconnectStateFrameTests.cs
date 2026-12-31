using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Coordination;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>
/// Spec #349 (AC1): the "Disconnect & restore internet" button must DELIVER a state frame — the SSE contract's source,
/// which the frozen hero never got when the press met a state with no live session. Pinned here at both levels: the
/// DesktopApp press (the synchronous section reports the cleared desire + the verified guard lift at once, and the
/// Engine no-session branch's own frame lands behind it) and the Engine branch itself (DisconnectAsync with no session
/// fires its frame instead of returning silently). The state the frames carry reads idle with leakGuard false — the
/// badge clears, and with the task-01 seam it is the VERIFIED truth, never a silent success.
/// </summary>
[Collection("engine-session")] // runs a real Engine/DesktopApp but shares no process-wide static (spec #617 inventory) — the engine-only lane
public sealed class DisconnectStateFrameTests
{
    /// <summary>One DesktopApp per test on isolated files, the supervisor's backoff parked far out: these tests pin
    /// the disconnect frame contract, and a background retry firing mid-test would only blur the frame counts.</summary>
    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly DesktopApp App;
        public readonly GuardPlatform Platform;

        public Fixture()
        {
            Dir = Directory.CreateTempSubdirectory("idnet-disconnect-frame-").FullName;
            Platform = new GuardPlatform();
            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), Platform,
                Path.Combine(Dir, "update-settings.json"), Path.Combine(Dir, "connection-state.json"),
                desiredReconnectBackoff: _ => TimeSpan.FromHours(1));

            App.Engine.DohProviderRoutesStatePath = Path.Combine(Dir, "doh-routes.json");
            App.Engine.LocalExitStatePath = Path.Combine(Dir, "local-exit.json");
            App.Engine.ProviderHostResolver = _ => [];
            App.Routing.SetLeakGuard(true); // issue #490: the guard is opt-in — this fixture pins the ARMED lifecycle (the frozen hero the button faces)
        }

        /// <summary>A profile that passes every validation but points at a dead control port — the deterministic
        /// never-Connects case (refused dial): the guard arms, the dial settles at Idle with NO session, and the
        /// hero freezes on exactly the state the reporter pressed the button from.</summary>
        public Profile AddDeadProfile(string name, int port) => App.AddProfile(new Profile
        {
            Name = name,
            Host = "127.0.0.1",
            TcpPort = port,
            UdpPort = port,
            ServerPubHex = ControlClient.ServerPubHexPlaceholder,
            NodeKeyHex = new string('b', 64),
            Network = "default",
        });

        public JsonElement State() => JsonSerializer.SerializeToElement(App.GetState());
        public string StateName() => State().GetProperty("state").GetString()!;
        public bool LeakGuardFlag() => State().GetProperty("leakGuard").GetBoolean();

        public void Dispose()
        {
            App.Engine.Shutdown();
            App.Dispose();
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    /// <summary>The seam twin: loopback TUNs so the engine machinery works, plus the guard seam with two counters —
    /// the fixture pins the FRAME contract, but the guard state must be real for the leakGuard flag to mean anything.</summary>
    private sealed class GuardPlatform : IClientPlatform, ILeakGuard
    {
        public int Installs;
        public int Removes;

        public string Name => "disconnect-frame-fake";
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

        public void Install(GuardPolicy policy) => Installs++;
        public bool Remove() { Removes++; return true; } // the verified lift — the happy-path seam result (spec #349)
        public bool GuardInstalled => Installs > Removes;
    }

    private static int FreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint!).Port;
        l.Stop();
        return port;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disconnect_From_The_Guard_Armed_No_Session_State_Delivers_The_Frame_With_The_Cleared_Truth()
    {
        // The reporter's state: guard armed, the refused dial settled at Idle with NO live session, the hero frozen —
        // the button press must DELIVER a state frame, and the state it carries must read idle with leakGuard false.
        using var fx = new Fixture();
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        var frames = 0;
        fx.App.StateChanged += () => Interlocked.Increment(ref frames);

        Assert.Null(fx.App.RequestConnect(p)); // arms the guard; the dead dial will settle at Idle with no session
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000);
        Assert.True(fx.LeakGuardFlag()); // the frozen state the button faces
        var atPress = Volatile.Read(ref frames);

        fx.App.RequestDisconnect(); // THE button — the synchronous section (desire clear + verified guard lift) reports at once

        Assert.True(Volatile.Read(ref frames) > atPress); // AC1: the frame was delivered from the press itself, no waiting
        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref frames) > atPress + 1, CancellationToken.None, 5_000); // …and the Engine no-session branch's own frame lands behind it
        Assert.Equal("idle", fx.StateName());
        Assert.False(fx.LeakGuardFlag()); // the badge clears — the verified removal, never a silent success
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Disconnect_On_A_Never_Connected_App_Delivers_A_Frame()
    {
        using var fx = new Fixture();
        var frames = 0;
        fx.App.StateChanged += () => Interlocked.Increment(ref frames);

        fx.App.RequestDisconnect(); // no connect was ever pressed — the desire clear + the lift (nothing stands) still report

        Assert.True(Volatile.Read(ref frames) >= 1); // the silent-return days are over: a frame arrives from the press
        Assert.Equal("idle", fx.StateName());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Engine_No_Session_Branch_Fires_Its_Own_State_Frame()
    {
        // The branch-level pin on the ENGINE event itself (not the app's re-fire): DisconnectAsync with no session used
        // to return silently — now it fires exactly the one frame and nothing else (the disarm is silent without a loop).
        using var fx = new Fixture();
        var frames = 0;
        fx.App.Engine.StateChanged += () => Interlocked.Increment(ref frames);

        await fx.App.Engine.DisconnectAsync(); // idle, no session — the early-return branch

        Assert.Equal(1, frames);
    }
}
