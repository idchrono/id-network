using Xunit;
using IdNet.Core.Dns;
using IdNet.Core.Protocol;

namespace IdNet.Tests;

/// <summary>The client-side <see cref="IDeviceDirectory"/> (plan dns-over-https): answers
/// <c>&lt;device&gt;.&lt;network&gt;.idnet</c> from the LIVE mesh peer list — a client has no server registry to
/// read, so only the peers we can actually reach resolve, matched by normalized name and strict on the network.</summary>
public class MeshDeviceDirectoryTests
{
    private static MeshPeer Peer(string name, string? ip) => new("aa", name, ip, false, "1.0");

    [Fact]
    public void Resolves_A_Peer_By_Its_Registration_Name()
    {
        var dir = new MeshDeviceDirectory(() => [Peer("alice-pc", "10.9.0.5")], "work");
        Assert.True(dir.TryResolve("work", "alice-pc", out var ip));
        Assert.Equal("10.9.0.5", ip);
    }

    [Fact]
    public void Matching_Is_Case_Insensitive_And_Normalized()
    {
        // "Alice PC" normalizes to "alice-pc"; a query "ALICE.PC" does too, so they match.
        var dir = new MeshDeviceDirectory(() => [Peer("Alice PC", "10.9.0.5")], "work");
        Assert.True(dir.TryResolve("work", "ALICE.PC", out var ip));
        Assert.Equal("10.9.0.5", ip);
    }

    [Fact]
    public void The_Network_Must_Match_Or_It_Never_Resolves()
    {
        var dir = new MeshDeviceDirectory(() => [Peer("alice-pc", "10.9.0.5")], "work");
        Assert.False(dir.TryResolve("other", "alice-pc", out var ip));
        Assert.Null(ip);
    }

    [Fact]
    public void A_Peer_Without_An_Overlay_Ip_Does_Not_Resolve()
    {
        var dir = new MeshDeviceDirectory(() => [Peer("alice-pc", null)], "work");
        Assert.False(dir.TryResolve("work", "alice-pc", out var ip));
        Assert.Null(ip);
    }

    [Fact]
    public void An_Unknown_Device_Is_Not_Resolved()
    {
        var dir = new MeshDeviceDirectory(() => [Peer("alice-pc", "10.9.0.5")], "work");
        Assert.False(dir.TryResolve("work", "bob-pc", out _));
    }

    [Fact]
    public void The_Peer_List_Is_Read_Live_So_Late_Joiners_Appear_Without_Rebuilding()
    {
        var peers = new List<MeshPeer> { Peer("alice-pc", "10.9.0.5") };
        var dir = new MeshDeviceDirectory(() => peers, "work");
        Assert.False(dir.TryResolve("work", "bob-pc", out _));
        peers.Add(Peer("bob-pc", "10.9.0.9")); // a join arrives after the directory was constructed
        Assert.True(dir.TryResolve("work", "bob-pc", out var ip));
        Assert.Equal("10.9.0.9", ip);
    }
}
