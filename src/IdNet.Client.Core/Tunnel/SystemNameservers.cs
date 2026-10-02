using System.Net;
using System.Net.Sockets;

namespace IdNet.Client.Tunnel;

/// <summary>Captures this machine's OWN upstream nameservers from /etc/resolv.conf at session start (plan
/// exit-node-domain-rules): the local forwarding resolver asks them exactly as the system would, so foreign DNS keeps
/// working while connected — no server is a DNS authority here. Loopback stub resolvers (systemd-resolved's 127.0.0.53)
/// work fine as marked upstream targets; mid-session churn applies on the next reconnect by design.</summary>
public static class SystemNameservers
{
    public const string ResolvConfPath = "/etc/resolv.conf";

    /// <summary>The machine's IPv4 nameserver entries in file order (deduped), or null when this platform has no
    /// resolv.conf / it is unreadable — the session then runs zone-only, exactly as before this feature. Best effort: never throws.</summary>
    public static IReadOnlyList<IPEndPoint>? Capture()
    {
        if (!OperatingSystem.IsLinux()) return null; // v1 is Linux only (macOS/Windows interception mechanisms are a later plan)
        try
        {
            var seen = new List<IPEndPoint>();
            foreach (var raw in File.ReadAllLines(ResolvConfPath))
            {
                var line = raw.Trim();
                if (!line.StartsWith("nameserver", StringComparison.OrdinalIgnoreCase)) continue; // skip search/domain/options/comments
                var host = line["nameserver".Length..].Trim().Split(' ', '\t').FirstOrDefault() ?? "";
                if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork) seen.Add(new IPEndPoint(ip, 53));
            }
            return seen.Count > 0 ? [.. seen.Distinct()] : null; // the mesh is IPv4-only — an AAAA stub would break the direct-UDP forwarder
        }
        catch { return null; } // missing/unreadable file — zone-only, as before this feature
    }
}
