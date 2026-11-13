using System.Net.NetworkInformation;
using IdNet.Client.Platform;
using IdNet.Core.Dns;

namespace IdNet.Client.Windows;

/// <summary>The machine's current system DNS servers (plan system-dns #167): the DNS servers configured on UP
/// interfaces via the managed <see cref="NetworkInterface"/> view — no helper process, so no cache needed. The grammar
/// filter does the honest work: loopback out (which drops the live-session adapter-override marker aliases
/// 127.0.0.54–58 while a dns-forwarding session runs — there the detection reads "not detected" and the UI says so),
/// <c>0.0.0.0</c> out, IPv6 out. NEVER throws — enumeration or per-NIC failures read as "not detected".</summary>
public static class WindowsSystemDns
{
    /// <summary>Production entry point: enumerate the NICs (failures swallowed into empty) and <see cref="Filter"/> them.</summary>
    public static IReadOnlyList<SystemDnsServer> Detect()
    {
        var interfaces = new List<(string Name, bool IsUp, IEnumerable<string> Addresses)>();
        NetworkInterface[] nics;
        try
        {
            nics = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception e)
        {
            AppLog.Debug($"system-dns: interface enumeration failed: {e.Message}");
            return [];
        }

        foreach (var nic in nics)
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue; // a down link answers no DNS question — its configured servers are not in play
            }

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            var addresses = new List<string>();
            try
            {
                addresses.AddRange(nic.GetIPProperties().DnsAddresses.Select(a => a.ToString()));
            }
            catch (Exception e)
            {
                AppLog.Debug($"system-dns: {nic.Name} properties unavailable: {e.Message}"); // NIC torn down mid-enumeration — no servers from it
            }

            interfaces.Add((nic.Name, true, addresses));
        }

        return Filter(interfaces);
    }

    /// <summary>The pure filter the unit tests drive: up interfaces only, IPv4-only grammar filter, global dedupe in
    /// order, source = interface name.</summary>
    public static IReadOnlyList<SystemDnsServer> Filter(IEnumerable<(string Name, bool IsUp, IEnumerable<string> Addresses)> interfaces)
    {
        var list = new List<SystemDnsServer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, isUp, addresses) in interfaces)
        {
            if (!isUp)
            {
                continue;
            }

            foreach (var raw in addresses)
            {
                var address = raw.Trim();
                if (DnsForwarderGrammar.TryParseEntry(address, out var kind, out _) && kind == DnsEntryKind.Plain && seen.Add(address))
                {
                    list.Add(new SystemDnsServer(address, name));
                }
            }
        }

        return list;
    }
}
