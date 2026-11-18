using System.Net;
using System.Net.Sockets;
using IdNet.Core.Install;
using IdNet.Core.Mesh;

namespace IdNet.Core.Net;

/// <summary>The Linux leak guard (plan leak-guard-desktop): a named filter chain <see cref="Chain"/> jumped to from
/// OUTPUT (and its v6 twin <see cref="ChainV6"/> in ip6tables) that drops the host's own internet egress unless it
/// matches the allow-list — the tunnel interface, loopback, the LANs, DHCP/broadcast/multicast, and everything idnet
/// itself sends (its sockets carry <see cref="MeshNode.SocketMark"/>, the same exemption <see cref="DnsRedirect"/>
/// returns on, plus belt-and-braces per-address allows for the server and pinned DoH providers so raw probes from the
/// guarded process pass even unmarked). INPUT is never touched: the machine stays reachable FROM the LAN, and replies
/// to LAN hosts are LAN-destination egress. Unlike routing, the DROP survives the death of the tunnel — that IS the
/// point: it is installed while the connect desire stands, so a crashed session leaves the block in place, not a
/// physical default route.
/// <para/>The idiom is <see cref="DnsRedirect"/>'s exactly: create-if-absent + flush + refill converges over a crashed
/// run's leftovers, the jump is added only when absent, teardown is best-effort and never throws. The command lists are
/// pure and testable (no execution); only <see cref="Install"/> shells out, and only as root.</summary>
public static class LeakGuard
{
    /// <summary>The v4 chain (filter/OUTPUT) — grep-friendly, sibling of IDNETDNS/IDNETAPP.</summary>
    public const string Chain = "IDNETGUARD";

    /// <summary>The v6 twin (ip6tables, filter/OUTPUT). One name keeps the leftovers-probe honest for both families.</summary>
    public const string ChainV6 = "IDNETGUARD6";

    /// <summary>The BOUNDED xtables lock wait of the availability fallback (#245): a bare <c>-w</c> waits forever for
    /// the lock, so a stuck holder (firewalld, an iptables-restore loop) used to hang Connect indefinitely. 5 s is the
    /// spec's floor (5–10): a healthy concurrent holder releases long before, a stuck one must not park the caller.</summary>
    internal const int LockWaitSeconds = 5;

    /// <summary>The availability probes (exposed for tests; no execution): a bare rule dump first, then the same with
    /// the bounded <c>-w</c> lock wait — never the bare <c>-w</c> (#245).</summary>
    internal static IReadOnlyList<string> AvailabilityProbes() =>
    [
        "-S OUTPUT",
        $"-w {LockWaitSeconds} -S OUTPUT",
    ];

    /// <summary>Shared bounded runner for every iptables/ip6tables spawn (#245). 10 s comfortably covers the worst
    /// probe (the fallback's own <c>-w</c> caps its lock wait) and the millisecond-scale rule commands.</summary>
    private static readonly ProcessRunner Runner = new();

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Install (or re-converge) the guard from <paramref name="policy"/>. Throws with the failing command's
    /// stderr when the v4 half fails; the v6 half is skipped (never fatal) when ip6tables is absent — the host simply
    /// has no v6 stack to guard.</summary>
    public static void Install(GuardPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("the Linux leak guard needs Linux (iptables) — run it on a Linux host");
        }

        var available = false;
        string? lastProbeFailure = null;
        foreach (var probe in AvailabilityProbes())
        {
            (var probeExit, lastProbeFailure) = RunProbe("iptables", probe);
            if (probeExit == 0)
            {
                available = true;
                break;
            }
        }

        if (!available)
        {
            throw new Exception(AvailabilityUnavailableMessage(lastProbeFailure));
        }

        if (RunQuiet("iptables", $"-N {Chain}") != 0) { /* exists — flushed and refilled below */ }
        foreach (var arguments in InstallCommands(policy))
        {
            RunOrThrow("iptables", arguments);
        }

        if (RunQuiet("iptables", $"-C OUTPUT -j {Chain}") != 0)
        {
            RunOrThrow("iptables", $"-A OUTPUT -j {Chain}"); // jump once, idempotently
        }

        if (policy.IncludeIpv6 && HasIp6Tables())
        {
            if (RunQuiet("ip6tables", $"-N {ChainV6}") != 0) { /* exists — flushed and refilled below */ }
            foreach (var arguments in InstallCommandsV6(policy))
            {
                RunOrThrow("ip6tables", arguments);
            }

            if (RunQuiet("ip6tables", $"-C OUTPUT -j {ChainV6}") != 0)
            {
                RunOrThrow("ip6tables", $"-A OUTPUT -j {ChainV6}");
            }
        }
    }

    /// <summary>Best-effort removal — explicit Disconnect and the crash drain (<c>cleanup-routing</c>). Never throws;
    /// absent chains (never installed, already removed) are the expected case.</summary>
    public static void Remove()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        foreach (var arguments in TeardownCommands())
        {
            RunQuiet("iptables", arguments);
        }

        foreach (var arguments in TeardownCommandsV6())
        {
            RunQuiet("ip6tables", arguments);
        }
    }

    /// <summary>True when the guard's jump is live in OUTPUT (the cheap installed-ness the lifecycle mirrors into the
    /// status; the doctor's parser refines this into a full verdict). A probe, never a mutation.</summary>
    public static bool IsInstalled() => OperatingSystem.IsLinux() && RunQuiet("iptables", $"-C OUTPUT -j {Chain}") == 0;

    /// <summary>The ordered iptables arguments that fill <see cref="Chain"/> (exposed for tests; no execution). The chain
    /// is flushed first, so re-installing over a stale/crashed run converges on exactly these rules. Order is
    /// load-bearing: every allow first, the catch-all DROP last — iptables evaluates top-down, and the tunnel-interface
    /// ACCEPT is what keeps a working session working while the block stands.</summary>
    internal static IReadOnlyList<string> InstallCommands(GuardPolicy policy)
    {
        var v4 = policy.LanCidrs.Where(IsV4).ToList();
        var servers = policy.ServerAddresses.Where(IsV4).ToList();
        var doh = (policy.DoHAddresses ?? []).Where(IsV4).ToList();
        var rules = new List<string>
        {
            $"-t filter -F {Chain}",
        };
        if (policy.TunnelInterface is { Length: > 0 } tun)
        {
            rules.Add($"-t filter -A {Chain} -o {tun} -j ACCEPT"); // the session's own path — the tunnel passes while the guard stands
        }

        rules.Add($"-t filter -A {Chain} -o lo -j ACCEPT");
        rules.Add($"-t filter -A {Chain} -d 127.0.0.0/8 ! -o lo -j ACCEPT"); // dns-forwarding (plan #135): IDNETDNS's REDIRECT lands on 127.0.0.1:port while filter/OUTPUT still sees the physical NIC as oif, so `-o lo` above never matches the rewritten query — without this it hits the DROP (issue #147); `! -o lo` leaves the unchanged lo path (127.0.0.53 stubs) to the rule above
        foreach (var cidr in v4)
        {
            rules.Add($"-t filter -A {Chain} -d {cidr} -j ACCEPT"); // LAN (directly-connected ∪ LocalSubnets)
        }

        rules.Add($"-t filter -A {Chain} -d 255.255.255.255/32 -j ACCEPT");
        rules.Add($"-t filter -A {Chain} -d 224.0.0.0/4 -j ACCEPT");
        rules.Add($"-t filter -A {Chain} -p udp --sport 67 --dport 68 -j ACCEPT"); // DHCP lease renewal
        rules.Add($"-t filter -A {Chain} -m mark --mark 0x{MeshNode.SocketMark:x}/0xffffffff -j ACCEPT"); // idnet's own sockets (the DnsRedirect exemption)
        foreach (var ip in servers)
        {
            rules.Add($"-t filter -A {Chain} -d {ip} -p tcp --dport {policy.ControlTcpPort} -j ACCEPT");
            rules.Add($"-t filter -A {Chain} -d {ip} -p udp --dport {policy.ControlUdpPort} -j ACCEPT");
        }

        foreach (var ip in doh)
        {
            rules.Add($"-t filter -A {Chain} -d {ip} -p tcp --dport 443 -j ACCEPT"); // pinned DoH egress stays reachable
        }

        foreach (var (addr, port) in (policy.PlainDnsAddresses ?? []).Where(x => IsV4(x.Address)).Distinct())
        {
            rules.Add($"-t filter -A {Chain} -d {addr} -p udp --dport {port} -j ACCEPT"); // plain DNS forwarder (plan dns-forwarding #135): the query rides UDP…
            rules.Add($"-t filter -A {Chain} -d {addr} -p tcp --dport {port} -j ACCEPT"); // …and TCP answers the truncated ones
        }

        rules.Add($"-t filter -A {Chain} -j DROP"); // everything else: the internet is NOT reachable while the guard stands
        return rules;
    }

    /// <summary>The v6 twin of <see cref="InstallCommands"/> for ip6tables (exposed for tests; no execution). LAN
    /// link-local + configured v6 prefixes + multicast stay; everything else drops.</summary>
    internal static IReadOnlyList<string> InstallCommandsV6(GuardPolicy policy)
    {
        var v6 = policy.LanCidrs.Where(IsV6).ToList();
        var servers = policy.ServerAddresses.Where(IsV6).ToList();
        var doh = (policy.DoHAddresses ?? []).Where(IsV6).ToList();
        var rules = new List<string>
        {
            $"-t filter -F {ChainV6}",
        };
        if (policy.TunnelInterface is { Length: > 0 } tun)
        {
            rules.Add($"-t filter -A {ChainV6} -o {tun} -j ACCEPT");
        }

        rules.Add($"-t filter -A {ChainV6} -o lo -j ACCEPT");
        rules.Add($"-t filter -A {ChainV6} -d fe80::/10 -j ACCEPT"); // link-local: ND, RA, mDNS/DNS-SD backbones
        foreach (var cidr in v6)
        {
            rules.Add($"-t filter -A {ChainV6} -d {cidr} -j ACCEPT");
        }

        rules.Add($"-t filter -A {ChainV6} -d ff00::/8 -j ACCEPT");
        rules.Add($"-t filter -A {ChainV6} -m mark --mark 0x{MeshNode.SocketMark:x}/0xffffffff -j ACCEPT");
        foreach (var ip in servers)
        {
            rules.Add($"-t filter -A {ChainV6} -d {ip} -p tcp --dport {policy.ControlTcpPort} -j ACCEPT");
            rules.Add($"-t filter -A {ChainV6} -d {ip} -p udp --dport {policy.ControlUdpPort} -j ACCEPT");
        }

        foreach (var ip in doh)
        {
            rules.Add($"-t filter -A {ChainV6} -d {ip} -p tcp --dport 443 -j ACCEPT");
        }

        foreach (var (addr, port) in (policy.PlainDnsAddresses ?? []).Where(x => IsV6(x.Address)).Distinct())
        {
            rules.Add($"-t filter -A {ChainV6} -d {addr} -p udp --dport {port} -j ACCEPT"); // plain forwarder, both transports (plan dns-forwarding #135)
            rules.Add($"-t filter -A {ChainV6} -d {addr} -p tcp --dport {port} -j ACCEPT");
        }

        rules.Add($"-t filter -A {ChainV6} -j DROP");
        return rules;
    }

    /// <summary>The ordered teardown for <see cref="Remove"/> (exposed for tests; no execution): jump out first, then
    /// flush + delete — the order that never strands a jump into a removed chain.</summary>
    internal static IReadOnlyList<string> TeardownCommands() =>
    [
        $"-t filter -D OUTPUT -j {Chain}",
        $"-t filter -F {Chain}",
        $"-t filter -X {Chain}",
    ];

    /// <summary>Its v6 twin (exposed for tests; no execution).</summary>
    internal static IReadOnlyList<string> TeardownCommandsV6() =>
    [
        $"-t filter -D OUTPUT -j {ChainV6}",
        $"-t filter -F {ChainV6}",
        $"-t filter -X {ChainV6}",
    ];

    private static bool IsV4(string cidr) => IPAddress.TryParse(cidr, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
        || (cidr.IndexOf('/') > 0 && IPAddress.TryParse(cidr[..cidr.IndexOf('/')], out var net) && net.AddressFamily == AddressFamily.InterNetwork);

    private static bool IsV6(string cidr) => (IPAddress.TryParse(cidr, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
        || (cidr.IndexOf('/') > 0 && IPAddress.TryParse(cidr[..cidr.IndexOf('/')], out var net) && net.AddressFamily == AddressFamily.InterNetworkV6);

    private static bool HasIp6Tables() => AvailabilityProbes().Any(probe => RunQuiet("ip6tables", probe) == 0);

    private static void RunOrThrow(string program, string arguments)
    {
        ProcessResult result;
        try
        {
            result = Runner.Run(program, ProcessRunner.SplitArguments(arguments), CommandTimeout);
        }
        catch (Exception ex) { throw new Exception($"`{program} {arguments}` failed: {ex.Message}"); } // e.g. iptables not installed, or a #245 timeout — the message names the hung command and the bound
        if (result.ExitCode != 0)
        {
            throw new Exception($"`{program} {arguments}` failed: {result.StandardError.Trim()}");
        }
    }

    private static int RunQuiet(string program, string arguments) => RunProbe(program, arguments).ExitCode; // swallow-to--1 for every caller that only asks "did it work"

    /// <summary>One availability probe with the failure kept (#245 review): the exit code plus why it failed — the
    /// probe's stderr, an exit note when it printed nothing, or the exception message when the run itself failed (a
    /// missing tool, a #245 timeout naming the command and its bound). That detail is what turns the generic
    /// "is iptables installed and are we root?" into the xtables-lock scenario's real reason.</summary>
    private static (int ExitCode, string? Failure) RunProbe(string program, string arguments)
    {
        try
        {
            var result = Runner.Run(program, ProcessRunner.SplitArguments(arguments), CommandTimeout);
            if (result.ExitCode == 0)
            {
                return (0, null);
            }

            var detail = result.StandardError.Trim();
            return (result.ExitCode, detail.Length > 0 ? detail : $"exit {result.ExitCode}");
        }
        catch (Exception ex)
        {
            return (-1, ex.Message); // a #245 timeout is a failed probe, same as a missing tool — the caller moves on
        }
    }

    /// <summary>The thrown message when every availability probe failed (#245 review): the generic hint plus the LAST
    /// probe's failure detail, so the bounded <c>-w</c> lock-wait expiry reads as itself, not as a missing tool.
    /// Internal and pure — pinned by <c>LeakGuardLinuxTests</c> without root.</summary>
    internal static string AvailabilityUnavailableMessage(string? lastProbeFailure)
        => "`iptables` is unavailable — cannot install the leak guard (is iptables installed and are we root?)"
           + (string.IsNullOrWhiteSpace(lastProbeFailure) ? "" : $" — last probe: {lastProbeFailure}");
}

/// <summary>The shape of one guard installation (plan leak-guard-desktop) — immutable data the platform builders turn
/// into command lines / config blocks, so tests pin the exact allow-list off-host. Lives beside its Linux builder
/// because the OS layers below <c>IdNet.Client.Core</c> consume it too (the dependency runs the other way); the seam
/// <see cref="Client.Platform.ILeakGuard"/> speaks this type. <paramref name="LanCidrs"/> arrives as the union of the
/// directly-connected subnets (computed by the caller from the host's interfaces at install time) and the configured
/// <c>LocalSubnets</c> — the same LAN truth the tunnel's LAN-bypass routing uses, which is exactly what the guard must
/// keep working while everything else is blocked.</summary>
/// <param name="TunnelInterface">The live session's TUN interface name, or null before any session exists — during the
/// dial itself idnet's own traffic rides the exempt path (mark / program / server table), not the interface one.</param>
/// <param name="ServerAddresses">The profile's server control addresses, NUMERIC (resolution is the caller's job — no
/// hostname ever reaches a firewall rule). The Darwin exemption (a pf table) needs them; Linux/Windows accept these
/// too as belt-and-braces alongside their own-socket exemption.</param>
/// <param name="ControlTcpPort">The profile's control TCP port (the server address + this port stays reachable).</param>
/// <param name="ControlUdpPort">The profile's data-plane UDP port.</param>
/// <param name="DoHAddresses">Pinned DoH provider addresses (numeric) when the session runs dns-forwarding DNS — they must
/// stay reachable for DNS resolution, or the guard silently degrades DNS. Null/empty = nothing to exempt.</param>
/// <param name="LanCidrs">LAN prefixes (v4 and/or v6 strings) that must keep passing: directly-connected subnets ∪
/// routing.json <c>LocalSubnets</c>.</param>
/// <param name="IncludeIpv6">Guard the v6 egress too (the platform skips the v6 half only where the stack has no v6).</param>
public sealed record GuardPolicy(
    string? TunnelInterface,
    IReadOnlyList<string> ServerAddresses,
    int ControlTcpPort,
    int ControlUdpPort,
    IReadOnlyList<string>? DoHAddresses,
    IReadOnlyList<string> LanCidrs,
    bool IncludeIpv6 = true,
    // The plain DNS forwarders of a mixed list (plan dns-forwarding #135): numeric entry + its port, each needing BOTH
    // the udp (the query) and the tcp (the truncated reply) allow beside the DoH tcp/443 exemptions.
    IReadOnlyList<(string Address, int Port)>? PlainDnsAddresses = null);
