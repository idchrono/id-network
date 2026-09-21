using System.Net;
using System.Net.Sockets;
using Android.Content;
using IdNet.Core;

namespace IdNet.Droid;

/// <summary>Turns a server-issued <see cref="ClientConfig"/> into a saved <see cref="Profile"/> (plan join-links):
/// the single place where file import, paste-link import and the <c>idnet://</c> deep link create profiles, so all
/// three share the naming, the per-client identity copy and the hostname fix.
///
/// <b>Hostname fix:</b> the phone connects by IPv4 literal only (<c>MainActivity.Connect</c> does
/// <c>IPAddress.TryParse</c> on the stored host), so a config whose <c>server</c> field is a hostname is resolved
/// to its first A record at import time; if it cannot be resolved the import fails with an actionable message
/// instead of silently storing a profile that can never connect.</summary>
public sealed class ProfileImport
{
    public Profile? Profile { get; private init; }

    /// <summary>Index of the imported profile in the (mutated) profile list — the caller makes it active.</summary>
    public int Index { get; private init; }

    /// <summary>Non-null when the import failed (unresolvable host, …); nothing was stored then.</summary>
    public string? Error { get; private init; }

    public static ProfileImport Fail(string error) => new() { Error = error };

    /// <summary>Appends the profile to <paramref name="profiles"/>, persists the store (imported profile becomes
    /// the active one) and returns it — or a <see cref="Fail"/> result with the reason.</summary>
    public static ProfileImport FromConfig(Context ctx, List<Profile> profiles, ClientConfig cfg)
    {
        var host = cfg.Server?.Trim() ?? "";
        if (host.Length > 0 && !IPAddress.TryParse(host, out _))
        {
            IPAddress? ip = null;
            try { ip = Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork); }
            catch (Exception) { /* no network / NXDOMAIN / timeout — reported below */ }
            if (ip is null)
                return Fail($"cannot resolve '{host}' — enter the IPv4 address in ⚙ Settings → Edit");
            host = ip.ToString();
        }

        var name = ProfileStore.UniqueName(profiles, string.IsNullOrWhiteSpace(cfg.Name) ? host : cfg.Name!);
        var profile = new Profile
        {
            Name = name, Host = host, TcpPort = cfg.TcpPort, UdpPort = cfg.UdpPort,
            PskHex = Convert.ToHexString(Convert.FromHexString(cfg.PskHex)), Stealth = cfg.Stealth, Dns = cfg.Dns?.ToList() ?? [],
            // Per-client identity (plan SPLIT T8): carried verbatim from the config.
            NodeKeyHex = cfg.NodeKeyHex, ClientId = cfg.ClientId, Network = cfg.Network, DeviceName = cfg.Name ?? "",
        };
        profiles.Add(profile);
        ProfileStore.Save(ctx, profiles, profiles.Count - 1);
        AppLog.Add($"imported config for {host} (stealth={cfg.Stealth}, network={cfg.Network})");
        return new ProfileImport { Profile = profile, Index = profiles.Count - 1 };
    }
}
