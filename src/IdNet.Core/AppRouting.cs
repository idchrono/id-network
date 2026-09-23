using System.Diagnostics;

namespace IdNet.Core;

public static class AppRouting
{
    public const string Table = "idnet";
    public const string Chain = "idnet_app_mark";
    public const string SetPids = "idnet_app_pids";
    public const string SetDomainIps = "idnet_domain_ips";
    public const int Mark = 0x4950;
    public const int PrioAppMark = 98;
    public const int PrioDomainMark = 97;
    public const string DnsRedirectChain = "IDNET_EXT_DNS";

    public static void SetupAppMarking()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunNft($"add table inet {Table}");
        RunNft($"add chain inet {Table} {Chain} {{ type filter hook output priority {PrioAppMark}; }}");
        RunNft($"add set inet {Table} {SetPids} {{ type pid; flags dynamic; }}");
        RunNft($"add rule inet {Table} {Chain} meta pid @{SetPids} meta mark set {Mark}");
    }

    public static void TeardownAppMarking()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunNftQuiet($"delete table inet {Table}");
    }

    public static void UpdateAppPids(IEnumerable<int> pids)
    {
        if (!OperatingSystem.IsLinux()) return;
        var elements = string.Join(", ", pids);
        RunNftQuiet($"flush set inet {Table} {SetPids}");
        if (pids.Any())
            RunNftQuiet($"add element inet {Table} {SetPids} {{ {elements} }}");
    }

    public static void SetupDomainIpSet()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunNft($"add table inet {Table}");
        RunNft($"add set inet {Table} {SetDomainIps} {{ type ipv4_addr; flags interval; }}");
        var chainName = "idnet_domain_mark";
        RunNft($"add chain inet {Table} {chainName} {{ type filter hook output priority {PrioDomainMark}; }}");
        RunNft($"add rule inet {Table} {chainName} ip daddr @{SetDomainIps} meta mark set {Mark}");
    }

    public static void AddDomainIp(string ip, int ttlSeconds)
    {
        if (!OperatingSystem.IsLinux()) return;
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

    public static void InstallDnsRedirect(int interceptorPort)
    {
        if (!OperatingSystem.IsLinux()) return;
        RunIptables($"-t nat -N {DnsRedirectChain}", quiet: true);
        RunIptables($"-t nat -F {DnsRedirectChain}");
        RunIptables($"-t nat -A {DnsRedirectChain} -d {ExitNode.OverlaySpace} -j RETURN");
        RunIptables($"-t nat -A {DnsRedirectChain} -m mark --mark {Mark} -p udp --dport 53 -j REDIRECT --to-ports {interceptorPort}");
        RunIptables($"-t nat -A {DnsRedirectChain} -m mark --mark {Mark} -p tcp --dport 53 -j REDIRECT --to-ports {interceptorPort}");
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

    private static int RunIptables(string arguments, bool quiet = false)
    {
        try
        {
            var psi = new ProcessStartInfo("iptables", arguments) { RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode;
        }
        catch { return -1; }
    }
}
