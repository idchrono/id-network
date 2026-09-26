using System.Net;
using System.Net.Sockets;

namespace IdNet.Core.Net;

/// <summary>The host's system DNS configuration (/etc/resolv.conf) — extended mode resolves excluded and
/// non-matching domains through it, off-mesh. Best-effort: a missing or empty file falls back to a public
/// resolver so interception never dead-ends.</summary>
public static class SystemDns
{
    public const string DefaultPath = "/etc/resolv.conf";

    /// <summary>The IPv4 nameservers from resolv.conf, in order and de-duplicated (max 4). Falls back to
    /// 1.1.1.1:53 when the file is unreadable or carries no usable entry.</summary>
    public static IReadOnlyList<IPEndPoint> Nameservers(string? path = null)
    {
        path ??= DefaultPath;
        var result = new List<IPEndPoint>();
        try
        {
            foreach (var raw in File.ReadAllLines(path))
            {
                var parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !string.Equals(parts[0], "nameserver", StringComparison.OrdinalIgnoreCase)) continue;
                // tolerate a trailing inline comment on the address field
                string host = parts[1];
                int hash = host.IndexOf('#');
                if (hash >= 0) host = host[..hash].Trim();
                if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                    result.Add(new IPEndPoint(ip, 53));
            }
        }
        catch { /* fall through to the fallback */ }
        return result.Count > 0 ? [.. result.Distinct().Take(4)] : [new IPEndPoint(IPAddress.Parse("1.1.1.1"), 53)];
    }
}
