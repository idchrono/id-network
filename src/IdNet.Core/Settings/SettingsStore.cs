using System.Text.Json;
using System.Text.Json.Nodes;
using IdNet.Core.Install;
using IdNet.Core.Logging;

namespace IdNet.Core.Settings;

/// <summary>The generic persisted settings document shared by server and desktop clients (plan sqlite-storage-and-server-dashboard):
/// one versioned JSON file at an arbitrary path — server `<data>/settings.json`, client `<config>/settings.json`, one instance per
/// process owns one file — holding opaque key/value pairs under `"settings"`: `{ "version": 1, "settings": { "&lt;key&gt;": &lt;json-value&gt;, ... } }`.
/// A JSON file rather than a DB row because the setting must work identically on hosts that have no database, and it stays hand-editable
/// with exactly the token strings the CLI flag and env var take. The first well-known key is <see cref="LogLevelKey"/>; every other key —
/// written by a future version of either host — round-trips verbatim through saves this build does not understand, so mixed versions
/// sharing one file never lose each other's data. Load-tolerant like its sibling stores (a missing or corrupt file never bricks startup),
/// atomic tmp+move save per the repo convention (<c>NetworkStore</c>, <c>ClientStore</c>, …), thread-safe for UI-thread writes.</summary>
public sealed class SettingsStore
{
    /// <summary>The `version` value this writer stamps. Readers deliberately do NOT gate on it: evolution is additive (new keys join, old
    /// ones are preserved), so an older binary still finds its keys in a newer document instead of refusing to start.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The well-known key of the realtime log level (plan task 03): stored as the existing lowercase token string
    /// (`debug|info|warn|error`, see <see cref="IdNetLogging.LevelTokens"/>) so a hand-edit matches what `--log-level` takes.</summary>
    public const string LogLevelKey = "logLevel";

    /// <summary>The admin UI bind address moved into the Web UI by spec #236 (the <c>--web-host</c>/<c>IDNET_WEB_HOST</c>
    /// channel is gone): an IP literal string ("0.0.0.0", "192.168.1.5", "::"), read at STARTUP only — a Kestrel listener
    /// cannot rebind, so the API reports <c>restartRequired</c>. Absent/garbage/default means loopback.</summary>
    public const string WebHostKey = "webHost";

    /// <summary>The runtime-settable public-IP pin (spec #236): the WAN address stamped into new client configs + join
    /// links (the old <c>--public-ip</c> value lives here now). An IPv4 string; absent/null = auto-detection.
    /// Env <c>IDNET_PUBLIC_IP</c> seeds it at boot (env beats settings, settings beat the auto-detector).</summary>
    public const string PublicIpPinKey = "publicIpPin";

    /// <summary>The trust-proxy IP/CIDR list moved into the Web UI by spec #236: a JSON array of entry strings
    /// ("10.0.0.0/8", "127.0.0.1"). Live — forwarded-headers trust follows the next request without a restart;
    /// env <c>IDNET_WEB_TRUST_PROXY</c> hard-overrides for the process while set.</summary>
    public const string TrustProxyKey = "trustProxy";

    /// <summary>The built-in admin TLS switch (spec #640): a boolean, read at STARTUP only — restart-applied like
    /// <see cref="WebHostKey"/> (a running Kestrel listener cannot swap its certificate scheme live), so the API
    /// reports <c>restartRequired</c> until the next start. Absent/false = the admin ui serves plain http (today's
    /// behavior); true makes the web port serve https with the operator's own PEM pair — a pair that is missing,
    /// unparseable or expired FAILS the startup closed (one Error naming the class), never a silent http fallback.</summary>
    public const string TlsEnabledKey = "tls.enabled";

    /// <summary>The PEM certificate path the built-in TLS serves (spec #640), read at startup; absent = the
    /// <c>&lt;data&gt;/tls/cert.pem</c> convention the exposure guide already names. A path that does not exist,
    /// does not parse or expired fails the startup closed (see <see cref="TlsEnabledKey"/>).</summary>
    public const string TlsCertPathKey = "tls.certPath";

    /// <summary>The PEM key path pairing with <see cref="TlsCertPathKey"/> (spec #640), read at startup; absent =
    /// the <c>&lt;data&gt;/tls/key.pem</c> convention. Same fail-closed startup validation as the certificate.</summary>
    public const string TlsKeyPathKey = "tls.keyPath";

    /// <summary>The server keys retired by spec #461 with the server's release hosting: the downloads switch, the downloads
    /// dir and the public update source. The server <see cref="Forget"/>s them at boot, so they are ignored and dropped on the
    /// next save (the round-trip-unknown-keys rule would otherwise keep them forever).</summary>
    public static readonly IReadOnlyList<string> RetiredServerKeys = ["downloadsEnabled", "downloadsDir", "publicDownloadsUrl"];

    // Indented + trailing newline on disk — the same human-readable style as networks.json and the backup manifest. Keys inside
    // "settings" are written exactly as stored (no naming policy): they are data, not DTO properties.
    private static readonly JsonSerializerOptions DiskJson = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _path;
    private readonly JsonObject _settings; // raw JSON values keyed verbatim — unknown keys ride through every save untouched

    /// <summary>True when <see cref="Open"/> found bytes it could not read as a settings document: memory started from defaults and the
    /// bad file was moved aside to `<path>.corrupt`. Hosts surface this once at startup so an operator learns the file was reset.</summary>
    public bool RecoveredFromCorruptFile { get; }

    /// <summary>Fires with the changed key after each <see cref="Set{T}"/> — outside the store lock, so listeners may call back into the
    /// store freely; listener exceptions propagate to the setter (the value is already persisted by then). This build only fires for own
    /// writes; there is no file watcher, matching every sibling store's read-once-then-write discipline.</summary>
    public event Action<string>? Changed;

    private SettingsStore(string path, JsonObject settings, bool recovered)
    {
        _path = path;
        _settings = settings;
        RecoveredFromCorruptFile = recovered;
    }

    /// <summary>Loads the document at `path`: a missing file simply means defaults. An unreadable or corrupt one also starts from
    /// defaults instead of throwing — never brick startup over a settings file — but its bytes are NOT silently destroyed: they are
    /// renamed to `<path>.corrupt` right away, so forensics survive and our own atomic save can never overwrite the evidence (a stale
    /// `.corrupt` from an earlier boot loses to the newest corruption; keeping history would need timestamps nobody reads). The rename
    /// cannot change any reader's behavior because "no file" reads as defaults too.</summary>
    public static SettingsStore Open(string path)
    {
        var settings = new JsonObject();
        var recovered = false;
        try
        {
            if (!File.Exists(path))
            {
                return new SettingsStore(path, settings, recovered: false); // fresh machine: defaults, nothing to preserve
            }

            var root = JsonNode.Parse(File.ReadAllText(path));
            if (root is not JsonObject obj)
            {
                throw new InvalidDataException("not a JSON object"); // valid JSON of the wrong shape counts as corrupt just the same
            }

            if (obj["settings"] is JsonObject values) // absent key = hand-edited minimal document: empty settings, still healthy
            {
                foreach (var kv in values)
                {
                    settings[kv.Key] = kv.Value?.DeepClone(); // detach from the parsed tree — a JsonNode has exactly one parent
                }
            }
        }
        // note: File.ReadAllText decodes leniently, so even undecodable bytes arrive as junk chars that fail the parse above.
        // A permission-denied read (wrong owner, restrictive ACL/mode) is UnauthorizedAccessException, not an IOException, and is
        // just as "unreadable" — it takes the same path instead of escaping and bricking startup
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            recovered = true;
            TryPreserveCorrupt(path);
        }

        return new SettingsStore(path, settings, recovered);
    }

    /// <summary>Reads one value. The fallback answers for an absent key, an explicit JSON null and any value that cannot be converted to
    /// `T` — garbage written by another version must never reach callers as an exception.</summary>
    public T Get<T>(string key, T fallback)
    {
        lock (_gate)
        {
            if (!_settings.TryGetPropertyValue(key, out var node) || node is null)
            {
                return fallback;
            }

            try
            {
                return node.Deserialize<T>()!;
            }
            catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException or InvalidCastException)
            {
                return fallback;
            }
        }
    }

    /// <summary>Sets one value and persists immediately (the plan's write path). Memory updates first and survives a disk failure — the
    /// next successful Set rewrites the whole document — exactly like every sibling store ("memory stays authoritative"). Fires
    /// <see cref="Changed"/> after the lock is released even when the disk write failed: in-process listeners still saw the change.</summary>
    public void Set<T>(string key, T value)
    {
        ArgumentNullException.ThrowIfNull(key);
        var node = JsonSerializer.SerializeToNode(value); // serializing before touching state: a caller-side type error throws with nothing changed
        lock (_gate)
        {
            _settings[key] = node; // SerializeToNode always returns a fresh unparented tree — safe to adopt directly
            PersistLocked();
        }

        Changed?.Invoke(key);
    }

    /// <summary>Drops one key from memory WITHOUT writing the file (spec #461's retired keys): the value is gone for every
    /// reader at once and disappears from disk with the next <see cref="Set{T}"/> — a key nobody sets again never costs a
    /// write at boot. True when the key was present. No <see cref="Changed"/> event: nothing was set.</summary>
    public bool Forget(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            return _settings.Remove(key);
        }
    }

    /// <summary>The realtime log level (plan task 03), stored under <see cref="LogLevelKey"/> as the token string. Reads through
    /// <see cref="IdNetLogging.TryParseLevel"/> semantics case-insensitively; anything unparseable falls back to
    /// <see cref="IdNetLogging.DefaultLevel"/> rather than throwing or guessing — the same stance the flag/env resolver takes, only
    /// non-fatal because startup must not die over a settings typo. The setter always writes the canonical lowercase token.</summary>
    public LogLevel LogLevel
    {
        get => IdNetLogging.TryParseLevel(Get<string?>(LogLevelKey, null), out var level) ? level : IdNetLogging.DefaultLevel;
        set => Set(LogLevelKey, Token(value));
    }

    // ---- internals (callers hold _gate unless noted) ------------------------------------------------------

    private static string Token(LogLevel level) => level switch // the canonical table shared with LogEntry.Render / LevelTokens
    {
        LogLevel.Debug => "debug",
        LogLevel.Info => "info",
        LogLevel.Warn => "warn",
        LogLevel.Error => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, null),
    };

    private void PersistLocked() // the secret writer (#211): atomic tmp+move, file born 0600 — a reader never sees a partial file, a crash never truncates settings
    {
        try
        {
            var root = new JsonObject
            {
                ["version"] = CurrentVersion,
                ["settings"] = (JsonObject)_settings.DeepClone(), // snapshot: concurrent Sets after this point must not leak into these bytes
            };
            ServiceFiles.WriteSecretFile(_path, root.ToJsonString(DiskJson) + "\n");
        }
        catch (Exception) { /* disk problem — memory stays authoritative; the next save retries the whole document */ }
    }

    private static void TryPreserveCorrupt(string path)
    {
        try
        {
            File.Move(path, path + ".corrupt", overwrite: true); // best effort: forensics are nice-to-have, startup is not
        }
        catch (Exception) { /* unwritable directory or vanished file — defaults stand either way */ }
    }
}
