using System.Net;
using IdNet.Core.Protocol;
using IdNet.Core.Settings;

namespace IdNet.Server.Web;

/// <summary>The server's public update source (plan client-update-sources #38, task 07): the downloads root it announces to
/// clients as <see cref="UpdateAnnouncement.BaseUrl"/> — e.g. <c>https://vpn.example.com/downloads/</c> behind Nginx Proxy
/// Manager. Effective value = the deploy-time pin (<c>--public-downloads-url</c> / <c>IDNET_PUBLIC_DOWNLOADS_URL</c>) &gt; the
/// value stored in <c>&lt;data&gt;/settings.json</c> under <see cref="SettingsKey"/> (written by the admin Web UI) &gt; the
/// mesh root <c>http://{overlayIp}:{web}/downloads/</c> while the web host's mesh listener is bound (issue #40 — /downloads
/// lives on the web port). Constructed by Program.cs only when downloads are enabled, read per registration by the
/// announcement provider, and its <see cref="Changed"/> joins the other <c>PushUpdate</c> triggers so a stored-value change
/// or a mesh listener (re)bind/loss (<see cref="MeshRootChanged"/>) reaches every live member as an <c>update-notify</c>.</summary>
/// <remarks>URL rules mirror the client's <c>UpdateSettings.NormalizeSourceUrl</c> (absolute http/https with a host, no
/// userinfo/query/fragment, lower-cased scheme and authority, exactly one trailing <c>/</c> on the path) so the root a client
/// stores for this server equals the one announced — plus one server-only rule: a loopback host (<c>localhost</c>,
/// <c>127.0.0.0/8</c>, <c>::1</c>) is refused for the pin and the stored value (issue #40: "use this page's address" over an
/// <c>ssh -L</c> tunnel would announce the admin's own machine to every client). The mesh root is not normalized and so not
/// affected. Duplicated here rather than shared through IdNet.Core: the server must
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
    private readonly Func<string?> _meshRoot;

    /// <param name="pin">The already-normalized pin (see <see cref="ResolvePin"/>), or null.</param>
    /// <param name="settings">The server's settings store — source of the stored value and of the change signal.</param>
    /// <param name="meshRoot">The downloads root on the web host's mesh listener (<c>http://{overlayIp}:{web}/downloads/</c>),
    /// null while it is down (exit node not up) — the fallback when nothing is pinned or stored. Read per call.</param>
    public PublicDownloadsSource(string? pin, SettingsStore settings, Func<string?> meshRoot)
    {
        Pin = pin;
        _settings = settings;
        _meshRoot = meshRoot;
        settings.Changed += key =>
        {
            if (key == SettingsKey)
            {
                Changed?.Invoke();
            }
        };
    }

    /// <summary>Fires after the stored value was written (any write, the effective value may stay pinned) and on every
    /// <see cref="MeshRootChanged"/>.</summary>
    public event Action? Changed;

    /// <summary>Signals that the mesh root changed — the mesh listener bound, rebound to a new endpoint or stopped
    /// (Program.cs hangs it on <see cref="WebServer.MeshListenerChanged"/>). Raises <see cref="Changed"/>.</summary>
    public void MeshRootChanged() => Changed?.Invoke();

    /// <summary>The deploy-time pin, normalized; null when not pinned.</summary>
    public string? Pin { get; }

    /// <summary>True when a pin overrides whatever is stored.</summary>
    public bool Pinned => Pin is not null;

    /// <summary>The operator-set root from settings.json, normalized; null when unset, cleared, or not a valid root (a
    /// hand-edited bad value reads as unset rather than being announced).</summary>
    public string? Stored => TryNormalize(_settings.Get<string?>(SettingsKey, null));

    /// <summary>The root announced to clients: pin &gt; stored &gt; the mesh root; null only when nothing is pinned or stored
    /// and the mesh listener is down (no announcement rather than an unreachable URL).</summary>
    public string? EffectiveBaseUrl => Pin ?? Stored ?? _meshRoot();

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
    /// normalized root, or an error message for a value that is not an absolute http(s) URL or points at a loopback host.</summary>
    public static (string? Pin, string? Error) ResolvePin(string? flagValue, string? envValue)
    {
        var raw = flagValue ?? (string.IsNullOrWhiteSpace(envValue) ? null : envValue);
        if (raw is null)
        {
            return (null, null);
        }

        var source = flagValue is not null ? Flag : EnvVar;
        if (TryNormalize(raw) is { } pin)
        {
            return (pin, null);
        }

        return LoopbackHost(raw) is { } host
            ? (null, $"error: {source} '{raw}' {LoopbackReason(host)}")
            : (null, $"error: {source} '{raw}' is not an absolute http(s) URL without user info, query or fragment (e.g. https://vpn.example.com/downloads/)");
    }

    /// <summary>The loopback host (<c>localhost</c>, a <c>127.0.0.0/8</c> address, <c>::1</c>) of an absolute http(s) URL, as
    /// written in the URL (e.g. <c>[::1]</c>); null when the URL does not parse or its host is not loopback. Lets callers tell
    /// "you gave this machine's own address" apart from a malformed URL after <see cref="TryNormalize"/> refused it.</summary>
    public static string? LoopbackHost(string? url) =>
        !string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ? LoopbackHost(uri) : null;

    /// <summary>The rejection text for a loopback root, shared by the pin and the web ui's <c>PUT /api/downloads/source</c>.</summary>
    public static string LoopbackReason(string host) =>
        $"points at the loopback host {host} — every client would look for updates on its own machine; give the address clients reach this server at (e.g. https://vpn.example.com/downloads/)";

    private static string? LoopbackHost(Uri uri)
    {
        var loopback = uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
            ? IPAddress.TryParse(uri.DnsSafeHost, out var ip) && IPAddress.IsLoopback(ip)
            : uri.Host.TrimEnd('.').Equals("localhost", StringComparison.OrdinalIgnoreCase);
        return loopback ? uri.Host : null;
    }

    /// <summary>Normalizes a downloads root: absolute http/https with a non-loopback host (see <see cref="LoopbackHost(string?)"/>),
    /// no userinfo/query/fragment; scheme and authority lower-cased (default port dropped), the path forced to end in <c>/</c>.
    /// Null for anything else.</summary>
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

        if (LoopbackHost(uri) is not null)
        {
            return null; // reachable only from this machine — never a root to announce to clients
        }

        var path = uri.AbsolutePath.EndsWith('/') ? uri.AbsolutePath : uri.AbsolutePath + "/";
        return $"{uri.Scheme.ToLowerInvariant()}://{uri.Authority.ToLowerInvariant()}{path}";
    }
}
