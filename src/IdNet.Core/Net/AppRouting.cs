using System.Diagnostics;

namespace IdNet.Core.Net;

/// <summary>nftables + iptables glue for extended mode (per-app and per-domain mesh routing). App traffic is
/// marked by cgroup membership: the client moves matched processes into a leaf under
/// <c>/sys/fs/cgroup/idnet/</c> (<see cref="CgroupName"/>) and one static rule marks every socket whose cgroup's
/// first path component is that name — nftables has no PID matching, so per-app granularity rides on the cgroup.
/// Domain traffic is marked by destination IP: a dynamic <c>ipv4_addr</c> set filled (with TTLs) by the DNS
/// interceptor. Both marks route into table 200 via the fwmark rule installed by
/// <see cref="NetConfig.SetupExtendedRouting"/>. The command lists are pure and testable, like
/// <see cref="DnsRedirect"/>.</summary>
public static class AppRouting
{
    public const string Table = "idnet";
    public const string Chain = "idnet_app_mark";
    public const string DomainChain = "idnet_domain_mark";
    public const string SetDomainIps = "idnet_domain_ips";
    public const int Mark = 0x4950; // "IP" — app/domain traffic -> tunnel table
    /// <summary>Stamps the DNS interceptor's OWN upstream sockets so the system-DNS redirection chain lets them
    /// pass (excluded domains must resolve off-mesh). Never set on real application traffic.</summary>
    public const int InternalMark = 0x4951; // "IQ" — idnet-internal queries, exempt from DNS redirects
    public const int PrioAppMark = 98;   // below the nat OUTPUT hook (priority 100) so marks exist before REDIRECT sees them
    public const int PrioDomainMark = 97;
    public const string DnsRedirectChain = "IDNET_EXT_DNS";

    /// <summary>The cgroup directory name under /sys/fs/cgroup that holds the matched processes. The nft rule
    /// matches on it as path component level 1, so any depth below (the client uses a single leaf) is covered.</summary>
    public const string CgroupName = "idnet";

    // ---- app marking ---------------------------------------------------------------------

    /// <summary>The ordered nft argument strings that build the app-marking scaffolding (exposed for tests; no execution).</summary>
    internal static IReadOnlyList<string> SetupAppCommands() =>
    [
        $"add table inet {Table}",
        $"add chain inet {Table} {Chain} {{ type filter hook output priority {PrioAppMark}; }}",
        // nftables has no PID matching: mark every socket whose cgroup lives under /sys/fs/cgroup/idnet/...
        $"add rule inet {Table} {Chain} socket cgroupv2 level 1 \"{CgroupName}\" meta mark set {Mark}",
    ];

    public static void SetupAppMarking()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunNftQuiet(SetupAppCommands()[0]); // the table may already exist (domain setup ran first) — everything else below is strict
        foreach (var arguments in SetupAppCommands().Skip(1)) RunNft(arguments);
    }

    public static void TeardownAppMarking()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunNftQuiet($"delete table inet {Table}"); // removes the domain chain + set with it (one shared table)
    }

    // ---- domain IP marking -----------------------------------------------------------------

    /// <summary>The ordered nft argument strings that build the domain-IP scaffolding (exposed for tests; no execution).</summary>
    internal static IReadOnlyList<string> SetupDomainCommands() =>
    [
        $"add set inet {Table} {SetDomainIps} {{ type ipv4_addr; flags interval; }}",
        $"add chain inet {Table} {DomainChain} {{ type filter hook output priority {PrioDomainMark}; }}",
        $"add rule inet {Table} {DomainChain} ip daddr @{SetDomainIps} meta mark set {Mark}",
    ];

    public static void SetupDomainIpSet()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunNftQuiet($"add table inet {Table}"); // idempotent — the app setup (or a crash-recovery remnant) may have made it
        foreach (var arguments in SetupDomainCommands()) RunNft(arguments);
    }

    public static void AddDomainIp(string ip, int ttlSeconds)
    {
        if (!OperatingSystem.IsLinux()) return;
        // timeout = kernel-side TTL eviction: the element self-expires when its DNS record does.
        RunNftQuiet($"add element inet {Table} {SetDomainIps} {{ {ip} timeout {ttlSeconds}s }}");
    }

    public static void RemoveDomainIp(string ip)
    {
        if (!OperatingSystem.IsLinux()) return;
        RunNftQuiet($"delete element inet {Table} {SetDomainIps} {{ {ip} }}");
    }

    public static void FlushDomainIps()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunNftQuiet($"flush set inet {Table} {SetDomainIps}");
    }

    // ---- DNS redirection for marked traffic --------------------------------------------------

    /// <summary>The ordered iptables argument strings that fill <see cref="DnsRedirectChain"/> (exposed for tests; no execution).
    /// Only MARKED :53 traffic is redirected — unmarked queries keep whatever path the system-DNS chain gives them.</summary>
    internal static IReadOnlyList<string> DnsRedirectCommands(int interceptorPort) =>
    [
        $"-t nat -F {DnsRedirectChain}",
        $"-t nat -A {DnsRedirectChain} -d {ExitNode.OverlaySpace} -j RETURN", // the mesh's own DNS must never loop back into us
        $"-t nat -A {DnsRedirectChain} -m mark --mark {Mark} -p udp --dport 53 -j REDIRECT --to-ports {interceptorPort}",
        $"-t nat -A {DnsRedirectChain} -m mark --mark {Mark} -p tcp --dport 53 -j REDIRECT --to-ports {interceptorPort}",
    ];

    /// <summary>Install the redirection (Linux, needs CAP_NET_ADMIN). Throws with the failing command's stderr —
    /// the caller decides to log and continue. The OUTPUT jump is added only when absent; install this BEFORE
    /// <see cref="DnsRedirect"/> so marked queries reach us first.</summary>
    public static void InstallDnsRedirect(int interceptorPort)
    {
        if (!OperatingSystem.IsLinux()) return;
        RunIptables($"-t nat -N {DnsRedirectChain}", quiet: true); // idempotent create (flushed below either way)
        foreach (var arguments in DnsRedirectCommands(interceptorPort)) RunIptables(arguments, throwOnError: true);
        if (RunIptables($"-t nat -C OUTPUT -j {DnsRedirectChain}", quiet: true) != 0)
            RunIptables($"-t nat -A OUTPUT -j {DnsRedirectChain}");
    }

    public static void RemoveDnsRedirect()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunIptables($"-t nat -D OUTPUT -j {DnsRedirectChain}", quiet: true);
        RunIptables($"-t nat -F {DnsRedirectChain}", quiet: true);
        RunIptables($"-t nat -X {DnsRedirectChain}", quiet: true);
    }

    // ---- process helpers ---------------------------------------------------------------------

    private static void RunNft(string arguments)
    {
        var psi = new ProcessStartInfo("nft", arguments) { RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception($"`nft {arguments}` failed: {err.Trim()}");
    }

    private static void RunNftQuiet(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("nft", arguments) { RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            p.StandardError.ReadToEnd();
            p.WaitForExit();
        }
        catch { }
    }

    private static int RunIptables(string arguments, bool quiet = false, bool throwOnError = false)
    {
        try
        {
            var psi = new ProcessStartInfo("iptables", arguments) { RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (throwOnError && p.ExitCode != 0) throw new Exception($"`iptables {arguments}` failed: {err.Trim()}");
            return p.ExitCode;
        }
        catch when (!throwOnError) { return -1; }
    }
}
