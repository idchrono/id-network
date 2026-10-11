using System.Text.Json;

namespace IdNet.Client.Storage;

/// <summary>The machine-local self-update settings (plan client-auto-update): the opt-in <c>autoUpdate</c> switch and the
/// one-shot <c>autoConnectOnce</c> was-connected marker, persisted as one JSON object at
/// <c>~/.config/idnet/update-settings.json</c>, shape <c>{ "autoUpdate": false, "autoConnectOnce": false }</c>.
/// Default OFF everywhere — applying an update replaces this binary and restarts it, so nothing happens until a human
/// (or a service deploy) opts in. Precedence for the EFFECTIVE value: explicit CLI flag <c>--auto-update on|off</c> &gt;
/// env <c>IDNET_AUTO_UPDATE</c> &gt; this file — resolved once at start-up by CliOptions/DesktopApp, so a service install
/// can pin the switch at deploy time without fighting the web-UI toggle (which writes ONLY this file). Read once per
/// start like dns.json: no watcher — an override is a process-lifetime decision. A corrupt or unreadable file falls
/// back to OFF on both keys (the safe default) and the next save rewrites valid JSON over it.
/// <para><c>autoConnectOnce</c> ONE-SHOT semantics (task 12): set right before an update-triggered install/restart, read +
/// cleared atomically by <see cref="ConsumeAutoConnectOnce"/> at the NEXT start — interactive mode then auto-connects with
/// the previously active profile exactly once; a second start sees no flag and stays idle. Service mode consumes it too
/// (clearing without acting — its unit connects via <c>--config</c> anyway), so the marker can never leak past one restart.</para></summary>
public sealed class UpdateSettings
{
    private readonly object _gate = new();
    private readonly string _path;

    public static string DefaultPath => ConfigPaths.File("update-settings.json");

    // Web serializer defaults → camelCase keys: { "autoUpdate": false, "autoConnectOnce": false } (the shape the plan pins).
    private sealed record FileShape(bool? AutoUpdate, bool? AutoConnectOnce);

    private bool _autoUpdate;      // OFF until a file says otherwise — absent key, corrupt file and fresh machine all read as off
    private bool _autoConnectOnce; // one-shot was-connected marker (task 12): set on an update-triggered exit, consumed once at the next start

    public UpdateSettings(string? path = null)
    {
        _path = path ?? DefaultPath;
        try
        {
            if (!File.Exists(_path))
            {
                return; // fresh machine: the default stands — auto update OFF, no pending one-shot connect
            }

            var f = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            _autoUpdate = f?.AutoUpdate ?? false;                     // missing key (hand-edited file) reads as off too — opt-in means opt-in
            _autoConnectOnce = f?.AutoConnectOnce ?? false;            // same safe default for the one-shot marker
        }
        catch { /* corrupt/unreadable -> safe fallback to OFF, same reseed convention as the other stores; the next save repairs the file */ }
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

    /// <summary>The one-shot was-connected marker as persisted right now (read-only peek — does NOT consume it).</summary>
    public bool AutoConnectOncePending { get { lock (_gate) { return _autoConnectOnce; } } }

    /// <summary>Marks the next start to auto-connect ONCE (plan client-auto-update task 12): called on every update-triggered
    /// exit path right before the install/restart, because a successful install kills this process mid-call — the marker must
    /// already be on disk when that happens. Interactive mode consumes it at its next start; service mode clears it without acting.</summary>
    public void MarkAutoConnectOnce()
    {
        lock (_gate)
        {
            _autoConnectOnce = true;
            PersistLocked();
        }
    }

    /// <summary>Consumes the one-shot marker atomically: true exactly once when it stood (clearing it on disk too), false after.
    /// A start that finds nothing set stays idle — this IS the "consumed exactly once" guarantee across restarts.</summary>
    public bool ConsumeAutoConnectOnce()
    {
        lock (_gate)
        {
            if (!_autoConnectOnce)
            {
                return false;
            }

            _autoConnectOnce = false; // clear BEFORE returning: the read itself is the consumption — a crash after this point loses the marker, never replays it
            PersistLocked();
            return true;
        }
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

            var json = JsonSerializer.Serialize(new FileShape(_autoUpdate, _autoConnectOnce), new JsonSerializerOptions(JsonSerializerDefaults.Web));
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
