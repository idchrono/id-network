using System.Text.Json;

namespace IdNet.Client.Storage;

/// <summary>The exit node's gateway DNS settings (plan gateway-doh-dns): whether this machine serves mesh DNS on its
/// overlay IP when running as an exit node, and which DoH provider foreign names are forwarded to. Machine-local like
/// the routing settings — persisted at <c>~/.config/idnet/dns.json</c>, read once per start (applied at connect time;
/// no hot reload in v1). Defaults: ON with Cloudflare — encrypted egress is the point of this feature, and opting out
/// (<c>--no-dns</c>) or picking another provider stays one flag / one file edit away.</summary>
public sealed class GatewayDnsSettings
{
    private readonly object _gate = new();
    private readonly string _path;

    /// <summary>The built-in providers (plan scope 4): a stored/CLI value may be one of these names OR any https URL.
    /// AdGuard's unfiltered endpoint — the filtered ones would silently eat domains this mesh is meant to resolve.</summary>
    public const string CloudflareUrl = "https://cloudflare-dns.com/dns-query";
    public const string GoogleUrl = "https://dns.google/dns-query";
    public const string AdGuardUnfilteredUrl = "https://unfiltered.adguard-dns.com/dns-query";

    /// <summary>The default provider when nothing is configured: Cloudflare.</summary>
    public static readonly string DefaultProvider = CloudflareUrl;

    private sealed record FileShape(bool? Enabled, string? DohUrl);

    private bool _enabled = true;      // missing key (pre-feature file) reads as on — the feature's default stance
    private string _providerUrl = DefaultProvider;

    public GatewayDnsSettings(string? path = null)
    {
        _path = path ?? ConfigPaths.File("dns.json");
        try
        {
            if (!File.Exists(_path)) return; // fresh machine: defaults stand
            var f = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            lock (_gate)
            {
                _enabled = f?.Enabled ?? true; // missing key (pre-feature file) reads as on — the feature's default stance
                if (!string.IsNullOrWhiteSpace(f?.DohUrl)) _providerUrl = Resolve(f!.DohUrl!) ?? DefaultProvider;
            }
        }
        catch { /* corrupt/unreadable -> defaults, same reseed convention as the other stores */ }
    }

    /// <summary>Whether this machine serves mesh DNS in the exit role (plan decision 4: on by default).</summary>
    public bool Enabled { get { lock (_gate) return _enabled; } }

    /// <summary>The configured DoH provider endpoint — a preset name or URL, resolved to its canonical https form.</summary>
    public string ProviderUrl { get { lock (_gate) return Resolve(_providerUrl); } }

    /// <summary>Sets the enabled flag and persists (atomic write; memory stays authoritative on disk failure).</summary>
    public void SetEnabled(bool enabled)
    {
        lock (_gate) { _enabled = enabled; PersistLocked(); }
    }

    /// <summary>Sets the provider (preset name or https URL) and persists. Throws when unresolvable.</summary>
    public void SetProviderUrl(string urlOrPreset)
    {
        if (Resolve(urlOrPreset) is null) throw new ArgumentException($"unknown DoH provider '{urlOrPreset}' — use cloudflare, google, adguard or an https URL");
        lock (_gate) { _providerUrl = urlOrPreset.Trim(); PersistLocked(); }
    }

    /// <summary>Resolves a stored/CLI value to its canonical endpoint: the preset names map to their URLs; anything else
    /// must be an http(s) URL (the DoH client POSTs there). Null when unresolvable.</summary>
    public static string? Resolve(string? urlOrPreset)
    {
        if (string.IsNullOrWhiteSpace(urlOrPreset)) return null;
        var v = urlOrPreset.Trim();
        switch (v.ToLowerInvariant())
        {
            case "cloudflare": return CloudflareUrl;
            case "google": return GoogleUrl;
            case "adguard": return AdGuardUnfilteredUrl;
            default:
                if (Uri.TryCreate(v, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)) return v;
                return null;
        }
    }

    private void PersistLocked() // caller holds _gate — same atomic-write convention as the other stores
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (dir is not null) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(new FileShape(_enabled, _providerUrl), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true); // rename is atomic on POSIX — a reader never sees a partial file
        }
        catch { /* disk problem — memory stays authoritative (the ProfileStore convention) */ }
    }
}
