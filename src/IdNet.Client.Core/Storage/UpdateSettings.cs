using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdNet.Client.Storage;

/// <summary>Where an update source came from: added by hand in the Updates card, or registered automatically from a
/// connected server's announcement (keyed by that server's public key, plan client-update-sources).</summary>
public enum UpdateSourceKind
{
    Manual,
    Server,
}

/// <summary>One persisted update source — a downloads root serving <c>manifest.json</c>. <paramref name="Url"/> is always
/// in the normalized form of <see cref="UpdateSettings.NormalizeSourceUrl"/>; <paramref name="ServerKey"/> is set only for
/// <see cref="UpdateSourceKind.Server"/> entries.</summary>
public sealed record UpdateSource(string Url, UpdateSourceKind Kind, string? ServerKey);

/// <summary>The machine-local self-update settings (plans client-auto-update, client-update-sources): the opt-in
/// <c>autoUpdate</c> switch and the update-source list with its single selected source, persisted as one JSON object at
/// <c>~/.config/idnet/update-settings.json</c>, shape
/// <c>{ "autoUpdate": false, "sources": [ { "url", "kind": "manual" | "server", "serverKey"? } ], "selectedSource": url | null }</c>.
/// Auto update defaults OFF — applying an update replaces this binary and restarts it, so nothing happens until a human
/// (or a service deploy) opts in. Precedence for the EFFECTIVE value: explicit CLI flag <c>--auto-update on|off</c> &gt;
/// env <c>IDNET_AUTO_UPDATE</c> &gt; this file — resolved once at start-up by CliOptions/DesktopApp, so a service install
/// can pin the switch at deploy time without fighting the web-UI toggle (which writes ONLY this file). Read once per
/// start like dns.json: no watcher — an override is a process-lifetime decision. A corrupt or unreadable file falls
/// back to the defaults (OFF, sources never initialized) and the next save rewrites valid JSON over it. Unknown keys are
/// ignored and dropped on the next save.
/// <para>A file without a <c>sources</c> key (a v1 file, a fresh machine) reads as <see cref="SourcesInitialized"/> = false —
/// the one-time migration trigger — and keeps writing the v1 shape until the list is initialized; an empty array means
/// "initialized, empty".</para></summary>
public sealed class UpdateSettings
{
    private readonly object _gate = new();
    private readonly string _path;

    public static string DefaultPath => ConfigPaths.File("update-settings.json");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web); // camelCase keys, the shape the plans pin

    private sealed record SourceShape(
        string? Url,
        string? Kind,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ServerKey);

    private sealed record FileShape(bool? AutoUpdate, List<SourceShape>? Sources, string? SelectedSource);

    // Written while the source list was never initialized: no "sources" key, so the migration trigger survives an autoUpdate toggle.
    private sealed record UninitializedFileShape(bool AutoUpdate);

    private bool _autoUpdate;              // OFF until a file says otherwise — absent key, corrupt file and fresh machine all read as off
    private List<UpdateSource>? _sources;  // null = never initialized (no "sources" key on disk)
    private string? _selected;             // always the Url of an entry in _sources, or null

    /// <summary>Raised after the source list or the selection actually changed. Fires outside the store's lock, on the
    /// mutating thread; handlers must be cheap.</summary>
    public event Action? SourcesChanged;

    public UpdateSettings(string? path = null)
    {
        _path = path ?? DefaultPath;
        try
        {
            if (!File.Exists(_path))
            {
                return; // fresh machine: the defaults stand — auto update OFF, sources never initialized
            }

            var f = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path), Json);
            _autoUpdate = f?.AutoUpdate ?? false;                     // missing key (hand-edited file) reads as off too — opt-in means opt-in
            if (f?.Sources is { } stored)
            {
                _sources = [];
                foreach (var s in stored)
                {
                    var url = TryNormalize(s?.Url);
                    if (url is null || _sources.Any(e => e.Url == url))
                    {
                        continue; // a hand-edited bad or duplicate entry is dropped, never fatal
                    }

                    var isServer = string.Equals(s!.Kind, "server", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s.ServerKey);
                    _sources.Add(isServer ? new UpdateSource(url, UpdateSourceKind.Server, s.ServerKey) : new UpdateSource(url, UpdateSourceKind.Manual, null));
                }

                var selected = TryNormalize(f.SelectedSource);
                _selected = _sources.Any(e => e.Url == selected) ? selected : null; // a selection naming no entry reads as none
            }
        }
        catch
        {
            // corrupt/unreadable -> safe fallback to the defaults, same reseed convention as the other stores; the next save repairs the file
            _autoUpdate = false;
            _sources = null;
            _selected = null;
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

    /// <summary>The update sources (a snapshot — safe to iterate off this object); empty while never initialized.</summary>
    public IReadOnlyList<UpdateSource> Sources { get { lock (_gate) { return _sources?.ToList() ?? []; } } }

    /// <summary>The Url of the selected source — the only origin of new versions — or null when none is selected.</summary>
    public string? SelectedSource { get { lock (_gate) { return _selected; } } }

    /// <summary>False while the file has no <c>sources</c> key (v1 file, fresh machine, corrupt file) — the trigger for the
    /// one-time migration through <see cref="InitializeSources"/>. Any mutator initializes the list.</summary>
    public bool SourcesInitialized { get { lock (_gate) { return _sources is not null; } } }

    /// <summary>The one URL rule for update sources: an absolute <c>http</c>/<c>https</c> URL without user info, query or
    /// fragment; scheme and host lower-cased, the path forced to end in <c>/</c> (so <c>HTTPS://Vpn.Example.com/downloads</c>
    /// and <c>https://vpn.example.com/downloads/</c> are one source). Anything else → <see cref="ArgumentException"/>.</summary>
    public static string NormalizeSourceUrl(string? url) =>
        TryNormalize(url) ?? throw new ArgumentException($"update source '{url}' is not an absolute http(s) URL", nameof(url));

    /// <summary>Adds a manual source and persists it. The first source becomes selected when none is. Invalid or
    /// duplicate (after normalization) URL → <see cref="ArgumentException"/>, nothing changed.</summary>
    public UpdateSource Add(string url)
    {
        var normalized = NormalizeSourceUrl(url);
        UpdateSource added;
        lock (_gate)
        {
            var list = _sources ?? [];
            if (list.Any(e => e.Url == normalized))
            {
                throw new ArgumentException($"update source '{normalized}' is already in the list", nameof(url));
            }

            added = new UpdateSource(normalized, UpdateSourceKind.Manual, null);
            list.Add(added);
            _sources = list;
            _selected ??= normalized;
            PersistLocked();
        }

        SourcesChanged?.Invoke(); // fire OUTSIDE the gate: arbitrary handler code must never run under our lock
        return added;
    }

    /// <summary>Removes a source and persists. Removing the selected source leaves no selection. Invalid or unknown URL →
    /// <see cref="ArgumentException"/>.</summary>
    public void Remove(string url)
    {
        var normalized = NormalizeSourceUrl(url);
        lock (_gate)
        {
            var i = _sources?.FindIndex(e => e.Url == normalized) ?? -1;
            if (i < 0)
            {
                throw new ArgumentException($"update source '{normalized}' is not in the list", nameof(url));
            }

            _sources!.RemoveAt(i);
            if (_selected == normalized)
            {
                _selected = null;
            }

            PersistLocked();
        }

        SourcesChanged?.Invoke();
    }

    /// <summary>Selects a source and persists. Invalid or unknown URL → <see cref="ArgumentException"/>; selecting the
    /// already-selected source changes nothing.</summary>
    public void Select(string url)
    {
        var normalized = NormalizeSourceUrl(url);
        lock (_gate)
        {
            if (_sources?.Any(e => e.Url == normalized) != true)
            {
                throw new ArgumentException($"update source '{normalized}' is not in the list", nameof(url));
            }

            if (_selected == normalized)
            {
                return;
            }

            _selected = normalized;
            PersistLocked();
        }

        SourcesChanged?.Invoke();
    }

    /// <summary>Registers or refreshes a connected server's source. The entry carrying <paramref name="serverKey"/> is
    /// updated in place (a selection pointing at its old URL follows it); otherwise a server entry is added and becomes
    /// selected only when nothing is. Never changes an existing different selection. Returns true when something changed.
    /// Invalid URL, empty key, or a URL already held by another entry → <see cref="ArgumentException"/>, nothing changed.</summary>
    public bool UpsertServer(string serverKey, string url)
    {
        if (string.IsNullOrWhiteSpace(serverKey))
        {
            throw new ArgumentException("server key is required", nameof(serverKey));
        }

        var normalized = NormalizeSourceUrl(url);
        lock (_gate)
        {
            var list = _sources ?? [];
            var i = list.FindIndex(e => e.Kind == UpdateSourceKind.Server && e.ServerKey == serverKey);
            if (i >= 0 && list[i].Url == normalized)
            {
                return false; // the same announcement again — nothing to persist
            }

            if (list.Any(e => e.Url == normalized))
            {
                throw new ArgumentException($"update source '{normalized}' is already in the list", nameof(url));
            }

            var entry = new UpdateSource(normalized, UpdateSourceKind.Server, serverKey);
            if (i >= 0)
            {
                if (_selected == list[i].Url)
                {
                    _selected = normalized; // the selection follows its server's moved root
                }

                list[i] = entry;
            }
            else
            {
                list.Add(entry);
                _selected ??= normalized;
            }

            _sources = list;
            PersistLocked();
        }

        SourcesChanged?.Invoke();
        return true;
    }

    /// <summary>One-shot initializer for the v1 migration: when the list was never initialized, stores
    /// <paramref name="entries"/> (invalid and duplicate URLs skipped, first one wins) and selects
    /// <paramref name="selected"/> when it names one of them, then persists — even an empty result, so the migration does
    /// not run again. Returns false (and changes nothing) when the list is already initialized.</summary>
    public bool InitializeSources(IEnumerable<UpdateSource> entries, string? selected)
    {
        bool changed;
        lock (_gate)
        {
            if (_sources is not null)
            {
                return false;
            }

            var list = new List<UpdateSource>();
            foreach (var e in entries)
            {
                var url = TryNormalize(e.Url);
                if (url is null || list.Any(x => x.Url == url))
                {
                    continue;
                }

                var isServer = e.Kind == UpdateSourceKind.Server && !string.IsNullOrWhiteSpace(e.ServerKey);
                list.Add(isServer ? new UpdateSource(url, UpdateSourceKind.Server, e.ServerKey) : new UpdateSource(url, UpdateSourceKind.Manual, null));
            }

            var sel = TryNormalize(selected);
            _sources = list;
            _selected = list.Any(x => x.Url == sel) ? sel : null;
            changed = list.Count > 0;
            PersistLocked();
        }

        if (changed)
        {
            SourcesChanged?.Invoke();
        }

        return true;
    }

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

    private void PersistLocked() // caller holds _gate — atomic tmp+move + the conventional 0600, same as RoutingSettings/AccessRuleStore
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }

            var json = _sources is null
                ? JsonSerializer.Serialize(new UninitializedFileShape(_autoUpdate), Json)
                : JsonSerializer.Serialize(new FileShape(
                    _autoUpdate,
                    [.. _sources.Select(s => new SourceShape(s.Url, s.Kind == UpdateSourceKind.Server ? "server" : "manual", s.ServerKey))],
                    _selected), Json);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true); // rename is atomic on POSIX — a reader never sees a partial file
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                try { File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { /* best effort */ }
            }
        }
        catch (Exception) { /* disk problem — memory stays authoritative; the next save retries */ }
    }
}
