using System.Globalization;
using System.Net;
using IdNet.Core.Net;

namespace IdNet.Core.Dns;

/// <summary>What transport a forwarder-list entry carries (plan dns-forwarding #135): <see cref="DoH"/> is a preset name or
/// an http(s) URL (resolved through <see cref="DohProviders"/>), <see cref="Plain"/> is a numeric <c>IPv4[:port]</c> server
/// dialed over UDP (with TCP on truncation) straight out of the machine. <see cref="System"/> (plan system-dns #167) is the
/// <c>system</c> alias — no transport of its own: the engine expands it at connect into the machine's current
/// <c>DetectSystemDns()</c> servers as plain entries (an alias, never dialed as written).</summary>
public enum DnsEntryKind
{
    DoH,
    Plain,
    System,
}

/// <summary>The one grammar a DNS forwarder entry is validated and classified with (plan dns-forwarding #135), shared VERBATIM
/// by every door that accepts the list — <c>RoutingSettings.SetDns</c> (and its load filter), the desktop API and the web UI —
/// so a rejected entry is described identically everywhere. Accepted: preset names, the <c>system</c> alias (plan
/// system-dns #167 — expanded at connect into the machine's own DNS servers), absolute <c>https</c> URLs, absolute
/// <c>http</c> URLs whose host is a private destination (plan #221 — cleartext DoH is for the LAN/overlay, never the
/// open internet; <see cref="IpPrivacy"/> is the table), and numeric <c>IPv4[:port]</c> (port 1–65535, default 53).
/// Rejected: hostnames (a plain server is dialed by number — DNS can't be used to find DNS), anything loopback-unspecified
/// (<c>127.0.0.0/8</c> — the resolver itself listens there, forwarding there is a loop; <c>0.0.0.0</c>), IPv6 in any spelling,
/// out-of-range ports, and <c>http</c> URLs to any non-private host (public IP literal or hostname alike).</summary>
public static class DnsForwarderGrammar
{
    /// <summary>The plain DNS port an entry without <c>:port</c> is dialed at.</summary>
    public const int DefaultPlainPort = 53;

    /// <summary>The shared rejection text — the entry quoted verbatim, every accepted form named. The exact string is
    /// part of the contract (settings, API 400s and the UI validation message reproduce it; task 13; <c>system</c> joined
    /// with plan system-dns #167 — the UI mirror in Web/ui/src/utils.ts and its vitest pin change together with it).</summary>
    public static string Error(string? entry) =>
        $"unknown DNS forwarder '{entry}' — use cloudflare, google, adguard, system, an https URL (http only for a LAN/private address) or an IPv4 address (optionally with :port)";

    /// <summary>True when <paramref name="entry"/> is any accepted form — the load-filter / validation one-liner.</summary>
    public static bool IsEntry(string? entry) => TryParseEntry(entry, out _, out _);

    /// <summary>Classifies and parses an entry: kind + canonical endpoint URL for DoH entries (preset resolved), parsed
    /// <see cref="IPEndPoint"/> for plain ones, <see cref="DnsEntryKind.System"/> with a null endpoint for the
    /// <c>system</c> alias (the engine resolves it at connect — the grammar only accepts it). Null out params when
    /// rejected; the caller reports with <see cref="Error"/>. Entries arrive trimmed from the settings; extra
    /// whitespace is tolerated here too.</summary>
    public static bool TryParseEntry(string? entry, out DnsEntryKind kind, out IPEndPoint? plain)
    {
        kind = DnsEntryKind.DoH;
        plain = null;
        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        var v = entry.Trim();
        switch (v.ToLowerInvariant())
        {
            case "cloudflare":
            case "google":
            case "adguard":
                return true; // DoH preset — DohProviders.Resolve maps it to its endpoint
            case "system":
                kind = DnsEntryKind.System; // plan system-dns #167: the alias — no endpoint of its own to parse
                return true;
        }

        // Plain first (a bare dotted quad or IPv4:port), then a scheme URL; anything else is rejected. A colon may equally
        // be IPv6 (rejected), a bare "1.2.3.4:"/"1.2.3.4:99999" (rejected) or the ':' of a scheme (DoH).
        if (TryPlain(v, out plain))
        {
            kind = DnsEntryKind.Plain;
            return true;
        }

        return IsUrl(v);
    }

    /// <summary>The DoH endpoint an accepted DoH entry speaks (null for plain/invalid) — what the engine's resolver
    /// pre-bakes; presets map through <see cref="DohProviders.Resolve"/>.</summary>
    public static string? ResolveEntry(string? entry)
    {
        if (!TryParseEntry(entry, out var kind, out _) || kind != DnsEntryKind.DoH)
        {
            return null;
        }

        return DohProviders.Resolve(entry);
    }

    private static bool IsUrl(string v) =>
        Uri.TryCreate(v, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || IsPrivateHttpUrl(u));

    /// <summary>Plan #221: cleartext DoH fits inside the local network only — an <c>http</c> URL passes when its host is
    /// a private destination per <see cref="IpPrivacy"/> (a LAN resolver, or a DoH server on the mesh overlay).
    /// Hostnames never qualify: nothing is resolved and no hostname is trusted over cleartext.</summary>
    private static bool IsPrivateHttpUrl(Uri u) => u.Scheme == Uri.UriSchemeHttp && IpPrivacy.IsPrivateHost(u.Host);

    /// <summary>The one rejected class the pre-#221 grammar accepted: a well-formed absolute <c>http</c> URL whose host is
    /// not a private destination. Lets the settings load filter tell "never was valid" (silent garbage drop, as today)
    /// from "was stored valid and the rule has since narrowed" (drop plus one Warn naming it) — the entry itself is
    /// reported with <see cref="Error"/> like every other rejection.</summary>
    public static bool IsNonPrivateHttpEntry(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        return Uri.TryCreate(entry.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttp && !IpPrivacy.IsPrivateHost(u.Host);
    }

    /// <summary><c>IPv4[:port]</c> — dotted-quad only (IPv6 in any spelling and the abbreviated <c>10.1</c> forms of
    /// <see cref="IPAddress.TryParse(string)"/> are out), no loopback, no <c>0.0.0.0</c>, port default 53 and 1–65535;
    /// a trailing bare colon ("1.2.3.4:") is a typo, not a port.</summary>
    private static bool TryPlain(string v, out IPEndPoint? endpoint)
    {
        endpoint = null;
        var ci = v.IndexOf(':');
        var host = ci < 0 ? v : v[..ci];
        var rest = ci < 0 ? null : v[(ci + 1)..];
        if (!TryDottedIPv4(host, out var ip))
        {
            return false; // IPv6 (any spelling), a hostname, or garbage
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any))
        {
            return false; // the forwarder must not be the machine's own resolver (127.0.0.0/8) or the unspecified address
        }

        var port = DefaultPlainPort;
        if (rest is not null && (rest.Length == 0 || !int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > ushort.MaxValue))
        {
            return false; // "", "99999", "-1", "abc"
        }

        endpoint = new IPEndPoint(ip, port);
        return true;
    }

    /// <summary>Strict dotted-quad: four plain-decimal 0–255 octets — what a dial-by-number DNS server address is.</summary>
    private static bool TryDottedIPv4(string host, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPAddress? ip)
    {
        ip = null;
        var parts = host.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[4];
        for (var i = 0; i < 4; i++)
        {
            if (!byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i]))
            {
                return false; // non-digits, empty, or > 255
            }
        }

        ip = new IPAddress(bytes);
        return true;
    }
}
