using System.Text.Json;

namespace IdNet.Client.Storage;

/// <summary>The client's persisted desired connection state (plan client-desired-state-reconnect): whether the user
/// WANTED to be connected and with which profile, written by every successful connect request and cleared by an
/// explicit disconnect (and by deleting the desired profile) — every start then restores the desire while it stands,
/// across crashes, updates, reboots and redeploys alike. Persisted as one JSON object at
/// <c>~/.config/idnet/connection-state.json</c>, shape <c>{ "connectOnStart": false, "profileId": null }</c>.
/// Default NO everywhere — a fresh machine (or an explicit disconnect) leaves the client idle at start. Read once per
/// start like update-settings.json: no watcher — a restart is a process-lifetime decision anyway. A corrupt or
/// unreadable file falls back to NO (the safe default — a starter must never fire over garbage) and the next save
/// rewrites valid JSON over it, same repair convention as <see cref="UpdateSettings"/>.</summary>
public sealed class ConnectionStateStore
{
    private readonly object _gate = new();
    private readonly string _path;

    /// <summary><c>connection-state.json</c> in the client state dir (<see cref="ConfigPaths.Directory"/>), next to update-settings.json.</summary>
    public static string DefaultPath => ConfigPaths.File("connection-state.json");

    // Web serializer defaults → camelCase keys: { "connectOnStart": false, "profileId": null } (the shape the plan pins).
    private sealed record FileShape(bool? ConnectOnStart, string? ProfileId);

    private bool _connectOnStart;  // NO until a file says otherwise — absent key, corrupt file and fresh machine all read as no
    private string? _profileId;    // the profile the desire names (null while the desire stands unfilled / cleared)

    /// <param name="path">Override for tests; null = the default location.</param>
    public ConnectionStateStore(string? path = null)
    {
        _path = path ?? DefaultPath;
        try
        {
            if (!File.Exists(_path))
            {
                return; // fresh machine: the default stands — nothing desired, restart leaves the client idle
            }

            var f = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            _connectOnStart = f?.ConnectOnStart ?? false; // missing key (hand-edited file) reads as no — a reconnect desire is opt-in like every sibling switch
            _profileId = f?.ProfileId;
        }
        catch { /* corrupt/unreadable -> safe fallback to defaults, same reseed convention as the other stores; the next save repairs the file */ }
    }

    /// <summary>WHETHER the user last wanted connected: true after a connect request passed validation, false again after an
    /// explicit disconnect — what ClientHost consults on every start (interactive mode only; service mode connects via --config).</summary>
    public bool ConnectOnStart { get { lock (_gate) { return _connectOnStart; } } }

    /// <summary>The profile the desire names, as persisted right now (read-only peek — ClientHost resolves it against the
    /// profile store and clears the desire when the id is no longer known).</summary>
    public string? ProfileId { get { lock (_gate) { return _profileId; } } }

    /// <summary>Records "wanted connected with THIS profile" (plan client-desired-state-reconnect): called on every successful
    /// connect request, synchronously at request time — deliberately independent of <see cref="IdNet.Client.Tunnel.Engine.SessionStarted"/>,
    /// so a connect that passes request validation but fails later during the handshake still leaves the desire standing (retry on the next restart).</summary>
    public void MarkConnected(string profileId)
    {
        lock (_gate)
        {
            _connectOnStart = true;
            _profileId = profileId;
            PersistLocked();
        }
    }

    /// <summary>Clears the desire (explicit user disconnect — or a deleted profile that can no longer be the target) and persists.
    /// A cleared desire means the next restart leaves the client idle, honoring the user's last action.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _connectOnStart = false;
            _profileId = null;
            PersistLocked();
        }
    }

    private void PersistLocked() // caller holds _gate — atomic tmp+move + the conventional 0600, same as UpdateSettings/RoutingSettings/AccessRuleStore
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(new FileShape(_connectOnStart, _profileId), new JsonSerializerOptions(JsonSerializerDefaults.Web));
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
