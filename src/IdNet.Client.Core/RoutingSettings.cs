using System.Text.Json;
using System.Text.Json.Nodes;

namespace IdNet.Client;

/// <summary>The machine-local routing settings: what shapes how THIS device routes traffic while connected but has no
/// server-side meaning — so it is deliberately NOT part of a profile (a saved *server* configuration) and can only be
/// configured locally. Persisted as one JSON object at <c>~/.config/idnet/routing.json</c>, next to profiles.json.
/// Currently holds the LAN-bypass subnets: CIDRs that must stay on the physical interface even in full-tunnel /
/// extended mode (LAN, printer, NAS…). Read once per connect by <see cref="DesktopApp"/>.</summary>
public sealed class RoutingSettings
{
    private readonly object _gate = new();
    private List<string> _localSubnets;
    private readonly string _path;

    /// <summary>The default LAN — the seed value profiles used to carry, so a fresh install behaves exactly as before.</summary>
    public const string DefaultLan = "192.168.1.0/24";

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet", "routing.json");

    public RoutingSettings(string? path = null)
    {
        _path = path ?? DefaultPath;
        (_localSubnets, _dnsForwarding) = Load(_path);
    }

    private sealed record FileShape(List<string>? LocalSubnets, bool? DnsForwarding);

    /// <summary>The CIDRs that must bypass the tunnel (LAN, printer, NAS…). A missing/corrupt file falls back to
    /// <see cref="DefaultLan"/>; an explicit list — even empty ("route everything through the mesh") — is respected.</summary>
    public IReadOnlyList<string> LocalSubnets { get { lock (_gate) return _localSubnets; } }

    /// <summary>When true, foreign DNS queries are forwarded through the mesh DNS endpoint (server-side resolution).
    /// When false, the local resolver answers *.idnet only and the system keeps its original DNS (no redirect).
    /// Default: true (existing behaviour).</summary>
    public bool DnsForwarding { get { lock (_gate) return _dnsForwarding; } }
    private bool _dnsForwarding;

    /// <summary>Replaces the whole list and persists it. Entries are trimmed, empties dropped (a bad CIDR is kept —
    /// the kernel rejects it per-entry at connect time with a logged warning, same as before this setting moved).</summary>
    public void SetLocalSubnets(IEnumerable<string>? subnets)
    {
        var clean = new List<string>((subnets ?? []).Select(s => s.Trim()).Where(s => s.Length > 0));
        lock (_gate) _localSubnets = clean;
        Save(_path, clean, _dnsForwarding);
    }

    /// <summary>Sets whether foreign DNS queries are forwarded through the mesh. Persists immediately.</summary>
    public void SetDnsForwarding(bool value)
    {
        lock (_gate) _dnsForwarding = value;
        Save(_path, _localSubnets, value);
    }

    public static (List<string> LocalSubnets, bool DnsForwarding) Load(string path)
    {
        if (!File.Exists(path)) return ([DefaultLan], true);
        try
        {
            var shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path));
            var subnets = shape?.LocalSubnets is not null ? new List<string>(shape.LocalSubnets) : [DefaultLan];
            var dns = shape?.DnsForwarding ?? true;
            return (subnets, dns);
        }
        catch (JsonException) { return ([DefaultLan], true); }
    }

    public static void Save(string path, List<string> localSubnets, bool dnsForwarding)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new FileShape(localSubnets, dnsForwarding), new JsonSerializerOptions { WriteIndented = false }));
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            try { System.IO.File.SetUnixFileMode(path, System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite); } catch { /* best effort */ }
    }

    /// <summary>One-time migration for the move out of profiles: a pre-move <c>profiles.json</c> still carries a
    /// per-profile <c>LocalSubnets</c>. When no routing file exists yet, seed it with the order-preserving deduped UNION
    /// across all legacy profiles — an upgrade must not silently drop this machine's LAN bypass. No-op when the routing
    /// file already exists (never overwrite a configured value) or nothing was found; best effort throughout.</summary>
    public static void SeedFromLegacyProfiles(string profilesPath, string? routingPath = null)
    {
        var target = routingPath ?? DefaultPath;
        if (File.Exists(target)) return;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(profilesPath));
            if (!doc.RootElement.TryGetProperty("Profiles", out var profiles) || profiles.ValueKind != JsonValueKind.Array) return;

            // An explicit array — even empty ("no bypass") — is migrated; a missing key contributes nothing.
            var seen = new List<string>();
            var sawKey = false;
            foreach (var p in profiles.EnumerateArray())
                if (p.TryGetProperty("LocalSubnets", out var subs) && subs.ValueKind == JsonValueKind.Array)
                {
                    sawKey = true;
                    foreach (var s in subs.EnumerateArray())
                        if (s.ValueKind == JsonValueKind.String)
                        {
                            var v = s.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(v) && !seen.Contains(v)) seen.Add(v);
                        }
                }

            // No key anywhere -> nothing to migrate. A key present but all-empty is still migrated (the user cleared it).
            if (sawKey || seen.Count > 0) Save(target, [.. seen], true);
        }
        catch (Exception) { /* missing/corrupt profiles.json — best effort */ }
    }
}
