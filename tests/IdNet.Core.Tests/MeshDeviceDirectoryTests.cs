using System.Net;
using Xunit;
using IdNet.Core.Dns;
using IdNet.Core.Protocol;

namespace IdNet.Tests;

/// <summary>The client-side <see cref="IDeviceDirectory"/> (plan dns-over-https): answers
/// <c>&lt;device&gt;.&lt;network&gt;.idnet</c> from the LIVE mesh peer list — a client has no server registry to
/// read, so only the peers we can actually reach resolve, matched by normalized name and strict on the network.
/// Optionally also answers THIS node's own name from a live self provider (plan resolver-self-name-nxdomain): the
/// server keeps us out of our own directory, so without it <c>&lt;own-name&gt;.idnet</c> would be NXDOMAIN locally.</summary>
public class MeshDeviceDirectoryTests
{
    private static MeshPeer Peer(string name, string? ip) => new("aa", name, ip, false, "1.0");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Resolves_A_Peer_By_Its_Registration_Name()
    {
        var dir = new MeshDeviceDirectory(() => [Peer("alice-pc", "10.9.0.5")]);
        Assert.True(dir.TryResolve("alice-pc", out var ip));
        Assert.Equal("10.9.0.5", ip);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Matching_Is_Case_Insensitive_And_Normalized()
    {
        // "Alice PC" normalizes to "alice-pc"; a query "ALICE.PC" does too, so they match.
        var dir = new MeshDeviceDirectory(() => [Peer("Alice PC", "10.9.0.5")]);
        Assert.True(dir.TryResolve("ALICE.PC", out var ip));
        Assert.Equal("10.9.0.5", ip);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Peer_Without_An_Overlay_Ip_Does_Not_Resolve()
    {
        var dir = new MeshDeviceDirectory(() => [Peer("alice-pc", null)]);
        Assert.False(dir.TryResolve("alice-pc", out var ip));
        Assert.Null(ip);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Unknown_Device_Is_Not_Resolved()
    {
        var dir = new MeshDeviceDirectory(() => [Peer("alice-pc", "10.9.0.5")]);
        Assert.False(dir.TryResolve("bob-pc", out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Peer_List_Is_Read_Live_So_Late_Joiners_Appear_Without_Rebuilding()
    {
        var peers = new List<MeshPeer> { Peer("alice-pc", "10.9.0.5") };
        var dir = new MeshDeviceDirectory(() => peers);
        Assert.False(dir.TryResolve("bob-pc", out _));
        peers.Add(Peer("bob-pc", "10.9.0.9")); // a join arrives after the directory was constructed
        Assert.True(dir.TryResolve("bob-pc", out var ip));
        Assert.Equal("10.9.0.9", ip);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Resolves_The_Own_Name_From_A_Live_Self_Provider()
    {
        // The server keeps this node OUT of its own directory (registration snapshot + PeerJoined), so the peer list never has us — only an explicit self provider can answer.
        var dir = new MeshDeviceDirectory(() => [Peer("alice-pc", "10.9.0.5")], () => ("ubuntu-dev", IPAddress.Parse("10.9.0.7"), null));
        Assert.True(dir.TryResolve("ubuntu-dev", out var ip));
        Assert.Equal("10.9.0.7", ip);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Own_Name_Does_Not_Resolve_Before_An_Overlay_Ip_Is_Assigned()
    {
        // Unregistered (or registration in flight): the provider reports no overlay IP, so there is nothing to answer with — NXDOMAIN as before.
        var dir = new MeshDeviceDirectory(() => [], () => ("ubuntu-dev", null, null));
        Assert.False(dir.TryResolve("ubuntu-dev", out var ip));
        Assert.Null(ip);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Self_Answer_Tracks_Re_Registration_Because_The_Provider_Is_Read_Live()
    {
        // Mirrors the peer-list-live test, but for self: a reconnect that gets assigned a new overlay IP must not leave a stale answer behind.
        (string Name, IPAddress? OverlayIp, IPAddress? OverlayIpv6)? self = ("ubuntu-dev", IPAddress.Parse("10.9.0.7"), null);
        var dir = new MeshDeviceDirectory(() => [], () => self);
        Assert.True(dir.TryResolve("ubuntu-dev", out var ip));
        Assert.Equal("10.9.0.7", ip);
        self = ("ubuntu-dev", IPAddress.Parse("10.9.0.8"), null); // re-registration assigned a new overlay IP
        Assert.True(dir.TryResolve("ubuntu-dev", out var ip2));
        Assert.Equal("10.9.0.8", ip2);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Own_Name_Matches_Case_Insensitive_And_Normalized_Like_Peers()
    {
        // "Ubuntu Dev" normalizes to "ubuntu-dev"; a query "UBUNTU.DEV" does too, so they match — the same rules as peer names.
        var dir = new MeshDeviceDirectory(() => [], () => ("Ubuntu Dev", IPAddress.Parse("10.9.0.7"), null));
        Assert.True(dir.TryResolve("UBUNTU.DEV", out var ip));
        Assert.Equal("10.9.0.7", ip);
    }

    // ---- spec #639: the AAAA half — the same walk against the member's /128 overlay IPv6 -------------------------

    private static MeshPeer Peer6(string name, string? ip, string? ip6) => new("aa", name, ip, false, "1.0", OverlayIpv6: ip6);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryResolveIpv6_Answers_The_Peers_V6_Half()
    {
        var dir = new MeshDeviceDirectory(() => [Peer6("alice-pc", "10.9.0.5", "fd6a:f42c:9107::2")]);
        Assert.True(dir.TryResolveIpv6("ALICE.PC", out var ip6)); // the same normalization as the v4 half
        Assert.Equal("fd6a:f42c:9107::2", ip6);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryResolveIpv6_A_V4_Only_Member_Resolves_With_No_Address()
    {
        // The name resolves (the member exists) but carries no v6 half: true + null — the resolver answers NODATA,
        // never NXDOMAIN for a name that does resolve over v4.
        var dir = new MeshDeviceDirectory(() => [Peer("alice-pc", "10.9.0.5")]);
        Assert.True(dir.TryResolveIpv6("alice-pc", out var ip6));
        Assert.Null(ip6);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryResolveIpv6_An_Unknown_Device_Is_Not_Resolved()
    {
        var dir = new MeshDeviceDirectory(() => [Peer6("alice-pc", "10.9.0.5", "fd6a:f42c:9107::2")]);
        Assert.False(dir.TryResolveIpv6("bob-pc", out var ip6));
        Assert.Null(ip6);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryResolveIpv6_Answers_The_Own_Name_From_The_Self_Provider()
    {
        var dir = new MeshDeviceDirectory(() => [], () => ("ubuntu-dev", IPAddress.Parse("10.9.0.7"), IPAddress.Parse("fd6a:f42c:9107::7")));
        Assert.True(dir.TryResolveIpv6("ubuntu-dev", out var ip6));
        Assert.Equal("fd6a:f42c:9107::7", ip6);
    }
}
