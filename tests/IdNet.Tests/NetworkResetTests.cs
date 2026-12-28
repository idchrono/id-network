using System.Net;
using IdNet.Client.App;
using IdNet.Client.Droid;
using IdNet.Client.Linux;
using IdNet.Client.Mac;
using IdNet.Client.Platform;
using IdNet.Client.Windows;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #337 task 01: the ONE network-settings reset sequence the CLI's <c>cleanup-routing</c> and the web
/// action both run — drain, guard-debris lift (skipped under <c>--keep-leak-guard</c>), exit-node NAT teardown, then the
/// leftover probe with the guard chains counted exactly when this run was allowed to lift them. Plus the capability pair
/// that keeps a phone or an unprivileged process from being offered a remedy that would remove nothing.</summary>
public sealed class NetworkResetTests
{
    /// <summary>Records the reset's calls in order (the probe carries its <c>includeLeakGuard</c> argument) and answers
    /// the leftover probe from <see cref="Leftovers"/>; <see cref="DrainFailure"/> is thrown from the drain to prove a
    /// boundary fault never escapes the helper.</summary>
    private sealed class RecordingHost : IClientPlatform
    {
        private readonly List<string> _calls = [];

        public IReadOnlyList<string> Calls { get { lock (_calls) { return [.. _calls]; } } }
        public bool Leftovers { get; init; }
        public Exception? DrainFailure { get; init; }
        private void Record(string call) { lock (_calls) { _calls.Add(call); } }

        public string Name => "recording-host";
        public void CleanupRouting()
        {
            Record("cleanup-routing");
            if (DrainFailure is { } ex)
            {
                throw ex;
            }
        }

        public void CleanupLeakGuardDebris() => Record("guard-remove");
        public void TeardownExitNodeNat() => Record("exit-node-nat");

        public bool RoutingLeftoversPresent(bool includeLeakGuard = true)
        {
            Record($"probe:{includeLeakGuard.ToString().ToLowerInvariant()}");
            return Leftovers;
        }

        public ITun CreateTun() => throw new PlatformNotSupportedException("a reset test must not open a TUN");
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => throw new PlatformNotSupportedException();
        public void SetupFullTunnel(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public void TeardownFullTunnel(TunnelRouting routing) { }
        public string? ExitNodeUnsupported => "test platform";
        public void SetupExitNodeNat() => throw new PlatformNotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => throw new PlatformNotSupportedException();
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => "test platform";
        public void SetupLocalExitBase(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new PlatformNotSupportedException();
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress destination) => throw new PlatformNotSupportedException();
        public void AddTunnelRoute(IPAddress destination) => throw new PlatformNotSupportedException();
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
        public void AddTunnelPrefixRoute(string cidr) => throw new PlatformNotSupportedException();
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new PlatformNotSupportedException();
    }

    private const string RootReason = "network settings reset needs root — run the client as its service or with sudo";
    private const string AdminReason = "network settings reset needs administrator rights — run the client as its service or elevated";

    [Fact]
    public void Run_Drains_Lifts_The_Guard_Tears_The_Nat_Then_Probes()
    {
        var platform = new RecordingHost();

        var result = NetworkReset.Run(platform);

        Assert.Equal(["cleanup-routing", "guard-remove", "exit-node-nat", "probe:true"], platform.Calls);
        Assert.True(result.Ok);
        Assert.False(result.Leftovers);
        Assert.Equal(NetworkReset.SuccessDetail, result.Detail);
    }

    [Fact]
    public void Keep_Leak_Guard_Skips_The_Guard_Debris_But_Still_Tears_The_Nat()
    {
        // The systemd stop hook's mode (#319 + #337): the standing egress block belongs to a still-wanted connection, so
        // it stays and its chains are not counted as leftovers — the crash-debris NAT has no such owner and still goes.
        var platform = new RecordingHost();

        var result = NetworkReset.Run(platform, keepLeakGuard: true);

        Assert.Equal(["cleanup-routing", "exit-node-nat", "probe:false"], platform.Calls);
        Assert.True(result.Ok);
        Assert.Equal(NetworkReset.SuccessDetail, result.Detail);
    }

    [Fact]
    public void Leftovers_Report_Not_Ok_And_Name_Administrator_Rights()
    {
        var platform = new RecordingHost { Leftovers = true };

        var result = NetworkReset.Run(platform);

        Assert.False(result.Ok);
        Assert.True(result.Leftovers);
        Assert.Equal(NetworkReset.LeftoversDetail, result.Detail);
        Assert.Contains("administrator rights", result.Detail);
    }

    [Fact]
    public void A_Throwing_Drain_Becomes_A_Failed_Result_With_The_Message()
    {
        var platform = new RecordingHost { DrainFailure = new InvalidOperationException("nft: operation not permitted") };

        var result = NetworkReset.Run(platform);

        Assert.False(result.Ok);
        Assert.True(result.Leftovers);
        Assert.Equal("nft: operation not permitted", result.Detail); // nothing escapes to become a 500
    }

    [Fact]
    public void Desktop_Platforms_Refuse_The_Reset_Without_Elevation()
    {
        Assert.Equal(RootReason, new LinuxPlatform { IsRootProbe = () => false }.NetworkResetUnavailableReason);
        Assert.Equal(RootReason, new MacPlatform { IsRootProbe = () => false }.NetworkResetUnavailableReason);
        Assert.Equal(AdminReason, new WinPlatform { IsAdminProbe = () => false }.NetworkResetUnavailableReason);
    }

    [Fact]
    public void Desktop_Platforms_Allow_The_Reset_With_Elevation()
    {
        Assert.Null(new LinuxPlatform { IsRootProbe = () => true }.NetworkResetUnavailableReason);
        Assert.Null(new MacPlatform { IsRootProbe = () => true }.NetworkResetUnavailableReason);
        Assert.Null(new WinPlatform { IsAdminProbe = () => true }.NetworkResetUnavailableReason);
    }

    [Fact]
    public void A_Host_Without_A_Platform_Refuses_By_Name()
    {
        Assert.Equal("no platform layer is wired into this process", NoClientPlatform.Instance.NetworkResetUnavailableReason);
    }

    /// <summary>Spec #337 F3: the phone's own capability sentence lives in an Android-free file, so the desktop-only
    /// wording is pinned by the host suite instead of only the demo/vitest copies.</summary>
    [Fact]
    public void Android_Refuses_The_Reset_With_The_Pure_Desktop_Only_Sentence()
    {
        Assert.False(string.IsNullOrWhiteSpace(NetworkResetWhy.DesktopOnly));
        Assert.Contains("desktop-only", NetworkResetWhy.DesktopOnly, StringComparison.Ordinal);
        Assert.Contains("VpnService owns the tunnel routes", NetworkResetWhy.DesktopOnly, StringComparison.Ordinal);
    }
}
