using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Linux per-app split-tunnel command builders (plan linux-per-app-split-tunnel, step 5 with the spike's binding
/// adjustments): the selected apps' systemd scopes are matched with <c>-m cgroup</c>, their NEW connections CONNMARKed 0x4945,
/// routed by the app rule at prio 97 (plan full-tunnel-app-domain-rules) into the tunnel table and SNATed to the overlay IP; their
/// IPv6 is rejected. Verified off-kernel by asserting
/// the exact command lists — and that nothing the app-mode-off session emits changes.</summary>
public class LinuxAppSplitCommandTests
{
    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7");
    private static readonly IPAddress Dest = IPAddress.Parse("198.51.100.7");

    private const string Scope = "user.slice/user-1000.slice/user@1000.service/app.slice/app-gnome-org.mozilla.firefox-4242.scope";

    [Fact]
    public void Constants_Take_Their_Own_Mark_And_The_Slot_Between_Lan_Bypass_And_Direct_Carve_Outs()
    {
        Assert.Equal(0x4945, Rt.AppMark);
        Assert.NotEqual(MeshNode.SocketMark, Rt.AppMark); // never overwrite idnet's own socket mark
        Assert.Equal(97, Rt.PrioAppTunnel);
        Assert.True(Rt.PrioAppTunnel > Rt.PrioLanBypass); // the LAN stays physical for the selected apps too
        Assert.True(Rt.PrioAppTunnel < Rt.PrioDirect);    // a selected app beats a domain rule that says "this device"
        Assert.True(Rt.PrioAppTunnel < Rt.PrioTunnel);    // …and is independent of the prio-100 catch-all
        Assert.Equal(101, Rt.LegacyPrioAppTunnel);       // where older builds put it — deleted for crash recovery only
    }

    [Fact]
    public void Setup_Builds_The_Chains_In_The_Spike_Proven_Order()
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
            new("iptables", "-t mangle -A IDNETAPP -m connmark --mark 0x4945 -j MARK --set-mark 0x4945"),
            new("iptables", "-t mangle -I OUTPUT -j IDNETAPP", Check: "-t mangle -C OUTPUT -j IDNETAPP"),
            new("iptables", "-t nat -N IDNETAPPNAT", Quiet: true),
            new("iptables", "-t nat -F IDNETAPPNAT"),
            new("iptables", "-t nat -A IDNETAPPNAT -o idnet0 -m mark --mark 0x4945 -j SNAT --to-source 100.64.0.7"),
            new("iptables", "-t nat -I POSTROUTING -j IDNETAPPNAT", Check: "-t nat -C POSTROUTING -j IDNETAPPNAT"),
            new("sysctl", "-w net.ipv4.conf.idnet0.rp_filter=2"),
            new("ip6tables", "-I OUTPUT -j IDNETAPP6", Check: "-C OUTPUT -j IDNETAPP6"),
        };
        Assert.Equal(expected, NetConfig.AppModeSetupCommands("idnet0", Overlay));
    }

    [Fact]
    public void Setup_Flushes_The_Per_Scope_Chains_Before_Any_Other_Edit() // iptables-legacy rejects every edit of a table holding a stale cgroup rule (spike 2b)
    {
        var setup = NetConfig.AppModeSetupCommands("idnet0", Overlay);
        Assert.Equal(new NetCommand("iptables", "-t mangle -F IDNETAPPS", Quiet: true), setup[0]);
        var firstOtherMangleEdit = setup.ToList().FindIndex(c => c.Tool == "iptables" && c.Arguments.StartsWith("-t mangle") && !c.Arguments.EndsWith("IDNETAPPS"));
        Assert.True(firstOtherMangleEdit > 0);
    }

    [Fact]
    public void Setup_Hooks_Are_Check_Then_Insert_So_A_Rerun_Never_Duplicates_Jumps()
    {
        var hooks = NetConfig.AppModeSetupCommands("idnet0", Overlay).Where(c => c.Check is not null).ToList();
        Assert.Equal(3, hooks.Count);
        Assert.All(hooks, h => Assert.Equal(h.Arguments.Replace("-I ", "-C "), h.Check)); // the probe is exactly the inserted rule
        Assert.All(NetConfig.AppModeSetupCommands("idnet0", Overlay), c => Assert.DoesNotContain(" -A OUTPUT", c.Arguments)); // no unconditional jump anywhere
    }

    [Fact]
    public void Scope_Restore_Rewrites_The_Whole_Mangle_Sub_Chain()
    {
        Assert.Equal(
            "*mangle\n" +
            "-F IDNETAPPS\n" +
            $"-A IDNETAPPS -m conntrack --ctstate NEW -m cgroup --path \"{Scope}\" -j CONNMARK --set-mark 0x4945\n" +
            "-A IDNETAPPS -m conntrack --ctstate NEW -m cgroup --path \"user.slice/b.scope\" -j CONNMARK --set-mark 0x4945\n" +
            "COMMIT\n",
            NetConfig.AppScopeRestoreInput([Scope, "user.slice/b.scope"]));
    }

    [Fact]
    public void Scope_Restore_Rejects_Ipv6_With_A_Tcp_Reset_Then_A_Plain_Reject()
    {
        Assert.Equal(
            "*filter\n" +
            "-F IDNETAPP6\n" +
            $"-A IDNETAPP6 -p tcp -m cgroup --path \"{Scope}\" -j REJECT --reject-with tcp-reset\n" +
            $"-A IDNETAPP6 -m cgroup --path \"{Scope}\" -j REJECT\n" +
            "COMMIT\n",
            NetConfig.AppScopeRestoreInput6([Scope]));
    }

    [Fact]
    public void Empty_Scope_Set_Is_Just_The_Flush()
    {
        Assert.Equal("*mangle\n-F IDNETAPPS\nCOMMIT\n", NetConfig.AppScopeRestoreInput([]));
        Assert.Equal("*filter\n-F IDNETAPP6\nCOMMIT\n", NetConfig.AppScopeRestoreInput6([]));
    }

    [Fact]
    public void Scope_Paths_Keep_Systemd_Escapes_Literally_And_Never_Inject_Lines()
    {
        var escaped = @"user.slice/app.slice/app-idnet-my\x2dapp-1.scope";
        Assert.Contains("--path \"user.slice/app.slice/app-idnet-my\\\\x2dapp-1.scope\"", NetConfig.AppScopeRestoreInput([escaped])); // restore un-escapes \\ inside quotes → literal \x2d (iptables-save form)
        Assert.Contains("--path \"a\\\"b.scope\"", NetConfig.AppScopeRestoreInput(["a\"b.scope"]));
        Assert.Equal("*mangle\n-F IDNETAPPS\nCOMMIT\n", NetConfig.AppScopeRestoreInput(["evil.scope\n-A IDNETAPPS -j ACCEPT", ""])); // a user-creatable cgroup name must not smuggle lines into a root restore
    }

    [Fact]
    public void Scope_Restore_Commands_Feed_Both_Payloads_On_Stdin_Without_Flushing_Other_Chains()
    {
        var cmds = NetConfig.AppScopeRestoreCommands([Scope]);
        Assert.Equal(2, cmds.Count);
        Assert.Equal(new NetCommand("iptables-restore", "--noflush", Stdin: NetConfig.AppScopeRestoreInput([Scope])), cmds[0]);
        Assert.Equal(new NetCommand("ip6tables-restore", "--noflush", Stdin: NetConfig.AppScopeRestoreInput6([Scope])), cmds[1]);
        Assert.All(cmds, c => Assert.False(c.Quiet)); // a failed restore (scope vanished meanwhile) must surface so the caller rescans and retries
    }

    [Fact]
    public void App_Rule_At_97_Routes_The_App_Mark_To_The_Tunnel_Table_And_Deletes_By_Its_Selector()
    {
        Assert.Equal("rule add fwmark 0x4945 priority 97 lookup 200", NetConfig.AppTunnelDefaultCommand());
        Assert.Equal("rule del fwmark 0x4945 priority 97 lookup 200", NetConfig.AppTunnelDefaultDeleteCommand()); // never selector-less
    }

    [Fact]
    public void Tunnel_Route_Delete_Still_Removes_An_Older_Builds_Fwmark_Scoped_Form()
    {
        // Plan route-mode-selector: app mode never meets local exit any more, so no current build installs the fwmark-scoped /32 —
        // but a crash-recovered older build's one must still go. The delete names only to/priority/lookup (the kernel ignores
        // selectors a delete omits), so it matches both the plain form and the old fwmark form in the same slot.
        const string olderAppModeForm = "rule add to 198.51.100.7/32 fwmark 0x4945 priority 100 lookup 200";
        Assert.Equal("rule del to 198.51.100.7/32 priority 100 lookup 200", NetConfig.TunnelRouteDeleteCommand(Dest));
        Assert.DoesNotContain("fwmark", NetConfig.TunnelRouteDeleteCommand(Dest));
        Assert.Equal(NetConfig.TunnelRouteDeleteCommand(Dest).Replace("rule del ", ""), olderAppModeForm.Replace("rule add ", "").Replace("fwmark 0x4945 ", ""));
        Assert.Equal(NetConfig.TunnelRouteDeleteCommand(Dest).Replace("rule del ", ""), NetConfig.TunnelRouteCommand(Dest).Replace("rule add ", ""));
    }

    [Fact]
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
            new("ip", "rule del fwmark 0x4945 priority 97 lookup 200", Quiet: true),
            new("ip", "rule del fwmark 0x4945 priority 101 lookup 200", Quiet: true), // an older build's slot; the fwmark selector spares the advertised-subnet rules there
        };
        Assert.Equal(expected, NetConfig.AppModeTeardownCommands());
    }

    [Fact]
    public void Cleanup_Routing_Removes_The_New_And_The_Old_Slots() // crash recovery (`cleanup-routing` after kill -9) leaves no IDNETAPP* chain, no app rule, no LAN bypass, no direct carve-out
    {
        var cleanup = NetConfig.CleanupRoutingCommands();
        Assert.Equal(
        [
            .. NetConfig.AppModeTeardownCommands(),                                           // app rule at 97 and at the old 101
            new NetCommand("ip", "rule del priority 96", Quiet: true, UntilFails: true),     // LAN bypass — no CIDR is known after a crash
            new NetCommand("ip", "rule del priority 98", Quiet: true, UntilFails: true),     // direct /32s AND an older build's LAN bypass
        ], cleanup);
        Assert.Contains(cleanup, c => c.Arguments == "rule del fwmark 0x4945 priority 97 lookup 200");
        Assert.Contains(cleanup, c => c.Arguments == "rule del fwmark 0x4945 priority 101 lookup 200");
        Assert.All(cleanup, c => Assert.True(c.Quiet)); // cleanup never throws on a host that never ran app mode
    }

    [Fact]
    public void A_Drain_Stops_At_The_First_Failure_And_Never_Throws() =>
        NetConfig.RunAll([new NetCommand("idnet-no-such-tool", "rule del priority 96", Quiet: true, UntilFails: true)]); // the tool cannot run → one failed attempt, no loop, no throw

    [Fact]
    public void Running_A_Teardown_Without_The_Tools_Never_Throws() => NetConfig.RunAll(NetConfig.AppModeTeardownCommands()); // all Quiet: the tools are missing on the test host

    [Fact]
    public void Running_A_Required_Command_That_Cannot_Run_Throws_With_The_Command() =>
        Assert.Contains("idnet-no-such-tool --x", Assert.Throws<Exception>(() => NetConfig.RunAll([new NetCommand("idnet-no-such-tool", "--x")])).Message);

    [Fact]
    public void App_Mode_Off_Builders_Emit_Exactly_Todays_Commands() // nothing the empty-allowlist session runs mentions the app mark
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
        Assert.Equal(101, Rt.PrioTunnelSubnet); // the advertised-subnet slot is untouched (alone there since the app rule moved to 97)
    }
}
