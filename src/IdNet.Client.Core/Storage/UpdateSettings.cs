using System.Text.Json;

namespace IdNet.Client.Storage;

/// <summary>The machine-local self-update settings (plan client-auto-update): the opt-in <c>autoUpdate</c> switch, persisted
/// as one JSON object at <c>~/.config/idnet/update-settings.json</c>, shape <c>{ "autoUpdate": false }</c>.
/// Default OFF — applying an update replaces this binary and restarts it, so nothing happens until a human
/// (or a service deploy) opts in. Precedence for the EFFECTIVE value: explicit CLI flag <c>--auto-update on|off</c> &gt;
/// env <c>IDNET_AUTO_UPDATE</c> &gt; this file — resolved once at start-up by CliOptions/DesktopApp, so a service install
/// can pin the switch at deploy time without fighting the web-UI toggle (which writes ONLY this file). Read once per
/// start like dns.json: no watcher — an override is a process-lifetime decision. A corrupt or unreadable file falls
/// back to OFF (the safe default) and the next save rewrites valid JSON over it. Legacy files that still carry the
/// pre-client-desired-state-reconnect one-shot reconnect key load fine — unknown keys are ignored and dropped on the
/// next save (restart restoration lives in connection-state.json now).</summary>
public sealed class UpdateSettings
{
    private readonly object _gate = new();
    private readonly string _path;

    public static string DefaultPath => ConfigPaths.File("update-settings.json");

    // Web serializer defaults → camelCase keys: { "autoUpdate": false } (the shape the plan pins).
    private sealed record FileShape(bool? AutoUpdate);

    private bool _autoUpdate;      // OFF until a file says otherwise — absent key, corrupt file and fresh machine all read as off

    public UpdateSettings(string? path = null)
    {
        _path = path ?? DefaultPath;
        try
        {
            if (!File.Exists(_path))
            {
                return; // fresh machine: the default stands — auto update OFF
            }

            var f = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            _autoUpdate = f?.AutoUpdate ?? false;                     // missing key (hand-edited file) reads as off too — opt-in means opt-in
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

    private void PersistLocked() // caller holds _gate — atomic tmp+move + the conventional 0600, same as RoutingSettings/AccessRuleStore
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(new FileShape(_autoUpdate), new JsonSerializerOptions(JsonSerializerDefaults.Web));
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
