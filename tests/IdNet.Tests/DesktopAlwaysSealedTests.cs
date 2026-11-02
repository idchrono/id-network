using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan control-channel-stealth-always-on, the desktop path end-to-end: a profile loaded through the real
/// DesktopApp produces a session that seals its control channel from byte one — the diag line proves the sealed
/// handshake; /api/state carries no stealth field (sealing is unconditional, there is nothing to report).</summary>
[Collection("engine-session")] // runs a real Engine against a live CoordinationServer and counts AppLog lines in windows — serialized with the other engine classes
public sealed class DesktopAlwaysSealedTests
{
    [Fact]
    public async Task Desktop_Profile_Connects_Sealed_And_State_Has_No_Stealth_Field()
    {
        await using var fx = MeshServerFixture.Create();
        var (cfg, _) = fx.Mint(name: "always-seal");

        var dir = Directory.CreateTempSubdirectory("idnet-always-sealed-").FullName;
        var profilesPath = Path.Combine(dir, "profiles.json");
        try
        {
            // The store's own PascalCase shape.
            File.WriteAllText(profilesPath,
                $$"""{"Profiles":[{"Id":"p1","Name":"always-seal","Host":"127.0.0.1","TcpPort":{{fx.Server.TcpPort}},"UdpPort":{{fx.Server.UdpPort}},"ServerPubHex":"{{cfg.ServerPubHex}}","NodeKeyHex":"{{cfg.NodeKeyHex}}","ClientId":"{{cfg.ClientId}}","Network":"{{cfg.Network}}","DeviceName":""}],"Active":"p1"}""");

            var platform = new RecordingPlatform();
            var app = new DesktopApp(profilesPath, Path.Combine(dir, "stats.json"),
                Path.Combine(dir, "rules.json"), Path.Combine(dir, "port-forwards.json"), Path.Combine(dir, "routing.json"), platform, Path.Combine(dir, "update-settings.json"));
            app.Engine.CapturedDomainsPath = Path.Combine(dir, "captured-domains.json"); // keep engine-side state out of the real user config dir (supervisor-fixture discipline)
            app.Engine.DohProviderRoutesStatePath = Path.Combine(dir, "doh-routes.json");
            app.Engine.LocalExitStatePath = Path.Combine(dir, "local-exit.json");
            app.Engine.ProviderHostResolver = _ => [];
            app.Engine.DnsBindPort = FreeLoopbackPort(); // never collide with a running client's local resolver port

            var baseline = AppLog.Snapshot().Split('\n');
            try
            {
                Assert.Null(app.RequestConnect()); // the profile loaded from disk connects
                await ControlClient.WaitUntilAsync(() => app.Engine.State == TunnelState.Connected, CancellationToken.None, 20_000);

                // The proof: this connection registered through the SEALED session handshake ("tcp: session handshake (m1 carries
                // the register)" comes from MeshNode through the engine's diag sink — logged at debug, no text prefix — on every connect).
                var newLines = AppLog.Snapshot().Split('\n').Where(l => !baseline.Contains(l)).ToList();
                Assert.Contains(newLines, l => l.Contains("tcp: session handshake"));
                Assert.Contains(AppLog.Entries(), e => e.Message.Contains("tcp: session handshake") && e.Level == IdNet.Core.Logging.LogLevel.Debug);


                // /api/state has no stealth field while connected — sealing is not a reportable mode.
                Assert.False(JsonSerializer.SerializeToElement(app.GetState()).TryGetProperty("stealth", out _));
            }
            finally
            {
                await app.Engine.DisconnectAsync();
                app.Engine.Shutdown();
                app.Dispose();
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { /* temp cleanup */ } }
    }

    private static int FreeLoopbackPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    /// <summary>Minimal recording platform (the supervisor-fixture pattern): loopback TUN pair so sessions start, everything else no-op.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        public string Name => "recording";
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
        public void AddTunnelSubnet(string cidr) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void RemoveTunnelSubnet(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
