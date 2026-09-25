using System.Text.Json;
using Android.Content;

namespace IdNet.Droid;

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

/// <summary>An ordered pair of profile IDs forming a 2-hop chain connection. Hop 0 uses VpnService; hop 1 tunnels through it.</summary>
public sealed record ChainProfile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public List<string> ProfileIds { get; init; } = [];
}

public sealed record ConnectionSettings(bool FullTunnel, List<string> AllowedApps, string? PreferredExitNodeId = null);

/// <summary>Named profiles persisted as one JSON array in the "idnet" SharedPreferences file. A config saved by a
/// pre-profiles build (flat keys) is imported once under its host name.</summary>
public static class ProfileStore
{
    public const string PrefsFile = "idnet";

    private const string ProfilesKey = "profiles_json", ActiveKey = "active_profile";
    private const string ChainsKey = "chains_json", ActiveChainKey = "active_chain";
    private const string ConnectionSettingsKey = "connection_settings_json";

    public static (List<Profile> Profiles, int Active, List<ChainProfile> Chains, int ActiveChain) Load(Context ctx)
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

        List<ChainProfile>? chains = null;
        if (sp.GetString(ChainsKey, null) is string chainsJson)
            try { chains = JsonSerializer.Deserialize<List<ChainProfile>>(chainsJson); } catch (JsonException) { }
        chains ??= [];

        var activeChain = Math.Clamp(sp.GetInt(ActiveChainKey, -1), -1, chains.Count - 1);

        return (list, Math.Clamp(sp.GetInt(ActiveKey, 0), 0, list.Count - 1), chains, activeChain);
    }

    public static void Save(Context ctx, List<Profile> profiles, int active, List<ChainProfile>? chains = null, int activeChain = -1)
    {
        var editor = ctx.GetSharedPreferences(PrefsFile, FileCreationMode.Private)?.Edit();
        if (editor is null) return;
        editor.PutString(ProfilesKey, JsonSerializer.Serialize(profiles));
        editor.PutInt(ActiveKey, Math.Clamp(active, 0, profiles.Count - 1));
        if (chains is not null)
        {
            editor.PutString(ChainsKey, JsonSerializer.Serialize(chains));
            editor.PutInt(ActiveChainKey, Math.Clamp(activeChain, -1, chains.Count - 1));
        }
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
