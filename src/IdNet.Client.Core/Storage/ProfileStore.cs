using System.Text.Json;
using IdNet.Core.Coordination;

namespace IdNet.Client.Storage;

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

    /// <summary>Obfuscate both planes against Deep Packet Inspection (ChaCha20-Poly1305 + random padding). The server
    /// auto-detects this mode per connection, so the checkbox only needs to be set on clients.</summary>
    public bool Stealth { get; init; }

    // Per-profile DNS egress (plan client-dns-modes) — deliberately reverses server-controlled-dns' "no DNS fields" stance:
    // the server still owns the mesh zone, but where THIS client's foreign-name lookups go is a per-connection choice (the
    // Android FullTunnel/PreferredExitNodeId precedent). The names differ from the legacy dns/doh* keys, which old
    // profiles.json files may still carry: those stay ignored by the deserializer and are dropped on the next save. A
    // file without these keys reads as the defaults below; old builds ignore them (the wire format is untouched).

    /// <summary>Where foreign-name lookups go while connected: <c>"direct-doh"</c> (default), <c>"tunnel-doh"</c> or
    /// <c>"gateway"</c> (see <see cref="IdNet.Client.Tunnel.ClientDnsMode"/>). Unknown values read as the default.</summary>
    public string DnsMode { get; init; } = IdNet.Client.Tunnel.ClientDnsModes.DirectDoh;

    /// <summary>The DoH provider for the doh modes: a preset name (<c>cloudflare</c> | <c>google</c> | <c>adguard</c>) or an
    /// https URL — the same table as the exit role's dns.json (<see cref="DohProviders"/>). Default Cloudflare.</summary>
    public string DohProvider { get; init; } = "cloudflare";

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

    // No local-subnet field either: LAN bypass is machine-local routing state, not server configuration — it lives in
    // RoutingSettings (~/.config/idnet/routing.json) and applies to every profile. Old profiles.json files that still
    // carry a per-profile LocalSubnets are ignored by the deserializer and dropped on the next save; DesktopApp seeds
    // routing.json from them once so an upgrade does not lose the machine's LAN bypass.
}

/// <summary>Named profiles persisted as one JSON file at <c>~/.config/idnet/profiles.json</c> (same shape the
/// Android client keeps in SharedPreferences, flattened into one object), plus the last UI selection —
/// the active profile. The web-UI one-time config is credential material (it carries the device's private key)
/// — the store file is created 0600 for the same reason.</summary>
public static class ProfileStore
{
    // Old files may still carry a "Mode" field ("split"/"full"/"extended") from when the mode was selectable —
    // it no longer exists (every connection is full tunnel), so the deserializer ignores it and the next save drops it.
    private sealed record FileShape(List<Profile> Profiles, string? Active);

    public static string DefaultPath => ConfigPaths.File("profiles.json");

    /// <summary>Load the stored profiles and selection; a missing/corrupt file yields a single empty profile (the Droid behaviour,
    /// so the UI always has something to select).</summary>
    public static (List<Profile> Profiles, string? ActiveId) Load(string? path = null)
    {
        path ??= DefaultPath;
        FileShape? shape = null;
        if (File.Exists(path))
            try { shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path)); }
            catch (JsonException) { /* corrupt -> reseed below */ }

        var list = (shape?.Profiles is { Count: > 0 } p ? p : []).ToList();
        if (list.Count == 0) list.Add(new Profile());
        var active = shape?.Active is string a && list.Any(p => p.Id == a) ? a : list[0].Id;
        return (list, active);
    }

    public static void Save(List<Profile> profiles, string? activeId, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new FileShape(profiles, activeId), new JsonSerializerOptions { WriteIndented = false }));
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
        Stealth = cfg.Stealth,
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
