namespace IdNet.Server.Web;

using IdNet.Core.Protocol;
using IdNet.Core.Updates;
using IdNet.Server.Logging;
using IdNet.Server.Maintenance;

/// <summary>Mutable catalog holder (plan release-upload-web-ui task 03): the ONE instance Program.cs resolves when
/// downloads are enabled, shared by the public endpoint, the admin card AND the registration announcement — so the
/// single-instance-sharing invariant of the one-shot load survives as sharing of a <em>holder</em>. A successful
/// publish/delete calls <see cref="Reload"/>, which re-runs <see cref="DownloadsCatalog.Load"/> (the only Load call
/// site in the server), swaps <see cref="Current"/> and raises <see cref="Changed"/>; readers never take a lock.
/// The dir is also watched for TOP-LEVEL changes (see <see cref="DownloadsState(string)"/>), so writes that bypass
/// the in-process publisher — the deploy script's rsync publish, a manual fix-up — hot-swap the catalog too.
/// Spec #236 added <see cref="Migrate"/>: the Web UI can point the holder at another dir live — same instance, so every
/// subscriber (the SSE stream, the runtime's announcement forwarder) keeps working across a dir switch.</summary>
/// <remarks>Thread model: publishes reload on request threads, the FS watcher reloads on a timer thread, while
/// registrations and requests read — <c>Current</c> is a volatile reference to an immutable snapshot, so a reader
/// sees either the old or the new catalog, never a torn one. Load never throws (missing/corrupt → empty), so Reload
/// cannot leave <c>Current</c> null or stale-fail. <c>Migrate</c> is the only writer of the dir and serializes with
/// Reload on <c>_gate</c>; readers stay lock-free.</remarks>
public sealed class DownloadsState : IDisposable
{
    private const int WatchDebounceMs = 500;   // coalesce an rsync burst / publish+watcher double-tap into one reload

    private readonly object _gate = new();     // serializes Reload against Migrate (the dir is read under it)
    private string _downloadsDir;
    private FileSystemWatcher? _watcher;       // null when the dir did not exist (or enabling failed)
    private Timer? _watchDebounce;
    private volatile DownloadsCatalog _current;

    /// <summary>Resolves the dir and loads the initial catalog — the single Load every surface then shares. When the
    /// dir exists, a top-level <see cref="FileSystemWatcher"/> schedules a debounced <see cref="Reload"/> for every
    /// top-level change: <c>manifest.json</c> (the publisher rewrites it atomically; so does the deploy script's
    /// remote publish) and version-dir create/delete/rename (publish move-in, prune). Rsync traffic <em>inside</em>
    /// a version dir never fires (<c>IncludeSubdirectories = false</c>), so one whole external deploy collapses to
    /// one reload; the in-process publish path calls <see cref="Reload"/> directly and the watcher's follow-up is
    /// cancelled there — no double tap. A dir absent at construction is simply not watched (tests pass temp dirs
    /// that the publisher creates later; production units get the dir from the installer).</summary>
    public DownloadsState(string downloadsDir)
    {
        _downloadsDir = downloadsDir;
        _current = DownloadsCatalog.Load(downloadsDir);
        TrySetupWatcher();
    }

    /// <summary>The dir this holder loads — stable for the object's whole life except across a
    /// <see cref="Migrate"/> (spec #236 live dir switch).</summary>
    public string Dir { get { lock (_gate) { return _downloadsDir; } } }

    /// <summary>The catalog as of the last load/reload — read per request (announcement, cards, public index).</summary>
    public DownloadsCatalog Current => _current;

    /// <summary>Re-reads the dir from disk, swaps <see cref="Current"/>, then raises <see cref="Changed"/>. Fired by
    /// the <see cref="ReleasePublisher"/> after a successful publish/delete — never after a rejected one — and by the
    /// debounced FS watcher after any top-level change; a pending watcher reload is cancelled first so a direct call
    /// never doubles up.</summary>
    public void Reload()
    {
        lock (_gate)
        {
            _watchDebounce?.Change(Timeout.Infinite, Timeout.Infinite);
            try
            {
                _current = DownloadsCatalog.Load(_downloadsDir);
            }
            catch (Exception e)
            {
                // spec #278: the FS-watcher Timer calls this on a thread-pool thread — an escaping throw takes the
                // process down. Load is total; this is the belt: keep the last good catalog, log, keep serving.
                ServerLog.Warn($"downloads: reload failed — {e.Message}; keeping the previous catalog");
            }
        }

        Changed?.Invoke();
    }

    /// <summary>Switches the watched dir IN PLACE (spec #236 task 02 — <c>PUT /api/downloads/config {"dir": …}</c>):
    /// disposes the old watcher, re-points, arms a watcher on the new dir when it exists, and reloads (raising
    /// <see cref="Changed"/>, so subscribers see the switch through the same event). Keeping the instance — instead of
    /// constructing a new holder — is what lets the SSE bridge and the announcement forwarder survive the move.</summary>
    public void Migrate(string downloadsDir)
    {
        ArgumentNullException.ThrowIfNull(downloadsDir);
        lock (_gate)
        {
            if (string.Equals(Path.GetFullPath(downloadsDir), Path.GetFullPath(_downloadsDir), StringComparison.Ordinal))
            {
                return; // same dir — nothing to move; the caller's persist already recorded it
            }

            _watcher?.Dispose();
            _watchDebounce?.Dispose();
            _watcher = null;
            _watchDebounce = null;
            _downloadsDir = downloadsDir;
            TrySetupWatcherLocked();
        }

        Reload(); // loads the new dir and announces — subscribers re-read Current
    }

    /// <summary>Raised once per successful reload (publish/delete, external dir change) — feeds the SSE
    /// <c>downloads</c> event so the UI refetches; subscribers are the per-connection handlers of
    /// <c>EventsEndpoint</c>, exactly like the address/backup events.</summary>
    public event Action? Changed;

    /// <summary>Stops the FS watcher and any pending debounced reload. The catalog itself needs no teardown —
    /// snapshots are immutable and readers are lock-free.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _watcher?.Dispose();
            _watchDebounce?.Dispose();
            _watcher = null;
            _watchDebounce = null;
        }
    }

    // ---- internals (callers hold _gate unless noted) -----------------------------------------------

    private void TrySetupWatcher()
    {
        lock (_gate)
        {
            TrySetupWatcherLocked();
        }
    }

    private void TrySetupWatcherLocked()
    {
        if (!Directory.Exists(_downloadsDir))
        {
            return;
        }

        var debounce = new Timer(_ => Reload(), null, Timeout.Infinite, Timeout.Infinite);
        var watcher = new FileSystemWatcher(_downloadsDir)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        watcher.Created += (_, _) => debounce.Change(WatchDebounceMs, Timeout.Infinite);
        watcher.Changed += (_, _) => debounce.Change(WatchDebounceMs, Timeout.Infinite);
        watcher.Deleted += (_, _) => debounce.Change(WatchDebounceMs, Timeout.Infinite);
        watcher.Renamed += (_, _) => debounce.Change(WatchDebounceMs, Timeout.Infinite);
        watcher.Error += (_, _) => debounce.Change(WatchDebounceMs, Timeout.Infinite);   // watch lost / buffer overflow → reload as the safety net
        try
        {
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
            _watchDebounce = debounce;
        }
        catch (Exception)
        {
            watcher.Dispose();
            debounce.Dispose();
        }
    }
}

/// <summary>The LIVE downloads surface (spec #236 task 02): the enabled/dir state the Web UI edits through
/// <c>GET/PUT /api/downloads/config</c>, plus the catalog holder, the release publisher and the update-signing key that
/// only EXIST while enabled. The /downloads routes stay mapped and consult <see cref="Enabled"/> per request (404 public,
/// 503 writes), so enabling is a state flip here — never a re-map. Enabling loads the signing key via
/// <see cref="UpdateSigningKeyStore.LoadOrMint"/>: mint-if-absent, NEVER overwrite, and a corrupt file throws (surfaced as
/// a clear 500 — the boot path keeps its fatal posture). Toggling and dir switches raise <see cref="Changed"/>, which
/// Program.cs rides into an update-notify push, so registrations answer with or without the announcement immediately.
/// One instance per process (both Kestrel hosts share the same WebOptions).</summary>
public sealed class DownloadsRuntime : IDisposable
{
    private readonly object _gate = new();
    private readonly string _signKeyPath;
    private readonly string _dataDir;
    private readonly Func<string?>? _backupDirectory;
    private UpdateSigningKeyStore? _signKey; // stays loaded across a disable — re-enable never re-reads a file it already trusted
    private ReleasePublisher? _publisher;
    private volatile bool _enabled;

    /// <param name="dir">The boot-resolved downloads dir (env &gt; settings &gt; the sibling of the data dir).</param>
    /// <param name="dataDir">The server data dir — home of <c>update-sign-key.json</c>, and the dir a downloads dir may not overlap.</param>
    /// <param name="backupDirectory">The effective backup dir, read per <see cref="CheckDir"/> (Program.cs passes
    /// <c>() =&gt; backups.EffectiveDirectoryPath</c>); null = no backup-vs-downloads rule.</param>
    public DownloadsRuntime(string dir, string dataDir, Func<string?>? backupDirectory = null)
    {
        State = new DownloadsState(dir);
        State.Changed += () => Changed?.Invoke(); // catalog reloads ride the same event as toggles/dir switches
        _signKeyPath = Path.Combine(dataDir, UpdateSigningKeyStore.FileName);
        _dataDir = dataDir;
        _backupDirectory = backupDirectory;
    }

    /// <summary>Why <paramref name="dir"/> cannot become the downloads dir (spec #315: it overlaps the data dir or the
    /// effective backup dir), or null when it may — <c>PUT /api/downloads/config</c> asks before anything moves.</summary>
    public string? CheckDir(string dir) => DirectoryOverlap.CheckDownloadsDir(_dataDir, dir, _backupDirectory?.Invoke());

    /// <summary>The one catalog holder — created eagerly (Load never throws) and re-pointed with
    /// <see cref="DownloadsState.Migrate"/>, so subscribers wired once at startup survive every switch.</summary>
    public DownloadsState State { get; }

    /// <summary>The announced downloads root (plan #38). Assigned once by Program.cs right after construction
    /// (its mesh-root closure needs the web host); null until then means nothing is announced.</summary>
    public PublicDownloadsSource? Source { get; set; }

    /// <summary>Whether /downloads answers at all — the per-request gate for the public routes and the card.</summary>
    public bool Enabled => _enabled;

    /// <summary>The dir currently served/watched (follows <see cref="SetDir"/> live).</summary>
    public string Dir => State.Dir;

    /// <summary>The kernel behind the write routes — present only while enabled; the routes answer 503 without it.</summary>
    public ReleasePublisher? Publisher => Volatile.Read(ref _publisher);

    /// <summary>The hex public half stamped into join-configs + Registered — null while disabled (the wire field is
    /// omitted, old shape).</summary>
    public string? SignPublicKey => _enabled ? Volatile.Read(ref _signKey)?.PublicHex : null;

    /// <summary>Raised after a catalog reload (forwarded from <see cref="State"/>), a successful enable, a disable and a
    /// dir switch — Program.cs pushes the fresh (possibly null) announcement to every live member through it.</summary>
    public event Action? Changed;

    /// <summary>The registration / update-notify announcement: the catalog's latest under the effective root —
    /// null while disabled (the registration reply omits the field), so disabling drops announcements without a restart.</summary>
    public UpdateAnnouncement? Announcement() => _enabled && Source is { } src ? src.Announcement(State) : null;

    /// <summary>Boot-time activation when the switch came up enabled: the caller has already loaded/minted the key
    /// through the fatal boot path and passes it in — only the publisher is wired here, and no event fires (nothing is
    /// subscribed yet; startup behavior stays byte-identical).</summary>
    public void ActivateAtBoot(UpdateSigningKeyStore key)
    {
        lock (_gate)
        {
            _signKey = key;
            _publisher = NewPublisher();
            _enabled = true;
        }
    }

    /// <summary>Runtime enable (<c>PUT /api/downloads/config {"enabled":true}</c>): loads the signing key, minting it
    /// when <c>update-sign-key.json</c> is ABSENT and never touching an existing file; wires the publisher on the current
    /// dir. Throws <see cref="InvalidDataException"/> (corrupt key file) or IOException for the endpoint to answer 500 —
    /// nothing flips then, downloads stay off.</summary>
    public void Enable()
    {
        lock (_gate)
        {
            if (_enabled)
            {
                return;
            }

            var key = _signKey ?? UpdateSigningKeyStore.LoadOrMint(_signKeyPath, out _); // mint-if-absent; corrupt throws before any state moves
            _signKey = key;
            _publisher = NewPublisher();
            _enabled = true;
        }

        Changed?.Invoke();
    }

    /// <summary>Runtime disable: the public routes answer 404, the write routes 503, and registrations drop the
    /// announcement (Announcement() reads the flag). The catalog holder and the loaded key survive for a later re-enable;
    /// only the publisher goes away — retired with it, after the lock, goes the replaced instance's stale-staging
    /// sweep (<see cref="ReleasePublisher.Dispose"/>; harmless to an in-flight publish, which keeps its disk ops).</summary>
    public void Disable()
    {
        ReleasePublisher? replaced;
        lock (_gate)
        {
            if (!_enabled)
            {
                return;
            }

            _enabled = false;
            replaced = _publisher;
            _publisher = null;
        }

        replaced?.Dispose(); // after the lock — Dispose only stops the sweep timer, so a publish still running on it is unaffected
        Changed?.Invoke();
    }

    /// <summary>Points the surface at another dir (spec #236 "dir switch re-reads the catalog"): migrates the holder
    /// (watcher + reload + event) and re-wires the enabled publisher on the new path, disposing the replaced instance
    /// (after the lock) so the old dir's stale-staging sweep retires promptly. The caller persists the setting.</summary>
    public void SetDir(string dir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dir);
        State.Migrate(dir);
        ReleasePublisher? replaced = null;
        lock (_gate)
        {
            if (_enabled)
            {
                replaced = _publisher;
                _publisher = NewPublisher();
            }
        }

        replaced?.Dispose(); // after the lock; harmless to an in-flight publish on the old dir (Dispose only stops its sweep)
    }

    public void Dispose() => State.Dispose();

    private ReleasePublisher NewPublisher() => new(State.Dir, onChanged: State.Reload, signingKeyPath: _signKeyPath);
}
