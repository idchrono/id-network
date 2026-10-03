using IdNet.Core.Mesh;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The IDNETDNS nat chain's command lists (plan exit-node-domain-rules): pure data, asserted here — the
/// execution itself needs CAP_NET_ADMIN and is covered by hand. The ordering IS the behavior: flush first so a stale
/// run converges, then the two loop-avoidance RETURNs BEFORE any REDIRECT can see a packet.</summary>
public class DnsRedirectCommandsTests
{
    [Fact]
    public void Install_Flushes_Then_Returns_Marked_Sockets_Before_Any_Redirect()
    {
        var cmds = DnsRedirect.InstallCommands(5353);

        Assert.Equal(new[]
        {
            $"-t nat -F {DnsRedirect.Chain}", // flush first: re-install over a crashed run converges on the same rules
            $"-t nat -A {DnsRedirect.Chain} -m mark --mark 0x{MeshNode.SocketMark:x}/0xffffffff -j RETURN", // idnet's own marked sockets escape — no loop
            $"-t nat -A {DnsRedirect.Chain} -d {ExitNode.OverlaySpace} -j RETURN", // the resolver's upstream queries (overlay IPs) pass through un-redirected
            "-t nat -A IDNETDNS -p udp --dport 53 -j REDIRECT --to-ports 5353",
            "-t nat -A IDNETDNS -p tcp --dport 53 -j REDIRECT --to-ports 5353",
        }, cmds);

        // The mark rule must precede every REDIRECT: a marked upstream query that hit the redirect first would bounce back into this machine's own DNS.
        var list = cmds.ToList();
        Assert.True(list.IndexOf($"-t nat -A {DnsRedirect.Chain} -m mark --mark 0x{MeshNode.SocketMark:x}/0xffffffff -j RETURN") < list.FindIndex(c => c.Contains("REDIRECT")));
    }

    [Fact]
    public void Stub_Upstreams_Get_A_Non_Loopback_Escape_Before_The_Redirects()
    {
        // When the captured upstreams are the OS's own stub (systemd-resolved 127.0.0.53), that daemon is ALSO a local
        // udp/53 sender: its queries toward real DNS must escape, or they bounce back into this machine and it can never
        // reach the internet while we observe — every forwarded query would loop forever (seen live on Ubuntu).
        var cmds = DnsRedirect.InstallCommands(15353, escapeNonLocal: true);

        Assert.Contains("-t nat -A IDNETDNS ! -d 127.0.0.0/8 -j RETURN", cmds);
        // ...and it must sit BEFORE any REDIRECT can see a packet (ordering IS the behavior):
        var list = cmds.ToList();
        Assert.True(list.IndexOf("-t nat -A IDNETDNS ! -d 127.0.0.0/8 -j RETURN") < list.FindIndex(c => c.Contains("REDIRECT")));

        // Non-stub machines keep today's semantics: no escape rule, everything on dport-53 is observed.
        Assert.DoesNotContain("-t nat -A IDNETDNS ! -d 127.0.0.0/8 -j RETURN", DnsRedirect.InstallCommands(15353));
    }

    [Fact]
    public void Output_Jumps_Cover_Udp_And_Tcp_53() =>
        Assert.Equal(new[] { "-p udp --dport 53 -j IDNETDNS", "-p tcp --dport 53 -j IDNETDNS" }, DnsRedirect.OutputJumps());

    [Fact]
    public void Teardown_Removes_Jumps_Flushes_And_Deletes_The_Chain() =>
        Assert.Equal(new[]
        {
            $"-t nat -D OUTPUT -p udp --dport 53 -j {DnsRedirect.Chain}",
            $"-t nat -D OUTPUT -p tcp --dport 53 -j {DnsRedirect.Chain}",
            $"-t nat -F {DnsRedirect.Chain}",
            $"-t nat -X {DnsRedirect.Chain}",
        }, DnsRedirect.TeardownCommands());
}
