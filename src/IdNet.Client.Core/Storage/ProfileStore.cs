using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Install;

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
    /// <summary>The server's static X25519 public key (hex) from the imported config — the session handshake's remote static.</summary>
    public string ServerPubHex { get; init; } = "";

    // No sealing switch: every plane rides the per-client session keys — a profile cannot opt out of it.

    // Per-client identity: set ONLY by importing a server-generated config — never hand-editable.
    // The imported node key IS the device's identity; the server public key authenticates the server to it.

    /// <summary>The client's private X25519 key (hex) from the imported config.</summary>
    public string NodeKeyHex { get; init; } = "";

    /// <summary>Stable id from the server's clients store (revocation target).</summary>
    public string ClientId { get; init; } = "";

    /// <summary>Target hosted network id to register into.</summary>
    public string Network { get; init; } = "";

    /// <summary>The device's DNS label from the config — sent as the register hostname. Empty = OS hostname.</summary>
    public string DeviceName { get; init; } = "";

    /// <summary>The server's Ed25519 update-signing public key (hex, spec #210): imported from the join config, refreshed by every
    /// registration that carries one (rotation). It authenticates the signed manifest when no announcement vouches for the fetched
    /// source; empty = never learned — checks against unannounced sources then fail closed until the next registration.</summary>
    public string UpdateSignPublicHex { get; init; } = "";

    // No local-subnet field either: LAN bypass is machine-local routing state, not server configuration — it lives in
    // RoutingSettings (~/.config/idnet/routing.json) and applies to every profile.

    // No DNS fields: where foreign-name lookups go is machine-local routing state too — and since #352 it is FIXED
    // (forwarding through this device's detected resolver), not a per-profile or even a stored machine-wide choice.
}

/// <summary>A profile as the web API shows it (plan per-client-keys): everything but the device's private node key — the API
/// never hands a stored secret back. The server's public key is public and stays.</summary>
public sealed record ProfileView(string Id, string Name, string Host, int TcpPort, int UdpPort, string ServerPubHex,
    string ClientId, string Network, string DeviceName)
{
    public static ProfileView From(Profile p) => new(p.Id, p.Name, p.Host, p.TcpPort, p.UdpPort, p.ServerPubHex, p.ClientId, p.Network, p.DeviceName);
}

/// <summary>Named profiles persisted as one JSON file at <c>~/.config/idnet/profiles.json</c> (same shape the
/// Android client keeps in SharedPreferences, flattened into one object), plus the active profile id. #351:
/// ONE profile per device — the store never holds more; a multi-profile file migrates on load (the active one,
/// else the first remaining, survives). The web-UI one-time config is credential material (it carries the
/// device's private key) — the store file is created 0600 for the same reason.</summary>
public static class ProfileStore
{
    private sealed record FileShape(List<Profile> Profiles, string? Active);

    public static string DefaultPath => ConfigPaths.File("profiles.json");

    /// <summary>Load the stored profile and selection. Profiles come only from importing a server config, so nothing is
    /// seeded: a missing, corrupt or empty file yields an empty list and a null selection (the UI points at "import config").
    /// A stored profile with neither a node key nor a host — the blank seed older builds created — is dropped. #351: the
    /// one-profile rule migrates a multi-profile file here — the stored <c>Active</c> profile survives (else the first
    /// remaining), the rest are dropped and named in the log; re-importing their configs is the documented way back.</summary>
    public static (List<Profile> Profiles, string? ActiveId) Load(string? path = null)
    {
        path ??= DefaultPath;
        FileShape? shape = null;
        if (File.Exists(path))
        {
            SelfHealMode(path); // #211: the file carries the device's private node key — a 0644 leftover from an older build must not stay readable, and Save is not guaranteed to run
            try { shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path)); }
            catch (JsonException) { /* corrupt -> empty list below */ }
        }

        var list = (shape?.Profiles ?? []).Where(p => p is not null && !IsBlankSeed(p)).ToList();
        var keep = shape?.Active is string a && list.Any(p => p.Id == a)
            ? list.First(p => p.Id == a)
            : list.FirstOrDefault();
        if (keep is not null && list.Count > 1)
        {
            var dropped = list.Where(p => p.Id != keep.Id).Select(p => $"'{p.Name}'").ToArray();
            AppLog.Info($"profiles: one profile per device — keeping '{keep.Name}', dropping {string.Join(", ", dropped)} (re-import their configs to use them again)");
        }

        return (keep is null ? [] : [keep], keep?.Id);
    }

    /// <summary>The blank profile older builds seeded into an empty store: no imported identity and no server host.</summary>
    private static bool IsBlankSeed(Profile p) => string.IsNullOrWhiteSpace(p.NodeKeyHex) && string.IsNullOrWhiteSpace(p.Host);

    /// <summary>Writes the store: at most ONE profile (the list shape stays for the file's history — #351 enforces the
    /// count at every writer) and its id as the active one.</summary>
    public static void Save(List<Profile> profiles, string? activeId, string? path = null)
    {
        path ??= DefaultPath;
        // #211: the state dir is 0700 and the file is BORN 0600 through the shared secret writer — atomic tmp+move, and its
        // !IsWindows guard covers Android (the old IsLinux||IsMacOS||IsAndroid chmod-after ran only once the whole file
        // already existed at umask mode).
        ServiceFiles.EnsureDirectory(Path.GetDirectoryName(path)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        ServiceFiles.WriteSecretFile(path, JsonSerializer.Serialize(new FileShape(profiles, activeId), new JsonSerializerOptions { WriteIndented = false }));
    }

    /// <summary>Best-effort 0600 on a more permissive existing store file at load (#211, same posture as the token-file
    /// self-heal): each platform without mode bits skips it, a failing chmod never breaks the load.</summary>
    private static void SelfHealMode(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            if ((File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch
        {
            // best effort — loading the profiles stands regardless of the mode
        }
    }

    /// <summary>Build a profile from a server-generated one-time config (the "Add device" JSON): the config IS the
    /// credential — node key + server public key — so everything is copied verbatim and the name comes from it.</summary>
    public static Profile FromClientConfig(ClientConfig cfg) => new()
    {
        Name = !string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Name! : cfg.Server,
        Host = cfg.Server,
        TcpPort = cfg.TcpPort,
        UdpPort = cfg.UdpPort,
        ServerPubHex = cfg.ServerPubHex,
        NodeKeyHex = cfg.NodeKeyHex,
        ClientId = cfg.ClientId,
        Network = cfg.Network,
        DeviceName = cfg.Name ?? "",
        UpdateSignPublicHex = cfg.UpdateSignPublicHex ?? "", // absent on a keyless server's config — the pin is learned on registration instead (#210)
    };
}
