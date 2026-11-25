using System.Text.RegularExpressions;
using IdNet.Client.Platform;
using IdNet.Core.Dns;
using IdNet.Core.Install;

namespace IdNet.Client.Linux;

/// <summary>The machine's current system DNS servers (plan system-dns #167): <c>/etc/resolv.conf</c> <c>nameserver</c>
/// lines (their <c>%zone</c> suffixes are cosmetic here), and — when every one of them is a loopback stub, i.e.
/// systemd-resolved sits in front (<c>127.0.0.53</c>) — the real upstreams behind it from <c>resolvectl dns</c>. A
/// non-systemd host with its own loopback stub (dnsmasq, unbound) has no discoverable upstream: the answer stays the
/// honest empty list. Address filtering rides <see cref="DnsForwarderGrammar"/> — every returned address is a valid
/// plain forwarder entry by construction (loopback/any/IPv6 out), the same grammar the settings, the API and the UI
/// use. Results cache for a few seconds: the web UI re-reads them on every routing fetch, and only the resolved path
/// costs a process. NEVER throws — every failure reads as "not detected".</summary>
public static class LinuxSystemDns
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
    private static readonly object Gate = new();
    private static IReadOnlyList<SystemDnsServer>? _cache;
    private static DateTime _cachedAtUtc;

    /// <summary>Production entry point — see the class summary.</summary>
    public static IReadOnlyList<SystemDnsServer> Detect()
    {
        lock (Gate)
        {
            if (_cache is not null && DateTime.UtcNow - _cachedAtUtc < CacheTtl)
            {
                return _cache;
            }

            var result = DetectUncached();
            _cache = result;
            _cachedAtUtc = DateTime.UtcNow;
            return result;
        }
    }

    private static IReadOnlyList<SystemDnsServer> DetectUncached()
    {
        string content;
        try
        {
            content = File.ReadAllText("/etc/resolv.conf"); // the file every libc/resolver-agnostic lookup reads
        }
        catch (Exception e)
        {
            AppLog.Debug($"system-dns: cannot read resolv.conf: {e.Message}");
            content = "";
        }

        var direct = ParseResolvConf(content); // real servers straight out of the file
        if (direct.Count > 0 || content.Length == 0)
        {
            return direct;
        }

        return ParseResolvectl(TryCapture("resolvectl", "dns")); // loopback-stubbed: ask resolved what IT dials
    }

    /// <summary><c>nameserver</c> lines only (options/search/comments carry no server), <c>%zone</c> stripped, the
    /// grammar filtering loopback/any/IPv6, dedupe in order. An all-loopback (stub) file parses to empty — the caller
    /// decides whether to go probing resolved.</summary>
    public static IReadOnlyList<SystemDnsServer> ParseResolvConf(string content)
    {
        var list = new List<SystemDnsServer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("nameserver", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var token = line[10..].Split(new[] { ' ', '\t', '#', ';' }, StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } parts ? parts[0] : "";
            var pct = token.IndexOf('%');
            if (pct >= 0)
            {
                token = token[..pct]; // "127.0.0.53%lo" — the scope id is libc noise, not part of the address
            }

            if (IsPlainEntry(token) && seen.Add(token))
            {
                list.Add(new SystemDnsServer(token, "resolv.conf"));
            }
        }

        return list;
    }

    /// <summary>One link line per address row in both output shapes systemd ever printed: <c>Link 2 (wlan0): 1.2.3.4
    /// 8.8.8.8</c> and the classic <c>2: wlan0: 1.2.3.4</c>. "Global:" sections, <c>~.</c> rows and links without
    /// servers yield nothing; addresses keep the grammar filter and the dedupe, the source is the link name.</summary>
    public static IReadOnlyList<SystemDnsServer> ParseResolvectl(string output)
    {
        var list = new List<SystemDnsServer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var addresses = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.TrimEnd(':', ','))
                .Where(IsPlainEntry)
                .ToList();
            if (addresses.Count == 0)
            {
                continue;
            }

            var source = LinkName(line) ?? "systemd-resolved";
            foreach (var address in addresses)
            {
                if (seen.Add(address))
                {
                    list.Add(new SystemDnsServer(address, source));
                }
            }
        }

        return list;
    }

    private static string? LinkName(string line)
    {
        var paren = Regex.Match(line, @"\((?<l>[^)]+)\)"); // modern: "Link 2 (wlan0): …"
        if (paren.Success)
        {
            return paren.Groups["l"].Value;
        }

        var parts = line.Split(':', StringSplitOptions.TrimEntries); // classic: "2: wlan0: 1.2.3.4"
        for (var i = parts.Length - 2; i >= 0; i--)
        {
            if (parts[i].Length > 0 && !char.IsDigit(parts[i][0]) && !IsPlainEntry(parts[i]))
            {
                return parts[i];
            }
        }

        return null;
    }

    /// <summary>The one filter: an address is reportable exactly when the shared grammar reads it as a plain forwarder
    /// entry — no loopback, no <c>0.0.0.0</c>, no IPv6, no garbage.</summary>
    private static bool IsPlainEntry(string token) =>
        DnsForwarderGrammar.TryParseEntry(token, out var kind, out _) && kind == DnsEntryKind.Plain;

    private static readonly ProcessRunner CommandRunner = new();

    /// <summary>The helper's own bound — the hard deadline this probe always had (#245 keeps the bound, the shared
    /// runner adds the concurrent drain + tree kill); a timeout reads exactly like the old expiry: "not detected".</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Read-only helper capture through the bounded <see cref="ProcessRunner"/> — missing binary, non-zero
    /// exit, hang: all read as "" so detection just says "not detected" (the class's never-throw contract); the runner
    /// drains both streams concurrently and kills the tree on expiry, so a chatty or wedged resolved can never stall us.</summary>
    private static string TryCapture(string fileName, string arguments)
    {
        try
        {
            var result = CommandRunner.Run(fileName, ProcessRunner.SplitArguments(arguments), ProbeTimeout);
            return result.ExitCode == 0 ? result.StandardOutput : "";
        }
        catch (Exception e)
        {
            AppLog.Debug($"system-dns: `{fileName} {arguments}` unavailable: {e.Message}");
            return "";
        }
    }
}
