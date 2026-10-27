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

    /// <summary>Evaluates the text of <c>dns-override.json</c> (null = file absent). Recognizes both state shapes the loader in
    /// <see cref="WinDnsOverride.LoadState"/> accepts (the multi-adapter record with optional MarkerIp, and the v1 flat record),
    /// reading them leniently case-insensitively: the probe must answer about files written by any build, present or past.
    /// Absent → healthy ("nothing installed"); present but unparseable → unhealthy; present with a resolver target outside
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
            if (root.ValueKind != JsonValueKind.Object || !HasProperty(root, "Adapters", out _) && !HasProperty(root, "InterfaceIndex", out _)) // neither the current nor the v1 shape — not our file
            {
                return new(true, false, "DNS override state has an unrecognized shape — written by another build?");
            }

            var adapterCount = CountAdapters(root);
            var markerRaw = GetString(root, "MarkerIp");
            var target = markerRaw ?? "127.0.0.1"; // no MarkerIp = the plain loopback bind (or a v1 file), per WinResolverBind's chain step 1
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
        => HasProperty(root, "Adapters", out var adapters) && adapters.ValueKind == JsonValueKind.Array ? adapters.GetArrayLength() : 1; // the v1 flat record describes exactly one adapter
}
