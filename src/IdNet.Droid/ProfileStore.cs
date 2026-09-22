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
    public bool FullTunnel { get; init; }

    /// <summary>Package names whose traffic goes through the VPN (split tunnel allowlist). Empty = ALL apps use it.
    /// Anything not listed keeps using the phone's normal network.</summary>
    public List<string> Apps { get; init; } = [];

    /// <summary>Obfuscate both planes against Deep Packet Inspection (ChaCha20-Poly1305 + random padding). The server
    /// auto-detects this mode per connection, so the checkbox only needs to be set on clients.</summary>
    public bool Stealth { get; init; }

    /// <summary>IPv4 resolvers whose traffic must go THROUGH the tunnel (needs an exit node); the phone's other traffic
    /// keeps its normal route in split mode. Empty = platform default (queries may leak to the local network).</summary>
    public List<string> Dns { get; init; } = [];

    // DNS-over-HTTPS (plan dns-over-https): when enabled, the phone's resolver is pointed at 127.0.0.1 and the
    // VPN service answers it on the tunnel fd — foreign names go to the provider over HTTPS (DohRoute decides
    // whether that egress escapes the tunnel or rides the exit node), with a plain-UDP fallback to Dns.
    // N/A in proxy mode (no VPN, nothing to intercept).

    /// <summary>Answer the phone's DNS from inside the VPN (see TunDnsResponder in IdNet.Core).</summary>
    public bool DohEnabled { get; init; }

    /// <summary>The DoH provider endpoint (e.g. https://cloudflare-dns.com/dns-query).</summary>
    public string DohUrl { get; init; } = "";

    /// <summary>"direct" (the provider egress bypasses the tunnel) or "tunnel" (it rides the exit node).</summary>
    public string DohRoute { get; init; } = "direct";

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

    /// <summary>Run MeshNode without VpnService (no VPN icon in status bar). The mesh still connects and peers are
    /// reachable by overlay IP, but no system-level tunnel is created — only apps configured to use the SOCKS proxy
    /// or explicit overlay sockets benefit. Full tunnel and per-app split tunnel are ignored in this mode.</summary>
    public bool ProxyMode { get; init; }
}

/// <summary>Named profiles persisted as one JSON array in the "idnet" SharedPreferences file. A config saved by a
/// pre-profiles build (flat keys) is imported once under its host name.</summary>
public static class ProfileStore
{
    public const string PrefsFile = "idnet";

    private const string ProfilesKey = "profiles_json", ActiveKey = "active_profile";

    public static (List<Profile> Profiles, int Active) Load(Context ctx)
    {
        var sp = ctx.GetSharedPreferences(PrefsFile, FileCreationMode.Private)!;
        List<Profile>? list = null;
        if (sp.GetString(ProfilesKey, null) is string json)
            try { list = JsonSerializer.Deserialize<List<Profile>>(json); } catch (JsonException) { /* corrupt -> reseed below */ }

        if (list is null || list.Count == 0)
        {
            list = [];
            var host = sp.GetString("host", "") ?? ""; // single-config era keys
            var psk = sp.GetString("psk_hex", "") ?? "";
            if (host.Length > 0 || psk.Length > 0)
                list.Add(new Profile { Name = host.Length > 0 ? host : "default", Host = host, TcpPort = sp.GetInt("tcp", 7443), UdpPort = sp.GetInt("udp", 7443), PskHex = psk, FullTunnel = sp.GetBoolean("full_tunnel", false) });
            else list.Add(new Profile());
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

    public static string UniqueName(List<Profile> profiles, string baseName)
    {
        var name = baseName;
        for (var n = 2; profiles.Any(p => p.Name == name); n++) name = $"{baseName}-{n}";
        return name;
    }
}
