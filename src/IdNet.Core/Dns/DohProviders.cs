namespace IdNet.Core.Dns;

/// <summary>The DoH provider preset table shared by every DoH speaker (plan client-dns-modes, scope 1): a full-tunnel
/// client's own local resolver (the machine-wide routing setting <see cref="RoutingSettings.DohProvider"/>). A stored value may be one of the preset names OR any
/// http(s) URL. AdGuard's unfiltered endpoint — the filtered ones would silently eat domains this mesh is meant to resolve.</summary>
public static class DohProviders
{
    public const string CloudflareUrl = "https://cloudflare-dns.com/dns-query";
    public const string GoogleUrl = "https://dns.google/dns-query";
    public const string AdGuardUnfilteredUrl = "https://unfiltered.adguard-dns.com/dns-query";

    /// <summary>The default provider when nothing is configured: Cloudflare.</summary>
    public const string DefaultUrl = CloudflareUrl;

    /// <summary>The preset name that reads as <see cref="DefaultUrl"/> — the stored default of a never-configured machine.</summary>
    public const string DefaultPreset = "cloudflare";

    /// <summary>The preset names the UI/CLI offer, in display order.</summary>
    public static readonly IReadOnlyList<string> PresetNames = ["cloudflare", "google", "adguard"];

    /// <summary>The chain a never-configured machine reads (plan dns-doh-failover-cache): ordered presets, a failed
    /// provider falls over to the next one; also what clearing the settings list restores.</summary>
    public static readonly IReadOnlyList<string> DefaultProviders = ["cloudflare", "google", "adguard"];

    /// <summary>Resolves a stored/CLI value to its canonical endpoint: the preset names map to their URLs; anything else
    /// must be an http(s) URL (the DoH client POSTs there). Null when unresolvable.</summary>
    public static string? Resolve(string? urlOrPreset)
    {
        if (string.IsNullOrWhiteSpace(urlOrPreset))
        {
            return null;
        }

        var v = urlOrPreset.Trim();
        switch (v.ToLowerInvariant())
        {
            case "cloudflare": return CloudflareUrl;
            case "google": return GoogleUrl;
            case "adguard": return AdGuardUnfilteredUrl;
            default:
                if (Uri.TryCreate(v, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp))
                {
                    return v;
                }

                return null;
        }
    }
}
