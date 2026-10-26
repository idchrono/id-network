using System.Net;
using System.Text.Json;
using IdNet.Core.Net;
using IdNet.Client.App;
using IdNet.Client.Mac;
using IdNet.Client.Platform;
using Xunit;

namespace IdNet.Tests;

/// <summary>The macOS client's platform layer (<c>idnet-client-mac</c>), verified off-macOS: everything asserted here is
/// either pure construction (the resolver file, the routing inputs) or a refusal, so no utun and no
/// ifconfig/route are ever touched. The real Darwin syscalls are covered by <see cref="MacTunFramingTests"/> /
/// <see cref="MacNetConfigTests"/> on the command-string level.</summary>
public class MacPlatformTests
{
    private static readonly MacPlatform Platform = new();

    // ---- the exit-node role: supported on macOS (pf NAT), refused only off-platform ------------------------

    [Fact]
    public void Exit_Node_Is_Supported_By_Name() => Assert.Null(Platform.ExitNodeUnsupported); // plan desktop-platform-parity: pf marker block + ip forwarding, no iptables needed

    [Fact]
    public void Setup_Exit_Node_Nat_Refuses_Off_MacOS_Before_Touching_Anything() =>
        Assert.Throws<PlatformNotSupportedException>(() => Platform.SetupExitNodeNat()); // the OS gate fires before route/pfctl/sysctl — safe to assert on any host

    // ---- full tunnel needs both addresses (macOS has no fwmark to exempt idnet's own traffic) --

    [Theory]
    [InlineData(null, "100.64.0.5", "server IP")]
    [InlineData("203.0.113.10", null, "overlay IP")]
    public void Full_Tunnel_Refuses_Without_The_Loop_Avoidance_Inputs(string? serverIp, string? overlayIp, string expected)
    {
        var routing = new TunnelRouting("utun7",
            serverIp is null ? null : IPAddress.Parse(serverIp),
            overlayIp is null ? null : IPAddress.Parse(overlayIp),
            null);

        var ex = Assert.Throws<Exception>(() => Platform.SetupFullTunnel(routing));
        Assert.Contains(expected, ex.Message);
    }

    // ---- the mesh DNS zone: /etc/resolver/idnet, the only macOS form that carries a port -------

    [Fact]
    public void Resolver_File_Points_The_Mesh_Zone_At_The_Local_Resolver()
    {
        var content = MacNetConfig.ResolverFile(5353);

        Assert.Equal("/etc/resolver/idnet", MacNetConfig.ResolverPath);
        Assert.Contains("nameserver 127.0.0.1", content);
        Assert.Contains("port 5353", content);
        Assert.DoesNotContain("\r", content); // libresolv reads it line by line — LF on every build host
    }

    [Fact]
    public void Remove_Resolver_Is_Safe_When_Nothing_Was_Installed() =>
        MacNetConfig.RemoveResolver(); // idempotent: teardown and crash recovery both call it unconditionally

    // ---- the shared web UI asks the platform what it can do ------------------------------------

    [Fact]
    public void State_Reports_The_Platform_Capabilities_To_The_Shared_Ui()
    {
        var app = NewApp(out _);

        var platform = JsonSerializer.SerializeToElement(app.GetState()).GetProperty("platform");

        Assert.Equal("macOS", platform.GetProperty("name").GetString());
        Assert.True(platform.GetProperty("exitNode").GetBoolean()); // plan desktop-platform-parity: pf NAT block, no iptables needed
        Assert.True(platform.GetProperty("localExit").GetBoolean());
        Assert.False(platform.GetProperty("apps").GetBoolean()); // plan linux-per-app-split-tunnel: no per-app inventory on macOS → /api/apps 404, card hidden
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static DesktopApp NewApp(out string profilesPath)
    {
        profilesPath = TempPath();
        return new DesktopApp(profilesPath, statsPath: TempPath(), accessRulesPath: TempPath(), platform: new MacPlatform());
    }

    private static string TempPath() => Path.Combine(Path.GetTempPath(), "idnet-client-mac-test-" + Guid.NewGuid().ToString("N") + ".json");
}
