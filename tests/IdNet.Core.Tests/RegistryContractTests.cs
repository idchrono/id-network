using Xunit;
using IdNet.Core.Coordination;

namespace IdNet.Tests;

/// <summary>Pins the executable semantics of the management contracts (Registry.cs) — the web layer and DNS build
/// against InMemoryNetworkRegistry, so its event/ordering/resolution rules are contract, not implementation detail.</summary>
public class RegistryContractTests
{
    private static DeviceStatus Dev(string nodeId, string name, string ip) =>
        new(nodeId, name, ip, Online: true, DateTime.UtcNow);

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("home-net", true)]
    [InlineData("default", true)]
    [InlineData("a", true)]
    [InlineData("", false)]                    // empty label breaks DNS
    [InlineData("-lead", false)]               // leading hyphen — invalid RFC 1035 label
    [InlineData("trail-", false)]              // trailing hyphen likewise
    [InlineData("UPPER", false)]               // device names double as DNS labels: lowercase only, no ambiguity games
    [InlineData("a_b", false)]                 // underscore is not a label character
    public void IsSafeLabel_enforces_dns_label_rules(string s, bool expected) =>
        Assert.Equal(expected, NetworkInfo.IsSafeLabel(s));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Fresh_registry_reads_are_empty_not_throwing()
    {
        var r = new InMemoryNetworkRegistry();
        Assert.Empty(r.GetDevices());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Upsert_fires_joined_once_then_updates_are_silent()
    {
        var r = new InMemoryNetworkRegistry();
        var events = new List<DeviceEvent>();
        r.PresenceChanged += e => events.Add(e);

        Assert.True(r.UpsertDevice(Dev("aa", "alice-laptop", "100.64.1.2")));  // first appearance = join
        Assert.False(r.UpsertDevice(Dev("aa", "alice-laptop", "100.64.1.9"))); // refresh (new IP) is not a new join

        var e = Assert.Single(events);
        Assert.True(e.Joined);
        Assert.Equal("aa", e.NodeIdHex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_fires_left_with_last_snapshot_once()
    {
        var r = new InMemoryNetworkRegistry();
        r.UpsertDevice(Dev("aa", "alice-laptop", "100.64.1.2"));
        var events = new List<DeviceEvent>();
        r.PresenceChanged += e => events.Add(e);

        Assert.True(r.RemoveDevice("aa"));
        Assert.False(r.RemoveDevice("aa")); // double-removal must not emit a second departure

        var e = Assert.Single(events);
        Assert.False(e.Joined);
        Assert.Equal(("alice-laptop", "100.64.1.2"), (e.Name, e.OverlayIp)); // last known labels for the toast
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Resolve_is_case_insensitive_and_only_for_registered_members()
    {
        var r = new InMemoryNetworkRegistry();
        Assert.False(r.TryResolve("alice-laptop", out _)); // nobody joined yet

        r.UpsertDevice(Dev("aa", "Alice-Laptop", "100.64.1.2"));
        Assert.True(r.TryResolve("alice-laptop", out var ip)); // case-insensitive per contract
        Assert.Equal("100.64.1.2", ip);

        r.RemoveDevice("aa");
        Assert.False(r.TryResolve("alice-laptop", out _)); // offline = NXDOMAIN, never a stale lease
    }
}
