using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Core.Net;

namespace IdNet.Client.Storage;

/// <summary>The desktop client's port forwards (plan port-forwarding): persisted to
/// <c>~/.config/idnet/port-forwards.json</c> next to access-rules, hot-reloaded through a FileSystemWatcher when the
/// file is edited externally (the CLI's <c>port-forwards</c> command, a hand edit), and read live by the
/// <see cref="PortForwarder"/> relay. Memory is authoritative — a failed or partial disk read keeps the last good
/// list. The <see cref="Changed"/> event fires after every content-changing in-memory swap (mutators AND external
/// reloads alike) so a live relay reconciles without reconnect.</summary>
public sealed class PortForwardStore : IDisposable
{
    private readonly object _gate = new();
    private readonly string _path;
    private List<PortForwardRule> _forwards;
    private FileSystemWatcher? _watcher;

    /// <summary>Raised after the persisted in-memory list actually changed — mutators and external-edit reloads
    /// alike — so the live relay reconciles. Handlers must be cheap; they run on whichever thread mutated the store.</summary>
    public event Action? Changed;

    /// <summary><c>port-forwards.json</c> in the client state dir (<see cref="ConfigPaths.Directory"/> —
    /// <c>%LOCALAPPDATA%\idnet</c> on Windows, <c>~/.config/idnet</c> elsewhere), next to access-rules.json (no
    /// secrets in it, but 0600 by convention).</summary>
    public static string DefaultPath => ConfigPaths.File("port-forwards.json");

    /// <param name="path">Override for tests; null = the default location.</param>
    public PortForwardStore(string? path = null)
    {
        _path = path ?? DefaultPath;
        var dir = Path.GetDirectoryName(_path);
        if (dir is not null)
        {
            try { Directory.CreateDirectory(dir); } catch { /* unwritable home — memory still works */ }
        }

        _forwards = LoadFile() ?? []; // a corrupt file on first start reseeds empty rather than crashing the client
        StartWatcher();
    }

    /// <summary>The current forwards (a copy — safe to iterate off this object).</summary>
    public IReadOnlyList<PortForwardRule> Forwards { get { lock (_gate) { return _forwards.ToList(); } } }

    /// <summary>Adds a forward. Returns the stored rule, or null when the listen port is already taken. Validates
    /// before storing and canonicalizes the target IP (parse → dotted string), so <c>192.168.001.005</c> and
    /// <c>192.168.1.5</c> are one address everywhere.</summary>
    public PortForwardRule? Add(int listenPort, string targetIp, int targetPort)
    {
        var listen = PortForward.ValidatePort(listenPort, "listen port");
        var ip = PortForward.ValidateTargetIp(targetIp);
        var target = PortForward.ValidatePort(targetPort, "target port");

        PortForwardRule? added = null;
        lock (_gate)
        {
            if (!_forwards.Any(r => r.ListenPort == listen))
            {
                added = new PortForwardRule(Guid.NewGuid().ToString("N"), listen, ip, target);
                _forwards.Add(added);
                PersistLocked();
            }
            // else: duplicate listen port — the caller reports it as a conflict (409)
        }

        if (added is not null)
        {
            Changed?.Invoke(); // fire OUTSIDE the gate: arbitrary handler code must never run under our lock
        }

        return added;
    }

    /// <summary>The PUT contract: present args replace, nulls keep. Returns the merged rule with
    /// <see cref="PortForwardUpdateResult.Updated"/>, or null with <see cref="PortForwardUpdateResult.NotFound"/>
    /// (unknown id) / <see cref="PortForwardUpdateResult.Duplicate"/> (the merged listen port collides with another
    /// rule — nothing is changed in that case) — callers need those apart (HTTP 404 vs 409).</summary>
    public (PortForwardRule? Rule, PortForwardUpdateResult Result) Update(string id, int? listenPort, string? targetIp, int? targetPort)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return (null, PortForwardUpdateResult.NotFound);
        }

        var listen = listenPort is null ? null : (int?)PortForward.ValidatePort(listenPort.Value, "listen port");
        var ip = targetIp is null ? null : PortForward.ValidateTargetIp(targetIp);
        var target = targetPort is null ? null : (int?)PortForward.ValidatePort(targetPort.Value, "target port");

        PortForwardRule? updated = null;
        var result = PortForwardUpdateResult.NotFound;
        lock (_gate)
        {
            var i = _forwards.FindIndex(r => r.Id == id);
            if (i >= 0)
            {
                var merged = _forwards[i] with
                {
                    ListenPort = listen ?? _forwards[i].ListenPort,
                    TargetIp = ip ?? _forwards[i].TargetIp,
                    TargetPort = target ?? _forwards[i].TargetPort,
                };
                if (_forwards.Any(r => r.Id != id && r.ListenPort == merged.ListenPort))
                {
                    result = PortForwardUpdateResult.Duplicate; // merged rule discarded — the original stays
                }
                else
                {
                    _forwards[i] = merged;
                    PersistLocked();
                    updated = merged;
                    result = PortForwardUpdateResult.Updated;
                }
            }
        }

        if (updated is not null)
        {
            Changed?.Invoke();
        }

        return (updated, result);
    }

    /// <summary>Removes one rule by its id. True when it existed.</summary>
    public bool Remove(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var removed = false;
        lock (_gate)
        {
            var key = id.Trim();
            var before = _forwards.Count;
            _forwards.RemoveAll(r => r.Id == key);
            removed = _forwards.Count < before;
            if (removed)
            {
                PersistLocked();
            }
        }

        if (removed)
        {
            Changed?.Invoke();
        }

        return removed;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try { _watcher?.Dispose(); } catch { /* shutting down anyway */ }
            _watcher = null;
        }
    }

    // ---- internals ------------------------------------------------------------------------

    /// <summary>Re-reads the file after an external edit (the watcher's debounced callback). A failed read — a partial
    /// write in flight, permissions — keeps the last good list; a real content change raises <see cref="Changed"/>.</summary>
    private void ReloadFromDisk()
    {
        List<PortForwardRule> old;
        List<PortForwardRule>? fresh;
        lock (_gate)
        {
            fresh = LoadFile();
            if (fresh is null)
            {
                return;
            }

            old = _forwards;
            _forwards = fresh;
        }

        // Our own persists round-trip through the watcher too — comparing (records carry value equality) keeps those
        // no-op reloads from firing spurious reconciles (and from "reverting" state that is already current).
        if (!old.SequenceEqual(fresh))
        {
            Changed?.Invoke();
        }
    }

    /// <summary>Null on read/parse failure (the caller keeps what it has), otherwise the list with invalid entries
    /// dropped — a hand-edited file must never put an unvalidated rule in front of the relay. Empty list when the
    /// file does not exist yet.</summary>
    private List<PortForwardRule>? LoadFile()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            var raw = JsonSerializer.Deserialize<List<PortForwardRule>>(File.ReadAllText(_path)) ?? [];
            var valid = new List<PortForwardRule>(raw.Count);
            var seenPorts = new HashSet<int>();
            foreach (var rule in raw)
            {
                try
                {
                    var listen = PortForward.ValidatePort(rule.ListenPort, "listen port");
                    var ip = PortForward.ValidateTargetIp(rule.TargetIp);
                    var target = PortForward.ValidatePort(rule.TargetPort, "target port");
                    if (seenPorts.Add(listen))
                    {
                        valid.Add(new PortForwardRule(rule.Id, listen, ip, target)); // canonicalized like every writer path
                    }
                }
                catch (ArgumentException) { /* a hand edit with garbage skips that entry — the good ones still load */ }
            }

            return valid;
        }
        catch (Exception) { return null; } // corrupt/partial — the caller keeps what it has
    }

    /// <summary>Atomic tmp+move so an external reader (the CLI, a hand edit) never sees a half-written file.</summary>
    private void PersistLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_forwards));
            File.Move(tmp, _path, overwrite: true); // rename is atomic on POSIX
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                try { File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { /* best effort */ }
            }
        }
        catch (Exception) { /* disk problem — memory stays authoritative; the next save retries */ }
    }

    private void StartWatcher()
    {
        var dir = Path.GetDirectoryName(_path);
        if (dir is null || !Directory.Exists(dir))
        {
            return; // nothing to watch yet — saves create it, and a later reload picks up external edits anyway
        }

        try
        {
            _watcher = new FileSystemWatcher(dir, Path.GetFileName(_path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
            };
            // All three: editors write in place (Changed), create the file fresh (Created), or save via temp+rename —
            // which is also how THIS store persists, so Renamed must be watched to survive our own writes.
            _watcher.Changed += OnFileEvent;
            _watcher.Created += OnFileEvent;
            _watcher.Renamed += OnFileEvent;
            _watcher.EnableRaisingEvents = true;
        }
        catch { /* watching is best-effort — the forwards still apply, they just need a restart to pick up external edits */ }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) =>
        // Debounce: one save fires several events (and our own atomic move fires Renamed+Created); settle before re-reading.
        _ = Task.Delay(TimeSpan.FromMilliseconds(150)).ContinueWith(_ => ReloadFromDisk());
}

/// <summary>Outcome of <see cref="PortForwardStore.Update"/> — callers need "unknown id" (HTTP 404) apart from
/// "another rule already listens on that port" (HTTP 409).</summary>
public enum PortForwardUpdateResult
{
    Updated,
    NotFound,
    Duplicate,
}
