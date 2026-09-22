using System.Text.Json;
using IdNet.Core;

namespace IdNet.Desktop;

/// <summary>A saved server configuration the user can name, edit and switch between. Field-for-field the
/// Android client's <c>Profile</c> (minus the Android-only per-app allowlist, which has no Linux equivalent),
/// plus a stable <see cref="Id"/> the web API addresses it by.</summary>
public sealed record Profile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string Name { get; init; } = "default";
    public string Host { get; init; } = "";
    public int TcpPort { get; init; } = 7443;
    public int UdpPort { get; init; } = 7443;
    public string PskHex { get; init; } = "";
    public bool FullTunnel { get; init; }

    /// <summary>Obfuscate both planes against Deep Packet Inspection (ChaCha20-Poly1305 + random padding). The server
    /// auto-detects this mode per connection, so the checkbox only needs to be set on clients.</summary>
    public bool Stealth { get; init; }

    /// <summary>IPv4 resolvers whose traffic must go THROUGH the tunnel (needs an exit node). Empty = provider-default
    /// (queries may leak to the local network).</summary>
    public List<string> Dns { get; init; } = [];

    /// <summary>DNS-over-HTTPS (plan dns-over-https): foreign names are POSTed to this provider endpoint as binary
    /// <c>application/dns-message</c> instead of plain UDP. Empty = DoH off for this profile (the local resolver
    /// falls back to plain-UDP forwarding to <see cref="Dns"/>). E.g. <c>https://cloudflare-dns.com/dns-query</c>.</summary>
    public string DohUrl { get; init; } = "";

    /// <summary>DoH egress route: <c>direct</c> — straight through the local connection (SO_MARK 0x4944 bypasses the
    /// full tunnel, so it never loops back into the TUN) — or <c>tunnel</c> — through the mesh's exit node (DNS stays
    /// private at the cost of latency). Ignored while DoH is off.</summary>
    public string DohRoute { get; init; } = "direct";

    /// <summary>Route this profile's foreign-name DNS through <see cref="DohUrl"/> (needs a non-empty url); when
    /// false the local resolver uses the existing plain-UDP forwarding.</summary>
    public bool DohEnabled { get; init; }

    // Per-client identity: set ONLY by importing a server-generated config — never hand-editable.
    // The imported node key IS the device's identity and the PSK is its own.
    // Empty = a pre-per-client profile on disk — it can no longer connect; re-import a fresh config.

    /// <summary>The client's private X25519 key (hex) from the imported config.</summary>
    public string NodeKeyHex { get; init; } = "";

    /// <summary>Stable id from the server's clients store (revocation target).</summary>
    public string ClientId { get; init; } = "";

    /// <summary>Target hosted network id to register into.</summary>
    public string Network { get; init; } = "";

    /// <summary>The device's DNS label from the config — sent as the register hostname. Empty = OS hostname.</summary>
    public string DeviceName { get; init; } = "";

    /// <summary>CIDR subnets that must bypass the tunnel even in full-tunnel mode (LAN, printer, NAS…). Traffic to
    /// these destinations stays on the physical interface. Default is 192.168.1.0/24 so the common home LAN is
    /// always reachable.</summary>
    public List<string> LocalSubnets { get; init; } = ["192.168.1.0/24"];
}

/// <summary>A chain of exactly 2 profiles that form a nested-tunnel connection: hop 0 connects to Server-A normally,
/// hop 1 connects to Server-B with its sockets bound to hop 0's TUN device. All application traffic exits through
/// the last link. Persisted alongside profiles in <c>profiles.json</c>.</summary>
public sealed record ChainProfile(
    string Id,
    string Name,
    List<string> ProfileIds
);

/// <summary>Named profiles persisted as one JSON file at <c>~/.config/idnet/profiles.json</c> (same shape the
/// Android client keeps in SharedPreferences, flattened into one object). The web-UI one-time config is
/// credential material (it carries the device's private key) — the store file is created 0600 for the same reason.</summary>
public static class ProfileStore
{
    private sealed record FileShape(List<Profile> Profiles, string? Active, List<ChainProfile>? Chains);

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet", "profiles.json");

    /// <summary>Load the stored profiles and chains; a missing/corrupt file yields a single empty profile (the Droid behaviour,
    /// so the UI always has something to select).</summary>
    public static (List<Profile> Profiles, string? ActiveId, List<ChainProfile> Chains) Load(string? path = null)
    {
        path ??= DefaultPath;
        FileShape? shape = null;
        if (File.Exists(path))
            try { shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path)); }
            catch (JsonException) { /* corrupt -> reseed below */ }

        var list = (shape?.Profiles is { Count: > 0 } p ? p : []).ToList();
        if (list.Count == 0) list.Add(new Profile());
        var active = shape?.Active is string a && list.Any(p => p.Id == a) ? a : list[0].Id;
        var chains = shape?.Chains?.Where(c => c.ProfileIds.Count == 2 && c.ProfileIds.All(id => list.Any(p => p.Id == id))).ToList() ?? [];
        return (list, active, chains);
    }

    public static void Save(List<Profile> profiles, string? activeId, List<ChainProfile>? chains = null, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new FileShape(profiles, activeId, chains), new JsonSerializerOptions { WriteIndented = false }));
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsAndroid())
            try { System.IO.File.SetUnixFileMode(path, System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite); } catch { /* best effort */ }
    }

    /// <summary>Build a profile from a server-generated one-time config (the "Add device" JSON): the config IS the
    /// credential — node key + network PSK — so everything is copied verbatim and the name comes from it.</summary>
    public static Profile FromClientConfig(ClientConfig cfg) => new()
    {
        Name = !string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Name! : cfg.Server,
        Host = cfg.Server,
        TcpPort = cfg.TcpPort,
        UdpPort = cfg.UdpPort,
        PskHex = cfg.PskHex,
        FullTunnel = false,
        Stealth = cfg.Stealth,
        Dns = [.. cfg.Dns ?? []],
        NodeKeyHex = cfg.NodeKeyHex,
        ClientId = cfg.ClientId,
        Network = cfg.Network,
        DeviceName = cfg.Name ?? "",
    };

    /// <summary>A unique display name: appends -2, -3… until it does not collide.</summary>
    public static string UniqueName(IEnumerable<Profile> profiles, string baseName)
    {
        var name = baseName;
        for (var n = 2; profiles.Any(p => p.Name == name); n++) name = $"{baseName}-{n}";
        return name;
    }
}
