using System.Net;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Windows client's platform layer (<c>idnet-client-win</c>), verified off-Windows: everything asserted here is
/// either pure construction or a refusal, so no Wintun adapter and no iphlpapi call are ever touched. The real Win32 calls
/// (Wintun P/Invoke in <see cref="IdNet.Core.Tun.WinTun"/>, IP Helper rows) live behind the same seams macOS covers with its
/// command-string tests — here they are asserted at the route-list level by <c>WinNetConfigTests</c>.</summary>
public class WinPlatformTests
{
    private static readonly IdNet.Client.Windows.WinPlatform Platform = new();

    // ---- what Windows cannot do is refused BY NAME, not silently no-oped ------------------------

    [Fact]
    public void Exit_Node_Is_Refused_With_A_Reason()
    {
        Assert.NotNull(Platform.ExitNodeUnsupported);
        Assert.Contains("MASQUERADE", Platform.ExitNodeUnsupported);
        Assert.Throws<PlatformNotSupportedException>(() => Platform.SetupExitNodeNat());
    }

    [Fact]
    public void Connect_As_An_Exit_Node_Is_Refused_Before_Any_Kernel_Call()
    {
        var app = NewApp(out _);
        app.ExitNode = true;
        var profile = ValidProfile(app);

        var err = app.RequestConnect(profile);

        Assert.NotNull(err);
        Assert.Contains("exit-node", err);
        Assert.Equal(TunnelState.Idle, app.Engine.State); // no Wintun adapter was even attempted
    }

    // ---- full tunnel needs the server IP (Windows has no fwmark/SO_MARK to exempt idnet's own traffic) --

    [Fact]
    public void Full_Tunnel_Refuses_Without_ServerIp()
    {
        var routing = new TunnelRouting("idnet", null, IPAddress.Parse("100.64.3.4"), null);

        var ex = Assert.Throws<Exception>(() => Platform.SetupFullTunnel(routing)); // before any LUID lookup — safe off-Windows
        Assert.Contains("server IP", ex.Message);
    }

    [Fact]
    public void Routing_A_Refused_When_This_Process_Never_Created_The_Adapter()
    {
        var routing = new TunnelRouting("somebody-elses-tun", IPAddress.Parse("203.0.113.10"), IPAddress.Parse("100.64.3.4"), null);

        Assert.Throws<Exception>(() => Platform.SetupFullTunnel(routing)); // _tun is null here — the LUID guard fires first
    }

    [Fact]
    public void Teardown_Is_Best_Effort_And_Never_Throws() =>
        Platform.TeardownFullTunnel(new TunnelRouting("idnet", null, null, ["192.168.1.0/24"])); // no LUID needed: routes match by destination

    [Fact]
    public void Cleanup_Routing_Is_Best_Effort_And_Never_Throws() => Platform.CleanupRouting(); // crash recovery calls it unconditionally

    // ---- the shared web UI asks the platform what it can do ------------------------------------

    [Fact]
    public void State_Reports_The_Platform_Capabilities_To_The_Shared_Ui()
    {
        var app = NewApp(out _);

        var platform = JsonSerializer.SerializeToElement(app.GetState()).GetProperty("platform");

        Assert.Equal("Windows", platform.GetProperty("name").GetString());
        Assert.False(platform.GetProperty("exitNode").GetBoolean());
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static DesktopApp NewApp(out string profilesPath)
    {
        profilesPath = TempPath();
        return new DesktopApp(profilesPath, statsPath: TempPath(), accessRulesPath: TempPath(), platform: Platform);
    }

    /// <summary>A profile that passes every credential check, so a refusal can only come from the platform.</summary>
    private static Profile ValidProfile(DesktopApp app) => app.UpsertProfile(new Profile
    {
        Name = "win",
        Host = "192.0.2.10", // TEST-NET-1: never resolved here — the platform refusal comes first
        PskHex = new string('a', 64),
        NodeKeyHex = new string('b', 64),
        Network = "default",
    });

    private static string TempPath() => Path.Combine(Path.GetTempPath(), "idnet-client-win-test-" + Guid.NewGuid().ToString("N") + ".json");
}
