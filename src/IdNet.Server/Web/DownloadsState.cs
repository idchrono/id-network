namespace IdNet.Server.Web;

/// <summary>Mutable catalog holder (plan release-upload-web-ui task 03): the ONE instance Program.cs resolves when
/// downloads are enabled, shared by the public endpoint, the admin card AND the registration announcement — so the
/// single-instance-sharing invariant of the one-shot load survives as sharing of a <em>holder</em>. A successful
/// publish/delete calls <see cref="Reload"/>, which re-runs <see cref="DownloadsCatalog.Load"/> (the only Load call
/// site in the server), swaps <see cref="Current"/> and raises <see cref="Changed"/>; readers never take a lock.
/// The dir is also watched for TOP-LEVEL changes (see <see cref="DownloadsState(string)"/>), so writes that bypass
/// the in-process publisher — the deploy script's rsync publish, a manual fix-up — hot-swap the catalog too.</summary>
/// <remarks>Thread model: publishes reload on request threads, the FS watcher reloads on a timer thread, while
/// registrations and requests read — <c>Current</c> is a volatile reference to an immutable snapshot, so a reader
/// sees either the old or the new catalog, never a torn one. Load never throws (missing/corrupt → empty), so Reload
/// cannot leave <c>Current</c> null or stale-fail.</remarks>
public sealed class DownloadsState : IDisposable
{
    private const int WatchDebounceMs = 500;   // coalesce an rsync burst / publish+watcher double-tap into one reload

    private readonly string _downloadsDir;
    private readonly FileSystemWatcher? _watcher;   // null when the dir did not exist at construction (or enabling failed)
    private readonly Timer? _watchDebounce;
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
        if (!Directory.Exists(downloadsDir))
        {
            return;
        }

        var debounce = new Timer(_ => Reload(), null, Timeout.Infinite, Timeout.Infinite);
        var watcher = new FileSystemWatcher(downloadsDir)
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

    /// <summary>The catalog as of the last load/reload — read per request (announcement, cards, public index).</summary>
    public DownloadsCatalog Current => _current;

    /// <summary>Re-reads the dir from disk, swaps <see cref="Current"/>, then raises <see cref="Changed"/>. Fired by
    /// the <see cref="ReleasePublisher"/> after a successful publish/delete — never after a rejected one — and by the
    /// debounced FS watcher after any top-level change; a pending watcher reload is cancelled first so a direct call
    /// never doubles up.</summary>
    public void Reload()
    {
        _watchDebounce?.Change(Timeout.Infinite, Timeout.Infinite);
        _current = DownloadsCatalog.Load(_downloadsDir);
        Changed?.Invoke();
    }

    /// <summary>Raised once per successful reload (publish/delete, external dir change) — feeds the SSE
    /// <c>downloads</c> event so the UI refetches; subscribers are the per-connection handlers of
    /// <c>EventsEndpoint</c>, exactly like the address/backup events.</summary>
    public event Action? Changed;

    /// <summary>Stops the FS watcher and any pending debounced reload. The catalog itself needs no teardown —
    /// snapshots are immutable and readers are lock-free.</summary>
    public void Dispose()
    {
        _watcher?.Dispose();
        _watchDebounce?.Dispose();
    }
}
