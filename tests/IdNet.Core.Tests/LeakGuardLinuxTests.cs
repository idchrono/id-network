using IdNet.Core.Mesh;
using IdNet.Core.Net;

namespace IdNet.Tests;

/// <summary>Plan leak-guard-desktop task 02: the Linux guard's command builders pinned exactly — the chain body is the
/// allow-list, nothing more (the DROP standing last is the feature; a reordered or extra ACCEPT is a leak), the mark
/// rule carries <see cref="MeshNode.SocketMark"/>, teardown removes the jump before the chain. #246 adds the atomic
/// rotation: the command shapes through the process seam prove that the OUTPUT jump NEVER points at a half-populated
/// chain, in either direction, and that a failure mid-refresh leaves the old chain and the jump exactly as before.
/// Spec #373 adds the carve-out chain: the fill jumps to IDNETCARVE(-6) immediately before the DROP (both rotation
/// slots), the rotation best-effort <c>-N</c>s it before the fill (its contents are the router's, never flushed), and
/// the teardown flushes + deletes it after the guard chains.
/// Pure text: no iptables is ever executed here, so these run on any host, root-free.</summary>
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
            "-t filter -A IDNETGUARD -p udp --sport 68 --dport 67 -j ACCEPT",
            "-t filter -A IDNETGUARD -m mark --mark 0x4944/0xffffffff -j ACCEPT", // idnet's own sockets
            "-t filter -A IDNETGUARD -m mark --mark 0x4946/0xffffffff -j ACCEPT", // the "this device" app groups (issue #418): IDNETAPP marks their packets 0x4946, the rule at 98 sends them out physically
            "-t filter -A IDNETGUARD -d 203.0.113.9 -p tcp --dport 7777 -j ACCEPT",
            "-t filter -A IDNETGUARD -d 203.0.113.9 -p udp --dport 7778 -j ACCEPT",
            "-t filter -A IDNETGUARD -d 185.12.64.1 -p tcp --dport 443 -j ACCEPT",
            "-t filter -A IDNETGUARD -j IDNETCARVE",             // #373: the router's per-destination DIRECT allows ride the carve-out chain…
            "-t filter -A IDNETGUARD -j DROP",                      // …and this last, always
        ], commands);
        // v6 addresses never leak into the v4 chain:
        Assert.DoesNotContain(commands, c => c.Contains("2001:db8::9") || c.Contains("fd00:beef::/64"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #450: the guard is an OUTPUT chain, so the DHCP allow can only match what the CLIENT sends — the
    // RENEWING-state unicast DHCPREQUEST from port 68 to the server's 67 (RFC 2131 §4.4.5). Its destination lies in no
    // LAN CIDR when the DHCP server is relayed (campus/enterprise, some ISPs), so without the line every T1 renewal
    // reaches the catch-all DROP and the lease survives only through the T2 broadcast rebind. The old 67→68 line
    // matched the server's REPLY — egress traffic the chain never sees. Pinned in both rotation slots, where the old
    // line stood (after the multicast allow, before the mark exemptions).
    public void Fills_Allow_The_Clients_Dhcp_Renewal_Not_The_Servers_Reply()
    {
        foreach (var chain in new[] { LeakGuard.Chain, LeakGuard.ChainAlt })
        {
            var list = LeakGuard.InstallCommands(Policy(), chain).ToList();
            var dhcp = list.IndexOf($"-t filter -A {chain} -p udp --sport 68 --dport 67 -j ACCEPT");
            Assert.True(dhcp >= 0, $"the {chain} fill must allow the client's unicast DHCP renewal (udp 68→67)");
            var multicast = list.IndexOf($"-t filter -A {chain} -d 224.0.0.0/4 -j ACCEPT");
            var mark = list.IndexOf($"-t filter -A {chain} -m mark --mark 0x{MeshNode.SocketMark:x}/0xffffffff -j ACCEPT");
            Assert.True(multicast >= 0 && dhcp > multicast, "the renewal allow stands after the multicast allow, where the old line stood");
            Assert.True(mark >= 0 && mark > dhcp, "…and before the mark exemptions");
            Assert.DoesNotContain(list, c => c.Contains("--sport 67 --dport 68", StringComparison.Ordinal)); // the server's direction never returns
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // plan dns-forwarding #135: a plain forwarder gets udp AND tcp allows, beside the DoH line and before the DROP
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

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #147: with dns-forwarding the nat REDIRECT rewrites the query to 127.0.0.1:<localPort> BEFORE filter/OUTPUT, while the output interface is still the physical NIC — the loopback-dst exception must pass the rewritten query (and only it: ! -o lo keeps loopback-nameserver packets on the unchanged `-o lo` path)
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void BeforeAnySession_NoTunnelRule_InstallStillEndsInDrop()
    {
        var commands = LeakGuard.InstallCommands(Policy(tun: null));
        Assert.DoesNotContain(commands, c => c.Contains("-o idnet")); // no interface rule yet — only the loopback one stays
        Assert.EndsWith("-t filter -A IDNETGUARD -j DROP", commands[^1]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_JumpOutBeforeChainDelete()
    {
        // #246: the drain covers BOTH rotation names, every jump out first, then flush + delete — never a stranded jump.
        // #373: the carve-out chains follow LAST — the guard chains' jumps keep them undeletable (busy) until the
        // guard chains themselves are gone.
        Assert.Equal(
        [
            "-t filter -D OUTPUT -j IDNETGUARD",
            "-t filter -D OUTPUT -j IDNETGUARD2",
            "-t filter -F IDNETGUARD",
            "-t filter -X IDNETGUARD",
            "-t filter -F IDNETGUARD2",
            "-t filter -X IDNETGUARD2",
            "-t filter -F IDNETCARVE",
            "-t filter -X IDNETCARVE",
        ], LeakGuard.TeardownCommands());
        Assert.Equal(
        [
            "-t filter -D OUTPUT -j IDNETGUARD6",
            "-t filter -D OUTPUT -j IDNETGUARD62",
            "-t filter -F IDNETGUARD6",
            "-t filter -X IDNETGUARD6",
            "-t filter -F IDNETGUARD62",
            "-t filter -X IDNETGUARD62",
            "-t filter -F IDNETCARVE6",
            "-t filter -X IDNETCARVE6",
        ], LeakGuard.TeardownCommandsV6());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // spec #373 AC "Guard shape (Linux)": the carve jump stands IMMEDIATELY before the catch-all DROP, in the
    // primary AND the rotation-slot fill, in both families — a fill that forgets the jump fails closed for the
    // carve-outs (drops, not leaks), so the exact position is pinned.
    public void CarveJump_Stands_Immediately_Before_The_CatchAll_In_Both_Fills()
    {
        foreach (var chain in new[] { LeakGuard.Chain, LeakGuard.ChainAlt })
        {
            var commands = LeakGuard.InstallCommands(Policy(), chain);
            var i = commands.ToList().IndexOf($"-t filter -A {chain} -j {LeakGuard.CarveChain}");
            Assert.True(i >= 0, $"the {chain} fill must jump to the carve-out chain");
            Assert.Equal($"-t filter -A {chain} -j DROP", commands[i + 1]);
        }

        foreach (var chain in new[] { LeakGuard.ChainV6, LeakGuard.ChainV6Alt })
        {
            var commands = LeakGuard.InstallCommandsV6(Policy(), chain);
            var i = commands.ToList().IndexOf($"-t filter -A {chain} -j {LeakGuard.CarveChainV6}");
            Assert.True(i >= 0, $"the {chain} fill must jump to the v6 carve-out chain");
            Assert.Equal($"-t filter -A {chain} -j DROP", commands[i + 1]);
            Assert.DoesNotContain(commands, c => c == $"-t filter -A {chain} -j {LeakGuard.CarveChain}"); // the v4 chain never leaks into the v6 fill
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #418: the "this device" app groups' packets carry Rt.AppLocalMark (0x4946) — IDNETAPP copies the
    // connmark onto every packet and the rule at 98 routes them out of the physical interface — so the guard must ACCEPT
    // the exact mark beside idnet's own socket mark, or they reach the catch-all DROP while the guard stands. Pinned in
    // all four fills (both rotation slots, both families): immediately after the 0x4944 line, before the carve jump.
    public void Fills_Exempt_The_This_Device_App_Mark_In_Both_Families()
    {
        foreach (var chain in new[] { LeakGuard.Chain, LeakGuard.ChainAlt })
        {
            var list = LeakGuard.InstallCommands(Policy(), chain).ToList();
            var socket = list.IndexOf($"-t filter -A {chain} -m mark --mark 0x{MeshNode.SocketMark:x}/0xffffffff -j ACCEPT");
            var local = list.IndexOf($"-t filter -A {chain} -m mark --mark 0x{Rt.AppLocalMark:x}/0xffffffff -j ACCEPT");
            Assert.True(socket >= 0, $"the {chain} fill must exempt idnet's own socket mark");
            Assert.Equal(socket + 1, local); // immediately after — the exemption never slips below the carve jump or the DROP
            Assert.True(local < list.IndexOf($"-t filter -A {chain} -j {LeakGuard.CarveChain}"));
        }

        foreach (var chain in new[] { LeakGuard.ChainV6, LeakGuard.ChainV6Alt })
        {
            var list = LeakGuard.InstallCommandsV6(Policy(), chain).ToList();
            var socket = list.IndexOf($"-t filter -A {chain} -m mark --mark 0x{MeshNode.SocketMark:x}/0xffffffff -j ACCEPT");
            var local = list.IndexOf($"-t filter -A {chain} -m mark --mark 0x{Rt.AppLocalMark:x}/0xffffffff -j ACCEPT");
            Assert.True(socket >= 0, $"the {chain} fill must exempt idnet's own socket mark");
            Assert.Equal(socket + 1, local);
            Assert.True(local < list.IndexOf($"-t filter -A {chain} -j {LeakGuard.CarveChainV6}"));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LeftoversProbe_CountsGuardChainsAsMarkers()
    {
        // The `cleanup-routing` verification must report a stranded guard as debris (both families) — and across the
        // #246 rotation both slot names of each family count (the rotation names carry their family name, which is
        // exactly why the substring markers hold for them too).
        Assert.True(NetConfig.RoutingLeftoversPresent(null, ["-N IDNETGUARD\n-A IDNETGUARD -j DROP\n", null, null]));
        Assert.True(NetConfig.RoutingLeftoversPresent(null, [null, "-N IDNETGUARD6\n", null]));
        Assert.True(NetConfig.RoutingLeftoversPresent(null, ["-N IDNETGUARD2\n-A IDNETGUARD2 -j DROP\n", null, null]));
        Assert.True(NetConfig.RoutingLeftoversPresent(null, [null, "-N IDNETGUARD62\n", null]));
        Assert.False(NetConfig.RoutingLeftoversPresent(null, ["-P OUTPUT ACCEPT\n-N DOCKER\n", "-P OUTPUT ACCEPT\n", null]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // spec #373: the carve-out chains are leftovers too when the run was to lift them — carve-out debris
    // without a guard is exactly the state cleanup-routing must report (the --keep-leak-guard gating is pinned in
    // CleanupRoutingCommandTests, where the flag's semantics live)
    public void LeftoversProbe_CountsCarveChainsAsMarkers()
    {
        Assert.True(NetConfig.RoutingLeftoversPresent(null, ["-N IDNETCARVE\n-A IDNETCARVE -d 198.51.100.7/32 -j ACCEPT\n", null, null]));
        Assert.True(NetConfig.RoutingLeftoversPresent(null, [null, "-N IDNETCARVE6\n"]));
    }

    // ---- #246: the atomic rotation, proven through the fake process seam (AC1) --------------------------------------

    private const string V4JumpPrimary = "-P OUTPUT ACCEPT\n-A OUTPUT -j IDNETGUARD\n";
    private const string V4JumpAlt = "-P OUTPUT ACCEPT\n-A OUTPUT -j IDNETGUARD2\n";

    /// <summary>The <see cref="LeakGuard"/> exec seam fake: records every (program, arguments), answers the read
    /// commands from scripted OUTPUT dumps, and scripts a failure on the Nth command containing a substring — the
    /// Nth-command injection the #246 acceptance criterion asks for.</summary>
    private sealed class FakeExec
    {
        public List<(string Program, string Args)> Calls { get; } = [];
        public string V4Output { get; init; } = "-P OUTPUT ACCEPT\n";
        public string V6Output { get; init; } = "-P OUTPUT ACCEPT\n";
        public bool Ip6Tables { get; init; }
        public string? FailOnContains { get; init; }
        public int FailOnNthMatch { get; init; } = 1;

        public LeakGuard.ExecOutcome Exec(string program, string arguments)
        {
            Calls.Add((program, arguments));
            if (FailOnContains is not null && arguments.Contains(FailOnContains, StringComparison.Ordinal)
                && Calls.Count(c => c.Args.Contains(FailOnContains, StringComparison.Ordinal)) >= FailOnNthMatch)
            {
                return new LeakGuard.ExecOutcome(1, "", "scripted failure");
            }

            var dump = program == "ip6tables" ? V6Output : V4Output;
            if (arguments is "-S OUTPUT" or "-w 5 -S OUTPUT")
            {
                return program == "ip6tables" && !Ip6Tables
                    ? new LeakGuard.ExecOutcome(1, "", "ip6tables: command not found")
                    : new LeakGuard.ExecOutcome(0, dump, "");
            }

            if (arguments.StartsWith("-C OUTPUT -j ", StringComparison.Ordinal))
            {
                var target = arguments["-C OUTPUT -j ".Length..];
                return dump.Split('\n').Any(l => l.Trim().EndsWith($"-j {target}", StringComparison.Ordinal))
                    ? new LeakGuard.ExecOutcome(0, "", "")
                    : new LeakGuard.ExecOutcome(1, "", "Chain doesn't exist in target `OUTPUT'"); // message irrelevant
            }

            return new LeakGuard.ExecOutcome(0, "", ""); // -N / -F / -A / -X / -R succeed
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // AC1: failure injected at the Nth command of a refresh must leave the old chain AND the jump exactly as
    // before — the guard stays fail-closed on the complete old chain, no partial state is published
    public void Refresh_FailureMidFill_LeavesOldChainAndJumpUntouched_StillFailClosed()
    {
        var fake = new FakeExec { V4Output = V4JumpPrimary, FailOnContains = "-A IDNETGUARD2 -d 255.255.255.255/32" };

        Assert.Throws<Exception>(() => LeakGuard.Install(Policy(v6: false), fake.Exec));

        var touchedLiveState = fake.Calls
            .Where(c => c.Program == "iptables")
            .Select(c => c.Args)
            .Where(a => a.StartsWith("-R OUTPUT", StringComparison.Ordinal)
                || a.StartsWith("-A OUTPUT", StringComparison.Ordinal) || a.StartsWith("-D OUTPUT", StringComparison.Ordinal)
                || a is "-t filter -F IDNETGUARD" or "-t filter -X IDNETGUARD"
                || a.StartsWith("-t filter -A IDNETGUARD ", StringComparison.Ordinal))
            .ToList();
        Assert.Empty(touchedLiveState); // the jump never moved, the old chain never changed — OUTPUT still ends in the old DROP
        Assert.Contains(fake.Calls, c => c.Args.StartsWith("-t filter -A IDNETGUARD2 ", StringComparison.Ordinal));
        // …and the failure landed mid-fill: the candidate never reached its catch-all DROP
        Assert.DoesNotContain(fake.Calls, c => c.Args == "-t filter -A IDNETGUARD2 -j DROP");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // The invariant: the candidate is filled COMPLETE — down to its catch-all DROP — strictly before the jump
    // re-points to it; the retired chain is deleted only after the swap
    public void Refresh_FillsCandidateCompletely_BeforeRepointingTheJump()
    {
        var fake = new FakeExec { V4Output = V4JumpPrimary };
        LeakGuard.Install(Policy(v6: false), fake.Exec);

        var args = fake.Calls.Select(c => c.Args).ToList();
        var fill = LeakGuard.InstallCommands(Policy(v6: false), LeakGuard.ChainAlt);
        var i = args.IndexOf($"-N {LeakGuard.ChainAlt}");
        Assert.True(i > 0, "the candidate rotation slot is created first");
        Assert.Equal($"-N {LeakGuard.CarveChain}", args[i - 1]); // #373: the carve chain is ensured (best-effort) just before — its contents are the router's, a refresh never flushes them
        Assert.Equal(fill, args.Skip(i + 1).Take(fill.Count).ToList()); // exactly the live chain's allow-list, flush-first, DROP-last
        Assert.Equal($"-R OUTPUT 1 -j {LeakGuard.ChainAlt}", args[i + 1 + fill.Count]); // in-place swap, no -D/-A window
        Assert.Equal(["-t filter -F IDNETGUARD", "-t filter -X IDNETGUARD"], args.Skip(i + 2 + fill.Count).ToList()); // retire after the jump moved
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // Two-chain rotation: with the jump on the slot, the next refresh rebuilds the primary and swaps back
    public void Refresh_SwapsBackToThePrimaryChain()
    {
        var fake = new FakeExec { V4Output = V4JumpAlt };
        LeakGuard.Install(Policy(v6: false), fake.Exec);

        var args = fake.Calls.Select(c => c.Args).ToList();
        var fill = LeakGuard.InstallCommands(Policy(v6: false));
        var i = args.IndexOf($"-N {LeakGuard.Chain}");
        Assert.True(i > 0);
        Assert.Equal(fill, args.Skip(i + 1).Take(fill.Count).ToList());
        Assert.Equal($"-R OUTPUT 1 -j {LeakGuard.Chain}", args[i + 1 + fill.Count]);
        Assert.Equal(["-t filter -F IDNETGUARD2", "-t filter -X IDNETGUARD2"], args.Skip(i + 2 + fill.Count).ToList());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // First install (no guard jump anywhere) keeps the pre-#246 command shape: fill the primary, the jump
    // only gets added last — "first install keeps the same rotation"
    public void FirstInstall_AddsTheJumpLast_OldCommandShapeUnchanged()
    {
        var fake = new FakeExec(); // V4Output has no guard jump
        LeakGuard.Install(Policy(v6: false), fake.Exec);

        var args = fake.Calls.Select(c => c.Args).ToList();
        var fill = LeakGuard.InstallCommands(Policy(v6: false));
        var i = args.IndexOf($"-N {LeakGuard.Chain}");
        Assert.True(i > 0);
        Assert.Equal(fill, args.Skip(i + 1).Take(fill.Count).ToList());
        Assert.Equal($"-C OUTPUT -j {LeakGuard.Chain}", args[i + 1 + fill.Count]);
        Assert.Equal($"-A OUTPUT -j {LeakGuard.Chain}", args[i + 2 + fill.Count]);
        Assert.Equal(args.Count, i + 3 + fill.Count); // nothing mutates after the jump
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // The v6 twin rotates the same way on ip6tables: fill IDNETGUARD62, in-place re-point, retire IDNETGUARD6
    public void Refresh_V6Twin_RotatesTheSameWay()
    {
        var fake = new FakeExec { Ip6Tables = true, V6Output = "-P OUTPUT ACCEPT\n-A OUTPUT -j IDNETGUARD6\n" };
        LeakGuard.Install(Policy(), fake.Exec);

        var v6 = fake.Calls.Where(c => c.Program == "ip6tables").Select(c => c.Args).ToList();
        var fill = LeakGuard.InstallCommandsV6(Policy(), LeakGuard.ChainV6Alt);
        var i = v6.IndexOf($"-N {LeakGuard.ChainV6Alt}");
        Assert.True(i > 0);
        Assert.Equal($"-N {LeakGuard.CarveChainV6}", v6[i - 1]); // #373: the v6 carve chain ensured before the v6 fill — same router-kept contents rule
        Assert.Equal(fill, v6.Skip(i + 1).Take(fill.Count).ToList());
        Assert.Equal($"-R OUTPUT 1 -j {LeakGuard.ChainV6Alt}", v6[i + 1 + fill.Count]);
        Assert.Equal(["-t filter -F IDNETGUARD6", "-t filter -X IDNETGUARD6"], v6.Skip(i + 2 + fill.Count).ToList());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // No ip6tables host: the v6 half is skipped exactly as today — only the probe ever touches ip6tables
    public void Refresh_NoIp6Tables_V6HalfSkipped()
    {
        var fake = new FakeExec { Ip6Tables = false };
        LeakGuard.Install(Policy(), fake.Exec); // must not throw

        Assert.DoesNotContain(fake.Calls, c => c.Program == "ip6tables" && !c.Args.Contains("-S OUTPUT"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #449: the v6 half failing AFTER the v4 half was published is a PARTIAL install — the new exception type
    // names the failing ip6tables command, and the v4 OUTPUT jump really was issued first (the block stands, so the
    // caller keeps the arm and the doctor reports the gap). On the pre-fix code the same failure threw a plain
    // exception that read as "nothing was installed".
    public void V6_Half_Failure_After_The_V4_Publish_Throws_A_Partial_Install()
    {
        var fake = new FakeExec { Ip6Tables = true, FailOnContains = "-A IDNETGUARD6 -d fe80::/10" };

        var ex = Assert.Throws<PartialGuardInstallException>(() => LeakGuard.Install(Policy(), fake.Exec));

        Assert.Contains("-A IDNETGUARD6 -d fe80::/10", ex.Message, StringComparison.Ordinal); // the failing command named
        Assert.NotNull(ex.InnerException);                                                     // the raw failure rides along
        Assert.Contains("scripted failure", ex.InnerException!.Message, StringComparison.Ordinal);

        // …and the v4 half really was published before the failure: the first install's OUTPUT jump was issued
        var jump = fake.Calls.FindIndex(c => c.Program == "iptables" && c.Args == $"-A OUTPUT -j {LeakGuard.Chain}");
        var failed = fake.Calls.FindIndex(c => c.Program == "ip6tables" && c.Args.Contains("-A IDNETGUARD6 -d fe80::/10", StringComparison.Ordinal));
        Assert.True(jump >= 0, "the IPv4 OUTPUT jump must have been issued before the v6 failure");
        Assert.True(failed > jump, "the v6 failure lands after the v4 publish");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // The pure jump-target parser the doctor (task 02) and the rotation both read
    public void LiveJump_ParsesBothRotationNames_AndCountsRulePositions()
    {
        Assert.Null(LeakGuard.LiveChain("-P OUTPUT ACCEPT\n"));
        Assert.Null(LeakGuard.LiveChain(null));
        Assert.Equal(LeakGuard.Chain, LeakGuard.LiveChain(V4JumpPrimary));
        Assert.Equal(LeakGuard.ChainAlt, LeakGuard.LiveChain(V4JumpAlt));

        // a foreign jump never matches, and the rule number counts -A lines only (how -R OUTPUT <rulenum> counts)
        var (name, rule) = LeakGuard.LiveJump("-P OUTPUT ACCEPT\n-A OUTPUT -p udp -m udp --dport 53 -j IDNETDNS\n-A OUTPUT -j IDNETGUARD2\n",
            LeakGuard.Chain, LeakGuard.ChainAlt);
        Assert.Equal(LeakGuard.ChainAlt, name);
        Assert.Equal(2, rule);

        // suffix-exact: a v4 primary jump is never read as the v6 family's (or as the v4 slot's)
        Assert.Equal((null, null), LeakGuard.LiveJump(V4JumpPrimary, LeakGuard.ChainV6, LeakGuard.ChainV6Alt));
        var (v6Name, _) = LeakGuard.LiveJump("-P OUTPUT ACCEPT\n-A OUTPUT -j IDNETGUARD6\n", LeakGuard.ChainV6, LeakGuard.ChainV6Alt);
        Assert.Equal(LeakGuard.ChainV6, v6Name);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // The cheap installed-ness probe follows the rotation: a jump to either name answers installed
    public void IsInstalled_TrueForEitherRotationJumpTarget()
    {
        Assert.True(LeakGuard.IsInstalled(new FakeExec { V4Output = V4JumpPrimary }.Exec));
        Assert.True(LeakGuard.IsInstalled(new FakeExec { V4Output = V4JumpAlt }.Exec));
        Assert.False(LeakGuard.IsInstalled(new FakeExec().Exec));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #245: the availability fallback's `-w` must be BOUNDED — bare -w waits forever for the xtables lock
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

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #245 review: when BOTH availability probes fail, the thrown message must carry the LAST probe's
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
