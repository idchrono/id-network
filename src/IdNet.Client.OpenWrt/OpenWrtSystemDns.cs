using System.Text.Json;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Core.Dns;
using IdNet.Core.Install;

namespace IdNet.Client.OpenWrt;

/// <summary>The OpenWrt machine's current system DNS servers (spec #380, Approach §3; the system-dns #167 contract):
/// the WAN-side resolvers netifd writes to <c>/tmp/resolv.conf.auto</c>, with a <c>ubus call network.interface.wan
/// status</c> fallback when that file is empty. NEVER dnsmasq's loopback — the session resolver forwards foreign names
/// through these, so pointing at the router's own dnsmasq stub would loop the chain. Address filtering rides
/// <see cref="DnsForwarderGrammar"/> exactly like <c>LinuxSystemDns</c> (loopback/any/IPv6 out — every returned address
/// is a storable, dialable plain forwarder entry). Results cache for a few seconds (the web UI re-reads them on every
/// routing fetch). NEVER throws — every failure reads as the honest empty list ("could not detect").</summary>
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
