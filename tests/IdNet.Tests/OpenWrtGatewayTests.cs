using IdNet.Client;
using IdNet.Client.OpenWrt;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The OpenWrt LAN-gateway command lists (spec #380, Approach §2): pure data, asserted NetConfig-style — the
/// execution itself needs CAP_NET_ADMIN on a router and is covered by the manual checks. The ordering IS the behavior:
/// the MASQUERADE sources forwarded LAN traffic to the router's overlay IP; the FORWARD guard allows the tunnel path +
/// LAN-local forwarding and drops everything else (LAN→WAN) while armed, v4 AND v6; the offload toggle rides the guard.
/// All idnet state lives in named chains so a later nft-native swap is local.</summary>
[Collection("config-paths")] // the offload-leftovers pin swaps the process-wide ConfigPaths.OverrideDirectory — serialized with every other collection
public class OpenWrtGatewayTests
{
    private static string[] Render(IReadOnlyList<NetCommand> cmds) => [.. cmds.Select(c => c.ToString())];

    private static GuardPolicy Policy(string? tun, params string[] lan) =>
        new(tun, ["203.0.113.7"], 443, 443, null, lan);

    // ---- MASQUERADE ----------------------------------------------------------------------------------------------

    [Fact]
    public void Masq_Flushes_Then_One_Masquerade_Per_Lan_Cidr_Then_Hooks_PostRouting()
    {
        var cmds = OpenWrtGateway.MasqCommands("idnet0", ["192.168.1.0/24", "10.0.0.0/24"]);

        Assert.Equal(new[]
        {
            "iptables -t nat -N IDNETMASQ",
            "iptables -t nat -F IDNETMASQ",
            "iptables -t nat -A IDNETMASQ -s 192.168.1.0/24 -o idnet0 -j MASQUERADE",
            "iptables -t nat -A IDNETMASQ -s 10.0.0.0/24 -o idnet0 -j MASQUERADE",
            "iptables -t nat -I POSTROUTING -j IDNETMASQ",
        }, Render(cmds));

        // The jump is check-then-insert (idempotent over a crashed run), never a bare append.
        Assert.Equal("-t nat -C POSTROUTING -j IDNETMASQ", cmds[^1].Check);
        // The chain create is best effort (present after a crash); the flush is not.
        Assert.True(cmds[0].Quiet);
        Assert.False(cmds[1].Quiet);
    }

    [Fact]
    public void Masq_Ignores_V6_Cidrs()
    {
        var cmds = OpenWrtGateway.MasqCommands("idnet0", ["192.168.1.0/24", "fd00::/64"]);
        Assert.Single(Render(cmds), c => c.Contains("MASQUERADE", StringComparison.Ordinal));
        Assert.DoesNotContain(Render(cmds), c => c.Contains("fd00::", StringComparison.Ordinal));
    }

    [Fact]
    public void Masq_Remove_Unhooks_Flushes_Deletes_All_Best_Effort()
    {
        var cmds = OpenWrtGateway.MasqRemoveCommands();
        Assert.Equal(new[]
        {
            "iptables -t nat -D POSTROUTING -j IDNETMASQ",
            "iptables -t nat -F IDNETMASQ",
            "iptables -t nat -X IDNETMASQ",
        }, Render(cmds));
        Assert.All(cmds, c => Assert.True(c.Quiet)); // absent chains read as success
    }

    // ---- FORWARD guard (v4) ---------------------------------------------------------------------------------------

    [Fact]
    public void Guard_Allows_Tunnel_And_Lan_Then_Carve_Then_Drop_Last()
    {
        var cmds = OpenWrtGateway.GuardCommands(Policy("idnet0", "192.168.1.0/24"));

        Assert.Equal(new[]
        {
            "iptables -t filter -N IDNETFWD",
            "iptables -t filter -F IDNETFWD",
            "iptables -t filter -A IDNETFWD -o idnet0 -j ACCEPT",
            "iptables -t filter -A IDNETFWD -i idnet0 -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT",
            "iptables -t filter -A IDNETFWD -d 192.168.1.0/24 -j ACCEPT",
            "iptables -t filter -N IDNETCARVE",
            "iptables -t filter -A IDNETFWD -j IDNETCARVE",
            "iptables -t filter -A IDNETFWD -j DROP",
            "iptables -t filter -I FORWARD -j IDNETFWD",
        }, Render(cmds));

        var list = Render(cmds).ToList();
        // The catch-all DROP is LAST (after every allow + the carve jump) — the kill-switch promise.
        Assert.Equal("iptables -t filter -A IDNETFWD -j DROP", list[^2]);
        // The carve jump sits immediately before the DROP (#373 per-destination DIRECT allows pass).
        Assert.True(list.IndexOf("iptables -t filter -A IDNETFWD -j IDNETCARVE") < list.FindIndex(c => c.EndsWith("-j DROP", StringComparison.Ordinal)));
        Assert.Equal("-t filter -C FORWARD -j IDNETFWD", cmds[^1].Check);
    }

    [Fact]
    public void Guard_Without_A_Tunnel_Interface_Still_Drops_Forwarded_Wan()
    {
        // Armed at the Connect desire before the TUN materializes: no interface ACCEPT yet, but the block stands.
        var cmds = OpenWrtGateway.GuardCommands(Policy(null, "192.168.1.0/24"));
        var rendered = Render(cmds);
        Assert.DoesNotContain(rendered, c => c.Contains("-o idnet0", StringComparison.Ordinal));
        Assert.Contains("iptables -t filter -A IDNETFWD -j DROP", rendered);
    }

    // ---- FORWARD guard (v6) ---------------------------------------------------------------------------------------

    [Fact]
    public void Guard_V6_Keeps_Lan_Local_And_Drops_Wan()
    {
        var cmds = OpenWrtGateway.GuardCommandsV6(Policy("idnet0", "192.168.1.0/24", "fd00:1::/64"));

        Assert.Equal(new[]
        {
            "ip6tables -N IDNETFWD6",
            "ip6tables -F IDNETFWD6",
            "ip6tables -A IDNETFWD6 -d fe80::/10 -j ACCEPT",
            "ip6tables -A IDNETFWD6 -d ff00::/8 -j ACCEPT",
            "ip6tables -A IDNETFWD6 -d fd00:1::/64 -j ACCEPT",
            "ip6tables -N IDNETCARVE6",
            "ip6tables -A IDNETFWD6 -j IDNETCARVE6",
            "ip6tables -A IDNETFWD6 -j DROP",
            "ip6tables -I FORWARD -j IDNETFWD6",
        }, Render(cmds));

        // The mesh is IPv4-only: no TUN ACCEPT in the v6 chain; the v4 LAN cidr never leaks into it.
        Assert.DoesNotContain(Render(cmds), c => c.Contains("192.168.1.0", StringComparison.Ordinal));
    }

    [Fact]
    public void Guard_Remove_Unhooks_Both_Families_All_Best_Effort()
    {
        var cmds = OpenWrtGateway.GuardRemoveCommands();
        Assert.Equal(new[]
        {
            "iptables -t filter -D FORWARD -j IDNETFWD",
            "iptables -t filter -F IDNETFWD",
            "iptables -t filter -X IDNETFWD",
            "ip6tables -D FORWARD -j IDNETFWD6",
            "ip6tables -F IDNETFWD6",
            "ip6tables -X IDNETFWD6",
        }, Render(cmds));
        Assert.All(cmds, c => Assert.True(c.Quiet));
    }

    // ---- flow offload ---------------------------------------------------------------------------------------------

    [Fact]
    public void Offload_Disable_Sets_Both_Toggles_Commits_And_Reloads_Fw4()
    {
        Assert.Equal(new[]
        {
            "uci set firewall.@defaults[0].flow_offloading=0",
            "uci set firewall.@defaults[0].flow_offloading_hw=0",
            "uci commit firewall",
            "/etc/init.d/firewall reload",
        }, Render(OpenWrtGateway.OffloadDisableCommands()));
    }

    [Fact]
    public void Offload_Restore_Puts_Back_Captured_Values_And_Deletes_Unset_Ones()
    {
        Assert.Equal(new[]
        {
            "uci set firewall.@defaults[0].flow_offloading=1",
            "uci delete firewall.@defaults[0].flow_offloading_hw",
            "uci commit firewall",
            "/etc/init.d/firewall reload",
        }, Render(OpenWrtGateway.OffloadRestoreCommands(new OpenWrtGateway.OffloadSnapshot("1", null))));
        Assert.True(OpenWrtGateway.OffloadRestoreCommands(new OpenWrtGateway.OffloadSnapshot("1", null))[1].Quiet);
    }

    // ---- leftovers probe ------------------------------------------------------------------------------------------

    [Fact]
    public void Leftovers_Detects_Each_Gateway_Chain_And_Respects_Keep_Leak_Guard()
    {
        Assert.True(OpenWrtGateway.LeftoversPresent("-A POSTROUTING -j IDNETMASQ", null, null));
        Assert.True(OpenWrtGateway.LeftoversPresent(null, "-A FORWARD -j IDNETFWD", null));
        Assert.True(OpenWrtGateway.LeftoversPresent(null, null, "-A FORWARD -j IDNETFWD6"));
        Assert.False(OpenWrtGateway.LeftoversPresent("-P PREROUTING ACCEPT", "-P FORWARD ACCEPT", "-P FORWARD ACCEPT"));
        Assert.False(OpenWrtGateway.LeftoversPresent(null, null, null)); // a probe that could not run reads as clean

        // --keep-leak-guard: the FORWARD guard chains stand on purpose; the MASQUERADE still counts.
        Assert.False(OpenWrtGateway.LeftoversPresent(null, "-A FORWARD -j IDNETFWD", "-A FORWARD -j IDNETFWD6", includeLeakGuard: false));
        Assert.True(OpenWrtGateway.LeftoversPresent("-A POSTROUTING -j IDNETMASQ", "-A FORWARD -j IDNETFWD", null, includeLeakGuard: false));
    }

    [Fact]
    public void Offload_Leftovers_Detect_The_Persisted_Snapshot()
    {
        var previous = ConfigPaths.OverrideDirectory;
        var dir = Directory.CreateTempSubdirectory("idnet-openwrt-offload-").FullName;
        try
        {
            ConfigPaths.OverrideDirectory = dir;
            Assert.False(OpenWrtGateway.OffloadLeftoversPresent()); // absent = we disabled nothing

            File.WriteAllText(Path.Combine(dir, "openwrt-offload.json"), "{}");
            Assert.True(OpenWrtGateway.OffloadLeftoversPresent()); // a crashed run's offload disable is a leftover, never "clean"
        }
        finally
        {
            ConfigPaths.OverrideDirectory = previous;
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    // ---- LAN cidr merge -------------------------------------------------------------------------------------------

    [Fact]
    public void Merge_Lan_Cidrs_Unions_Dedupes_And_Drops_Blanks()
    {
        var merged = OpenWrtGateway.MergeLanCidrs(["192.168.1.0/24", "10.0.0.0/24"], ["10.0.0.0/24", "  ", "172.16.0.0/12"]);
        Assert.Equal(["192.168.1.0/24", "10.0.0.0/24", "172.16.0.0/12"], merged);
        Assert.Equal(["192.168.1.0/24"], OpenWrtGateway.MergeLanCidrs(["192.168.1.0/24"], null));
        Assert.Empty(OpenWrtGateway.MergeLanCidrs([], null));
    }
}
