using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core.Install;

namespace IdNet.Client.Storage;

/// <summary>The machine-local self-update settings (plan client-auto-update; single announcement-fed source since plan #53):
/// the opt-in <c>autoUpdate</c> switch and the ONE update source, persisted as one JSON object at
/// <c>~/.config/idnet/update-settings.json</c>, shape <c>{ "autoUpdate": bool, "source": url | (omitted), "feedEpoch": 1 }</c>.
/// The source is the connected server's announced downloads root — every registration / update-notify announcement refreshes
/// it (<see cref="SetSource"/>) — and it is the only origin of new versions; it survives restarts so off-mesh checks keep
/// working against the last known root. Spec #378: <c>feedEpoch</c> is the additive one-time migration marker — a file a
/// pre-feed build wrote (a source with no epoch) loads with its source dropped once (the first check falls back to the
/// built-in official feed; the next server announcement re-sets the source through <see cref="SetSource"/>) and the epoch
/// stamped. Auto update defaults OFF — applying an update replaces this binary and restarts it,
/// so nothing happens until a human (or a service deploy) opts in. Precedence for the EFFECTIVE value: explicit CLI flag
/// <c>--auto-update on|off</c> &gt; env <c>IDNET_AUTO_UPDATE</c> &gt; this file — resolved once at start-up by
/// CliOptions/DesktopApp, so a service install can pin the switch at deploy time without fighting the web-UI toggle (which
/// writes ONLY this file). Read once per start like dns.json: no watcher — an override is a process-lifetime decision. A
/// corrupt or unreadable file falls back to the defaults (OFF, no source) and the next save rewrites valid JSON over it.
/// Unknown keys — the legacy <c>sources</c>/<c>selectedSource</c> of the pre-#53 list shape — are ignored by the serializer
/// on read and dropped on the next save; no migration reads them.</summary>
public sealed class UpdateSettings
{
    private readonly object _gate = new();
    private readonly string _path;

    public static string DefaultPath => ConfigPaths.File("update-settings.json");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web); // camelCase keys, the shape the plans pin

    private sealed record FileShape(
        bool? AutoUpdate,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source,
        int? FeedEpoch); // spec #378: additive one-time migration marker — every save stamps 1; a file WITHOUT it predates the official feed

    private bool _autoUpdate;   // OFF until a file says otherwise — absent key, corrupt file and fresh machine all read as off
    private string? _source;    // normalized root (see NormalizeSourceUrl) or null = never announced yet

    /// <summary>Raised after the update source actually changed. Fires outside the store's lock, on the mutating thread;
    /// handlers must be cheap.</summary>
    public event Action? SourceChanged;

    public UpdateSettings(string? path = null)
    {
        _path = path ?? DefaultPath;
        try
        {
            if (!File.Exists(_path))
            {
                return; // fresh machine: the defaults stand — auto update OFF, no source yet
            }

            var f = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path), Json);
            _autoUpdate = f?.AutoUpdate ?? false;              // missing key (hand-edited file) reads as off too — opt-in means opt-in
            _source = TryNormalize(f?.Source);                 // a hand-edited bad root reads as none, never fatal
            if (_source is not null && (f?.FeedEpoch ?? 0) < 1)
            {
                // spec #378 one-time migration: this file was written by a pre-feed build (a source, no epoch marker).
                // The announced root is dropped ONCE — the first check falls back to the built-in official feed, and the
                // next server announcement re-sets the source through SetSource — and the epoch is stamped right here,
                // so the drop is observable on disk even if no save ever follows. No SourceChanged: nothing re-selected
                // the source, the migration did (the trigger loop reads SourceProvider afresh on its next check).
                _source = null;
                PersistLocked();
            }
        }
        catch
        {
            // corrupt/unreadable -> safe fallback to the defaults, same reseed convention as the other stores; the next save repairs the file
            _autoUpdate = false;
            _source = null;
        }
    }

    /// <summary>The persisted auto-update switch. The EFFECTIVE value may be higher up: a CLI/env override wins over this (see DesktopApp.IsAutoUpdateEnabled).</summary>
    public bool AutoUpdate { get { lock (_gate) { return _autoUpdate; } } }

    /// <summary>Sets the switch and persists it atomically (the web-UI toggle's path — writes ONLY this file). Memory stays authoritative on a disk failure, like every sibling store.</summary>
    public void SetAutoUpdate(bool enabled)
    {
        lock (_gate)
        {
            _autoUpdate = enabled;
            PersistLocked();
        }
    }

    /// <summary>The single update source — the connected server's announced downloads root in normalized form — or null while
    /// nothing has ever been announced: no source, no fetch.</summary>
    public string? Source { get { lock (_gate) { return _source; } } }

    /// <summary>Stores an announced downloads root as THE source: normalized through <see cref="NormalizeSourceUrl"/>'s rule —
    /// a null/unusable url leaves everything untouched (an announcement never clears a known root), the same root as now
    /// changes nothing. Otherwise the new root is persisted atomically and <see cref="SourceChanged"/> fires outside the lock.
    /// Returns true only when the source actually changed.</summary>
    public bool SetSource(string? url)
    {
        var normalized = TryNormalize(url);
        if (normalized is null)
        {
            return false; // unusable (or absent) announced root — the standing source stays
        }

        lock (_gate)
        {
            if (normalized == _source)
            {
                return false; // the same announcement again — nothing to persist
            }

            _source = normalized;
            PersistLocked();
        }

        SourceChanged?.Invoke(); // fire OUTSIDE the gate: arbitrary handler code must never run under our lock
        return true;
    }

    /// <summary>The one URL rule for update sources: an absolute <c>http</c>/<c>https</c> URL without user info, query or
    /// fragment; scheme and host lower-cased, the path forced to end in <c>/</c> (so <c>HTTPS://Vpn.Example.com/downloads</c>
    /// and <c>https://vpn.example.com/downloads/</c> are one source). Anything else → <see cref="ArgumentException"/>.</summary>
    public static string NormalizeSourceUrl(string? url) =>
        TryNormalize(url) ?? throw new ArgumentException($"update source '{url}' is not an absolute http(s) URL", nameof(url));

    private static string? TryNormalize(string? url)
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

    private void PersistLocked() // caller holds _gate — atomic tmp+move + the conventional 0600, same as RoutingSettings
    {
        try
        {
            var json = JsonSerializer.Serialize(new FileShape(_autoUpdate, _source, FeedEpoch: 1), Json); // every save stamps the feed epoch (spec #378) — post-migration files always carry it
            // #211: state dir 0700, file BORN 0600 through the shared secret writer (atomic tmp+move) — the old
            // after-move chmod exposed the published file at umask mode until it ran, and skipped Android.
            ServiceFiles.EnsureDirectory(Path.GetDirectoryName(_path)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ServiceFiles.WriteSecretFile(_path, json);
        }
        catch (Exception) { /* disk problem — memory stays authoritative; the next save retries */ }
    }
}
