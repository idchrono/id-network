using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Linux per-app split-tunnel command builders (plan linux-per-app-split-tunnel, step 5 with the spike's binding
/// adjustments; app groups by plan traffic-rules-app-groups): an app group's running systemd scopes are matched with <c>-m cgroup</c>,
/// their NEW connections CONNMARKed with their group's value — a tunnel slot (0x4945 | slot &lt;&lt; 16, one per exit node) or
/// "this device" (0x4946) — tunnel apps routed by the masked app rule at prio 97 into the tunnel table and SNATed into their slot's
/// source-port range, "this device" apps routed by the local rule at 98 to the main table (their advertised LANs kept in the tunnel
/// at 97); only the tunnel apps' IPv6 is rejected. Verified off-kernel by asserting the exact command lists — and that nothing the
/// app-mode-off session emits changes.</summary>
public class LinuxAppSplitCommandTests
{
    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7");
    private static readonly IPAddress Dest = IPAddress.Parse("198.51.100.7");

    private const string Scope = "user.slice/user-1000.slice/user@1000.service/app.slice/app-gnome-org.mozilla.firefox-4242.scope";
    private const string LocalScope = "user.slice/user-1000.slice/user@1000.service/app.slice/app-gnome-org.gnome.Terminal-17.scope";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Constants_Take_Their_Own_Mark_And_The_Slot_Between_Lan_Bypass_And_Direct_Carve_Outs()
    {
        Assert.Equal(0x4945, Rt.AppMark);
        Assert.NotEqual(MeshNode.SocketMark, Rt.AppMark); // never overwrite idnet's own socket mark
        Assert.Equal(97, Rt.PrioAppTunnel);
        Assert.True(Rt.PrioAppTunnel > Rt.PrioLanBypass); // the LAN stays physical for app-group apps too
        Assert.True(Rt.PrioAppTunnel < Rt.PrioDirect);    // a tunnel app beats a domain rule that says "this device"
        Assert.True(Rt.PrioAppTunnel < Rt.PrioTunnel);    // …and is independent of the prio-100 catch-all
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Slot_Marks_Share_The_Low_Half_And_Never_Touch_Idnets_Own_Or_The_Local_Mark()
    {
        Assert.Equal(0x4946, Rt.AppLocalMark);
        Assert.Equal(0xffff, Rt.AppMarkMask);
        Assert.Equal(16, Rt.AppSlotShift);
        Assert.Equal(16, Rt.AppSlots); // spec #370: 15 node slots — 16 × 4032 = 64512 = 65536 − 1024 exactly
        Assert.Equal(
            [0x4945, 0x14945, 0x24945, 0x34945, 0x44945, 0x54945, 0x64945, 0x74945, 0x84945, 0x94945, 0xa4945, 0xb4945, 0xc4945, 0xd4945, 0xe4945, 0xf4945],
            Enumerable.Range(0, Rt.AppSlots).Select(Rt.AppTunnelMark)); // the plan's slot table
        Assert.All(Enumerable.Range(0, Rt.AppSlots), k => Assert.True(Rt.IsAppTunnelMark(Rt.AppTunnelMark(k)))); // one masked rule (0x4945/0xffff) routes every slot…
        Assert.False(Rt.IsAppTunnelMark(Rt.AppLocalMark));                                                         // …but never "this device"…
        Assert.False(Rt.IsAppTunnelMark(MeshNode.SocketMark));                                                     // …nor idnet's own sockets
        Assert.NotEqual(MeshNode.SocketMark, Rt.AppLocalMark);
        Assert.Throws<ArgumentOutOfRangeException>(() => Rt.AppTunnelMark(16));
        Assert.Throws<ArgumentOutOfRangeException>(() => Rt.AppPortRange(-1));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Port_Ranges_Split_1024_To_65535_Into_Sixteen_Equal_Slots_And_Back()
    {
        Assert.Equal(1024, Rt.AppPortBase);
        Assert.Equal(4032, Rt.AppPortSpan);
        Assert.Equal(
            [(1024, 5055), (5056, 9087), (9088, 13119), (13120, 17151), (17152, 21183), (21184, 25215), (25216, 29247), (29248, 33279),
             (33280, 37311), (37312, 41343), (41344, 45375), (45376, 49407), (49408, 53439), (53440, 57471), (57472, 61503), (61504, 65535)],
            Enumerable.Range(0, Rt.AppSlots).Select(Rt.AppPortRange)); // the plan's slot table — the top range ends exactly at 65535, no clamp
        foreach (var slot in Enumerable.Range(0, Rt.AppSlots))
        {
            var (first, last) = Rt.AppPortRange(slot);
            Assert.Equal(slot, Rt.AppPortSlot(first));
            Assert.Equal(slot, Rt.AppPortSlot(last));
        }

        Assert.Equal(15, Rt.AppPortSlot(65535));        // spec #370's pin: the topmost port belongs to the topmost slot
        Assert.Equal(-1, Rt.AppPortSlot(1023)); // below every range: no slot SNATs there
        Assert.Equal(-1, Rt.AppPortSlot(0));
        Assert.Equal(-1, Rt.AppPortSlot(65536));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_Builds_The_Chains_In_The_Spike_Proven_Order_With_Per_Value_Restores_And_The_Static_Snat_Slots()
    {
        var expected = new NetCommand[]
        {
            new("iptables", "-t mangle -F IDNETAPPS", Quiet: true),
            new("iptables", "-t mangle -N IDNETAPPS", Quiet: true),
            new("ip6tables", "-F IDNETAPP6", Quiet: true),
            new("ip6tables", "-N IDNETAPP6", Quiet: true),
            new("iptables", "-t mangle -N IDNETAPP", Quiet: true),
            new("iptables", "-t mangle -F IDNETAPP"),
            new("iptables", "-t mangle -A IDNETAPP -m mark ! --mark 0 -j RETURN"),
            new("iptables", "-t mangle -A IDNETAPP -p tcp ! --syn -m conntrack --ctstate NEW -j RETURN"),
            new("iptables", "-t mangle -A IDNETAPP -j IDNETAPPS"),
            // one exact restore per value — the sixteen tunnel slots, then "this device"; never a bare --restore-mark
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x4945 -j MARK --set-mark 0x4945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x14945 -j MARK --set-mark 0x14945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x24945 -j MARK --set-mark 0x24945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x34945 -j MARK --set-mark 0x34945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x44945 -j MARK --set-mark 0x44945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x54945 -j MARK --set-mark 0x54945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x64945 -j MARK --set-mark 0x64945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x74945 -j MARK --set-mark 0x74945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x84945 -j MARK --set-mark 0x84945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x94945 -j MARK --set-mark 0x94945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0xa4945 -j MARK --set-mark 0xa4945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0xb4945 -j MARK --set-mark 0xb4945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0xc4945 -j MARK --set-mark 0xc4945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0xd4945 -j MARK --set-mark 0xd4945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0xe4945 -j MARK --set-mark 0xe4945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0xf4945 -j MARK --set-mark 0xf4945"),
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x4946 -j MARK --set-mark 0x4946"),
            new("iptables", "-t mangle -I OUTPUT -j IDNETAPP", Check: "-t mangle -C OUTPUT -j IDNETAPP"),
            new("iptables", "-t nat -N IDNETAPPNAT", Quiet: true),
            new("iptables", "-t nat -F IDNETAPPNAT"),
            // per slot: TCP and UDP into the slot's source-port range (the plan's slot table — spec #370: 4032 ports each)
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0x4945 -j SNAT --to-source 100.64.0.7:1024-5055"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0x4945 -j SNAT --to-source 100.64.0.7:1024-5055"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0x14945 -j SNAT --to-source 100.64.0.7:5056-9087"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0x14945 -j SNAT --to-source 100.64.0.7:5056-9087"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0x24945 -j SNAT --to-source 100.64.0.7:9088-13119"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0x24945 -j SNAT --to-source 100.64.0.7:9088-13119"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0x34945 -j SNAT --to-source 100.64.0.7:13120-17151"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0x34945 -j SNAT --to-source 100.64.0.7:13120-17151"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0x44945 -j SNAT --to-source 100.64.0.7:17152-21183"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0x44945 -j SNAT --to-source 100.64.0.7:17152-21183"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0x54945 -j SNAT --to-source 100.64.0.7:21184-25215"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0x54945 -j SNAT --to-source 100.64.0.7:21184-25215"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0x64945 -j SNAT --to-source 100.64.0.7:25216-29247"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0x64945 -j SNAT --to-source 100.64.0.7:25216-29247"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0x74945 -j SNAT --to-source 100.64.0.7:29248-33279"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0x74945 -j SNAT --to-source 100.64.0.7:29248-33279"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0x84945 -j SNAT --to-source 100.64.0.7:33280-37311"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0x84945 -j SNAT --to-source 100.64.0.7:33280-37311"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0x94945 -j SNAT --to-source 100.64.0.7:37312-41343"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0x94945 -j SNAT --to-source 100.64.0.7:37312-41343"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0xa4945 -j SNAT --to-source 100.64.0.7:41344-45375"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0xa4945 -j SNAT --to-source 100.64.0.7:41344-45375"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0xb4945 -j SNAT --to-source 100.64.0.7:45376-49407"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0xb4945 -j SNAT --to-source 100.64.0.7:45376-49407"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0xc4945 -j SNAT --to-source 100.64.0.7:49408-53439"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0xc4945 -j SNAT --to-source 100.64.0.7:49408-53439"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0xd4945 -j SNAT --to-source 100.64.0.7:53440-57471"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0xd4945 -j SNAT --to-source 100.64.0.7:53440-57471"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0xe4945 -j SNAT --to-source 100.64.0.7:57472-61503"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0xe4945 -j SNAT --to-source 100.64.0.7:57472-61503"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0xf4945 -j SNAT --to-source 100.64.0.7:61504-65535"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0xf4945 -j SNAT --to-source 100.64.0.7:61504-65535"),
            // a tunnel app's other protocols (ICMP…): no port range — iptables takes one only with tcp / udp
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -m mark --mark 0x4945/0xffff -j SNAT --to-source 100.64.0.7"),
            // non-app TCP / UDP entering the TUN for the internet: range 0, so its ephemeral ports never pose as an app slot; mesh keeps its ports
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p tcp -m mark --mark 0 ! -d 100.64.0.0/10 -j SNAT --to-source 100.64.0.7:1024-5055"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -p udp -m mark --mark 0 ! -d 100.64.0.0/10 -j SNAT --to-source 100.64.0.7:1024-5055"),
            // "this device" apps leaving physically with the overlay source their unmarked first route lookup gave them
            new("iptables", "-t nat -A IDNETAPPNAT ! -o idnet0 -s 100.64.0.7 ! -d 100.64.0.7 -m mark --mark 0x4946 -j MASQUERADE"),
            new("iptables", "-t nat -I POSTROUTING -j IDNETAPPNAT", Check: "-t nat -C POSTROUTING -j IDNETAPPNAT"),
            new("sysctl", "-w net.ipv4.conf.idnet0.rp_filter=2"),
            new("ip6tables", "-I OUTPUT -j IDNETAPP6", Check: "-C OUTPUT -j IDNETAPP6"),
        };
        Assert.Equal(expected, NetConfig.AppModeSetupCommands("idnet0", Overlay));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_Never_Restores_A_Mark_Blindly_And_The_Catch_All_Spares_The_Mesh()
    {
        var setup = NetConfig.AppModeSetupCommands("idnet0", Overlay);
        Assert.DoesNotContain(setup, c => c.Arguments.Contains("--restore-mark", StringComparison.Ordinal)); // would clobber 0x4944
        Assert.Equal(17, setup.Count(c => c.Arguments.Contains("-j MARK --set-mark", StringComparison.Ordinal))); // 16 slots + "this device"
        var catchAll = setup.Where(c => c.Arguments.Contains("-j SNAT", StringComparison.Ordinal) && c.Arguments.Contains("--mark 0 ", StringComparison.Ordinal)).ToList();
        Assert.Equal(["tcp", "udp"], catchAll.Select(c => c.Arguments.Split(" -p ")[1].Split(' ')[0]));
        Assert.All(catchAll, c => Assert.Contains($"! -d {ExitNode.OverlaySpace} -j SNAT --to-source 100.64.0.7:1024-5055", c.Arguments)); // range 0, mesh excluded
        Assert.DoesNotContain(setup, c => c.Arguments.Contains("--mark 0x4946 -j SNAT", StringComparison.Ordinal)); // "this device" never takes a port slot
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_Flushes_The_Per_Scope_Chains_Before_Any_Other_Edit() // iptables-legacy rejects every edit of a table holding a stale cgroup rule (spike 2b)
    {
        var setup = NetConfig.AppModeSetupCommands("idnet0", Overlay);
        Assert.Equal(new NetCommand("iptables", "-t mangle -F IDNETAPPS", Quiet: true), setup[0]);
        var firstOtherMangleEdit = setup.ToList().FindIndex(c => c.Tool == "iptables" && c.Arguments.StartsWith("-t mangle") && !c.Arguments.EndsWith("IDNETAPPS"));
        Assert.True(firstOtherMangleEdit > 0);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_Hooks_Are_Check_Then_Insert_So_A_Rerun_Never_Duplicates_Jumps()
    {
        var hooks = NetConfig.AppModeSetupCommands("idnet0", Overlay).Where(c => c.Check is not null).ToList();
        Assert.Equal(3, hooks.Count);
        Assert.All(hooks, h => Assert.Equal(h.Arguments.Replace("-I ", "-C "), h.Check)); // the probe is exactly the inserted rule
        Assert.All(NetConfig.AppModeSetupCommands("idnet0", Overlay), c => Assert.DoesNotContain(" -A OUTPUT", c.Arguments)); // no unconditional jump anywhere
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Scope_Restore_Rewrites_The_Whole_Mangle_Sub_Chain_With_Each_Scopes_Own_Mark()
    {
        Assert.Equal(
            "*mangle\n" +
            "-F IDNETAPPS\n" +
            $"-A IDNETAPPS -m conntrack --ctstate NEW -m cgroup --path \"{Scope}\" -j CONNMARK --set-mark 0x24945\n" +
            "-A IDNETAPPS -m conntrack --ctstate NEW -m cgroup --path \"user.slice/b.scope\" -j CONNMARK --set-mark 0x4945\n" +
            $"-A IDNETAPPS -m conntrack --ctstate NEW -m cgroup --path \"{LocalScope}\" -j CONNMARK --set-mark 0x4946\n" +
            "COMMIT\n",
            NetConfig.AppScopeRestoreInput(Marks((Scope, Rt.AppTunnelMark(2)), ("user.slice/b.scope", Rt.AppMark), (LocalScope, Rt.AppLocalMark))));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Scope_Restore_Rejects_Only_The_Tunnel_Apps_Ipv6_With_A_Tcp_Reset_Then_A_Plain_Reject()
    {
        Assert.Equal(
            "*filter\n" +
            "-F IDNETAPP6\n" +
            $"-A IDNETAPP6 -p tcp -m cgroup --path \"{Scope}\" -j REJECT --reject-with tcp-reset\n" +
            $"-A IDNETAPP6 -m cgroup --path \"{Scope}\" -j REJECT\n" +
            $"-A IDNETAPP6 -m mark --mark 0 -m cgroup --path \"{LocalScope}\" -j MARK --set-mark 0x4946\n" +
            "COMMIT\n",
            NetConfig.AppScopeRestoreInput6(Marks((Scope, Rt.AppTunnelMark(5)), (LocalScope, Rt.AppLocalMark)))); // the "this device" app's IPv6 is MARKed 0x4946 for the leak guard (issue #418), never REJECTED
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #418: without this MARK the "this device" apps' IPv6 packets carry no mark at all (IDNETAPP is
    // v4-only) and IDNETGUARD6 drops them — IDNETAPP6 marks them 0x4946, the exact value the guard's v6 exemption
    // matches. `--mark 0` never re-marks an already-marked packet (IDNETAPP's never-re-mark rule), the MARK is
    // non-terminating (the guard still judges the packet), and a scope's lines follow the dictionary's order.
    public void Scope_Restore_Marks_The_This_Device_Apps_Ipv6_For_The_Leak_Guard()
    {
        // a "this device" scope listed FIRST still gets its own MARK line — one per scope, in the dictionary's order
        Assert.Equal(
            "*filter\n" +
            "-F IDNETAPP6\n" +
            $"-A IDNETAPP6 -m mark --mark 0 -m cgroup --path \"{LocalScope}\" -j MARK --set-mark 0x4946\n" +
            $"-A IDNETAPP6 -p tcp -m cgroup --path \"{Scope}\" -j REJECT --reject-with tcp-reset\n" +
            $"-A IDNETAPP6 -m cgroup --path \"{Scope}\" -j REJECT\n" +
            "COMMIT\n",
            NetConfig.AppScopeRestoreInput6(Marks((LocalScope, Rt.AppLocalMark), (Scope, Rt.AppTunnelMark(5)))));
        // …and a "this device"-only set is the flush plus the MARK lines — nothing rejected, no REJECT at all
        Assert.Equal(
            "*filter\n" +
            "-F IDNETAPP6\n" +
            $"-A IDNETAPP6 -m mark --mark 0 -m cgroup --path \"{LocalScope}\" -j MARK --set-mark 0x4946\n" +
            "COMMIT\n",
            NetConfig.AppScopeRestoreInput6(Marks((LocalScope, Rt.AppLocalMark))));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Empty_Scope_Set_Is_Just_The_Flush()
    {
        Assert.Equal("*mangle\n-F IDNETAPPS\nCOMMIT\n", NetConfig.AppScopeRestoreInput(Marks()));
        Assert.Equal("*filter\n-F IDNETAPP6\nCOMMIT\n", NetConfig.AppScopeRestoreInput6(Marks()));
        Assert.Equal(
            "*filter\n-F IDNETAPP6\n" +
            $"-A IDNETAPP6 -m mark --mark 0 -m cgroup --path \"{LocalScope}\" -j MARK --set-mark 0x4946\n" +
            "COMMIT\n",
            NetConfig.AppScopeRestoreInput6(Marks((LocalScope, Rt.AppLocalMark)))); // only "this device" scopes: marked for the leak guard (issue #418), nothing rejected
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Scope_Paths_Keep_Systemd_Escapes_Literally_And_Never_Inject_Lines()
    {
        var escaped = @"user.slice/app.slice/app-idnet-my\x2dapp-1.scope";
        Assert.Contains("--path \"user.slice/app.slice/app-idnet-my\\\\x2dapp-1.scope\"", NetConfig.AppScopeRestoreInput(Marks((escaped, Rt.AppMark)))); // restore un-escapes \\ inside quotes → literal \x2d (iptables-save form)
        Assert.Contains("--path \"a\\\"b.scope\"", NetConfig.AppScopeRestoreInput(Marks(("a\"b.scope", Rt.AppMark))));
        Assert.Equal("*mangle\n-F IDNETAPPS\nCOMMIT\n", NetConfig.AppScopeRestoreInput(Marks(("evil.scope\n-A IDNETAPPS -j ACCEPT", Rt.AppMark), ("", Rt.AppLocalMark)))); // a user-creatable cgroup name must not smuggle lines into a root restore
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Scope_Restore_Commands_Feed_Both_Payloads_On_Stdin_Without_Flushing_Other_Chains()
    {
        var marks = Marks((Scope, Rt.AppTunnelMark(1)), (LocalScope, Rt.AppLocalMark));
        var cmds = NetConfig.AppScopeRestoreCommands(marks);
        Assert.Equal(2, cmds.Count);
        Assert.Equal(new NetCommand("iptables-restore", "--noflush", Stdin: NetConfig.AppScopeRestoreInput(marks)), cmds[0]);
        Assert.Equal(new NetCommand("ip6tables-restore", "--noflush", Stdin: NetConfig.AppScopeRestoreInput6(marks)), cmds[1]);
        Assert.All(cmds, c => Assert.False(c.Quiet)); // a failed restore (scope vanished meanwhile) must surface so the caller rescans and retries
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #451: a host without a usable ip6tables gets the IPv4 half whole — the setup list minus exactly its three
    // ip6tables commands, the scope restore exactly one command (f4a65376: both builders emitted the IPv6 half unconditionally)
    public void Without_Ip6tables_App_Mode_Emits_No_Ipv6_Command()
    {
        var full = NetConfig.AppModeSetupCommands("idnet0", Overlay);
        var without = NetConfig.AppModeSetupCommands("idnet0", Overlay, ipv6: false);
        Assert.Equal(3, full.Count(c => c.Tool == "ip6tables")); // the IDNETAPP6 flush + create and the OUTPUT hook…
        Assert.Equal(full.Where(c => c.Tool != "ip6tables"), without); // …are exactly the ones left out — nothing else moves, order and shape stand
        Assert.DoesNotContain(without, c => c.Tool == "ip6tables");
        Assert.Equal(new NetCommand("iptables", "-t mangle -F IDNETAPPS", Quiet: true), without[0]); // flush-first still holds
        Assert.Equal(2, without.Count(c => c.Check is not null)); // the two IPv4 hooks keep their check-then-insert

        var marks = Marks((Scope, Rt.AppTunnelMark(1)), (LocalScope, Rt.AppLocalMark));
        Assert.Equal(
            [new NetCommand("iptables-restore", "--noflush", Stdin: NetConfig.AppScopeRestoreInput(marks))],
            NetConfig.AppScopeRestoreCommands(marks, ipv6: false)); // the ip6tables-restore twin is skipped whole
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void App_Rule_At_97_Routes_Every_Tunnel_Slot_And_Its_Delete_Removes_The_Masked_Form()
    {
        Assert.Equal("rule add fwmark 0x4945/0xffff priority 97 lookup 200", NetConfig.AppTunnelDefaultCommand());
        Assert.Equal(
        [
            new NetCommand("ip", "rule del fwmark 0x4945/0xffff priority 97 lookup 200", Quiet: true),
        ], NetConfig.AppTunnelDefaultDeleteCommands());
        Assert.All(NetConfig.AppTunnelDefaultDeleteCommands(), c => Assert.Contains("fwmark", c.Arguments)); // never selector-less
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void This_Device_Apps_Have_Their_Rule_At_98_And_The_Drain_Clears_Every_This_Device_Rule()
    {
        Assert.Equal("rule add fwmark 0x4946/0xffff priority 98 lookup main", NetConfig.AppLocalRuleCommand());
        Assert.Equal("rule del fwmark 0x4946/0xffff priority 98 lookup main", NetConfig.AppLocalRuleDeleteCommand()); // the slot's direct /32s carry no fwmark: untouched
        Assert.Equal(
        [
            new NetCommand("ip", "rule del fwmark 0x4946/0xffff priority 98 lookup main", Quiet: true, UntilFails: true),
            new NetCommand("ip", "rule del fwmark 0x4946/0xffff priority 97 lookup 200", Quiet: true, UntilFails: true), // nothing installs at this selector since #180 — it only drains a killed or pre-upgrade host's stale advertised-LAN rules, no CIDR knowledge needed
        ], NetConfig.AppLocalDrainCommands());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tunnel_Route_Delete_Matches_Its_Add()
    {
        Assert.Equal("rule del to 198.51.100.7/32 priority 100 lookup 200", NetConfig.TunnelRouteDeleteCommand(Dest));
        Assert.Equal(NetConfig.TunnelRouteDeleteCommand(Dest).Replace("rule del ", ""), NetConfig.TunnelRouteCommand(Dest).Replace("rule add ", ""));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_Flushes_Per_Scope_Chains_First_Then_Removes_Everything_Best_Effort()
    {
        var expected = new NetCommand[]
        {
            new("iptables", "-t mangle -F IDNETAPPS", Quiet: true),
            new("ip6tables", "-F IDNETAPP6", Quiet: true),
            new("iptables", "-t mangle -D OUTPUT -j IDNETAPP", Quiet: true),
            new("iptables", "-t mangle -F IDNETAPP", Quiet: true),
            new("iptables", "-t mangle -X IDNETAPP", Quiet: true),
            new("iptables", "-t mangle -X IDNETAPPS", Quiet: true),
            new("iptables", "-t nat -D POSTROUTING -j IDNETAPPNAT", Quiet: true),
            new("iptables", "-t nat -F IDNETAPPNAT", Quiet: true),
            new("iptables", "-t nat -X IDNETAPPNAT", Quiet: true),
            new("ip6tables", "-D OUTPUT -j IDNETAPP6", Quiet: true),
            new("ip6tables", "-X IDNETAPP6", Quiet: true),
            new("ip", "rule del fwmark 0x4945/0xffff priority 97 lookup 200", Quiet: true),                     // the masked app rule
            new("ip", "rule del fwmark 0x4946/0xffff priority 98 lookup main", Quiet: true, UntilFails: true),  // the local rule, every copy
            new("ip", "rule del fwmark 0x4946/0xffff priority 97 lookup 200", Quiet: true, UntilFails: true),   // every local advertised-LAN rule
        };
        Assert.Equal(expected, NetConfig.AppModeTeardownCommands());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cleanup_Routing_Removes_Every_Idnet_Slot() // crash recovery (`cleanup-routing` after kill -9) leaves no IDNETAPP* chain, no app rule, no "this device" rule, no LAN bypass, no direct carve-out
    {
        var cleanup = NetConfig.CleanupRoutingCommands();
        Assert.Equal(
        [
            .. NetConfig.AppModeTeardownCommands(),                                           // app rule at 97, "this device" rules at 97 / 98
            new NetCommand("ip", "rule del priority 96", Quiet: true, UntilFails: true),     // LAN bypass — no CIDR is known after a crash
            new NetCommand("ip", "rule del priority 98", Quiet: true, UntilFails: true),     // direct /32s
            new NetCommand("iptables", "-t filter -F IDNETCARVE", Quiet: true),              // #373: the guard's carve-out surface is
            new NetCommand("iptables", "-t filter -X IDNETCARVE", Quiet: true),              // session-scoped like the routes — it drains
            new NetCommand("ip6tables", "-t filter -F IDNETCARVE6", Quiet: true),            // under BOTH --keep-leak-guard and a
            new NetCommand("ip6tables", "-t filter -X IDNETCARVE6", Quiet: true),            // manual cleanup (the guard chain stands per #319)
        ], cleanup);
        Assert.Contains(cleanup, c => c.Arguments == "rule del fwmark 0x4945/0xffff priority 97 lookup 200");
        Assert.Contains(cleanup, c => c.Arguments == "rule del fwmark 0x4946/0xffff priority 98 lookup main" && c.UntilFails);
        Assert.Contains(cleanup, c => c.Arguments == "rule del fwmark 0x4946/0xffff priority 97 lookup 200" && c.UntilFails);
        Assert.All(cleanup, c => Assert.True(c.Quiet)); // cleanup never throws on a host that never ran app mode
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Drain_Stops_At_The_First_Failure_And_Never_Throws() => // meaningfulness: the assertion is the absence of a throw — a drain stops at the first failure and never throws
        NetConfig.RunAll([new NetCommand("idnet-no-such-tool", "rule del priority 96", Quiet: true, UntilFails: true)]); // the tool cannot run → one failed attempt, no loop, no throw

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Running_A_Teardown_Without_The_Tools_Never_Throws() => NetConfig.RunAll(NetConfig.AppModeTeardownCommands()); // all Quiet: the tools are missing on the test host // meaningfulness: the assertion is the absence of a throw — teardown without the tools never throws

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Running_A_Required_Command_That_Cannot_Run_Throws_With_The_Command() =>
        Assert.Contains("idnet-no-such-tool --x", Assert.Throws<Exception>(() => NetConfig.RunAll([new NetCommand("idnet-no-such-tool", "--x")])).Message);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void App_Mode_Off_Builders_Emit_Exactly_Todays_Commands() // nothing a session without app groups runs mentions the app marks
    {
        Assert.Equal("rule add to 198.51.100.7/32 priority 98 lookup main", NetConfig.DirectRouteCommand(Dest));
        Assert.Equal("rule add to 198.51.100.7/32 priority 100 lookup 200", NetConfig.TunnelRouteCommand(Dest));
        Assert.Equal(new[]
        {
            "-t nat -F IDNETDNS",
            "-t nat -A IDNETDNS -m mark --mark 0x4944/0xffffffff -j RETURN",
            $"-t nat -A IDNETDNS -d {ExitNode.OverlaySpace} -j RETURN",
            "-t nat -A IDNETDNS -p udp --dport 53 -j REDIRECT --to-ports 5353",
            "-t nat -A IDNETDNS -p tcp --dport 53 -j REDIRECT --to-ports 5353",
        }, DnsRedirect.InstallCommands(5353));
        Assert.Equal(new[] { "-p udp --dport 53 -j IDNETDNS", "-p tcp --dport 53 -j IDNETDNS" }, DnsRedirect.OutputJumps());
        Assert.Equal(new[]
        {
            "-t nat -D OUTPUT -p udp --dport 53 -j IDNETDNS",
            "-t nat -D OUTPUT -p tcp --dport 53 -j IDNETDNS",
            "-t nat -F IDNETDNS",
            "-t nat -X IDNETDNS",
        }, DnsRedirect.TeardownCommands());
        Assert.Equal(100, Rt.PrioTunnel);
    }

    /// <summary>A path → mark set in the given order (the restore payload follows it).</summary>
    private static IReadOnlyDictionary<string, int> Marks(params (string Path, int Mark)[] scopes)
    {
        var marks = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (path, mark) in scopes)
        {
            marks.Add(path, mark);
        }

        return marks;
    }
}
