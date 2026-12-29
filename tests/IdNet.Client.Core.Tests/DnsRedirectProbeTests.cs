using IdNet.Client.Platform;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan #171: the pure parsers behind the desktop redirect probes — the doctor's eyes for the shapes that make
/// DNS silent mid-session: no redirect at all, a redirect pointing at a stale port (the resolver rebound), the guard
/// dropping the redirected packets (the pre-#147 Linux shape), and the Windows adapter set that only partly follows
/// the override (adapter churn). The platforms stay 5-line capture + parse; ALL semantics live here.</summary>
public class DnsRedirectProbeTests
{
    private const string ChainOk =
        """
        -A IDNETDNS -m mark --mark 0x4944/0xffffffff -j RETURN
        -A IDNETDNS -d 100.64.0.0/10 -j RETURN
        -A IDNETDNS -p udp -m udp --dport 53 -j REDIRECT --to-ports 15353
        -A IDNETDNS -p tcp -m tcp --dport 53 -j REDIRECT --to-ports 15353
        """;

    // Verbatim `iptables -t nat -S` output (iptables 1.8.11 nf_tables) of what DnsRedirect.Install writes — the jump is
    // match-scoped and saved with its explicit -m module (#175: the probe used to ask for a bare "-A OUTPUT -j IDNETDNS"
    // the installer never creates, so a healthy redirect read as "OUTPUT jump MISSING" on every real host).
    private const string OutputJump = """
        -P OUTPUT ACCEPT
        -A OUTPUT -p udp -m udp --dport 53 -j IDNETDNS
        -A OUTPUT -p tcp -m tcp --dport 53 -j IDNETDNS
        """;

    private const string GuardWithLoopbackAllow = """
        -P IDNETGUARD DROP
        -A IDNETGUARD -o idnet0 -j ACCEPT
        -A IDNETGUARD -d 127.0.0.0/8 ! -o lo -j ACCEPT
        """;

    private const string GuardWithoutLoopbackAllow = """
        -P IDNETGUARD DROP
        -A IDNETGUARD -o idnet0 -j ACCEPT
        """;

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Healthy_Redirect_Points_At_The_Resolver_And_The_Guard_Allows_It()
    {
        var (present, points, toPort, allows, _) = LinuxProbe.AssessDnsRedirect(ChainOk, OutputJump, GuardWithLoopbackAllow, resolverPort: 15353);
        Assert.True(present);
        Assert.True(points);
        Assert.Equal(15353, toPort);
        Assert.True(allows); // the #147 twin is in place
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #175, the evidence shape: the REAL save-dialect jump (per-protocol, -m-inserted) must read as healthy —
    // the field runs showed "REDIRECT → :15353, OUTPUT jump MISSING" forever while DNS actually worked
    public void Linux_Real_Save_Dialect_Jump_Reports_Ok()
    {
        var (present, points, toPort, _, detail) = LinuxProbe.AssessDnsRedirect(ChainOk, OutputJump, null, resolverPort: 15353);
        Assert.True(present);
        Assert.True(points, detail);
        Assert.Equal(15353, toPort);
        Assert.Contains("OUTPUT jump ok", detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // the leniency by design: a bare jump an older installer left routes :53 into the chain too (it filters by
    // dport itself) — the probe asks "does OUTPUT send its DNS into the chain", not "in exactly which spelling"
    public void Linux_Bare_Jump_Still_Counts()
    {
        var bare = "-P OUTPUT ACCEPT\n-A OUTPUT -j IDNETDNS";
        Assert.True(LinuxProbe.AssessDnsRedirect(ChainOk, bare, null, 15353).PointsAtResolver);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Absent_Chain_Is_An_Explicit_No_Not_An_Error()
    {
        var (present, points, toPort, allows, detail) = LinuxProbe.AssessDnsRedirect(null, "-P OUTPUT ACCEPT", null, 15353);
        Assert.False(present);
        Assert.False(points);
        Assert.Null(toPort);
        Assert.True(allows);
        Assert.Contains("IDNETDNS", detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Redirect_On_A_Stale_Port_Does_Not_Point_At_The_Resolver()
    {
        // The resolver rebound on its ephemeral port but the chain still rewrites to :53 — the machine would answer
        // nothing on 53 (nothing listens) while the chain is "present and green-looking".
        var stale = ChainOk.Replace("--to-ports 15353", "--to-ports 53");
        var (present, points, toPort, _, detail) = LinuxProbe.AssessDnsRedirect(stale, OutputJump, null, resolverPort: 15353);
        Assert.True(present);
        Assert.False(points);
        Assert.Equal(53, toPort);
        Assert.Contains(":15353", detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Missing_Output_Jump_Breaks_The_Story_Even_With_A_Right_Port()
    {
        var (present, points, _, _, detail) = LinuxProbe.AssessDnsRedirect(ChainOk, "-P OUTPUT ACCEPT", null, 15353);
        Assert.True(present);
        Assert.False(points);
        Assert.Contains("MISSING", detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Guard_Without_The_Loopback_Accept_Is_The_Pre147_Silence()
    {
        // Chain healthy, resolver home — but the armed guard has no `-d 127.0.0.0/8 ... -j ACCEPT` twin, so it eats
        // the redirected :53 packets exactly like before #147 fixed it. The pointer itself is right (that is what
        // PointsAtResolver reports); the guard flag is the independent third failure shape.
        var (present, points, _, allows, detail) = LinuxProbe.AssessDnsRedirect(ChainOk, OutputJump, GuardWithoutLoopbackAllow, 15353);
        Assert.True(present);
        Assert.True(points);
        Assert.False(allows);
        Assert.Contains("#147", detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Unarmed_Guard_Allows()
    {
        // Guard not installed at all (-S fails → null) or an empty chain: nothing is allowed *in*, but nothing
        // blocks the redirect either — that is the no-guard mode, not a fault.
        Assert.True(LinuxProbe.AssessDnsRedirect(ChainOk, OutputJump, null, 15353).GuardAllowsRedirected);
        Assert.True(LinuxProbe.AssessDnsRedirect(ChainOk, OutputJump, "-P IDNETGUARD ACCEPT", 15353).GuardAllowsRedirected);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Windows_All_Carrying_Adapters_On_The_Marker_Point()
    {
        var adapters = new (string, IReadOnlyList<string>)[]
        {
            ("Wi-Fi", ["127.0.0.54"]),
            ("Ethernet", ["127.0.0.54"]),
            ("Bluetooth PAN", []), // no list = machine default, not a mismatch
        };
        var (present, points, toPort, allows, detail) = WinProbe.AssessDnsRedirect(adapters, "127.0.0.54");
        Assert.True(present);
        Assert.True(points);
        Assert.Null(toPort); // the adapter list carries no port — the mechanism has none
        Assert.True(allows);
        Assert.Contains("2 DNS-carrying", detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Windows_One_Stray_Adapter_Is_The_Churn_Gap()
    {
        // The shape from the field: override applied, a NIC (re)connected afterwards and kept the DHCP servers —
        // apps pinned to that interface keep asking the real DNS and bypass the tunnel's observation.
        var adapters = new (string, IReadOnlyList<string>)[]
        {
            ("Wi-Fi", ["127.0.0.54"]),
            ("vEthernet (Default Switch)", ["192.168.1.1"]),
        };
        var (present, points, _, _, detail) = WinProbe.AssessDnsRedirect(adapters, "127.0.0.54");
        Assert.True(present);
        Assert.False(points);
        Assert.Contains("vEthernet", detail);
        Assert.Contains("192.168.1.1", detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Windows_Nothing_Carrying_Is_Absent_Redirection()
    {
        var adapters = new (string, IReadOnlyList<string>)[] { ("Wi-Fi", []), ("Ethernet", []) };
        var (present, points, _, allows, _) = WinProbe.AssessDnsRedirect(adapters, "127.0.0.54");
        Assert.False(present);
        Assert.False(points);
        Assert.True(allows);
    }

    /// <summary>A platform family with no redirect to observe (macOS today): the interface default answers null — the
    /// doctor reads that as UNKNOWN, never as healthy — and the implementing classes keep compiling untouched.</summary>
    private sealed class NoProbePlatform : IClientDiagnostics
    {
        public string Name => "TestOS";

        public DiagProbeResult TunProbe() => new(true, "n/a");

        public DiagProbeResult RoutingProbe(TunnelRouting? active) => new(true, "n/a");

        public LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected) => null;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Platforms_Without_A_Probe_Answer_Null_Not_Healthy()
    {
        Assert.Null(((IClientDiagnostics)new NoProbePlatform()).DnsRedirectProbe("127.0.0.1", 15353)); // DIM members are interface members — reached through the interface
    }
}
