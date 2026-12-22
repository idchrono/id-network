using System.Text.Json;
using IdNet.Core.Install;

namespace IdNet.Client.Storage;

/// <summary>The machine-local self-update settings (plan client-auto-update): the opt-in <c>autoUpdate</c> switch, persisted as
/// one JSON object at <c>~/.config/idnet/update-settings.json</c>, shape <c>{ "autoUpdate": bool, "feedEpoch": 2 }</c>. Since
/// spec #461 there is no update source to store: every check reads the built-in official feed (GitHub Releases). The
/// <c>feedEpoch</c> marker is the additive one-time migration stamp (spec #378 introduced epoch 1, spec #461 epoch 2): a file
/// with an older epoch — or none — loads with its legacy <c>source</c> (a server's announced downloads root) dropped, and the
/// file is rewritten with epoch 2 on the spot, so the drop is observable on disk even if no other save follows. Auto update
/// defaults OFF — applying an update replaces this binary and restarts it, so nothing happens until a human (or a service
/// deploy) opts in. Precedence for the EFFECTIVE value: explicit CLI flag <c>--auto-update on|off</c> &gt; env
/// <c>IDNET_AUTO_UPDATE</c> &gt; this file — resolved once at start-up by CliOptions/DesktopApp, so a service install can pin
/// the switch at deploy time without fighting the web-UI toggle (which writes ONLY this file). Read once per start like
/// dns.json: no watcher — an override is a process-lifetime decision. A corrupt or unreadable file falls back to the default
/// (OFF) and the next save rewrites valid JSON over it. Unknown keys — the retired <c>source</c> and the pre-#53
/// <c>sources</c>/<c>selectedSource</c> — are ignored by the serializer on read and dropped on the next save.</summary>
public sealed class UpdateSettings
{
    /// <summary>The migration epoch every save stamps (spec #461): a file below it carries a retired server source.</summary>
    public const int CurrentFeedEpoch = 2;

    private readonly object _gate = new();
    private readonly string _path;

    public static string DefaultPath => ConfigPaths.File("update-settings.json");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web); // camelCase keys, the shape the plans pin

    private sealed record FileShape(bool? AutoUpdate, int? FeedEpoch); // spec #378/#461: additive migration marker — every save stamps CurrentFeedEpoch

    private bool _autoUpdate;   // OFF until a file says otherwise — absent key, corrupt file and fresh machine all read as off

    public UpdateSettings(string? path = null)
    {
        _path = path ?? DefaultPath;
        try
        {
            if (!File.Exists(_path))
            {
                return; // fresh machine: the default stands — auto update OFF
            }

            var f = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path), Json);
            _autoUpdate = f?.AutoUpdate ?? false;              // missing key (hand-edited file) reads as off too — opt-in means opt-in
            if ((f?.FeedEpoch ?? 0) < CurrentFeedEpoch)
            {
                // spec #461 one-time migration: a file from an older build may carry a server's announced downloads root as
                // `source`. The server no longer hosts updates, so the root is dropped (the serializer never read it) and the
                // file is rewritten right here with the new epoch — the drop is on disk even if no save ever follows.
                lock (_gate) { PersistLocked(); }
            }
        }
        catch
        {
            // corrupt/unreadable -> safe fallback to the default, same reseed convention as the other stores; the next save repairs the file
            _autoUpdate = false;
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

    private void PersistLocked() // caller holds _gate — atomic tmp+move + the conventional 0600, same as RoutingSettings
    {
        try
        {
            var json = JsonSerializer.Serialize(new FileShape(_autoUpdate, CurrentFeedEpoch), Json); // every save stamps the feed epoch — post-migration files always carry it
            // #211: state dir 0700, file BORN 0600 through the shared secret writer (atomic tmp+move) — the old
            // after-move chmod exposed the published file at umask mode until it ran, and skipped Android.
            ServiceFiles.EnsureDirectory(Path.GetDirectoryName(_path)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ServiceFiles.WriteSecretFile(_path, json);
        }
        catch (Exception) { /* disk problem — memory stays authoritative; the next save retries */ }
    }
}
