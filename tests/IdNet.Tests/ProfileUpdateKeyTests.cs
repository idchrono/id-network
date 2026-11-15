using System.Net;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Client.Updates;
using IdNet.Core.Coordination;
using IdNet.Core.Tun;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #210, the client-side trust anchor: the profile stores the pinned update-signing key (imported from the server's
/// config, persisted through the profiles.json round trip), registrations refresh it (rotation follows the connection; a registration
/// that carried no key never clears the pin), and the stored pin is exactly what answers the verification seam — an unsigned manifest
/// on a source no announcement vouches for rejects by signature failure against THIS profile's key.</summary>
public class ProfileUpdateKeyTests
{
    private const string KeyA = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"; // two distinct valid 32-byte hex keys
    private const string KeyB = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";

    // ---- storage: import, round trip, old files --------------------------------------------------------------

    [Fact]
    public void Import_Stores_The_Key_And_Profiles_Json_Round_Trips_It()
    {
        var cfg = new ClientConfig { Server = "h", ServerPubHex = KeyB, Name = "home", Network = "default", ClientId = "c-1", NodeKeyHex = KeyA, UpdateSignPublicHex = KeyA };
        var p = ProfileStore.FromClientConfig(cfg);
        Assert.Equal(KeyA, p.UpdateSignPublicHex); // the join config's stamped key lands on the profile verbatim

        var path = Path.Combine(Directory.CreateTempSubdirectory("idnet-pinkey-").FullName, "profiles.json");
        try
        {
            ProfileStore.Save([p], p.Id, path);
            var (profiles, active) = ProfileStore.Load(path);
            Assert.Equal(KeyA, Assert.Single(profiles).UpdateSignPublicHex); // Load → Save → Load preserves it
            Assert.Equal(p.Id, active);

            Assert.Equal("", ProfileStore.FromClientConfig(cfg with { UpdateSignPublicHex = null }).UpdateSignPublicHex); // a keyless server's config: empty, nothing to pin yet

            File.WriteAllText(path, """{"Profiles":[{"Id":"x","Name":"old","Host":"h"}],"Active":"x"}"""); // a profiles.json from before #210: no field at all
            Assert.Equal("", Assert.Single(ProfileStore.Load(path).Profiles).UpdateSignPublicHex); // loads as un-pinned — never a crash, never a phantom key
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    // ---- live session: pin on registration, rotate, keyless sessions keep the pin --------------------------------

    /// <summary>One DesktopApp against the shared mesh fixture with a mutable update-key provider.</summary>
    private sealed class Scenario : IAsyncDisposable
    {
        public readonly string Dir = Directory.CreateTempSubdirectory("idnet-pinkey-").FullName;
        public readonly Func<string?>? KeyProvider;
        public MeshServerFixture Fx = null!;
        public DesktopApp App = null!;
        public string ProfilesPath => Path.Combine(Dir, "profiles.json");

        public Scenario(Func<string?>? keyProvider) => KeyProvider = keyProvider;

        public async Task ConnectAsync()
        {
            Fx = MeshServerFixture.Create(updateSignPublicKey: KeyProvider);
            var (cfg, _) = Fx.Mint("pin-key");
            var profile = ProfileStore.FromClientConfig(cfg with { TcpPort = Fx.Server.TcpPort, UdpPort = Fx.Server.UdpPort });
            ProfileStore.Save([profile], profile.Id, ProfilesPath);

            App = new DesktopApp(ProfilesPath, Path.Combine(Dir, "stats.json"), Path.Combine(Dir, "rules.json"),
                Path.Combine(Dir, "port-forwards.json"), Path.Combine(Dir, "routing.json"), new LoopbackPlatform(),
                updateSettingsPath: Path.Combine(Dir, "update-settings.json"), connectionStatePath: Path.Combine(Dir, "connection-state.json"),
                updateCheckInterval: TimeSpan.FromHours(6)); // no timer fires inside a test
            Assert.Null(App.RequestConnect());
            await ControlClient.WaitUntilAsync(() => App.Engine.State == TunnelState.Connected, CancellationToken.None, 20_000);
        }

        public string ProfilesJson() => File.ReadAllText(ProfilesPath);

        public async Task ReconnectWithServerEvictionAsync()
        {
            Fx.Server.EvictMember(App.Engine.NodeIdHex); // the link drops; the supervisor re-registers — this is the rotation transport
            await ControlClient.WaitUntilAsync(() => App.Engine.State == TunnelState.Connected, CancellationToken.None, 20_000);
        }

        public async ValueTask DisposeAsync()
        {
            App?.Dispose();
            if (Fx is not null)
            {
                await Fx.DisposeAsync();
            }

            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task Registration_Pins_The_Key_Rotates_It_And_A_Keyless_Session_Keeps_It()
    {
        var key = KeyA; // the server's provider closure — flipping it IS the rotation / keylessness
        await using var sc = new Scenario(() => key);
        await sc.ConnectAsync();

        await ControlClient.WaitUntilAsync(() => sc.ProfilesJson().Contains(KeyA, StringComparison.Ordinal), CancellationToken.None, 10_000); // registration #1 pinned it into profiles.json
        Assert.Equal(KeyA, Assert.Single(ProfileStore.Load(sc.ProfilesPath).Profiles).UpdateSignPublicHex);

        key = KeyB; // the server rotated its signing key…
        await sc.ReconnectWithServerEvictionAsync();
        await ControlClient.WaitUntilAsync(() => ProfileStore.Load(sc.ProfilesPath).Profiles.Single().UpdateSignPublicHex == KeyB, CancellationToken.None, 10_000); // …and the stored pin followed without any user action

        key = null; // …now a registration that carries NO key (an old server, or downloads off)
        await sc.ReconnectWithServerEvictionAsync();
        await Task.Delay(400); // let any stray pin write settle — there must be none
        Assert.Equal(KeyB, Assert.Single(ProfileStore.Load(sc.ProfilesPath).Profiles).UpdateSignPublicHex); // a no-key reply must never un-pin the device
    }

    [Fact]
    public async Task The_Profile_Pin_Is_What_The_Check_Gate_Verifies_Against()
    {
        // AC3: UpdateService.PinnedKeyProvider answers the ACTIVE profile's key — observable through the gate itself.
        await using var sc = new Scenario(() => TestManifests.PinnedHex); // the server signs manifests with exactly the shared test key
        await sc.ConnectAsync();
        await ControlClient.WaitUntilAsync(() => ProfileStore.Load(sc.ProfilesPath).Profiles.Single().UpdateSignPublicHex == TestManifests.PinnedHex, CancellationToken.None, 10_000); // the profile pinned the key it learned

        sc.App.Updates.RidProvider = () => "linux-x64"; // this machine's artifact exists in the test manifests
        var json = TestManifests.Json("2099.12.31.235959", ("linux-x64", "idnet-client-linux-x64", "aa")); // UNSIGNED — and no announcement vouches for this manual root
        sc.App.Updates.ManifestFetcher = _ => Task.FromResult<string?>(json);
        sc.App.UpdateSettings.SetSource("https://dl.example.test/downloads/"); // the file-change wake checks at once

        await ControlClient.WaitUntilAsync(() => sc.App.Updates.State == UpdateService.Status.Error, CancellationToken.None, 10_000); // fail closed on the signature…
        Assert.Contains("carries no update signature", sc.App.Updates.Error, StringComparison.Ordinal); // …named as a signature failure against the profile's pin

        sc.App.Updates.ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.SignedJson("2099.12.31.235959", ("linux-x64", "idnet-client-linux-x64", "aa")));
        await sc.App.CheckForUpdatesNowAsync(); // the same source with a manifest signed by the PINNED key…
        Assert.Equal(UpdateService.Status.UpdateAvailable, sc.App.Updates.State); // …lands — the seam is observably answering with the profile's key
    }

    /// <summary>No-op platform over a loopback TUN (the DesktopOffMeshTriggerTests fixture's shape) — connects need no root.</summary>
    private sealed class LoopbackPlatform : IClientPlatform
    {
        public string Name => "loopback";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) { }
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
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
