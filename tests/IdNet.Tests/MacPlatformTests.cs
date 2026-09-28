using System.Net;
using System.Text.Json;
using IdNet.Core.Net;
using IdNet.Client.App;
using IdNet.Client.Mac;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>The macOS client's platform layer (<c>idnet-client-mac</c>), verified off-macOS: everything asserted here is
/// either pure construction (the resolver file, the routing inputs) or a refusal, so no utun and no
/// ifconfig/route are ever touched. The real Darwin syscalls are covered by <see cref="MacTunFramingTests"/> /
/// <see cref="MacNetConfigTests"/> on the command-string level.</summary>
public class MacPlatformTests
{
    private static readonly MacPlatform Platform = new();

    // ---- what macOS cannot do is refused BY NAME, not silently no-oped ------------------------

    [Fact]
    public void Exit_Node_Is_Refused_With_A_Reason()
    {
        Assert.NotNull(Platform.ExitNodeUnsupported);
        Assert.Contains("MASQUERADE", Platform.ExitNodeUnsupported);
        Assert.Throws<PlatformNotSupportedException>(() => Platform.SetupExitNodeNat());
    }

    [Fact]
    public void Extended_Mode_Is_Refused_With_A_Reason()
    {
        Assert.NotNull(Platform.ExtendedModeUnsupported);
        Assert.Contains("cgroup", Platform.ExtendedModeUnsupported);
        Assert.Throws<PlatformNotSupportedException>(() => Platform.CreateExtendedMode(_ => { }));
    }

    [Fact]
    public void Connect_In_Extended_Mode_Is_Refused_Before_Any_Kernel_Call()
    {
        var app = NewApp(out _);
        var profile = ValidProfile(app);

        var err = app.RequestConnect(profile, fullTunnel: false, extendedMode: true);

        Assert.NotNull(err);
        Assert.Contains("extended mode", err);
        Assert.Contains("macOS", err);
        Assert.Equal(TunnelState.Idle, app.Engine.State); // nothing was started
    }

    [Fact]
    public void Connect_As_An_Exit_Node_Is_Refused_Before_Any_Kernel_Call()
    {
        var app = NewApp(out _);
        app.ExitNode = true;
        var profile = ValidProfile(app);

        var err = app.RequestConnect(profile, fullTunnel: false);

        Assert.NotNull(err);
        Assert.Contains("exit-node", err);
        Assert.Equal(TunnelState.Idle, app.Engine.State);
    }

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
        Assert.False(platform.GetProperty("extendedMode").GetBoolean());
        Assert.False(platform.GetProperty("exitNode").GetBoolean());
        Assert.Contains("cgroup", platform.GetProperty("extendedModeReason").GetString());
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static DesktopApp NewApp(out string profilesPath)
    {
        profilesPath = TempPath();
        return new DesktopApp(profilesPath, statsPath: TempPath(), domainRulesPath: TempPath(),
            accessRulesPath: TempPath(), platform: new MacPlatform());
    }

    /// <summary>A profile that passes every credential check, so a refusal can only come from the platform.</summary>
    private static Profile ValidProfile(DesktopApp app) => app.UpsertProfile(new Profile
    {
        Name = "mac",
        Host = "192.0.2.10", // TEST-NET-1: never resolved here — the platform refusal comes first
        PskHex = new string('a', 64),
        NodeKeyHex = new string('b', 64),
        Network = "default",
    });

    private static string TempPath() => Path.Combine(Path.GetTempPath(), "idnet-client-mac-test-" + Guid.NewGuid().ToString("N") + ".json");
}
