using System.Text.Json;
using IdNet.Core.Mesh;

namespace IdNet.Client.Storage;

/// <summary>The desktop client's per-peer access rules (plan mesh-inter-device-access): persisted to
/// <c>~/.config/idnet/access-rules.json</c> next to profiles/stats, hot-reloaded through a FileSystemWatcher when the
/// file is edited externally (the CLI's <c>access-rules</c> command), and exposed as one shared
/// <see cref="PeerAccessPolicy"/> that every MeshNode consults on its TUN path. Memory is authoritative — a failed or
/// partial disk read keeps the last good list.</summary>
public sealed class AccessRuleStore : IDisposable
{
    private readonly object _gate = new();
    private readonly string _path;
    private List<PeerAccessRule> _rules;
    private FileSystemWatcher? _watcher;

    /// <summary>The live policy handed to every MeshNode — the TUN path reads it on every packet.</summary>
    public PeerAccessPolicy Policy { get; }

    /// <summary><c>access-rules.json</c> in the client state dir (<see cref="ConfigPaths.Directory"/> —
    /// <c>%LOCALAPPDATA%\idnet</c> on Windows, <c>~/.config/idnet</c> elsewhere), next to profiles/stats (no secrets
    /// in it, but 0600 by convention).</summary>
    public static string DefaultPath => ConfigPaths.File("access-rules.json");

    /// <param name="path">Override for tests; null = the default location.</param>
    public AccessRuleStore(string? path = null)
    {
        _path = path ?? DefaultPath;
        var dir = Path.GetDirectoryName(_path);
        if (dir is not null)
        {
            try { Directory.CreateDirectory(dir); } catch { /* unwritable home — memory still works */ }
        }

        _rules = LoadFile() ?? []; // a corrupt file on first start reseeds empty rather than crashing the client
        Policy = new PeerAccessPolicy(_rules.ToList());
        StartWatcher();
    }

    /// <summary>The current rules (a copy — safe to iterate off this object).</summary>
    public IReadOnlyList<PeerAccessRule> Rules { get { lock (_gate) { return _rules.ToList(); } } }

    /// <summary>Adds a rule. Returns the stored rule, or null when an identical one already exists. A nodeId of
    /// <c>"*"</c> (<see cref="PeerAccessRule.AllNodes"/>) is the all-nodes sentinel: it matches every peer while exact-node
    /// rules outrank it.</summary>
    public PeerAccessRule? Add(string nodeId, PeerAccessAction action, List<PortRange>? ports = null)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            throw new ArgumentException("node id is required");
        }

        lock (_gate)
        {
            var rule = new PeerAccessRule(Guid.NewGuid().ToString("N"), nodeId.Trim(), action, NormalizePorts(ports));
            if (_rules.Any(r => r.NodeId.Equals(rule.NodeId, StringComparison.OrdinalIgnoreCase) && r.Action == rule.Action && SamePorts(r.Ports, rule.Ports)))
            {
                return null; // duplicate — the caller reports it as a no-op error
            }

            _rules.Add(rule);
            PersistLocked();
            Policy.SetRules(_rules.ToList()); // swap BEFORE returning: a packet racing this call already sees the new list
            return rule;
        }
    }

    /// <summary>Sets the action of an existing rule in place (the peer panel's allow/block switch): one persist + one
    /// policy swap, so a packet never sees "removed but not yet re-added". Returns the updated rule or null when unknown.</summary>
    public PeerAccessRule? SetAction(string id, PeerAccessAction action)
    {
        lock (_gate)
        {
            var i = _rules.FindIndex(r => r.Id == id);
            if (i < 0)
            {
                return null;
            }

            var updated = _rules[i] with { Action = action };
            // A flip can collide with an existing rule of the other action for the same node+ports — drop that one so
            // "block everything, then allow port 22" never leaves a stale wildcard block behind.
            _rules.RemoveAll(r => r.Id != id && r.NodeId.Equals(updated.NodeId, StringComparison.OrdinalIgnoreCase) && SamePorts(r.Ports, updated.Ports));
            _rules[i] = updated;
            PersistLocked();
            Policy.SetRules(_rules.ToList());
            return updated;
        }
    }

    /// <summary>Removes one rule by its id — or EVERY rule for that node when given a node id (the CLI form). True when anything was removed.
    /// Given the all-nodes sentinel <c>"*"</c> (<see cref="PeerAccessRule.AllNodes"/>) this removes ALL all-nodes rules at once;
    /// the UI deletes them individually by rule id.</summary>
    public bool Remove(string idOrNodeId)
    {
        if (string.IsNullOrWhiteSpace(idOrNodeId))
        {
            return false;
        }

        lock (_gate)
        {
            var key = idOrNodeId.Trim();
            var before = _rules.Count;
            _rules.RemoveAll(r => r.Id == key || r.NodeId.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (_rules.Count == before)
            {
                return false;
            }

            PersistLocked();
            Policy.SetRules(_rules.ToList());
            return true;
        }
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
    /// write in flight, permissions — keeps the last good list.</summary>
    private void ReloadFromDisk()
    {
        lock (_gate)
        {
            var fresh = LoadFile();
            if (fresh is null)
            {
                return;
            }

            _rules = fresh;
            Policy.SetRules(_rules.ToList());
        }
    }

    /// <summary>Null on read/parse failure, empty list when the file does not exist yet.</summary>
    private List<PeerAccessRule>? LoadFile()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<PeerAccessRule>>(File.ReadAllText(_path)) ?? [];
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
            File.WriteAllText(tmp, JsonSerializer.Serialize(_rules));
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
        catch { /* watching is best-effort — the rules still apply, they just need a reconnect to pick up external edits */ }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) =>
        // Debounce: one save fires several events (and our own atomic move fires Renamed+Created); settle before re-reading.
        _ = Task.Delay(TimeSpan.FromMilliseconds(150)).ContinueWith(_ => ReloadFromDisk());

    private static List<PortRange>? NormalizePorts(List<PortRange>? ports) =>
        ports is null ? null : [.. ports.Where(p => p.Start >= 0 && p.End <= 65535).Select(p => new PortRange(Math.Min(p.Start, p.End), Math.Max(p.Start, p.End)))];

    private static bool SamePorts(IReadOnlyList<PortRange>? a, IReadOnlyList<PortRange>? b)
    {
        var x = (a ?? []).OrderBy(r => r.Start).ThenBy(r => r.End);
        var y = (b ?? []).OrderBy(r => r.Start).ThenBy(r => r.End);
        return x.SequenceEqual(y);
    }
}
