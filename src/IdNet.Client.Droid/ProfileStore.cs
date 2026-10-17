using System.Text.Json;
using System.Text.Json.Serialization;
using Android.Content;
using IdNet.Core.Dns;

namespace IdNet.Client.Droid;

/// <summary>A saved server configuration the user can name, edit and switch between.</summary>
public sealed record Profile
{
    public string Name { get; init; } = "default";
    public string Host { get; init; } = "";
    public int TcpPort { get; init; } = 7443;
    public int UdpPort { get; init; } = 7443;
    public string PskHex { get; init; } = "";

    /// <summary>Obfuscate both planes against Deep Packet Inspection (ChaCha20-Poly1305 + random padding). The server
    /// auto-detects this mode per connection, so the checkbox only needs to be set on clients.</summary>
    public bool Stealth { get; init; }

    // No DNS settings here (plan server-controlled-dns): the server is the mesh's DNS authority and delivers its
    // endpoint in Registered — old profiles with dns/doh* fields are ignored on load and dropped on the next save.

    // Per-client identity (plan SPLIT T8): set ONLY by importing a server-generated config — never hand-editable.
    // The imported node key IS the device's identity and the PSK is its own.
    // Empty = a pre-per-client profile on this phone — it can no longer connect; re-import a fresh config.

    /// <summary>The client's private X25519 key (hex) from the imported config.</summary>
    public string NodeKeyHex { get; init; } = "";

    /// <summary>Stable id from the server's clients store (revocation target).</summary>
    public string ClientId { get; init; } = "";

    /// <summary>Target hosted network id to register into.</summary>
    public string Network { get; init; } = "";

    /// <summary>The device's DNS label from the config — sent as the register hostname. Empty = OS hostname.</summary>
    public string DeviceName { get; init; } = "";
}

/// <summary>The machine-local connection settings (global, not per-profile): full-tunnel mode, the allowed-apps list,
/// the preferred exit-node, the data-plane transport and the DNS mode — plus the LAN-bypass subnets. Old saved values
/// without a key deserialize to its default.</summary>
/// <param name="Transport">Data-plane transport for the next connect (plan tcp-data-transport): "udp" (default) or
/// "tcp". A missing key, null or any other value means udp — read it through <see cref="EffectiveTransport"/>.</param>
/// <param name="DnsMode">DNS handling for the next connect (plan dns-two-mode-unification): "direct-doh" answers the
/// phone's DNS on the tunnel fd (zone names from the peer list, foreign names over DoH from the phone's own
/// connection); "system" (default) leaves the phone's resolvers untouched. Old stored values ("gateway", anything
/// unrecognized) read as "system" — read the mode through <see cref="EffectiveDnsMode"/>.</param>
/// <param name="DohProvider">The DoH provider for direct-doh mode: a preset name (<see cref="DohProviders.PresetNames"/>)
/// or an absolute http(s) URL. A never-set key reads as <see cref="DohProviders.DefaultPreset"/> — read it through
/// <see cref="SafeDohProvider"/>.</param>
public sealed record ConnectionSettings(bool FullTunnel, List<string> AllowedApps, string? PreferredExitNodeId = null,
    string Transport = "udp", string DnsMode = "system", string? DohProvider = null)
{
    /// <summary>The normalized DNS mode: "direct-doh" only for that wire name (case/whitespace-insensitive); every
    /// other value — including a stored "gateway" from the steering era — reads as "system"
    /// (plan dns-two-mode-unification). Not persisted.</summary>
    [JsonIgnore]
    public string EffectiveDnsMode =>
        string.Equals(DnsMode?.Trim(), "direct-doh", StringComparison.OrdinalIgnoreCase) ? "direct-doh" : "system";

    /// <summary>Whether foreign names resolve over DoH from the phone's own connection (direct-doh mode), and the
    /// tunnel fd answers the phone's DNS; false = "system" mode, the phone's resolvers left as-is. Not persisted.</summary>
    [JsonIgnore]
    public bool DohEnabled => EffectiveDnsMode == "direct-doh";

    /// <summary>The normalized DoH provider for direct-doh mode: a preset name or an absolute http(s) URL (validated
    /// through <see cref="DohProviders.Resolve"/>); null/blank/invalid reads as <see cref="DohProviders.DefaultPreset"/>.
    /// Connect-time validation of a CUSTOM url happens before use — the service never sees a bad one. Not persisted.</summary>
    [JsonIgnore]
    public string SafeDohProvider => DohProviders.Resolve(DohProvider) ?? DohProviders.DefaultPreset;

    /// <summary>The normalized <see cref="Transport"/>: <see cref="IdNet.Core.Mesh.DataTransport.Tcp"/> only for "tcp"
    /// (case/whitespace-insensitive), else <see cref="IdNet.Core.Mesh.DataTransport.Udp"/>. Not persisted.</summary>
    [JsonIgnore]
    public IdNet.Core.Mesh.DataTransport EffectiveTransport =>
        string.Equals(Transport?.Trim(), "tcp", StringComparison.OrdinalIgnoreCase) ? IdNet.Core.Mesh.DataTransport.Tcp : IdNet.Core.Mesh.DataTransport.Udp;

    /// <summary>CIDRs that must stay on the phone's own network even in full-tunnel mode (LAN, printer…) — a device
    /// setting, never part of a server profile. Empty = no bypass (everything through the mesh).</summary>
    public List<string> LocalSubnets { get; init; } = new();
}

/// <summary>Named profiles persisted as one JSON array in the "idnet" SharedPreferences file. A config saved by a
/// pre-profiles build (flat keys) is imported once under its host name.</summary>
public static class ProfileStore
{
    public const string PrefsFile = "idnet";

    private const string ProfilesKey = "profiles_json", ActiveKey = "active_profile";
    private const string ConnectionSettingsKey = "connection_settings_json";

    public static (List<Profile> Profiles, int Active) Load(Context ctx)
    {
        var sp = ctx.GetSharedPreferences(PrefsFile, FileCreationMode.Private)!;
        List<Profile>? list = null;
        if (sp.GetString(ProfilesKey, null) is string json)
            try { list = JsonSerializer.Deserialize<List<Profile>>(json); } catch (JsonException) { }

        bool migratedFullTunnel = false;
        if (list is null || list.Count == 0)
        {
            list = [];
            var host = sp.GetString("host", "") ?? "";
            var psk = sp.GetString("psk_hex", "") ?? "";
            if (host.Length > 0 || psk.Length > 0)
                list.Add(new Profile { Name = host.Length > 0 ? host : "default", Host = host, TcpPort = sp.GetInt("tcp", 7443), UdpPort = sp.GetInt("udp", 7443), PskHex = psk });
            else list.Add(new Profile());
            migratedFullTunnel = sp.GetBoolean("full_tunnel", false);
        }
        else
        {
            if (sp.GetString(ConnectionSettingsKey, null) is null)
            {
                var rawJson = sp.GetString(ProfilesKey, "[]")!;
                try
                {
                    using var doc = JsonDocument.Parse(rawJson);
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.TryGetProperty("FullTunnel", out var ft) && ft.GetBoolean()) { migratedFullTunnel = true; break; }
                    }
                }
                catch { }
            }
        }

        if (migratedFullTunnel && sp.GetString(ConnectionSettingsKey, null) is null)
        {
            var editor = sp.Edit();
            editor.PutString(ConnectionSettingsKey, JsonSerializer.Serialize(new ConnectionSettings(true, [])));
            editor.Apply();
        }

        return (list, Math.Clamp(sp.GetInt(ActiveKey, 0), 0, list.Count - 1));
    }

    public static void Save(Context ctx, List<Profile> profiles, int active)
    {
        var editor = ctx.GetSharedPreferences(PrefsFile, FileCreationMode.Private)?.Edit();
        if (editor is null) return;
        editor.PutString(ProfilesKey, JsonSerializer.Serialize(profiles));
        editor.PutInt(ActiveKey, Math.Clamp(active, 0, profiles.Count - 1));
        editor.Apply();
    }

    public static ConnectionSettings LoadConnectionSettings(Context ctx)
    {
        var sp = ctx.GetSharedPreferences(PrefsFile, FileCreationMode.Private)!;
        if (sp.GetString(ConnectionSettingsKey, null) is string json)
            try { return JsonSerializer.Deserialize<ConnectionSettings>(json) ?? new ConnectionSettings(false, []); } catch (JsonException) { }
        return new ConnectionSettings(false, []);
    }

    public static void SaveConnectionSettings(Context ctx, ConnectionSettings settings)
    {
        var editor = ctx.GetSharedPreferences(PrefsFile, FileCreationMode.Private)?.Edit();
        if (editor is null) return;
        editor.PutString(ConnectionSettingsKey, JsonSerializer.Serialize(settings));
        editor.Apply();
    }

    public static string UniqueName(List<Profile> profiles, string baseName)
    {
        var name = baseName;
        for (var n = 2; profiles.Any(p => p.Name == name); n++) name = $"{baseName}-{n}";
        return name;
    }
}
