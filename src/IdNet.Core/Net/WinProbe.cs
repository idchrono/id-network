using System.Net;
using System.Text.Json;

namespace IdNet.Core.Net;

/// <summary>Pure parsers behind the read-only Windows diagnostics probes (plan diagnostics-doctor-page task 04). The command
/// runners live in <c>WinPlatform</c>; these functions take CAPTURED output / file text only, so CI feeds them real-format
/// fixtures without touching an adapter or the registry. DNS-override recognition covers both resolver targets from plan
/// windows-exit-rules-dns-observation: the plain <c>127.0.0.1</c> bind and the <see cref="WinResolverBind"/> fallback chain's
/// marker aliases <c>127.0.0.54..58</c>.</summary>
public static class WinProbe
{
    /// <summary>Friendly name of our Wintun tunnel adapter (<c>WinTun(name: "idnet")</c> — reuse-first, survives clean shutdowns).</summary>
    public const string AdapterName = "idnet";

    /// <summary>One row of <c>netsh interface ipv4 show interfaces</c>: ifindex + oper-state word + friendly name.</summary>
    public sealed record AdapterEntry(int IfIndex, string State, string Name);

    /// <summary>Parses the fixed-column table printed by <c>netsh interface ipv4 show interfaces</c> (header
    /// <c>Idx Met MTU State Name</c>, then one row per IPv4-enabled interface). A data row is any line starting with three
    /// integers; everything after the state word is the NAME VERBATIM — friendly names carry spaces ("vEthernet (Default Switch)").
    /// Header/separator lines fail the integer test and are skipped.</summary>
    public static IReadOnlyList<AdapterEntry> ParseInterfaces(string netshOutput)
    {
        var rows = new List<AdapterEntry>();
        foreach (var raw in netshOutput.Split('\n'))
        {
            var tokens = raw.TrimEnd().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 5 || !int.TryParse(tokens[0], out var idx))
            {
                continue; // header, separator or blank
            }

            rows.Add(new AdapterEntry(idx, tokens[3], string.Join(' ', tokens.Skip(4))));
        }

        return rows;
    }

    /// <summary>The adapter entry for our tunnel device, null when it does not exist on this machine (never created yet).</summary>
    public static AdapterEntry? FindTunnelAdapter(IEnumerable<AdapterEntry> adapters)
        => adapters.FirstOrDefault(a => a.Name.Equals(AdapterName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Verdict over the DNS-override state file (<c>dns-override.json</c>): whether an override is installed at all
    /// and whether its recorded resolver target is one idnet recognizes. Corrupt/unreadable content reports unhealthy — that
    /// IS the half-state the doctor exists to catch (an override pointing adapters somewhere unknown while no live session owns it).</summary>
    public sealed record DnsOverrideVerdict(bool Installed, bool Healthy, string Detail);

    /// <summary>Evaluates the text of <c>dns-override.json</c> (null = file absent). Recognizes the state shape the loader in
    /// <see cref="WinDnsOverride.LoadState"/> accepts (the multi-adapter record with optional MarkerIp), reading it leniently
    /// case-insensitively. Absent → healthy ("nothing installed"); present but unparseable → unhealthy; present with a resolver target outside
    /// plain loopback / the 54–58 alias block → unhealthy.</summary>
    public static DnsOverrideVerdict ParseDnsOverrideState(string? jsonText)
    {
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return new(false, true, "no DNS override installed");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonText);
        }
        catch (JsonException)
        {
            return new(true, false, "DNS override state is unreadable (corrupt JSON) — an override may still point adapters at this host");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !HasProperty(root, "Adapters", out _)) // not the state shape — not our file
            {
                return new(true, false, "DNS override state has an unrecognized shape — written by another build?");
            }

            // #420: a file whose records are ALL pending — every adapter was absent at Disconnect and its restore is
            // kept pending by GUID. Nothing points at a dead resolver (the pending records carry no MarkerIp), so this
            // is healthy: the doctor names the adapters and says they land when the adapter returns.
            if (AllAdaptersRestorePending(root, out var pendingIds))
            {
                return new(true, true, $"DNS restore pending for {pendingIds.Count} adapter(s) absent at Disconnect: {string.Join(", ", pendingIds)} — restored when the adapter returns");
            }

            var adapterCount = CountAdapters(root);
            var markerRaw = GetString(root, "MarkerIp");
            var target = markerRaw ?? "127.0.0.1"; // no MarkerIp = the plain loopback bind, per WinResolverBind's chain step 1
            if (!IPAddress.TryParse(target, out var ip) || !IsKnownResolverTarget(ip))
            {
                return new(true, false, $"DNS override names resolver '{target}' — expected 127.0.0.1 or a bind-fallback alias 127.0.0.54-58");
            }

            var suffix = ip.Equals(IPAddress.Loopback) ? "" : " (bind-fallback alias)";
            return new(true, true, $"DNS override active on {adapterCount} adapter(s), resolver at {target}{suffix}");
        }
    }

    /// <summary>Whether an address is one of the two targets idnet points adapters' DNS at: plain <see cref="IPAddress.Loopback"/>
    /// or a bind-fallback marker alias from <see cref="WinResolverBind.MarkerCandidates"/> (127.0.0.54–58; deliberately not
    /// 127.0.0.53, Win11's dnscache stub, which we never bind).</summary>
    public static bool IsKnownResolverTarget(IPAddress ip)
    {
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false;
        }

        var b = ip.GetAddressBytes();
        return b[0] == 127 && b[1] == 0 && b[2] == 0 && (b[3] == 1 || (b[3] >= 54 && b[3] <= 58));
    }

    private static bool HasProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, string name)
        => HasProperty(obj, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int CountAdapters(JsonElement root)
        => HasProperty(root, "Adapters", out var adapters) && adapters.ValueKind == JsonValueKind.Array ? adapters.GetArrayLength() : 0;

    /// <summary>#420: true when EVERY record of the state file is flagged RestorePending (an empty list is not
    /// "all pending" — that is the regular verdict's job). <paramref name="identifiers"/> collects one display name
    /// per pending adapter: its InterfaceGuid when the record carries one, else its stored index (legacy shape).</summary>
    private static bool AllAdaptersRestorePending(JsonElement root, out List<string> identifiers)
    {
        identifiers = [];
        if (!HasProperty(root, "Adapters", out var adapters) || adapters.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var adapter in adapters.EnumerateArray())
        {
            if (adapter.ValueKind != JsonValueKind.Object
                || !HasProperty(adapter, "RestorePending", out var pending)
                || pending.ValueKind != JsonValueKind.True)
            {
                return false; // one live record (or a non-object row) — the regular verdict stands
            }

            identifiers.Add(GetString(adapter, "InterfaceGuid") ?? $"index {FormatIndex(adapter)}");
        }

        return identifiers.Count > 0;
    }

    /// <summary>The stored interface index of one record as display text (a NUMBER in the state shape — GetString
    /// would answer null); "?" when the record carries no readable index.</summary>
    private static string FormatIndex(JsonElement adapter)
        => HasProperty(adapter, "InterfaceIndex", out var idx) && idx.ValueKind == JsonValueKind.Number && idx.TryGetUInt32(out var index) ? index.ToString() : "?";

    // ---- leak guard verdict (plan leak-guard-desktop task 07) ----------------------------------------------------

    /// <summary>Judge the installed Windows leak guard: the enforcement is the current profile's OUTBOUND default
    /// (<paramref name="profileOutput"/> = <c>netsh advfirewall show currentprofile</c>), the allow-list is the
    /// <c>idnet-guard-*</c> rule group (<paramref name="rules"/> maps each rule name to its
    /// <c>netsh … show rule name=&lt;n&gt; verbose</c> capture, null where the rule is absent), and
    /// <paramref name="stateJson"/> the guard's restore-snapshot file (null/empty when gone). Installed = outbound is
    /// really blocked. <paramref name="expected"/> (null = only ask whether the block stands) decides WHICH rules the
    /// builder owed this machine (self/mesh always; tunnel/servers/doh/lan only with data) and deep-checks the drift that
    /// matters operationally: LAN rule remote addresses and the tunnel rule's interface alias still name the expected
    /// values. A missing snapshot file never flips the verdict — the block standing is what protects the user, the file
    /// only remembers how to undo it (debris is cleanup-routing's job).</summary>
    public static (bool Installed, bool AllowListMatches, string Detail) ParseGuard(
        string? profileOutput, IReadOnlyDictionary<string, string?> rules, string? stateJson, GuardPolicy? expected)
    {
        var policy = WinLeakGuard.ParseFirewallPolicy(profileOutput);
        if (policy is null)
        {
            return (false, true, "current firewall profile unreadable");
        }

        var outbound = policy.Split(',')[1];
        if (!outbound.Equals("blockoutbound", StringComparison.OrdinalIgnoreCase))
        {
            return (false, true, $"profile allows outbound ({policy})");
        }

        var notes = new List<string>();
        if (string.IsNullOrWhiteSpace(stateJson) || !stateJson.Contains("FirewallPolicy", StringComparison.OrdinalIgnoreCase))
        {
            notes.Add("restore snapshot missing — Disconnect will not know the pre-guard policy (cleanup-routing still drains the rules)");
        }

        if (expected is null)
        {
            return (true, true, "outbound blocked" + (notes.Count > 0 ? "; " + string.Join("; ", notes) : " (intent not compared)"));
        }

        var required = new List<string> { "self", "mesh" };
        if (expected.TunnelInterface is { Length: > 0 })
        {
            required.Add("tunnel");
        }

        if (expected.ServerAddresses.Count > 0)
        {
            required.AddRange(["server-tcp", "server-udp"]);
        }

        if (expected.DoHAddresses is { Count: > 0 })
        {
            required.Add("doh");
        }

        foreach (var (addr, port) in expected.PlainDnsAddresses ?? []) // plain forwarders (plan dns-forwarding #135): both rule names per entry
        {
            required.Add($"plain-udp-{addr}-{port}");
            required.Add($"plain-tcp-{addr}-{port}");
        }

        if (expected.LanCidrs.Count > 0)
        {
            required.Add("lan");
        }

        var missing = required.Where(name => rules.TryGetValue(name, out var capture) && capture is not null ? false : true).ToList();
        var drifted = new List<string>();
        if (missing.Count == 0)
        {
            var lan = rules["lan"];
            foreach (var cidr in expected.LanCidrs)
            {
                if (lan is null || !lan.Contains(cidr, StringComparison.OrdinalIgnoreCase))
                {
                    drifted.Add($"lan {cidr}");
                }
            }

            if (expected.TunnelInterface is { Length: > 0 } tun)
            {
                var tunnel = rules["tunnel"];
                if (tunnel is null || !tunnel.Contains(tun, StringComparison.OrdinalIgnoreCase))
                {
                    drifted.Add($"interface {tun}");
                }
            }

            foreach (var ip in expected.ServerAddresses)
            {
                var server = rules["server-tcp"];
                if (server is null || !server.Contains(ip, StringComparison.OrdinalIgnoreCase))
                {
                    drifted.Add($"server {ip}");
                }
            }
        }

        var stale = missing.Select(m => $"rule {m}")
            .Concat(drifted)
            .ToList();
        var detail = string.Join("; ", notes);
        return stale.Count == 0
            ? (true, true, "outbound blocked, allow-list matches" + (detail.Length > 0 ? "; " + detail : ""))
            : (true, false, "stale: " + string.Join(", ", stale.Take(4)) + (stale.Count > 4 ? $" (+{stale.Count - 4} more)" : "") + (detail.Length > 0 ? "; " + detail : ""));
    }

    /// <summary>DNS-redirection reality on Windows (plan #171, the doctor's <c>system-dns-path</c>): the adapter-DNS
    /// override IS the redirection, so the probe is a pure comparison of every UP adapter's DNS server list against the
    /// resolver address the session points them at. Present = at least one UP adapter carries a list; points = every
    /// carrying adapter lists EXACTLY the resolver address — a partial set (the documented mid-session adapter churn:
    /// a NIC that came up after the override) answers false, which is precisely the "works until some app asks the
    /// old server" shape. Adapters without a DNS list (DHCP default, machine resolver) follow the machine setting and
    /// are not a mismatch. The Windows guard never filters loopback (it is outside the WFP scope), hence guard = true.</summary>
    public static (bool ChainPresent, bool PointsAtResolver, int? ToPort, bool GuardAllowsRedirected, string Detail) AssessDnsRedirect(
        IEnumerable<(string Name, IReadOnlyList<string> Dns)> upAdapters, string resolverAddress)
    {
        var carrying = upAdapters.Where(a => a.Dns.Count > 0).ToList();
        if (carrying.Count == 0)
        {
            return (false, false, null, true, "no UP adapter carries a DNS server list (all follow the machine setting)");
        }

        string? badName = null;
        string? badDns = null;
        foreach (var a in carrying)
        {
            if (!(a.Dns.Count == 1 && string.Equals(a.Dns[0], resolverAddress, StringComparison.OrdinalIgnoreCase)))
            {
                (badName, badDns) = (a.Name, string.Join(",", a.Dns));
                break;
            }
        }

        return badName is null
            ? (true, true, null, true, $"{carrying.Count} DNS-carrying adapter(s) → {resolverAddress}")
            : (true, false, null, true, $"adapter '{badName}' → {badDns} (expected {resolverAddress} only)");
    }
}
