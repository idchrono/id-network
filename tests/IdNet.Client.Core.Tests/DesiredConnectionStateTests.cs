using System.Net;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Coordination;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan client-desired-state-reconnect, the DesktopApp half: every successful connect request records
/// "wanted connected with THIS profile" in connection-state.json, a request that fails validation never records anything,
/// an explicit disconnect clears the desire, and #351's replacing import clears a desire keyed to the REPLACED identity
/// (an in-place re-import of the same device keeps it). TryRestoreConnection — ClientHost's start-up decision,
/// unit-tested here so ClientHost.RunAsync (which has no test seam) stays out of it — restores a standing desire
/// (connect attempted, desire kept), clears one whose profile vanished, and is a no-op for idle starts,
/// post-disconnect restarts and starts that already requested a connect (the first-boot --config import). Service mode
/// restores like any other start — plan #205: the profile store is authoritative and --config is bootstrap-only, so the
/// standing desire is the service's reconnect mechanism. The connect is driven with the ClientDnsModesTests-style
/// recording platform (loopback TUN, no real server): the tests assert the INTENT, not the session outcome — a connect
/// may still fail during its later handshake while the desire it recorded stands (that is exactly the retry-on-next-
/// restart semantics this plan pins).</summary>
public sealed class DesiredConnectionStateTests
{
    // ---- fixture: one DesktopApp (recording platform, isolated files), no web server needed ----------------------

    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly DesktopApp App;
        public readonly string ConnectionStatePath;
        public readonly RecordingPlatform Platform;

        public Fixture()
        {
            Dir = Directory.CreateTempSubdirectory("idnet-desired-").FullName;
            ConnectionStatePath = Path.Combine(Dir, "connection-state.json");
            Platform = new RecordingPlatform(); // CreateTun records every call — the restore tests' observability of "a connect was really attempted"
            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), Platform,
                Path.Combine(Dir, "update-settings.json"), ConnectionStatePath);
            // Keep every engine-side state file out of the real user config dir (same discipline as FullTunnelEngineTests):
            App.Engine.DohProviderRoutesStatePath = Path.Combine(Dir, "doh-routes.json");
            App.Engine.LocalExitStatePath = Path.Combine(Dir, "local-exit.json");
            App.Engine.ProviderHostResolver = _ => []; // failed DoH pre-resolution → gateway-served DNS: no network, no local resolver in this test
        }

        /// <summary>A profile that passes every validation check, so Engine.Connect starts a (loopback-TUN) session whose
        /// handshake may fail in the background — the recorded intent is what the test asserts.</summary>
        public Profile AddProfile(string name, string host = "127.0.0.1") => App.AddProfile(new Profile
        {
            Name = name,
            Host = host,
            TcpPort = 1, // a deliberately dead control port: deterministic "never really connects" without a server fixture
            UdpPort = 1,
            ServerPubHex = ControlClient.ServerPubHexPlaceholder,
            NodeKeyHex = new string('b', 64),
            Network = "default",
        });

        public void Dispose()
        {
            App.Engine.Shutdown(); // cancel any pump this test started and disarm its reconnect loop — nothing outlives the fixture
            App.Dispose();         // stops the settings-file watchers
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    // ---- successful connect request marks the desire ----------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Successful_RequestConnect_Marks_The_Desire_With_The_Profile_Id()
    {
        using var fx = new Fixture();
        var p = fx.AddProfile("tunnel");

        var err = fx.App.RequestConnect(p); // returns null once the request is VALIDATED and the session handed off — the handshake may still fail later, the intent must already be on disk

        Assert.Null(err);
        Assert.True(fx.App.ConnectionState.ConnectOnStart);
        Assert.Equal(p.Id, fx.App.ConnectionState.ProfileId);

        using (var doc = JsonDocument.Parse(File.ReadAllText(fx.ConnectionStatePath))) // the raw file, not just the peeks: { "connectOnStart": true, "profileId": <id> }
        {
            Assert.True(doc.RootElement.GetProperty("connectOnStart").GetBoolean());
            Assert.Equal(p.Id, doc.RootElement.GetProperty("profileId").GetString());
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Failed_Validation_Marks_Nothing()
    {
        using var fx = new Fixture();
        var p = fx.AddProfile("broken", host: ""); // empty host → refused inside RequestConnect, before the engine is ever called

        var err = fx.App.RequestConnect(p);

        Assert.NotNull(err);
        Assert.False(fx.App.ConnectionState.ConnectOnStart);
        Assert.Null(fx.App.ConnectionState.ProfileId);
        Assert.False(File.Exists(fx.ConnectionStatePath)); // no desire, no file — a fresh machine stays a fresh machine
    }

    // ---- explicit disconnect clears the desire ----------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RequestDisconnect_Clears_The_Desire()
    {
        using var fx = new Fixture();
        var p = fx.AddProfile("tunnel");
        Assert.Null(fx.App.RequestConnect(p)); // the desire stands after the connect…
        Assert.True(fx.App.ConnectionState.ConnectOnStart);

        fx.App.RequestDisconnect(); // the user's explicit "no longer wanted" …

        Assert.False(fx.App.ConnectionState.ConnectOnStart); // …records the intent SYNCHRONOUSLY, before/regardless of the teardown's outcome
        Assert.Null(fx.App.ConnectionState.ProfileId);
        using (var doc = JsonDocument.Parse(File.ReadAllText(fx.ConnectionStatePath))) // cleared on disk too — a restart sees no desire on the raw file
        {
            Assert.False(doc.RootElement.GetProperty("connectOnStart").GetBoolean());
        }
    }

    // ---- #351: replacing imports and the desire ---------------------------------------------------------------

    /// <summary>A one-time config JSON for a device with this identity — #351's import is the only way in, so the
    /// desire tests drive replacement through it (AddProfile stays the fixture shortcut for the neutral cases).</summary>
    private static string CfgJson(string name, string clientId, string nodeKeyHex) => new ClientConfig
    {
        Server = "127.0.0.1",
        TcpPort = 1,
        UdpPort = 1,
        ServerPubHex = ControlClient.ServerPubHexPlaceholder,
        Name = name,
        Network = "default",
        ClientId = clientId,
        NodeKeyHex = nodeKeyHex,
    }.ToJson();

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reimport_Of_The_Same_Device_Keeps_The_Desire()
    {
        using var fx = new Fixture();
        var desired = fx.AddProfile("wanted");
        fx.App.ConnectionState.MarkConnected(desired.Id); // a live desire from an earlier session of this process's life

        var again = fx.App.ImportConfig(CfgJson("wanted", "c-wanted", new string('b', 64))); // same identity — #351's in-place update keeps the Id

        Assert.Equal(desired.Id, again.Id); // …so the desire keyed to it stays valid
        Assert.True(fx.App.ConnectionState.ConnectOnStart);
        Assert.Equal(desired.Id, fx.App.ConnectionState.ProfileId);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Replacing_The_Desired_Profile_With_A_Different_Device_Clears_It()
    {
        using var fx = new Fixture();
        var desired = fx.AddProfile("wanted");
        fx.App.ConnectionState.MarkConnected(desired.Id);
        Assert.True(fx.App.ConnectionState.ConnectOnStart);

        var replaced = fx.App.ImportConfig(CfgJson("laptop", "c-laptop", new string('d', 64))); // #351 AC5: a different device REPLACES the one profile

        Assert.NotEqual(desired.Id, replaced.Id);
        Assert.False(fx.App.ConnectionState.ConnectOnStart); // the replaced profile can no longer be the restore target…
        Assert.Null(fx.App.ConnectionState.ProfileId);       // …the desire died with it — no auto-connect with an unknown identity (Q5)
        using (var doc = JsonDocument.Parse(File.ReadAllText(fx.ConnectionStatePath))) // cleared on disk too — a restart sees no desire either
        {
            Assert.False(doc.RootElement.GetProperty("connectOnStart").GetBoolean());
        }
    }

    // ---- start-up restore (ClientHost's decision, unit-tested on DesktopApp) ---------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryRestoreConnection_With_A_Known_Desired_Profile_Attempts_The_Connect_And_Keeps_The_Desire()
    {
        using var fx = new Fixture();
        var p = fx.AddProfile("tunnel");
        fx.App.ConnectionState.MarkConnected(p.Id); // the desire from the previous process's life, found on disk at start
        var before = fx.Platform.TunCreations;

        var err = fx.App.TryRestoreConnection(connectAlreadyRequested: false);

        Assert.Null(err); // the request passed validation and was handed to the engine (the handshake may still fail in the background)
        Assert.Equal(before + 1, fx.Platform.TunCreations); // a TUN was created — the connect was really attempted
        Assert.True(fx.App.ConnectionState.ConnectOnStart); // the desire KEPT even though the connect itself may fail asynchronously…
        Assert.Equal(p.Id, fx.App.ConnectionState.ProfileId); // …naming the same profile, so the next restart retries
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryRestoreConnection_With_An_Unknown_Desired_Profile_Clears_The_Desire_And_Attempts_Nothing()
    {
        using var fx = new Fixture();
        fx.App.ConnectionState.MarkConnected("gone"); // a desire naming a profile that no longer exists (replaced or deleted while the client was down)
        var before = fx.Platform.TunCreations;

        var err = fx.App.TryRestoreConnection(connectAlreadyRequested: false);

        Assert.Null(err);
        Assert.Equal(before, fx.Platform.TunCreations); // no connect attempt
        Assert.False(fx.App.ConnectionState.ConnectOnStart); // the desire died with the profile — cleared in memory…
        Assert.Null(fx.App.ConnectionState.ProfileId);
        using (var doc = JsonDocument.Parse(File.ReadAllText(fx.ConnectionStatePath))) // …and on disk: the next start sees no desire either
        {
            Assert.False(doc.RootElement.GetProperty("connectOnStart").GetBoolean());
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryRestoreConnection_Without_A_Desire_Is_A_No_Op()
    {
        using var fx = new Fixture(); // fresh machine: no connection-state.json, nothing desired — idle start is the normal case
        var before = fx.Platform.TunCreations;

        var err = fx.App.TryRestoreConnection(connectAlreadyRequested: false);

        Assert.Null(err);
        Assert.Equal(before, fx.Platform.TunCreations);
        Assert.False(fx.App.ConnectionState.ConnectOnStart);
        Assert.False(File.Exists(fx.ConnectionStatePath)); // a no-op wrote nothing
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryRestoreConnection_When_This_Start_Already_Requested_A_Connect_Is_A_No_Op_And_Keeps_The_Desire()
    {
        using var fx = new Fixture();
        var p = fx.AddProfile("tunnel");
        fx.App.ConnectionState.MarkConnected(p.Id);
        var before = fx.Platform.TunCreations;

        var err = fx.App.TryRestoreConnection(connectAlreadyRequested: true); // a first-boot --config import already dialed — restore must not dial a second one

        Assert.Null(err);
        Assert.Equal(before, fx.Platform.TunCreations); // nothing attempted…
        Assert.True(fx.App.ConnectionState.ConnectOnStart); // …and the desire is untouched (the next start restores it if this one dies)
        Assert.Equal(p.Id, fx.App.ConnectionState.ProfileId);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryRestoreConnection_In_Service_Mode_Restores_A_Standing_Desire_Like_Any_Other_Start()
    {
        // Plan #205: the profile store is authoritative and --config is bootstrap-only — ClientHost therefore calls
        // TryRestoreConnection(connectAlreadyRequested: false) on service starts that did NOT just import a config, and the
        // standing desire is the service's reconnect mechanism (a deleted profile never comes back to drive a connect).
        using var fx = new Fixture();
        var p = fx.AddProfile("tunnel");
        fx.App.ConnectionState.MarkConnected(p.Id);
        var before = fx.Platform.TunCreations;

        var err = fx.App.TryRestoreConnection(connectAlreadyRequested: false);

        Assert.Null(err);
        Assert.Equal(before + 1, fx.Platform.TunCreations); // the restore really dialed
        Assert.True(fx.App.ConnectionState.ConnectOnStart);
        Assert.Equal(p.Id, fx.App.ConnectionState.ProfileId);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void HasStoredProfiles_Reflects_The_Store()
    {
        using var fx = new Fixture();

        Assert.False(fx.App.HasStoredProfiles); // empty store → a service start may bootstrap from --config
        fx.AddProfile("tunnel");
        Assert.True(fx.App.HasStoredProfiles); // anything stored → profiles.json is authoritative, --config is never read again
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryRestoreConnection_After_An_Explicit_Disconnect_Does_Nothing()
    {
        using var fx = new Fixture();
        var p = fx.AddProfile("tunnel");
        Assert.Null(fx.App.RequestConnect(p)); // was connected…
        fx.App.RequestDisconnect();            // …then the user's explicit "no longer wanted" cleared the desire
        var before = fx.Platform.TunCreations;

        var err = fx.App.TryRestoreConnection(connectAlreadyRequested: false); // the restart after that disconnect must honor the intent

        Assert.Null(err);
        Assert.Equal(before, fx.Platform.TunCreations);
        Assert.False(fx.App.ConnectionState.ConnectOnStart);
    }

    /// <summary>Records every kernel-facing call (the ClientDnsModesTests pattern): per-destination routing is supported
    /// and the full-tunnel setup is a no-op, so a session comes up on a loopback TUN pair with zero host footprint. The
    /// TUN-creation count is the restore tests' probe — Engine.Connect creates the TUN synchronously inside Connect.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        public int TunCreations; // every CreateTun() call = one real connect attempt
        public string Name => "recording";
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
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null); // present for the interface — this test never installs anything
    }
}
