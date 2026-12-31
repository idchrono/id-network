using System.Net.NetworkInformation;
using IdNet.Client;
using IdNet.Client.OpenWrt;
using IdNet.Client.Platform;
using IdNet.Core.Install;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The OpenWrt LAN-gateway command lists (spec #380, Approach §2): pure data, asserted NetConfig-style — the
/// execution itself needs CAP_NET_ADMIN on a router and is covered by the manual checks. The ordering IS the behavior:
/// the MASQUERADE sources forwarded LAN traffic to the router's overlay IP; the FORWARD guard allows the tunnel path +
/// LAN-local forwarding and drops everything else (LAN→WAN) while armed, v4 AND v6; the offload toggle rides the guard.
/// All idnet state lives in named chains so a later nft-native swap is local.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class OpenWrtGatewayTests
{
    private static string[] Render(IReadOnlyList<NetCommand> cmds) => [.. cmds.Select(c => c.ToString())];

    private static GuardPolicy Policy(string? tun, params string[] lan) =>
        new(tun, ["203.0.113.7"], 443, 443, null, lan);

    // ---- MASQUERADE ----------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Masq_Ignores_V6_Cidrs()
    {
        var cmds = OpenWrtGateway.MasqCommands("idnet0", ["192.168.1.0/24", "fd00::/64"]);
        Assert.Single(Render(cmds), c => c.Contains("MASQUERADE", StringComparison.Ordinal));
        Assert.DoesNotContain(Render(cmds), c => c.Contains("fd00::", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_First_Install_Fills_The_Primary_Then_Hooks_Once()
    {
        // No guard jump in the dump → the first install keeps the fill-then-hook shape on the canonical chain.
        var cmds = OpenWrtGateway.GuardCommands(Policy("idnet0", "192.168.1.0/24"), "-P FORWARD ACCEPT");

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
        // The catch-all DROP is LAST in the fill (after every allow + the carve jump) — the kill-switch promise.
        Assert.Equal("iptables -t filter -A IDNETFWD -j DROP", list[^2]);
        // The carve jump sits immediately before the DROP (#373 per-destination DIRECT allows pass).
        Assert.True(list.IndexOf("iptables -t filter -A IDNETFWD -j IDNETCARVE") < list.FindIndex(c => c.EndsWith("-j DROP", StringComparison.Ordinal)));
        // The jump arrives only once the chain is complete, check-then-insert (idempotent over a crashed run).
        Assert.Equal("-t filter -C FORWARD -j IDNETFWD", cmds[^1].Check);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Refresh_Rotates_The_Jump_In_Place_And_Never_Deletes_It()
    {
        // A live jump on the primary at rule 1 → the candidate is the rotation slot, filled COMPLETE off-jump, then ONE
        // -R replacement swaps the jump over and the retired chain drains best effort.
        var cmds = OpenWrtGateway.GuardCommands(Policy("idnet0", "192.168.1.0/24"), "-P FORWARD ACCEPT\n-A FORWARD -j IDNETFWD");

        Assert.Equal(new[]
        {
            "iptables -t filter -N IDNETFWD2",
            "iptables -t filter -F IDNETFWD2",
            "iptables -t filter -A IDNETFWD2 -o idnet0 -j ACCEPT",
            "iptables -t filter -A IDNETFWD2 -i idnet0 -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT",
            "iptables -t filter -A IDNETFWD2 -d 192.168.1.0/24 -j ACCEPT",
            "iptables -t filter -N IDNETCARVE",
            "iptables -t filter -A IDNETFWD2 -j IDNETCARVE",
            "iptables -t filter -A IDNETFWD2 -j DROP",
            "iptables -t filter -R FORWARD 1 -j IDNETFWD2",
            "iptables -t filter -F IDNETFWD",
            "iptables -t filter -X IDNETFWD",
        }, Render(cmds));

        var list = Render(cmds).ToList();
        // THE fail-closed pin: the refresh never removes the guard jump before the replacement exists — no -D FORWARD
        // anywhere, the single -R swap comes only AFTER the candidate's catch-all DROP, and the retired chain's
        // flush/delete come only AFTER the swap (nothing jumps to it anymore).
        Assert.DoesNotContain(list, c => c.Contains("-D FORWARD", StringComparison.Ordinal));
        var swap = list.FindIndex(c => c.StartsWith("iptables -t filter -R FORWARD", StringComparison.Ordinal));
        Assert.True(list.FindIndex(c => c.EndsWith("-j DROP", StringComparison.Ordinal)) < swap);
        Assert.True(swap < list.IndexOf("iptables -t filter -F IDNETFWD"));
        Assert.True(swap < list.IndexOf("iptables -t filter -X IDNETFWD"));
        Assert.Single(list, c => c.Contains("-R FORWARD", StringComparison.Ordinal)); // ONE rule replacement, not delete-then-insert
        Assert.False(cmds[swap].Quiet); // the swap is loud: a failed re-point throws with the old chain + jump untouched
        Assert.True(cmds[^1].Quiet); // the retirement is best effort
        Assert.True(cmds[^2].Quiet);
        Assert.Null(cmds[swap].Check); // a replacement, never a check-then-insert that could skip the swap
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Refresh_Swaps_Back_From_The_Rotation_Slot_And_Counts_The_Real_Rule_Position()
    {
        // The jump lives on the slot at rule 2 (another rule precedes it) → the candidate is the primary again, and the
        // -R carries the dump's 1-based position among the -A lines, not a hardcoded 1.
        var cmds = OpenWrtGateway.GuardCommands(Policy("idnet0", "192.168.1.0/24"), "-P FORWARD ACCEPT\n-A FORWARD -m comment --comment \"other\"\n-A FORWARD -j IDNETFWD2");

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
            "iptables -t filter -R FORWARD 2 -j IDNETFWD",
            "iptables -t filter -F IDNETFWD2",
            "iptables -t filter -X IDNETFWD2",
        }, Render(cmds));
        Assert.DoesNotContain(Render(cmds), c => c.Contains("-D FORWARD", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Without_A_Tunnel_Interface_Still_Drops_Forwarded_Wan()
    {
        // Armed at the Connect desire before the TUN materializes: no interface ACCEPT yet, but the block stands.
        var cmds = OpenWrtGateway.GuardCommands(Policy(null, "192.168.1.0/24"), null);
        var rendered = Render(cmds);
        Assert.DoesNotContain(rendered, c => c.Contains("-o idnet0", StringComparison.Ordinal));
        Assert.Contains("iptables -t filter -A IDNETFWD -j DROP", rendered);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Forward_Jump_Parses_The_Live_Name_And_Rule_Position_Suffix_Exact()
    {
        // -A lines only, 1-based; the policy line never counts.
        Assert.Equal(("IDNETFWD", 1), OpenWrtGateway.ForwardJump("-P FORWARD ACCEPT\n-A FORWARD -j IDNETFWD", "IDNETFWD", "IDNETFWD2"));
        Assert.Equal(("IDNETFWD2", 2), OpenWrtGateway.ForwardJump("-P FORWARD ACCEPT\n-A FORWARD -m comment --comment \"x\"\n-A FORWARD -j IDNETFWD2", "IDNETFWD", "IDNETFWD2"));
        // Suffix-exact: the slot's jump never reads as the primary's (and a v4 name never matches a v6 dump line).
        Assert.Equal(("IDNETFWD2", 1), OpenWrtGateway.ForwardJump("-A FORWARD -j IDNETFWD2", "IDNETFWD", "IDNETFWD2"));
        Assert.Equal((null, null), OpenWrtGateway.ForwardJump("-A FORWARD -j IDNETFWD6", "IDNETFWD", "IDNETFWD2"));
        Assert.Equal((null, null), OpenWrtGateway.ForwardJump("-P FORWARD ACCEPT", "IDNETFWD", "IDNETFWD2"));
        Assert.Equal((null, null), OpenWrtGateway.ForwardJump(null, "IDNETFWD", "IDNETFWD2")); // an unreadable dump reads as no jump
    }

    // ---- FORWARD guard (v6) ---------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_V6_Keeps_Lan_Local_And_Drops_Wan()
    {
        var cmds = OpenWrtGateway.GuardCommandsV6(Policy("idnet0", "192.168.1.0/24", "fd00:1::/64"), "-P FORWARD ACCEPT");

        Assert.Equal(new[]
        {
            "ip6tables -N IDNETFWD6",
            "ip6tables -F IDNETFWD6",
            "ip6tables -A IDNETFWD6 -o idnet0 -j ACCEPT",                                          // spec #639: the mesh is dual-stack — forwarded v6 INTO the tunnel is the intended path
            "ip6tables -A IDNETFWD6 -i idnet0 -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT", // …and the replies back from it ride the created states
            "ip6tables -A IDNETFWD6 -d fe80::/10 -j ACCEPT",
            "ip6tables -A IDNETFWD6 -d ff00::/8 -j ACCEPT",
            "ip6tables -A IDNETFWD6 -d fd00:1::/64 -j ACCEPT",
            "ip6tables -N IDNETCARVE6",
            "ip6tables -A IDNETFWD6 -j IDNETCARVE6",
            "ip6tables -A IDNETFWD6 -j DROP",
            "ip6tables -I FORWARD -j IDNETFWD6",
        }, Render(cmds));

        // The tunnel pair is the mesh's v6 path now; the v4 LAN cidr still never leaks into the v6 chain.
        Assert.DoesNotContain(Render(cmds), c => c.Contains("192.168.1.0", StringComparison.Ordinal));
        Assert.Equal("-C FORWARD -j IDNETFWD6", cmds[^1].Check);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_V6_Refresh_Rotates_The_Jump_In_Place_And_Never_Deletes_It()
    {
        var cmds = OpenWrtGateway.GuardCommandsV6(Policy("idnet0", "192.168.1.0/24", "fd00:1::/64"), "-P FORWARD ACCEPT\n-A FORWARD -j IDNETFWD6");

        Assert.Equal(new[]
        {
            "ip6tables -N IDNETFWD62",
            "ip6tables -F IDNETFWD62",
            "ip6tables -A IDNETFWD62 -o idnet0 -j ACCEPT",
            "ip6tables -A IDNETFWD62 -i idnet0 -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT",
            "ip6tables -A IDNETFWD62 -d fe80::/10 -j ACCEPT",
            "ip6tables -A IDNETFWD62 -d ff00::/8 -j ACCEPT",
            "ip6tables -A IDNETFWD62 -d fd00:1::/64 -j ACCEPT",
            "ip6tables -N IDNETCARVE6",
            "ip6tables -A IDNETFWD62 -j IDNETCARVE6",
            "ip6tables -A IDNETFWD62 -j DROP",
            "ip6tables -R FORWARD 1 -j IDNETFWD62",
            "ip6tables -F IDNETFWD6",
            "ip6tables -X IDNETFWD6",
        }, Render(cmds));

        var list = Render(cmds).ToList();
        // The same fail-closed pin as v4: no -D FORWARD, the candidate's DROP precedes the single -R swap, the retirement follows it.
        Assert.DoesNotContain(list, c => c.Contains("-D FORWARD", StringComparison.Ordinal));
        var swap = list.FindIndex(c => c.StartsWith("ip6tables -R FORWARD", StringComparison.Ordinal));
        Assert.True(list.FindIndex(c => c.EndsWith("-j DROP", StringComparison.Ordinal)) < swap);
        Assert.True(swap < list.IndexOf("ip6tables -F IDNETFWD6"));
        Assert.True(swap < list.IndexOf("ip6tables -X IDNETFWD6"));
        Assert.Single(list, c => c.Contains("-R FORWARD", StringComparison.Ordinal));
        Assert.False(cmds[swap].Quiet);
        Assert.True(cmds[^1].Quiet);
        Assert.True(cmds[^2].Quiet);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Remove_Unhooks_Both_Rotation_Names_Of_Both_Families_All_Best_Effort()
    {
        var cmds = OpenWrtGateway.GuardRemoveCommands();
        Assert.Equal(new[]
        {
            "iptables -t filter -D FORWARD -j IDNETFWD",
            "iptables -t filter -D FORWARD -j IDNETFWD2",
            "iptables -t filter -F IDNETFWD",
            "iptables -t filter -X IDNETFWD",
            "iptables -t filter -F IDNETFWD2",
            "iptables -t filter -X IDNETFWD2",
            "ip6tables -D FORWARD -j IDNETFWD6",
            "ip6tables -D FORWARD -j IDNETFWD62",
            "ip6tables -F IDNETFWD6",
            "ip6tables -X IDNETFWD6",
            "ip6tables -F IDNETFWD62",
            "ip6tables -X IDNETFWD62",
        }, Render(cmds));
        Assert.All(cmds, c => Assert.True(c.Quiet)); // absent chains (either rotation name) read as success
    }

    // ---- InstallGuard's partial-install wrap (#542) -------------------------------------------------------------

    /// <summary>The seam runner of <see cref="OpenWrtGateway.InstallGuard(GuardPolicy, Func{string, string, string?}, Func{bool}, Action{IReadOnlyList{NetCommand}})"/>:
    /// records every command in order and throws the NetConfig.RunAll failure shape (the command named, its stderr
    /// carried) at the first command whose arguments contain <see cref="FailOnContains"/> — so a failure injected at
    /// the Nth command is provable off-host, root-free (house style, cf. LeakGuardLinuxTests' FakeExec).</summary>
    private sealed class FakeGuardRun
    {
        public List<NetCommand> Calls { get; } = [];
        public string? FailOnContains { get; init; }

        public void Run(IReadOnlyList<NetCommand> cmds)
        {
            foreach (var c in cmds)
            {
                Calls.Add(c);
                if (FailOnContains is not null && c.Arguments.Contains(FailOnContains, StringComparison.Ordinal))
                {
                    throw new Exception($"`{c}` failed: scripted failure");
                }
            }
        }
    }

    private static string? NoJumpDump(string tool, string table) => "-P FORWARD ACCEPT"; // first install on both families

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #542 (AC1/AC3): a v6-half failure AFTER the v4 FORWARD jump was published is a PARTIAL install — the
    // PartialGuardInstallException names the failing ip6tables command and carries the raw failure, and the v4 half
    // really was issued first (the block stands, so the caller keeps the arm and the doctor reports the gap). On the
    // pre-fix code the same failure threw a plain exception that read as "nothing was installed".
    public void InstallGuard_V6_Half_Failure_After_The_V4_Publish_Throws_A_Partial_Install()
    {
        var run = new FakeGuardRun { FailOnContains = "-A IDNETFWD6 -j DROP" };

        var ex = Assert.Throws<PartialGuardInstallException>(() =>
            OpenWrtGateway.InstallGuard(Policy("idnet0", "192.168.1.0/24"), NoJumpDump, () => true, run.Run));

        Assert.Contains("the IPv6 half failed", ex.Message, StringComparison.Ordinal);
        Assert.Contains("-A IDNETFWD6 -j DROP", ex.Message, StringComparison.Ordinal); // the failing command named
        Assert.NotNull(ex.InnerException);                                             // the raw failure rides along
        Assert.Contains("scripted failure", ex.InnerException!.Message, StringComparison.Ordinal);

        // …and the v4 half really was published before the failure: the first install's FORWARD jump was issued
        var jump = run.Calls.FindIndex(c => c.Tool == "iptables" && c.Arguments == "-t filter -I FORWARD -j IDNETFWD");
        var failed = run.Calls.FindIndex(c => c.Tool == "ip6tables" && c.Arguments.Contains("-A IDNETFWD6 -j DROP", StringComparison.Ordinal));
        Assert.True(jump >= 0, "the IPv4 FORWARD jump must have been issued before the v6 failure");
        Assert.True(failed > jump, "the v6 failure lands after the v4 publish");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #542 (AC2): an IPv4 command failing is still the PLAIN exception — nothing stands, the caller drops the
    // arm exactly as today; the partial type is reserved for the v6-half-after-v4-publish shape.
    public void InstallGuard_V4_Half_Failure_Stays_A_Plain_Exception()
    {
        var run = new FakeGuardRun { FailOnContains = "-t filter -F IDNETFWD" };

        var ex = Record.Exception(() =>
            OpenWrtGateway.InstallGuard(Policy("idnet0", "192.168.1.0/24"), NoJumpDump, () => true, run.Run));

        Assert.IsType<Exception>(ex); // the fake's plain failure shape — NOT the partial type
        Assert.DoesNotContain(run.Calls, c => c.Tool == "ip6tables"); // the v6 half never ran
    }

    // ---- flow offload ---------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    // ---- fw4 zone (#406) -------------------------------------------------------------------------------------------

    /// <summary>The <c>uci show firewall</c> of a fresh OpenWrt 24.10 image: zones <c>lan</c>/<c>wan</c>, forwarding
    /// <c>lan → wan</c>, the stock rules — nothing registers <c>idnet*</c>.</summary>
    private const string StockFw4UciShow = """
        firewall.@defaults[0]=defaults
        firewall.@defaults[0].syn_flood='1'
        firewall.@defaults[0].input='REJECT'
        firewall.@defaults[0].output='ACCEPT'
        firewall.@defaults[0].forward='REJECT'
        firewall.@zone[0]=zone
        firewall.@zone[0].name='lan'
        firewall.@zone[0].network='lan'
        firewall.@zone[0].input='ACCEPT'
        firewall.@zone[0].output='ACCEPT'
        firewall.@zone[0].forward='ACCEPT'
        firewall.@zone[1]=zone
        firewall.@zone[1].name='wan'
        firewall.@zone[1].network='wan' 'wan6'
        firewall.@zone[1].input='REJECT'
        firewall.@zone[1].output='ACCEPT'
        firewall.@zone[1].forward='REJECT'
        firewall.@zone[1].masq='1'
        firewall.@zone[1].mtu_fix='1'
        firewall.@forwarding[0]=forwarding
        firewall.@forwarding[0].src='lan'
        firewall.@forwarding[0].dest='wan'
        firewall.@rule[0]=rule
        firewall.@rule[0].name='Allow-DHCP-Renew'
        firewall.@rule[0].src='wan'
        firewall.@rule[0].proto='udp'
        firewall.@rule[0].dest_port='68'
        firewall.@rule[0].target='ACCEPT'
        firewall.@rule[0].family='ipv4'
        firewall.@rule[1]=rule
        firewall.@rule[1].name='Allow-Ping'
        firewall.@rule[1].src='wan'
        firewall.@rule[1].proto='icmp'
        firewall.@rule[1].icmp_type='echo-request'
        firewall.@rule[1].family='ipv4'
        firewall.@rule[1].target='ACCEPT'
        """;

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Firewall_Zone_Plan_On_Stock_Fw4_Creates_The_Idnet_Zone_And_The_Lan_Forwarding()
    {
        var plan = OpenWrtGateway.FirewallZonePlan(StockFw4UciShow);

        Assert.Equal(new[]
        {
            "uci set firewall.idnet=zone",
            "uci set firewall.idnet.name=idnet",
            "uci delete firewall.idnet.device",
            "uci add_list firewall.idnet.device=idnet+",
            "uci set firewall.idnet.input=REJECT",
            "uci set firewall.idnet.output=ACCEPT",
            "uci set firewall.idnet.forward=REJECT",
            "uci set firewall.idnet_lan=forwarding",
            "uci set firewall.idnet_lan.src=lan",
            "uci set firewall.idnet_lan.dest=idnet",
            "uci commit firewall",
            "/etc/init.d/firewall reload",
        }, Render(plan));
        Assert.True(plan[2].Quiet); // a fresh section has no device list to clear
        Assert.Single(plan, c => c.Quiet);
        // No masquerade (IDNETMASQ stays), no mtu_fix, no idnet → lan forwarding (#180).
        Assert.DoesNotContain(Render(plan), c => c.Contains("masq", StringComparison.Ordinal) || c.Contains("mtu_fix", StringComparison.Ordinal) || c.Contains("src=idnet", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Firewall_Zone_Plan_Is_Empty_When_The_Zone_And_A_Lan_Forwarding_Stand()
    {
        // The operator renamed the forwarding, tightened the zone and added a guest forwarding — all kept.
        var show = StockFw4UciShow + """

            firewall.idnet=zone
            firewall.idnet.name='idnet'
            firewall.idnet.device='idnet+'
            firewall.idnet.input='DROP'
            firewall.idnet.output='ACCEPT'
            firewall.idnet.forward='REJECT'
            firewall.@forwarding[1]=forwarding
            firewall.@forwarding[1].src='lan'
            firewall.@forwarding[1].dest='idnet'
            firewall.@forwarding[2]=forwarding
            firewall.@forwarding[2].src='guest'
            firewall.@forwarding[2].dest='idnet'
            """;

        Assert.Empty(OpenWrtGateway.FirewallZonePlan(show)); // no commit, no reload on reconnect

        // The zone alone (no LAN forwarding yet) plans only the forwarding — the zone is never rewritten.
        var zoneOnly = StockFw4UciShow + "\nfirewall.idnet=zone\nfirewall.idnet.name='idnet'\nfirewall.idnet.device='idnet+'\n";
        Assert.Equal(new[]
        {
            "uci set firewall.idnet_lan=forwarding",
            "uci set firewall.idnet_lan.src=lan",
            "uci set firewall.idnet_lan.dest=idnet",
            "uci commit firewall",
            "/etc/init.d/firewall reload",
        }, Render(OpenWrtGateway.FirewallZonePlan(zoneOnly)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Firewall_Zone_Plan_Without_A_Lan_Zone_Throws_With_The_Uci_Recipe()
    {
        var show = StockFw4UciShow.Replace("firewall.@zone[0].network='lan'", "firewall.@zone[0].network='home'", StringComparison.Ordinal);

        var ex = Assert.Throws<InvalidOperationException>(() => OpenWrtGateway.FirewallZonePlan(show));

        Assert.Contains("uci set firewall.idnet_lan=forwarding", ex.Message, StringComparison.Ordinal);
        Assert.Contains("uci set firewall.idnet_lan.src=<your LAN zone>", ex.Message, StringComparison.Ordinal);
        Assert.Contains("uci set firewall.idnet_lan.dest=idnet", ex.Message, StringComparison.Ordinal);

        // A forwarding into idnet the operator added by hand (any source zone) satisfies it: only the zone is planned.
        var withForwarding = show + "\nfirewall.@forwarding[1]=forwarding\nfirewall.@forwarding[1].src='home'\nfirewall.@forwarding[1].dest='idnet'\n";
        var plan = Render(OpenWrtGateway.FirewallZonePlan(withForwarding));
        Assert.Equal("uci set firewall.idnet=zone", plan[0]);
        Assert.DoesNotContain(plan, c => c.Contains("idnet_lan", StringComparison.Ordinal));
        Assert.Equal(new[] { "uci commit firewall", "/etc/init.d/firewall reload" }, plan[^2..]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Firewall_Zone_Remove_Deletes_Both_Sections_Commits_And_Reloads_Fw4()
    {
        var cmds = OpenWrtGateway.FirewallZoneRemoveCommands();

        Assert.Equal(new[]
        {
            "uci delete firewall.idnet_lan",
            "uci delete firewall.idnet",
            "uci commit firewall",
            "/etc/init.d/firewall reload",
        }, Render(cmds));
        Assert.True(cmds[0].Quiet && cmds[1].Quiet); // absent sections read as success
    }

    // ---- leftovers probe ------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Leftovers_Detects_Each_Gateway_Chain_And_Respects_Keep_Leak_Guard()
    {
        Assert.True(OpenWrtGateway.LeftoversPresent("-A POSTROUTING -j IDNETMASQ", null, null));
        Assert.True(OpenWrtGateway.LeftoversPresent(null, "-A FORWARD -j IDNETFWD", null));
        Assert.True(OpenWrtGateway.LeftoversPresent(null, null, "-A FORWARD -j IDNETFWD6"));
        // The rotation slots are substring twins of the canonical names — a crashed refresh's candidate counts too.
        Assert.True(OpenWrtGateway.LeftoversPresent(null, "-A FORWARD -j IDNETFWD2", null));
        Assert.True(OpenWrtGateway.LeftoversPresent(null, null, "-A FORWARD -j IDNETFWD62"));
        Assert.False(OpenWrtGateway.LeftoversPresent("-P PREROUTING ACCEPT", "-P FORWARD ACCEPT", "-P FORWARD ACCEPT"));
        Assert.False(OpenWrtGateway.LeftoversPresent(null, null, null)); // a probe that could not run reads as clean

        // --keep-leak-guard: the FORWARD guard chains stand on purpose; the MASQUERADE still counts.
        Assert.False(OpenWrtGateway.LeftoversPresent(null, "-A FORWARD -j IDNETFWD", "-A FORWARD -j IDNETFWD6", includeLeakGuard: false));
        Assert.False(OpenWrtGateway.LeftoversPresent(null, "-A FORWARD -j IDNETFWD2", "-A FORWARD -j IDNETFWD62", includeLeakGuard: false));
        Assert.True(OpenWrtGateway.LeftoversPresent("-A POSTROUTING -j IDNETMASQ", "-A FORWARD -j IDNETFWD", null, includeLeakGuard: false));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    // ---- #452: atomic snapshot writes and safe recovery of a broken one ---------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Truncated_Offload_Snapshot_Parses_As_Missing()
    {
        // A partial write (ENOSPC mid-write, a power cut) must never read as a snapshot — it reads as missing,
        // and the recovery rules (re-capture on arm, named re-enable on release) decide instead.
        Assert.Null(OpenWrtGateway.ParseOffloadSnapshot(""));
        Assert.Null(OpenWrtGateway.ParseOffloadSnapshot("   "));
        Assert.Null(OpenWrtGateway.ParseOffloadSnapshot("not json at all"));

        var complete = System.Text.Json.JsonSerializer.Serialize(new OpenWrtGateway.OffloadSnapshot("1", null));
        Assert.Null(OpenWrtGateway.ParseOffloadSnapshot(complete[..(complete.Length - 3)])); // truncated mid-document

        var parsed = OpenWrtGateway.ParseOffloadSnapshot(complete);
        Assert.Equal("1", parsed!.FlowOffloading);
        Assert.Null(parsed.FlowOffloadingHw);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Offload_Snapshot_Is_Saved_Through_The_Atomic_Writer()
    {
        // The save goes through ServiceFiles.WriteSecretFile (#452): the file is born complete — it parses, it is
        // owner-only 0600 on Unix, and the writer's temp never survives the rename.
        var previous = ConfigPaths.OverrideDirectory;
        var dir = Directory.CreateTempSubdirectory("idnet-openwrt-offload-save-").FullName;
        try
        {
            ConfigPaths.OverrideDirectory = dir;
            OpenWrtGateway.SaveOffloadSnapshot(new OpenWrtGateway.OffloadSnapshot("1", null));

            var path = Path.Combine(dir, "openwrt-offload.json");
            Assert.True(File.Exists(path));
            Assert.Equal(new OpenWrtGateway.OffloadSnapshot("1", null), OpenWrtGateway.ParseOffloadSnapshot(File.ReadAllText(path)));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // exactly 0600, not the umask's 0644
            }

            Assert.Single(Directory.GetFiles(dir)); // the target only — no *.tmp temp of this (or any) write remains
        }
        finally
        {
            ConfigPaths.OverrideDirectory = previous;
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    // ---- LAN cidr merge -------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Merge_Lan_Cidrs_Unions_Dedupes_And_Drops_Blanks()
    {
        var merged = OpenWrtGateway.MergeLanCidrs(["192.168.1.0/24", "10.0.0.0/24"], ["10.0.0.0/24", "  ", "172.16.0.0/12"]);
        Assert.Equal(["192.168.1.0/24", "10.0.0.0/24", "172.16.0.0/12"], merged);
        Assert.Equal(["192.168.1.0/24"], OpenWrtGateway.MergeLanCidrs(["192.168.1.0/24"], null));
        Assert.Empty(OpenWrtGateway.MergeLanCidrs([], null));
    }

    // ---- LAN truth (#419): the router's LAN-side subnets — the bypass AND the MASQUERADE ---------------------------

    private static OpenWrtGateway.LanInterface Iface(string name, NetworkInterfaceType type, OperationalStatus status, params string[] cidrs) =>
        new(name, type, status, cidrs);

    private static string[] Ordered(IReadOnlySet<string> devices) => [.. devices.OrderBy(d => d, StringComparer.Ordinal)];

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Wan_Devices_Come_From_The_Main_Table_Default_Routes()
    {
        var v4 = "default via 203.0.113.1 dev wan proto static src 203.0.113.10\n";
        var v6 = "default from 2001:db8:1::/48 via fe80::1 dev wan proto static metric 512 pref medium\n";

        // The multipath answer: every nexthop line's dev counts too — a multi-WAN router's secondary WAN is excluded as well.
        var multipath = "default proto static metric 20\n\tnexthop via 10.0.0.1 dev wan weight 1\n\tnexthop via 10.1.0.1 dev wwan weight 1\n";

        Assert.Equal(["wan"], Ordered(OpenWrtGateway.WanDevices(v4, v6)));
        Assert.Equal(["wan", "wwan"], Ordered(OpenWrtGateway.WanDevices(multipath, v6)));
        Assert.Empty(OpenWrtGateway.WanDevices(null, null)); // a null capture (the command could not run) contributes nothing
        Assert.Empty(OpenWrtGateway.WanDevices("", null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Lan_Truth_Skips_Wan_Tunnel_Loopback_And_Down_Interfaces()
    {
        // A stock 24.10 router whose LAN is 192.168.2.0/24 (not the seed's), with a guest bridge, the WAN, the mesh
        // TUN (.NET reports a Linux TUN as Unknown — only the name check catches it), loopback and a down spare port.
        var interfaces = new[]
        {
            Iface("br-lan", NetworkInterfaceType.Ethernet, OperationalStatus.Up, "192.168.2.0/24"),
            Iface("br-guest", NetworkInterfaceType.Ethernet, OperationalStatus.Up, "192.168.3.0/24"),
            Iface("wan", NetworkInterfaceType.Ethernet, OperationalStatus.Up, "203.0.113.0/24"),
            Iface("idnet0", NetworkInterfaceType.Unknown, OperationalStatus.Up, "100.64.0.0/16"),
            Iface("lo", NetworkInterfaceType.Loopback, OperationalStatus.Up, "127.0.0.0/8"),
            Iface("eth9", NetworkInterfaceType.Ethernet, OperationalStatus.Down, "10.9.0.0/24"),
        };
        var wan = OpenWrtGateway.WanDevices("default via 203.0.113.1 dev wan proto static src 203.0.113.10\n", null);

        var truth = OpenWrtGateway.LanTruth(interfaces, wan, ["192.168.1.0/24"]);

        Assert.Equal(["192.168.2.0/24", "192.168.3.0/24", "192.168.1.0/24"], truth); // the router's LANs first, the configured rows merged in
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Bypass_Cidrs_Keep_Only_Ipv4_In_Order()
    {
        // The truth may hold v6 prefixes (a ULA on br-lan); table 200 and the prio-96 slot are IPv4-only.
        Assert.Equal(
            ["192.168.2.0/24", "192.168.3.0/24", "192.168.1.0/24"],
            OpenWrtGateway.BypassCidrs(["192.168.2.0/24", "fd12::/64", "192.168.3.0/24", "192.168.1.0/24"]));
        Assert.Empty(OpenWrtGateway.BypassCidrs(["fd12::/64", "fe80::/10"]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Bypass_Adds_The_Router_Lan_And_Skips_Wan_And_Tunnel()
    {
        // The #419 regression pin: a stock 24.10 router with the LAN changed to 192.168.2.1/24 and the seed
        // routing.json left alone (the single 192.168.1.0/24 local row). The bypass must carry the router's REAL
        // LAN — the configured rows alone are the bug (every packet addressed to a 192.168.2.x client rode table
        // 200 the moment the router connected) — and never the WAN subnet or idnet0's 100.64.0.0/16 (they would
        // send WAN-side traffic around the tunnel). On f4a65376 the bypass is the configured rows only.
        var interfaces = new[]
        {
            Iface("br-lan", NetworkInterfaceType.Ethernet, OperationalStatus.Up, "192.168.2.0/24"),
            Iface("wan", NetworkInterfaceType.Ethernet, OperationalStatus.Up, "203.0.113.0/24"),
            Iface("idnet0", NetworkInterfaceType.Unknown, OperationalStatus.Up, "100.64.0.0/16"),
        };
        var wan = OpenWrtGateway.WanDevices("default via 203.0.113.1 dev wan proto static src 203.0.113.10\n", null);

        var bypass = OpenWrtGateway.BypassCidrs(OpenWrtGateway.LanTruth(interfaces, wan, ["192.168.1.0/24"]));

        Assert.Equal(["192.168.2.0/24", "192.168.1.0/24"], bypass);
    }

    // ---- the failed-WAN-capture fallback through the injected-runner seam (the host-bound `ip` run is the only
    // thing it stands in for; the happy-path exclusion stays pinned by the pure tests above) -------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capture_Lan_Truth_With_Both_Route_Listings_Failing_Carries_No_Wan_Exclusion()
    {
        // Both `ip … route show default` captures fail: the truth keeps today's behaviour — the WAN set stays EMPTY
        // (nothing is excluded) and the configured rows still merge.
        var routing = new TunnelRouting("idnet0", null, null, ["192.168.1.0/24", "192.168.77.0/24"]);
        var failed = OpenWrtGateway.CaptureLanTruth(routing, _ => new ProcessResult(1, "", "boom"));

        Assert.False(failed.WanCaptureOk);
        Assert.Contains("192.168.77.0/24", failed.Cidrs); // the configured rows still merge

        // "No WAN exclusion" == a successful capture whose listings name no device: the same truth, minus the flag.
        var emptyWan = OpenWrtGateway.CaptureLanTruth(routing, _ => new ProcessResult(0, "", ""));
        Assert.True(emptyWan.WanCaptureOk);
        Assert.Equal(emptyWan.Cidrs, failed.Cidrs);

        // One Warn per failed capture, naming the command and the captured stderr.
        Assert.Contains(AppLog.Entries(), e => e.Level == IdNet.Core.Logging.LogLevel.Warn
            && e.Message.StartsWith("openwrt gateway: `ip -4 route show default` failed (boom)", StringComparison.Ordinal)
            && e.Message.Contains("the LAN truth carries no WAN exclusion this session", StringComparison.Ordinal));
        Assert.Contains(AppLog.Entries(), e => e.Level == IdNet.Core.Logging.LogLevel.Warn
            && e.Message.StartsWith("openwrt gateway: `ip -6 route show default` failed (boom)", StringComparison.Ordinal)
            && e.Message.Contains("the LAN truth carries no WAN exclusion this session", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capture_Lan_Truth_With_One_Route_Listing_Failing_Is_All_Or_Nothing()
    {
        // A half-captured WAN set never stands: the successful v4 listing's `dev wan` token excludes NOTHING —
        // the failed v6 capture drops the whole exclusion, exactly as when both fail.
        var routing = new TunnelRouting("idnet0", null, null, ["192.168.1.0/24"]);
        var halfFailed = OpenWrtGateway.CaptureLanTruth(routing, args =>
            args[0] == "-4"
                ? new ProcessResult(0, "default via 203.0.113.1 dev wan proto static src 203.0.113.10\n", "")
                : new ProcessResult(1, "", "v6 down"));
        var bothFailed = OpenWrtGateway.CaptureLanTruth(routing, _ => new ProcessResult(1, "", "gone"));

        Assert.False(halfFailed.WanCaptureOk);
        Assert.Equal(bothFailed.Cidrs, halfFailed.Cidrs); // the v4 listing's device never leaks in
        Assert.Contains(AppLog.Entries(), e => e.Level == IdNet.Core.Logging.LogLevel.Warn
            && e.Message.StartsWith("openwrt gateway: `ip -6 route show default` failed (v6 down)", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capture_Lan_Truth_With_Both_Route_Listings_Succeeding_Excludes_The_Named_Wan_Devices()
    {
        // Both listings succeed and name EVERY host interface as a WAN device: the exclusion stands, so the
        // interface table contributes nothing and only the configured rows remain — the seam's success path
        // wires both listings through WanDevices into LanTruth.
        var routing = new TunnelRouting("idnet0", null, null, ["192.168.1.0/24", "192.168.77.0/24"]);
        var listing = string.Join('\n', NetworkInterface.GetAllNetworkInterfaces()
            .Select(ni => $"default via 203.0.113.1 dev {ni.Name} proto static")) + "\n";
        var capture = OpenWrtGateway.CaptureLanTruth(routing, _ => new ProcessResult(0, listing, ""));

        Assert.True(capture.WanCaptureOk);
        Assert.Equal(["192.168.1.0/24", "192.168.77.0/24"], capture.Cidrs);
    }
}
