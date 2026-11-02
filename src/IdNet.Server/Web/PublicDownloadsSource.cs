using IdNet.Core.Protocol;
using IdNet.Core.Settings;

namespace IdNet.Server.Web;

/// <summary>The server's public update source (plan client-update-sources #38, task 07): the downloads root it announces to
/// clients as <see cref="UpdateAnnouncement.BaseUrl"/> — e.g. <c>https://vpn.example.com/downloads/</c> behind Nginx Proxy
/// Manager. Effective value = the deploy-time pin (<c>--public-downloads-url</c> / <c>IDNET_PUBLIC_DOWNLOADS_URL</c>) &gt; the
/// value stored in <c>&lt;data&gt;/settings.json</c> under <see cref="SettingsKey"/> (written by the admin Web UI) &gt; the
/// built-in <c>http://{publicAddress}:{dl}/downloads/</c>. Constructed by Program.cs only when downloads are enabled, read per
/// registration by the announcement provider, and its <see cref="Changed"/> joins the other <c>PushUpdate</c> triggers so a
/// stored-value change reaches every live member as an <c>update-notify</c>.</summary>
/// <remarks>URL rules mirror the client's <c>UpdateSettings.NormalizeSourceUrl</c> (absolute http/https with a host, no
/// userinfo/query/fragment, lower-cased scheme and authority, exactly one trailing <c>/</c> on the path) so the root a client
/// stores for this server equals the one announced. Duplicated here rather than shared through IdNet.Core: the server must
/// not depend on client code, and the client helper is private to its store.</remarks>
public sealed class PublicDownloadsSource
{
    /// <summary>The well-known <see cref="SettingsStore"/> key holding the operator-set root (a normalized URL string).</summary>
    public const string SettingsKey = "publicDownloadsUrl";

    /// <summary>The deploy-time pin flag; wins over the stored value.</summary>
    public const string Flag = "--public-downloads-url";

    /// <summary>The env twin of <see cref="Flag"/> (the flag wins when both are given).</summary>
    public const string EnvVar = "IDNET_PUBLIC_DOWNLOADS_URL";

    private readonly SettingsStore _settings;
    private readonly Func<string?> _publicAddress;
    private readonly int _dlPort;

    /// <param name="pin">The already-normalized pin (see <see cref="ResolvePin"/>), or null.</param>
    /// <param name="settings">The server's settings store — source of the stored value and of the change signal.</param>
    /// <param name="publicAddress">The server's current WAN address (null until detected) for the http fallback.</param>
    /// <param name="dlPort">The public download endpoint's port for the http fallback.</param>
    public PublicDownloadsSource(string? pin, SettingsStore settings, Func<string?> publicAddress, int dlPort)
    {
        Pin = pin;
        _settings = settings;
        _publicAddress = publicAddress;
        _dlPort = dlPort;
        settings.Changed += key =>
        {
            if (key == SettingsKey)
            {
                Changed?.Invoke();
            }
        };
    }

    /// <summary>Fires after the stored value was written (any write, the effective value may stay pinned).</summary>
    public event Action? Changed;

    /// <summary>The deploy-time pin, normalized; null when not pinned.</summary>
    public string? Pin { get; }

    /// <summary>True when a pin overrides whatever is stored.</summary>
    public bool Pinned => Pin is not null;

    /// <summary>The operator-set root from settings.json, normalized; null when unset, cleared, or not a valid root (a
    /// hand-edited bad value reads as unset rather than being announced).</summary>
    public string? Stored => TryNormalize(_settings.Get<string?>(SettingsKey, null));

    /// <summary>The root announced to clients: pin &gt; stored &gt; <c>http://{publicAddress}:{dl}/downloads/</c>; null only
    /// when nothing is pinned or stored and the public address is not detected yet (never an unresolvable URL).</summary>
    public string? EffectiveBaseUrl => Pin ?? Stored ?? (_publicAddress() is { } addr ? $"http://{addr}:{_dlPort}/downloads/" : null);

    /// <summary>The admin Web UI's write path (<c>PUT /api/downloads/source</c>, task 08): stores <paramref name="url"/>
    /// normalized under <see cref="SettingsKey"/>, or clears it when null/blank — either way <see cref="Changed"/> fires and the
    /// new effective root is pushed. Returns false with nothing written for a value <see cref="TryNormalize"/> rejects. The pin
    /// check is the caller's (the endpoint answers 409 before calling).</summary>
    public bool TrySetStored(string? url)
    {
        string? value = null;
        if (!string.IsNullOrWhiteSpace(url) && (value = TryNormalize(url)) is null)
        {
            return false;
        }

        _settings.Set(SettingsKey, value);
        return true;
    }

    /// <summary>The registration/<c>update-notify</c> announcement: the catalog's latest release under
    /// <see cref="EffectiveBaseUrl"/>. Null when nothing is published or no root is resolvable yet.</summary>
    public UpdateAnnouncement? Announcement(DownloadsState state)
    {
        if (EffectiveBaseUrl is not { } baseUrl)
        {
            return null;
        }

        var cat = state.Current; // the CURRENT snapshot — re-read per call
        return cat.IsEmpty ? null : new UpdateAnnouncement
        {
            Version = cat.Latest!.Version, // Load guarantees Latest whenever the catalog has versions
            BaseUrl = baseUrl,
            Artifacts = cat.Latest.Artifacts.ToDictionary(x => x.Platform, x => x.Sha256),
        };
    }

    /// <summary>Resolves the pin from the flag value (wins) or the env value. A blank env value means unset. Returns the
    /// normalized root, or an error message for a value that is not an absolute http(s) URL.</summary>
    public static (string? Pin, string? Error) ResolvePin(string? flagValue, string? envValue)
    {
        var raw = flagValue ?? (string.IsNullOrWhiteSpace(envValue) ? null : envValue);
        if (raw is null)
        {
            return (null, null);
        }

        var source = flagValue is not null ? Flag : EnvVar;
        return TryNormalize(raw) is { } pin
            ? (pin, null)
            : (null, $"error: {source} '{raw}' is not an absolute http(s) URL without user info, query or fragment (e.g. https://vpn.example.com/downloads/)");
    }

    /// <summary>Normalizes a downloads root: absolute http/https with a host, no userinfo/query/fragment; scheme and
    /// authority lower-cased (default port dropped), the path forced to end in <c>/</c>. Null for anything else.</summary>
    public static string? TryNormalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        if ((uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || string.IsNullOrEmpty(uri.Host)
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            return null; // a root with a query/fragment cannot be joined as {root}{version}/{file}
        }

        var path = uri.AbsolutePath.EndsWith('/') ? uri.AbsolutePath : uri.AbsolutePath + "/";
        return $"{uri.Scheme.ToLowerInvariant()}://{uri.Authority.ToLowerInvariant()}{path}";
    }
}
