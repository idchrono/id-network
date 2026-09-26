using Xunit;
using IdNet.Core.Coordination;

namespace IdNet.Tests;

/// <summary>Pins the executable semantics of the T0 management contracts (Registry.cs) — tracks B/C build against
/// InMemoryNetworkRegistry, so its event/ordering/resolution rules are contract, not implementation detail.</summary>
public class RegistryContractTests
{
    private static NetworkInfo Net(string id = "home-net") => new(id, "Home", "100.64.1.0/24");

    private static DeviceStatus Dev(string nodeId, string name, string ip) =>
        new(nodeId, name, ip, Online: true, DateTime.UtcNow, PublicEndpoint: null);

    [Theory]
    [InlineData("home-net", true)]
    [InlineData("default", true)]
    [InlineData("a", true)]
    [InlineData("", false)]                    // empty label breaks DNS
    [InlineData("-lead", false)]               // leading hyphen — invalid RFC 1035 label
    [InlineData("trail-", false)]              // trailing hyphen likewise
    [InlineData("UPPER", false)]               // ids double as DNS labels: lowercase only, no ambiguity games
    [InlineData("a_b", false)]                 // underscore is not a label character
    public void IsSafeLabel_enforces_dns_label_rules(string s, bool expected) =>
        Assert.Equal(expected, NetworkInfo.IsSafeLabel(s));

    [Fact]
    public void AddNetwork_rejects_unsafe_id_and_duplicates()
    {
        var r = new InMemoryNetworkRegistry();
        Assert.Throws<ArgumentException>(() => r.AddNetwork(new NetworkInfo("Bad Id", "x", "100.64.1.0/24")));
        r.AddNetwork(Net());
        Assert.Throws<ArgumentException>(() => r.AddNetwork(Net())); // duplicate id — two networks with one name would split DNS
    }

    [Fact]
    public void Unknown_network_reads_are_empty_not_throwing()
    {
        var r = new InMemoryNetworkRegistry();
        Assert.Null(r.FindNetwork("nope"));
        Assert.Empty(r.GetDevices("nope")); // callers map 404 via FindNetwork; the list itself must not throw
        Assert.Throws<InvalidOperationException>(() => r.UpsertDevice("nope", Dev("aa", "x", "100.64.1.2")));
    }

    [Fact]
    public void Upsert_fires_joined_once_then_updates_are_silent()
    {
        var r = new InMemoryNetworkRegistry();
        r.AddNetwork(Net());
        var events = new List<DeviceEvent>();
        r.PresenceChanged += e => events.Add(e);

        Assert.True(r.UpsertDevice("home-net", Dev("aa", "alice-laptop", "100.64.1.2")));  // first appearance = join
        Assert.False(r.UpsertDevice("home-net", Dev("aa", "alice-laptop", "100.64.1.9"))); // refresh (new IP) is not a new join

        var e = Assert.Single(events);
        Assert.True(e.Joined);
        Assert.Equal(("home-net", "aa"), (e.NetworkId, e.NodeIdHex));
    }

    [Fact]
    public void Remove_fires_left_with_last_snapshot_once()
    {
        var r = new InMemoryNetworkRegistry();
        r.AddNetwork(Net());
        r.UpsertDevice("home-net", Dev("aa", "alice-laptop", "100.64.1.2"));
        var events = new List<DeviceEvent>();
        r.PresenceChanged += e => events.Add(e);

        Assert.True(r.RemoveDevice("home-net", "aa"));
        Assert.False(r.RemoveDevice("home-net", "aa")); // double-removal must not emit a second departure

        var e = Assert.Single(events);
        Assert.False(e.Joined);
        Assert.Equal(("alice-laptop", "100.64.1.2"), (e.Name, e.OverlayIp)); // last known labels for the toast
    }

    [Fact]
    public void Resolve_is_case_insensitive_and_only_for_registered_members()
    {
        var r = new InMemoryNetworkRegistry();
        r.AddNetwork(Net());
        Assert.False(r.TryResolve("home-net", "alice-laptop", out _)); // nobody joined yet

        r.UpsertDevice("home-net", Dev("aa", "Alice-Laptop", "100.64.1.2"));
        Assert.True(r.TryResolve("home-net", "alice-laptop", out var ip)); // case-insensitive per contract
        Assert.Equal("100.64.1.2", ip);

        r.RemoveDevice("home-net", "aa");
        Assert.False(r.TryResolve("home-net", "alice-laptop", out _)); // offline = NXDOMAIN, never a stale lease
    }
}
