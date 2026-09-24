using System.Text.Json;
using IdNet.Core;

namespace IdNet.Desktop;

/// <summary>The connection mode, chosen separately from the profile: <see cref="Split"/> routes only mesh traffic
/// through the TUN, <see cref="Full"/> routes everything through the mesh's advertised exit node. It is persisted as
/// the last-selected value (next to the active profile) — never inside a profile.</summary>
public enum ConnMode { Split, Full, Extended }

/// <summary>A saved server configuration the user can name, edit and switch between. Field-for-field the
/// Android client's <c>Profile</c> (minus the Android-only per-app allowlist, which has no Linux equivalent,
/// and minus the mode — full tunnel is a connection-time selection, see <see cref="ConnMode"/>),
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

    // No DNS/DoH fields (plan server-controlled-dns): the server is the single DNS authority for the mesh and
    // delivers the endpoint at registration. Old profiles.json files that still carry dns/doh* fields are
    // ignored by the deserializer and dropped on the next save.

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
/// Android client keeps in SharedPreferences, flattened into one object), plus the last UI selection —
/// the active profile (or a <c>chain:&lt;id&gt;</c> chain) and the connection mode. The web-UI one-time
/// config is credential material (it carries the device's private key) — the store file is created 0600 for
/// the same reason.</summary>
public static class ProfileStore
{
    private sealed record FileShape(List<Profile> Profiles, string? Active, string? Mode, List<ChainProfile>? Chains);

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet", "profiles.json");

    /// <summary>The wire name of a <see cref="ConnMode"/> as stored in the file / sent by the web UI.</summary>
    internal static string ModeName(ConnMode mode) => mode == ConnMode.Full ? "full" : mode == ConnMode.Extended ? "extended" : "split";

    /// <summary>Parse a stored/selected mode; anything unknown (or a pre-mode file) reads as split.</summary>
    internal static ConnMode ParseMode(string? mode) =>
        string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase) ? ConnMode.Full
        : string.Equals(mode, "extended", StringComparison.OrdinalIgnoreCase) ? ConnMode.Extended
        : ConnMode.Split;

    /// <summary>Load the stored profiles, chains and selection; a missing/corrupt file yields a single empty profile (the Droid behaviour,
    /// so the UI always has something to select).</summary>
    public static (List<Profile> Profiles, string? ActiveId, ConnMode Mode, List<ChainProfile> Chains) Load(string? path = null)
    {
        path ??= DefaultPath;
        FileShape? shape = null;
        if (File.Exists(path))
            try { shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path)); }
            catch (JsonException) { /* corrupt -> reseed below */ }

        var list = (shape?.Profiles is { Count: > 0 } p ? p : []).ToList();
        if (list.Count == 0) list.Add(new Profile());
        var chains = shape?.Chains?.Where(c => c.ProfileIds.Count == 2 && c.ProfileIds.All(id => list.Any(p => p.Id == id))).ToList() ?? [];
        // The selection is a profile id or a "chain:<id>" chain id; a dangling one falls back to the first profile.
        var active = shape?.Active is string a
            && (a.StartsWith("chain:", StringComparison.Ordinal) ? chains.Any(c => "chain:" + c.Id == a) : list.Any(p => p.Id == a))
            ? a : list[0].Id;
        return (list, active, ParseMode(shape?.Mode), chains);
    }

    public static void Save(List<Profile> profiles, string? activeId, ConnMode mode, List<ChainProfile>? chains = null, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new FileShape(profiles, activeId, ModeName(mode), chains), new JsonSerializerOptions { WriteIndented = false }));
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
