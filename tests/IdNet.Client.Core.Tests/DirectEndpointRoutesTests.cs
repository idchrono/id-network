using System.Net;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan lan-direct #178, task 05: the owner of the /32 escape routes for ACTIVE direct endpoints — added while a
/// peer's endpoint is on-link, dropped when the peer moves or leaves, retried after refusal, mirrored to the
/// crash-recovery file that cleanup-routing sweeps. (The platform builders themselves — macOS' <c>route add -host</c> and
/// Windows' <c>ip/32</c> forward row — are pinned by MacNetConfigTests / WinPlatformTests.)</summary>
public class DirectEndpointRoutesTests
{
    private sealed class RecordingPlatform : IClientPlatform
    {
        public readonly List<string> Calls = [];
        public HashSet<IPAddress>? FailAddsFor; // ips whose AddDirectRoute throws while set — removed after one attempt (the retry path)

        public string Name => "fake";
        public ITun CreateTun() => throw new NotSupportedException();
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => "fake";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { }
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) { }
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public IPAddress? GetFirstRoutableAddress() => null;

        public void AddDirectRoute(IPAddress destination)
        {
            if (FailAddsFor is not null && FailAddsFor.Remove(destination))
            {
                Calls.Add($"add-FAILED {destination}");
                throw new Exception($"simulated kernel failure for {destination}");
            }

            Calls.Add($"add {destination}");
        }

        public void RemoveDirectRoute(IPAddress destination) => Calls.Add($"remove {destination}");
        public void AddTunnelRoute(IPAddress destination) => throw new NotSupportedException();
        public void RemoveTunnelRoute(IPAddress destination) => throw new NotSupportedException();
        public void AddTunnelPrefixRoute(string cidr) => throw new NotSupportedException();
        public void RemoveTunnelPrefixRoute(string cidr) => throw new NotSupportedException();
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new NotSupportedException();
    }

    private static readonly IPAddress Ip1 = IPAddress.Parse("192.168.1.11");
    private static readonly IPAddress Ip2 = IPAddress.Parse("192.168.1.12");
    private static readonly IPAddress Ip3 = IPAddress.Parse("10.30.0.4");

    private readonly string _statePath = Path.Combine(TestTempDir.Create("direct-routes"), $"idnet-direct-routes-{Guid.NewGuid():N}.json");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Active_Endpoints_Add_Once_And_A_Moving_Peer_Replaces_Only_What_Changed()
    {
        var platform = new RecordingPlatform();
        using (var routes = new DirectEndpointRoutes(platform, _statePath, _ => { }))
        {
            routes.SetEndpoints("aa", [Ip1, Ip2]);
            routes.SetEndpoints("bb", [Ip3]);
            Assert.Contains($"add {Ip1}", platform.Calls);
            Assert.Contains($"add {Ip2}", platform.Calls);
            Assert.Contains($"add {Ip3}", platform.Calls);

            routes.SetEndpoints("aa", [Ip1, Ip2]); // idempotent: the directory repeats itself constantly
            Assert.Equal(3, platform.Calls.Count);

            routes.SetEndpoints("aa", [Ip2]); // peer moved: Ip1 was only aa's — gone; the shared-by-value Ip2 stays (bb never had it, aa still wants it)
            Assert.Contains($"remove {Ip1}", platform.Calls);
            Assert.DoesNotContain($"remove {Ip2}", platform.Calls);

            routes.SetEndpoints("bb", []); // departure: exactly that peer's rows
            Assert.Contains($"remove {Ip3}", platform.Calls);
            Assert.Contains(Ip2, routes.Applied); // aa's endpoint survives
        }

        Assert.False(File.Exists(_statePath)); // dispose deleted the crash-recovery mirror with the session
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Refused_Adds_Stay_Unapplied_And_A_ReApply_Retries_Them()
    {
        var platform = new RecordingPlatform { FailAddsFor = [Ip1] };
        try
        {
            using var routes = new DirectEndpointRoutes(platform, _statePath, _ => { });
            routes.SetEndpoints("aa", [Ip1]);
            Assert.DoesNotContain(Ip1, routes.Applied); // a failed add is never claimed…
            Assert.True(File.Exists(_statePath) is false || routes.Applied.Count > 0); // …and never mirrored

            routes.Apply(); // the engine re-applies after the tunnel route is up
            Assert.Contains(Ip1, routes.Applied);
            Assert.Contains($"add {Ip1}", platform.Calls);
        }
        finally
        {
            File.Delete(_statePath);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cleanup_Routing_Removes_What_A_Killed_Run_Left_And_Eats_A_Corrupt_File()
    {
        var platform = new RecordingPlatform();
        File.WriteAllText(_statePath, """{"Peers":[{"NodeIdHex":"aa","Direct":["192.168.1.11","192.168.1.12"]}]}""");
        DirectEndpointRoutes.CleanupLeftovers(platform, _statePath);
        Assert.Contains($"remove {Ip1}", platform.Calls);
        Assert.Contains($"remove {Ip2}", platform.Calls);
        Assert.False(File.Exists(_statePath));

        File.WriteAllText(_statePath, "{ not json");
        DirectEndpointRoutes.CleanupLeftovers(platform, _statePath); // never throws — junk means nothing to remove
        Assert.False(File.Exists(_statePath));
    }
}
