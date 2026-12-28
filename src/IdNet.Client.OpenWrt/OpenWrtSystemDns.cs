using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Core.Dns;
using IdNet.Core.Install;

namespace IdNet.Client.OpenWrt;

/// <summary>The OpenWrt machine's system DNS servers (spec #380, Approach §3; the system-dns #167 contract): FIRST
/// the operator's dnsmasq upstreams (spec #619 item 6 — <c>uci show dhcp.@dnsmasq[0].server</c>, or the persisted
/// snapshot when the live section is idnet's own redirect: https-dns-proxy's <c>127.0.0.1#5053</c>/<c>#5054</c> are
/// the resolvers this router was configured to trust, and the WAN list alone could never use them), then the WAN-side
/// resolvers netifd writes to <c>/tmp/resolv.conf.auto</c>, with a <c>ubus call network.interface.wan
/// status</c> fallback when that file is empty. NEVER dnsmasq's loopback stub at :53 (and never the session resolver's
/// own bind — also loopback :53 here): the session resolver forwards foreign names through these, so pointing at the
/// router's own dnsmasq would loop the chain. The WAN parsers filter through <see cref="DnsForwarderGrammar"/> exactly
/// like <c>LinuxSystemDns</c>; the dnsmasq-upstream parser keeps loopback entries that carry a NON-default port
/// (https-dns-proxy) and drops the stub. Results cache for a few seconds (the web UI re-reads them on every routing
/// fetch). NEVER throws — every failure reads as the honest empty list ("could not detect").</summary>
public static class OpenWrtSystemDns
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
        // Spec #619 item 6: the operator's dnsmasq upstreams FIRST — when the router was configured to trust
        // https-dns-proxy (or anything else dnsmasq forwards to), those are the resolvers the `system` alias must
        // expand to; the WAN list stays the fallback for a router with no upstreams of its own.
        var operatorUpstreams = DetectOperatorUpstreams();
        if (operatorUpstreams.Count > 0)
        {
            return operatorUpstreams;
        }

        string content;
        try
        {
            content = File.ReadAllText("/tmp/resolv.conf.auto"); // netifd's WAN-side resolver file (never dnsmasq's loopback stub)
        }
        catch (Exception e)
        {
            AppLog.Debug($"system-dns: cannot read resolv.conf.auto: {e.Message}");
            content = "";
        }

        var direct = ParseResolvConfAuto(content);
        if (direct.Count > 0)
        {
            return direct;
        }

        return ParseUbusDns(TryCapture("ubus", "call network.interface.wan status")); // the netifd/ubus fallback
    }

    /// <summary>The operator's dnsmasq upstreams (spec #619 item 6): the live <c>uci show dhcp.@dnsmasq[0]</c> server
    /// list — or the PERSISTED snapshot's when the live section carries the redirect signature AND a snapshot backs it
    /// (a genuine idnet redirect's live list holds only the resolver's own loopback :53 bind, which would loop the
    /// chain; the snapshot carries the operator's upstreams as they were before the change). The signature alone does
    /// NOT prove the redirect is idnet's — a pure https-dns-proxy operator config (<c>noresolv='1'</c> + loopback
    /// upstreams on non-default ports, the standard setup) looks exactly like it — so with no snapshot behind it the
    /// live list is parsed itself: the proxy's upstreams are read, and a genuine redirect reads as its own loopback
    /// :53 bind, which <see cref="ParseDnsmasqServers"/> excludes — the honest empty list, the WAN fallback. Never
    /// throws.</summary>
    private static IReadOnlyList<SystemDnsServer> DetectOperatorUpstreams()
    {
        var live = OpenWrtDns.ParseSnapshot(TryCapture("uci", "show dhcp.@dnsmasq[0]"));
        OpenWrtDns.DnsSnapshot? saved = null;
        if (OpenWrtDns.LooksRedirected(live))
        {
            try
            {
                // The KB promises ONE debug line for a missing OR corrupt snapshot over a live self-redirect (the
                // honest WAN fallback stays) — a read that throws names its own error below.
                if (!File.Exists(OpenWrtDns.SnapshotPath))
                {
                    AppLog.Debug("system-dns: the dnsmasq snapshot is missing — the WAN resolvers stay the fallback");
                }
                else
                {
                    saved = OpenWrtDns.ParseSnapshotFile(File.ReadAllText(OpenWrtDns.SnapshotPath));
                    if (saved is null)
                    {
                        AppLog.Debug("system-dns: the dnsmasq snapshot is corrupt — the WAN resolvers stay the fallback");
                    }
                }
            }
            catch (Exception e)
            {
                AppLog.Debug($"system-dns: the dnsmasq snapshot is unreadable: {e.Message}");
            }
        }

        var selected = SelectOperatorUpstreamSource(live, saved);
        return ParseDnsmasqServers(selected.Servers, selected.Source);
    }

    /// <summary>Which server list the operator-upstream detection reads (pure, exposed for tests — spec #619 item 6):
    /// the PERSISTED snapshot's when the live section carries the redirect signature AND a snapshot backs it; the live
    /// section's own servers otherwise — including a redirect-shaped live section with no snapshot behind it, which is
    /// the operator's own https-dns-proxy setup as often as a stuck idnet redirect (the signature cannot tell them
    /// apart). A genuine redirect with no snapshot then contributes its own loopback :53 bind, which
    /// <see cref="ParseDnsmasqServers"/> excludes — the honest empty list, the WAN fallback, and the chain never
    /// loops. Each pick carries the source label the entries get.</summary>
    public static (IReadOnlyList<string> Servers, string Source) SelectOperatorUpstreamSource(OpenWrtDns.DnsSnapshot live, OpenWrtDns.DnsSnapshot? savedSnapshot)
    {
        if (OpenWrtDns.LooksRedirected(live) && savedSnapshot is not null)
        {
            return (savedSnapshot.Servers, "dnsmasq (snapshot)");
        }

        return (live.Servers, "dnsmasq (uci)");
    }

    /// <summary>Parses a dnsmasq server list into plain forwarder entries (pure, exposed for tests): <c>address#port</c>
    /// and bare <c>address</c> (dnsmasq's own default :53), IPv4 only. The dnsmasq stub AND the session resolver's own
    /// bind — both loopback :53 on this platform — are excluded; every other address is kept, loopback port INCLUDED
    /// (https-dns-proxy's 127.0.0.1#5053/#5054 are the whole point of spec #619 item 6). Deduped in order.</summary>
    public static IReadOnlyList<SystemDnsServer> ParseDnsmasqServers(IReadOnlyList<string> servers, string source)
    {
        var list = new List<SystemDnsServer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in servers)
        {
            var token = raw.Trim();
            if (token.Length == 0)
            {
                continue;
            }

            var hash = token.IndexOf('#');
            var address = hash < 0 ? token : token[..hash];
            var port = DnsForwarderGrammar.DefaultPlainPort;
            if (hash >= 0 && (!int.TryParse(token[(hash + 1)..], out port) || port is < 1 or > 65535))
            {
                continue; // a bad port is garbage, not a silent :53
            }

            if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.Equals(IPAddress.Any))
            {
                continue; // IPv6, a hostname, garbage — the WAN parsers' filter shape, port aside
            }

            if (IPAddress.IsLoopback(ip) && port == DnsForwarderGrammar.DefaultPlainPort)
            {
                continue; // the dnsmasq stub (:53) and the resolver's own bind — both loopback :53 on this platform
            }

            if (seen.Add(token))
            {
                list.Add(new SystemDnsServer(ip.ToString(), source, port));
            }
        }

        return list;
    }

    /// <summary><c>nameserver</c> lines of <c>/tmp/resolv.conf.auto</c> (pure, exposed for tests): <c>%zone</c>
    /// stripped, the grammar filtering loopback/any/IPv6, dedupe in order, source labelled <c>resolv.conf.auto</c>.
    /// An all-loopback file parses to empty — the caller falls back to ubus.</summary>
    public static IReadOnlyList<SystemDnsServer> ParseResolvConfAuto(string content)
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
                token = token[..pct];
            }

            if (IsPlainEntry(token) && seen.Add(token))
            {
                list.Add(new SystemDnsServer(token, "resolv.conf.auto"));
            }
        }

        return list;
    }

    /// <summary>The <c>dns-server</c> arrays of a <c>ubus call network.interface.wan status</c> document (pure, exposed
    /// for tests): every string address under any <c>dns-server</c> property, grammar-filtered and deduped in order,
    /// source labelled <c>wan (ubus)</c>. Malformed JSON reads as empty (never throws).</summary>
    public static IReadOnlyList<SystemDnsServer> ParseUbusDns(string json)
    {
        var list = new List<SystemDnsServer>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return list;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            Walk(doc.RootElement, seen, list);
        }
        catch (JsonException e)
        {
            AppLog.Debug($"system-dns: ubus status unreadable: {e.Message}");
        }

        return list;
    }

    private static void Walk(JsonElement element, HashSet<string> seen, List<SystemDnsServer> list)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (prop.NameEquals("dns-server") && prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in prop.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } token && IsPlainEntry(token) && seen.Add(token))
                            {
                                list.Add(new SystemDnsServer(token, "wan (ubus)"));
                            }
                        }
                    }
                    else
                    {
                        Walk(prop.Value, seen, list);
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, seen, list);
                }

                break;
        }
    }

    /// <summary>The one filter: an address is reportable exactly when the shared grammar reads it as a plain forwarder
    /// entry — no loopback (the dnsmasq stub), no <c>0.0.0.0</c>, no IPv6, no garbage.</summary>
    private static bool IsPlainEntry(string token) =>
        DnsForwarderGrammar.TryParseEntry(token, out var kind, out _) && kind == DnsEntryKind.Plain;

    private static readonly ProcessRunner CommandRunner = new();
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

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
