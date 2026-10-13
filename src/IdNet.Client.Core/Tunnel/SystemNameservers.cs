using System.Net;
using System.Net.Sockets;
using IdNet.Core.Net;

namespace IdNet.Client.Tunnel;

/// <summary>Captures this machine's OWN upstream nameservers at session start (plan exit-node-domain-rules): the local
/// forwarding resolver asks them exactly as the system would, so foreign DNS keeps working while connected — no server is a
/// DNS authority here. Loopback stub resolvers (systemd-resolved's 127.0.0.53 on Linux, mDNSResponder's on macOS) work fine
/// as upstream targets; mid-session churn applies on the next reconnect by design.</summary>
public static class SystemNameservers
{
    public const string ResolvConfPath = "/etc/resolv.conf";

    /// <summary>Test hook: replaces where Capture() reads from (null in production) so integration tests can point a session's
    /// forwarding resolver at a scripted loopback upstream instead of this machine's real resolv.conf — which may not exist, or
    /// answer differently, on the CI box.</summary>
    internal static Func<IReadOnlyList<IPEndPoint>?>? UpstreamSourceOverride;

    /// <summary>The machine's IPv4 nameserver entries in file order (deduped), or null when this platform has no readable
    /// source / it is unreadable — the session then runs zone-only, exactly as before this feature. Best effort: never throws.</summary>
    public static IReadOnlyList<IPEndPoint>? Capture() => (UpstreamSourceOverride ?? RealCapture)();

    private static IReadOnlyList<IPEndPoint>? RealCapture()
    {
        if (OperatingSystem.IsWindows())
        {
            return WinDnsOverride.CaptureUpstreams(); // deduped union of every DNS-carrying adapter's servers (default-route adapter first) — read BEFORE any override is installed, so it IS the original lists
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return null;
        }

        try
        {
            var seen = new List<IPEndPoint>();
            foreach (var raw in File.ReadAllLines(ResolvConfPath))
            {
                ParseNameserverLine(raw, seen); // Linux: systemd-resolved's stub at 127.0.0.53; macOS: the same file mDNSResponder regenerates — on a stub host it lists exactly that loopback entry (the escapeNonLocal case)
            }

            return seen.Count > 0 ? [.. seen.Distinct()] : null; // the mesh is IPv4-only — an AAAA stub would break the direct-UDP forwarder
        }
        catch { return null; } // missing/unreadable file — zone-only, as before this feature
    }

    /// <summary>One resolv.conf line → its nameserver entry (pure; shared by Linux and macOS). Non-nameserver lines
    /// (search/domain/options/comments) are skipped.</summary>
    internal static void ParseNameserverLine(string raw, List<IPEndPoint> seen)
    {
        var line = raw.Trim();
        if (!line.StartsWith("nameserver", StringComparison.OrdinalIgnoreCase))
        {
            return; // skip search/domain/options/comments
        }

        var host = line["nameserver".Length..].Trim().Split(' ', '\t').FirstOrDefault() ?? "";
        if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
        {
            seen.Add(new IPEndPoint(ip, 53));
        }
    }
}
