using IdNet.Core.Mesh;
using IdNet.Core.Net;

namespace IdNet.Tests;

/// <summary>Plan leak-guard-desktop task 02: the Linux guard's command builders pinned exactly — the chain body is the
/// allow-list, nothing more (the DROP standing last is the feature; a reordered or extra ACCEPT is a leak), the mark
/// rule carries <see cref="MeshNode.SocketMark"/>, teardown removes the jump before the chain. Pure text: no iptables
/// is ever executed here, so these run on any host, root-free.</summary>
public class LeakGuardLinuxTests
{
    private static GuardPolicy Policy(string? tun = "idnet0", bool v6 = true) => new(
        tun,
        ["203.0.113.9", "2001:db8::9"],
        ControlTcpPort: 7777,
        ControlUdpPort: 7778,
        DoHAddresses: ["185.12.64.1"],
        LanCidrs: ["192.168.1.0/24", "fd00:beef::/64"],
        IncludeIpv6: v6);

    [Fact]
    public void ChainBody_IsExactlyTheAllowList_OrderLoadBearing()
    {
        var commands = LeakGuard.InstallCommands(Policy());
        Assert.Equal(
        [
            "-t filter -F IDNETGUARD",
            "-t filter -A IDNETGUARD -o idnet0 -j ACCEPT",          // the tunnel itself keeps working under the block
            "-t filter -A IDNETGUARD -o lo -j ACCEPT",
            "-t filter -A IDNETGUARD -d 127.0.0.0/8 ! -o lo -j ACCEPT", // dns-forwarding redirect lands on loopback before lo is the oif (#147)
            "-t filter -A IDNETGUARD -d 192.168.1.0/24 -j ACCEPT",  // LAN: directly-connected ∪ LocalSubnets
            "-t filter -A IDNETGUARD -d 255.255.255.255/32 -j ACCEPT",
            "-t filter -A IDNETGUARD -d 224.0.0.0/4 -j ACCEPT",
            "-t filter -A IDNETGUARD -p udp --sport 67 --dport 68 -j ACCEPT",
            "-t filter -A IDNETGUARD -m mark --mark 0x4944/0xffffffff -j ACCEPT", // idnet's own sockets
            "-t filter -A IDNETGUARD -d 203.0.113.9 -p tcp --dport 7777 -j ACCEPT",
            "-t filter -A IDNETGUARD -d 203.0.113.9 -p udp --dport 7778 -j ACCEPT",
            "-t filter -A IDNETGUARD -d 185.12.64.1 -p tcp --dport 443 -j ACCEPT",
            "-t filter -A IDNETGUARD -j DROP",                      // …and this last, always
        ], commands);
        // v6 addresses never leak into the v4 chain:
        Assert.DoesNotContain(commands, c => c.Contains("2001:db8::9") || c.Contains("fd00:beef::/64"));
    }

    [Fact] // plan dns-forwarding #135: a plain forwarder gets udp AND tcp allows, beside the DoH line and before the DROP
    public void ChainBody_PlainForwarders_AllowBothTransports()
    {
        var policy = Policy() with { PlainDnsAddresses = [("192.168.1.1", 5300), ("2001:db8::5", 53)] };
        var commands = LeakGuard.InstallCommands(policy);
        var list = commands.ToList();
        var i = list.IndexOf("-t filter -A IDNETGUARD -d 192.168.1.1 -p udp --dport 5300 -j ACCEPT");
        Assert.True(i > 0);
        Assert.Equal("-t filter -A IDNETGUARD -d 192.168.1.1 -p tcp --dport 5300 -j ACCEPT", list[i + 1]);
        Assert.Equal("-t filter -A IDNETGUARD -j DROP", commands[^1]); // …and the block still stands last
        Assert.DoesNotContain(commands, c => c.Contains("2001:db8::5")); // v6 pairs stay out of the v4 chain

        var v6 = LeakGuard.InstallCommandsV6(policy);
        Assert.Contains("-t filter -A IDNETGUARD6 -d 2001:db8::5 -p udp --dport 53 -j ACCEPT", v6);
        Assert.Contains("-t filter -A IDNETGUARD6 -d 2001:db8::5 -p tcp --dport 53 -j ACCEPT", v6);
        Assert.DoesNotContain(v6, c => c.Contains("192.168.1.1"));
    }

    [Fact] // issue #147: with dns-forwarding the nat REDIRECT rewrites the query to 127.0.0.1:<localPort> BEFORE filter/OUTPUT, while the output interface is still the physical NIC — the loopback-dst exception must pass the rewritten query (and only it: ! -o lo keeps loopback-nameserver packets on the unchanged `-o lo` path)
    public void ChainBody_LoopbackDstException_PassesRedirectedSystemDns_BeforeTheDrop()
    {
        var commands = LeakGuard.InstallCommands(Policy());
        var list = commands.ToList();
        var i = list.IndexOf("-t filter -A IDNETGUARD -d 127.0.0.0/8 ! -o lo -j ACCEPT");
        Assert.True(i > 0, "the loopback-dst exception must be in the chain");
        Assert.Equal("-t filter -A IDNETGUARD -o lo -j ACCEPT", list[i - 1]); // directly after lo: a 127.0.0.53 stub's path never reaches it
        Assert.Equal("-t filter -A IDNETGUARD -j DROP", commands[^1]);        // …and the block still stands after it
        Assert.True(i < list.Count - 1);
    }

    [Fact]
    public void BeforeAnySession_NoTunnelRule_InstallStillEndsInDrop()
    {
        var commands = LeakGuard.InstallCommands(Policy(tun: null));
        Assert.DoesNotContain(commands, c => c.Contains("-o idnet")); // no interface rule yet — only the loopback one stays
        Assert.EndsWith("-t filter -A IDNETGUARD -j DROP", commands[^1]);
    }

    [Fact]
    public void V6Twin_GuardsV6EgressKeepsLinkLocalMulticastAndLan()
    {
        var commands = LeakGuard.InstallCommandsV6(Policy());
        Assert.Equal("-t filter -F IDNETGUARD6", commands[0]);
        Assert.Contains("-t filter -A IDNETGUARD6 -o idnet0 -j ACCEPT", commands);
        Assert.Contains("-t filter -A IDNETGUARD6 -d fe80::/10 -j ACCEPT", commands);
        Assert.Contains("-t filter -A IDNETGUARD6 -d fd00:beef::/64 -j ACCEPT", commands);
        Assert.Contains("-t filter -A IDNETGUARD6 -d ff00::/8 -j ACCEPT", commands);
        Assert.Contains(commands, c => c.Contains($"--mark 0x{MeshNode.SocketMark:x}/0xffffffff"));
        Assert.Contains("-t filter -A IDNETGUARD6 -d 2001:db8::9 -p tcp --dport 7777 -j ACCEPT", commands);
        Assert.EndsWith("-t filter -A IDNETGUARD6 -j DROP", commands[^1]);
        Assert.DoesNotContain(commands, c => c.Contains("192.168.1.0/24")); // v4 stays out of v6
    }

    [Fact]
    public void Teardown_JumpOutBeforeChainDelete()
    {
        Assert.Equal(
        [
            "-t filter -D OUTPUT -j IDNETGUARD",
            "-t filter -F IDNETGUARD",
            "-t filter -X IDNETGUARD",
        ], LeakGuard.TeardownCommands());
        Assert.Equal("-t filter -D OUTPUT -j IDNETGUARD6", LeakGuard.TeardownCommandsV6()[0]);
    }

    [Fact]
    public void LeftoversProbe_CountsGuardChainsAsMarkers()
    {
        // The `cleanup-routing` verification must report a stranded guard as debris (both families).
        Assert.True(NetConfig.RoutingLeftoversPresent(null, ["-N IDNETGUARD\n-A IDNETGUARD -j DROP\n", null, null]));
        Assert.True(NetConfig.RoutingLeftoversPresent(null, [null, "-N IDNETGUARD6\n", null]));
        Assert.False(NetConfig.RoutingLeftoversPresent(null, ["-P OUTPUT ACCEPT\n-N DOCKER\n", "-P OUTPUT ACCEPT\n", null]));
    }

    [Fact] // issue #245: the availability fallback's `-w` must be BOUNDED — bare -w waits forever for the xtables lock
    // (a stuck firewalld / iptables-restore loop used to hang Connect on this exact probe). Pinned on the observable
    // probe list; the real lock-held scenario needs root + a lock holder → manual check (see the task's PROGRESS note).
    public void AvailabilityProbes_LockWaitIsBounded()
    {
        var probes = LeakGuard.AvailabilityProbes();
        Assert.Equal("-S OUTPUT", probes[0]); // fast path first: a bare dump, no lock wait at all
        var fallback = Assert.Single(probes, p => p != "-S OUTPUT");
        var match = System.Text.RegularExpressions.Regex.Match(fallback, @"^-w (\d+) -S OUTPUT$");
        Assert.True(match.Success, $"fallback probe must be `-w <bounded seconds> -S OUTPUT`, was: {fallback}");
        Assert.InRange(int.Parse(match.Groups[1].Value), 1, 10); // spec: bounded, ~5 — never the unbounded bare -w
    }

    [Fact] // issue #245 review: when BOTH availability probes fail, the thrown message must carry the LAST probe's
    // failure detail (its stderr, or the timeout note) — the xtables-lock scenario must not read as "is iptables
    // installed and are we root?" alone. The message builder is pure, so it is pinned root-free; driving the probe
    // loop itself needs root + a lock holder → manual (as above).
    public void AvailabilityUnavailableMessage_CarriesLastProbeFailure()
    {
        var generic = LeakGuard.AvailabilityUnavailableMessage(null);
        Assert.Contains("is iptables installed and are we root?", generic, StringComparison.Ordinal);
        Assert.DoesNotContain("last probe", generic, StringComparison.Ordinal); // nothing known → exactly the old hint

        var locked = LeakGuard.AvailabilityUnavailableMessage("Another app is currently holding the xtables lock.");
        Assert.Contains("last probe: Another app is currently holding the xtables lock.", locked, StringComparison.Ordinal);

        var timedOut = LeakGuard.AvailabilityUnavailableMessage("iptables -w 5 -S OUTPUT: timed out after 00:00:10 and the process tree was killed");
        Assert.Contains("timed out after 00:00:10", timedOut, StringComparison.Ordinal);
    }
}
