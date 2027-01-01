using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core.Install;
using IdNet.Core.Logging;
using IdNet.Core.Maintenance;
using IdNet.Server.Maintenance;

namespace IdNet.Server.Backup;

/// <summary>The persisted backup settings (backups.json in the data dir). <see cref="Directory"/> empty =
/// the default <c>&lt;data&gt;/backups</c>; a non-empty value must be an absolute path (it may live outside
/// the data dir, e.g. a bigger disk). <see cref="Encryption"/> is the spec #638 opt-in passphrase encryption
/// setting (default off).</summary>
public sealed record BackupConfig(bool Enabled, int IntervalHours, int Keep, string Directory, BackupEncryptionConfig Encryption);

/// <summary>Spec #638: the opt-in passphrase encryption setting of the backup config — <see cref="Enabled"/>
/// off by default; <see cref="Iterations"/> is the PBKDF2-HMAC-SHA256 count, floored at
/// <see cref="EncryptedBackupArchive.MinIterations"/> (the OWASP 2023 baseline — the config refuses less).
/// The passphrase itself never rides this setting: it comes with the create request or the
/// <c>IDNET_BACKUP_PASSPHRASE</c> env seam, and is never persisted.</summary>
public sealed record BackupEncryptionConfig(bool Enabled, int Iterations);

/// <summary>The partial spec #638 encryption update (the PATCH body's <c>encryption</c> block): nulls keep
/// the current values — the same partial-patch semantics as the rest of <see cref="BackupService.UpdateConfig"/>.</summary>
public sealed record BackupEncryptionPatch(bool? Enabled, int? Iterations);

/// <summary>Spec #315 / #412: a run refused because the effective backup dir cannot be used — it either breaks the
/// directory rules (it is the data dir or one of its parents, #315) or is unavailable (a configured dir that does not
/// exist or carries no <c>.idnet-backup-dir</c> marker, #412). The only failures <c>POST /api/backups</c>
/// maps to 409 — every other failure, an <see cref="InvalidDataException"/> from a corrupt backups.json value or an
/// archive write included, keeps surfacing as a server error. (<see cref="InvalidDataException"/> is sealed, so this is
/// its own type; every service-side catch is a catch-all, so the run fails, logs and reports exactly as before.)</summary>
public sealed class BackupDirectoryRejectedException(string message) : Exception(message);

/// <summary>Spec #638: a backup run refused because encryption is enabled but no passphrase was supplied —
/// neither on the create request (the web UI's POST field) nor through the <c>IDNET_BACKUP_PASSPHRASE</c> env
/// seam. The run refuses BEFORE any archive or <c>.part</c> is written: an archive is never silently written
/// unencrypted while the operator opted in. <c>POST /api/backups</c> maps it to 400; a scheduled run logs it
/// (the Error line of <see cref="CreateAsync"/> + the #278 backoff) like any other failed run.</summary>
public sealed class BackupPassphraseRequiredException(string message) : Exception(message);

/// <summary>One backup archive (the backups.json manifest row and the web UI table row). <see cref="Encrypted"/>
/// records the archive's format (spec #638): true on a sealed <c>.tar.gz.idnetenc</c> archive — the manifest
/// carries it so a future restore tooling can tell the formats apart; false (the default) on a plaintext tar.gz.</summary>
public sealed record BackupInfo(string FileName, DateTime CreatedAtUtc, long SizeBytes, string Sha256, bool Encrypted = false);

/// <summary>The outcome of a backup run — the SSE `backup` event payload ({ "status", "fileName" }).</summary>
public sealed record BackupResult(bool Completed, string? FileName, string? Error)
{
    public string Status => Completed ? "completed" : "failed";
}

/// <summary>In-server backups (plan container-deploy): the server snapshots its own data directory on a
/// schedule and the web UI manages everything — configure (enabled / interval / retention), create now,
/// list, download, delete. One implementation serves the binary and the container deploy alike (same
/// binary, same data dir); there is no target-side backup timer or script.
///
/// A backup is a tar.gz of the whole data dir (networks.json, clients.json, the server static key
/// server-key.json, the gateway key, dns.json, backups.json) minus the backup directory itself, stray *.tmp files, the
/// root-level security.json (its base32 TOTP secret must not ride in downloadable archives — audit
/// finding #4), the root-level idnet.db* SQLite store (a hot WAL database cannot be archived
/// consistently; logs/metrics are not credentials), and the root-level <c>tls/</c> subtree (the built-in TLS's
/// live default cert/key directory — the operator's PEM pair that tls.certPath / tls.keyPath default to; a
/// downloadable archive must never carry the live private key, and a restore never re-imports it) and the
/// root-level <c>bundle-extract/</c> payload cache (regenerable single-file
/// host cache — excluded so archives never carry ~100-150 MB per kept copy, #248). Consequence: restoring an archive brings the web
/// admin up with 2FA OFF (re-enroll via the UI or --web-totp-reset) and empty logs/metrics. The stores
/// persist atomically (tmp+rename), so a snapshot is always a set of complete files. The manifest
/// (backups.json) is reconciled against the
/// directory at load — a manually deleted file drops out of the list, and an archive that exists but is not indexed
/// (a restore of an older manifest) is adopted (#412). A manifest that cannot be read is quarantined to
/// backups.json.corrupt and the service runs on defaults with the archives re-indexed, and a configured backup dir
/// that is missing or unmarked (an unmounted disk) keeps its index but refuses writes until it is back (#412) —
/// neither ever takes the server down.
///
/// A backup is a FULL CREDENTIAL DUMP: archives are 0600 on the target and the download endpoint is
/// Bearer-gated + no-store. Spec #638 adds an OPT-IN passphrase encryption: with <c>encryption</c> enabled in
/// the config, new archives are sealed (<c>idnet-backup-&lt;stamp&gt;.tar.gz.idnetenc</c>, PBKDF2-HMAC-SHA256 +
/// chunked ChaCha20-Poly1305 — see <see cref="EncryptedBackupArchive"/>) under a passphrase that rides only the
/// create request or the <c>IDNET_BACKUP_PASSPHRASE</c> env seam — never persisted, never logged, never argv —
/// while plaintext archives stay valid as they are.</summary>
public class BackupService
{
    public const int MinIntervalHours = 1;
    public const int MaxIntervalHours = 8760; // a year
    public const int MinKeep = 1;
    public const int MaxKeep = 100;
    public const string DefaultFileNamePrefix = "idnet-backup-";

    /// <summary>The glob patterns of the backup archive name shapes — the one shared source (#678) every
    /// selection site enumerates: adoption (<see cref="ReconcileLocked"/>), the kept-archive count
    /// (<see cref="CountArchivesIn"/>) and the install service's re-own selection
    /// (<c>ServerInstallService.BackupArchivesIn</c>). Built from <see cref="DefaultFileNamePrefix"/> and
    /// <see cref="EncryptedBackupArchive.FileSuffix"/> — the very constants the create path names its
    /// archives with — so a future shape extends this one place instead of every site in lockstep. Each
    /// site keeps its own post-filter (adoption validates the stamp, the re-own selection drops symlinks
    /// and sorts ordinally): the deduplication stays at the pattern level.</summary>
    public static IReadOnlyList<string> ArchiveSearchPatterns { get; } =
    [
        DefaultFileNamePrefix + "*.tar.gz",
        DefaultFileNamePrefix + "*.tar.gz" + EncryptedBackupArchive.FileSuffix, // spec #638: the sealed shape
    ];

    /// <summary>Spec #638: the env seam of the backup-encryption passphrase — the non-UI channel (the web UI's
    /// create field is the other one). Env only, never argv, never logged; read per run, so a restarted unit
    /// picks up a rotated value. The request's passphrase wins when both are supplied.</summary>
    public const string PassphraseEnvVar = "IDNET_BACKUP_PASSPHRASE";

    private const int DefaultEncryptionIterations = EncryptedBackupArchive.MinIterations; // the reset value when a persisted encryption.iterations is below the floor (#638, the #412 normalize pattern)
    private const string ManifestName = "backups.json";
    private const string CorruptManifestSuffix = ".corrupt"; // the SettingsStore quarantine pattern (#412): an unreadable manifest is moved here, never destroyed
    private const string DirMarkerName = ".idnet-backup-dir"; // #412: a configured backup dir is only usable when it carries this marker — an unmounted mount point does not, and the service never creates a configured dir implicitly
    private const int DefaultIntervalHours = 24; // the reset value when a persisted intervalHours is out of range (#412)
    private const int DefaultKeep = 14; // the reset value when a persisted keep is out of range (#412)
    private const string SecurityJsonName = "security.json"; // holds the TOTP secret — never archived
    private const string TlsDirName = "tls"; // the built-in TLS's live default cert/key directory (the operator's PEM pair, tls.certPath / tls.keyPath's default) — never archived
    private const string BundleExtractDirName = "bundle-extract"; // single-file payload cache (DOTNET_BUNDLE_EXTRACT_BASE_DIR) — regenerable, never a credential, never worth archive bytes (#248)

    // Root-level file names that never get archived: security.json plus the live SQLite store (idnet.db
    // and its WAL sidecars). A hot WAL database cannot be snapshotted consistently into a tar, and
    // logs/metrics are not credentials — a restore simply comes up with empty logs/metrics. Matching is
    // exact relative-path equality against the data-dir root only (same mechanism as security.json);
    // nested files of those names belong to other data and stay in the archive.
    private static readonly string[] RootExcludedNames = [SecurityJsonName, "idnet.db", "idnet.db-wal", "idnet.db-shm"];

    /// <summary>The data-root secret files (#277): tighten-on-read targets after a restore, and the classification
    /// fallback when a source mode cannot be read while archiving.</summary>
    internal static readonly string[] SecretFileNames = ["server-key.json", "clients.json", "web-token"];

    internal static bool IsRootSecret(string rel) => Array.IndexOf(SecretFileNames, rel) >= 0;

    private const UnixFileMode LegacyFile0644 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    /// <summary>The real Unix mode of an entry being archived (#277 mode fidelity). Null on Windows or when reading
    /// the mode fails — the callers classify, and the writer floors files at 0600 / defaults dirs to 0755.</summary>
    private static UnixFileMode? ReadMode(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            return File.GetUnixFileMode(path);
        }
        catch
        {
            return null; // a mode read never fails a backup
        }
    }

    // Root-level directory NAMES never archived, with their whole subtree: <data>/tls/ is the built-in TLS's live
    // default cert/key directory — the operator's PEM pair (cert.pem + key.pem, the convention tls.certPath /
    // tls.keyPath default to). Archives are downloadable through the admin api, so shipping them would put the
    // LIVE private key on the operator's laptop; the subtree stays out of every archive and a restored archive
    // never re-imports it — the next start serves the pair already on the host. Only the data-dir ROOT is matched (the
    // security.json rule) — a nested dir of that name belongs to other data and stays in the archive. <data>/bundle-extract/ is
    // the single-file host's payload cache (the unit sets DOTNET_BUNDLE_EXTRACT_BASE_DIR there): ~100-150 MB of regenerable
    // extracted assemblies — never a credential, and gzipping it into every kept archive is a disk self-DoS on small hosts (#248).
    private static readonly string[] RootExcludedDirs = [TlsDirName, BundleExtractDirName];
    private const string TmpSuffix = ".tmp";
    private const string PartSuffix = ".part"; // a <name>.part never looks like a finished archive
    private const int SchedulerIdleSeconds = 60; // re-read the config this often while disabled

    /// <summary>Raised after every run (scheduled or manual) — the web UI bridges it to the SSE `backup` event.</summary>
    public event Action<BackupResult>? Completed;

    // Mutable internal row: the JSON (de)serializer needs plain setters.
    private sealed class EntryRow
    {
        public string FileName { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; }
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; } = "";
        public bool Encrypted { get; set; } // spec #638: the archive's format — a manifest predating it reads false
        [JsonIgnore] public BackupInfo Info => new(FileName, CreatedAtUtc, SizeBytes, Sha256, Encrypted);
    }

    // Spec #638: the opt-in encryption setting, persisted in backups.json next to the schedule. A manifest
    // without the block (or with it null) reads the default row — off at the iteration floor.
    private sealed class EncryptionRow
    {
        public bool Enabled { get; set; }
        public int Iterations { get; set; } = DefaultEncryptionIterations;
    }

    private sealed class StoredFile
    {
        public bool Enabled { get; set; } = true;
        public int IntervalHours { get; set; } = 24;
        public int Keep { get; set; } = 14;
        public string Directory { get; set; } = "";
        public EncryptionRow Encryption { get; set; } = new();
        public List<EntryRow> Entries { get; set; } = [];
    }

    private readonly object _gate = new();
    private readonly string _dataDir;
    private readonly string _manifest;
    private readonly List<EntryRow> _entries = new();
    private StoredFile _file;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Action<LogLevel, string>? _log;
    private readonly Func<string?> _passphraseProvider; // spec #638: the env seam — read per run, never the argv
    private int _creating; // 0/1 single-flight gate
    private string? _runPassphrase; // spec #638: the create request's passphrase — read by CreateNow under the single-flight slot (CreateAsync sets/clears it around the run), never logged

    /// <summary>Scheduler failure backoff floor (spec #278): while scheduled runs keep failing, the next attempt waits
    /// <c>min(interval, floor * 2^failures)</c> after the last attempt — never faster than this floor, capped at the
    /// configured interval — instead of re-running instantly. Without it, a due pass with zero wait hot-loops full
    /// data-dir walks (plus two log lines and one SSE event each) until the first ever backup succeeds.</summary>
    public const int FailureBackoffFloorSeconds = 60;
    private DateTime? _lastAttemptUtc; // scheduler state (_gate): the backoff basis
    private int _consecutiveFailures;  // scheduler state (_gate): the first success clears it

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <param name="dataDir">The server's data dir — the thing being backed up (backups.json lives in it).</param>
    /// <param name="log">Leveled sink (the server's [backup] lines: lifecycle Info, failed run Error, skipped scheduled run Warn); null = silent.</param>
    /// <param name="clock">Injectable clock (tests); default UtcNow.</param>
    /// <param name="delay">Injectable scheduler delay (tests); default Task.Delay.</param>
    /// <param name="passphraseProvider">Spec #638: the non-UI passphrase seam, read per run when encryption is
    /// enabled and the create request carries none; default reads the <see cref="PassphraseEnvVar"/> env var
    /// (env only — never argv, never logged). Tests inject their own.</param>
    public BackupService(string dataDir, Action<LogLevel, string>? log = null, Func<DateTimeOffset>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null, Func<string?>? passphraseProvider = null)
    {
        _dataDir = Path.GetFullPath(dataDir);
        _manifest = Path.Combine(_dataDir, ManifestName);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? ((ts, ct) => Task.Delay(ts, ct));
        _log = log;
        _passphraseProvider = passphraseProvider ?? (() => Environment.GetEnvironmentVariable(PassphraseEnvVar));
        _file = new StoredFile();
        Directory.CreateDirectory(_dataDir);
        if (File.Exists(_manifest))
        {
            // #412: an unreadable manifest never takes the server down — quarantine the bytes (the SettingsStore
            // pattern), run on defaults, and let the reconcile below re-index whatever the default dir holds.
            bool quarantined = false;
            string reason = "";
            try
            {
                var loaded = JsonSerializer.Deserialize<StoredFile>(File.ReadAllText(_manifest), Json)
                    ?? throw new JsonException("the document is null");
                _file = loaded;
                _entries.AddRange((loaded.Entries ?? []).Where(e => e is not null && e.FileName is not null)); // #412: a hand-edited manifest's "entries": null, null elements or rows with a null fileName drop cleanly instead of crash-looping the boot (AddRange on null, a deref on a null element, a Path.Combine on a null fileName in the drop loop or the adopt check)
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                TryPreserveCorruptManifest();
                _file = new StoredFile();
                _entries.Clear();
                quarantined = true;
                reason = ex.Message;
            }

            NormalizeConfigLocked(); // an out-of-range intervalHours/keep resets to its default with a Warn — never a startup failure (#412)
            AdoptDirectoryLocked();  // the upgrade marker rule for a configured dir that predates the marker (#412)
            var reIndexed = ReconcileLocked(); // available → drop missing rows + adopt unlisted archives; unavailable → rows kept + one Warn (#412)
            if (quarantined)
            {
                Log(LogLevel.Warn, $"backups.json was unreadable ({reason}) — moved aside to {ManifestName}{CorruptManifestSuffix}; defaults in effect, {reIndexed} archive(s) re-indexed; save the backup directory again if it was not the default");
            }

            TryPersistOnLoad(); // best effort: a manifest that cannot be written warns — it never bricks startup (#412)
        }
        else
        {
            TryPersistOnLoad(); // a fresh install gets the default config (enabled, 24 h, keep 14) on disk
        }
    }

    /// <summary>The effective backup directory: the configured one, or <c>&lt;data&gt;/backups</c>. Only the DEFAULT
    /// directory is created on demand — a configured directory that is missing is reported through
    /// <see cref="DirectoryProblem"/>, never silently recreated (#412).</summary>
    public string BackupDirectory
    {
        get
        {
            lock (_gate)
            {
                return EffectiveDirectoryLocked();
            }
        }
    }

    /// <summary>The operator text when the effective backup dir cannot be used (#412): a configured directory that
    /// does not exist, or exists without the <c>.idnet-backup-dir</c> marker while the index points into it (an
    /// unmounted disk). Null while the dir is fine — the default <c>&lt;data&gt;/backups</c> always is. The Backups
    /// page renders it as a warn notice; a backup run refuses with <see cref="BackupDirectoryRejectedException"/>
    /// carrying the same text (the API's 409). Read-only here — the index is kept while the dir is unavailable.</summary>
    public string? DirectoryProblem
    {
        get
        {
            lock (_gate)
            {
                return DirectoryProblemLocked();
            }
        }
    }

    /// <summary>The effective backup directory as a full path — like <see cref="BackupDirectory"/> but side-effect-free
    /// (never creates it): the boot overlap check reads it (spec #315).</summary>
    public string EffectiveDirectoryPath
    {
        get
        {
            lock (_gate)
            {
                return EffectiveDirectoryPathLocked();
            }
        }
    }

    /// <summary>This service's crashed-backup debris class for the shared temporary-files scanner (spec #237 S4):
    /// <c>*.part</c> siblings in the EFFECTIVE directory, named from this class's own <see cref="PartSuffix"/> — the
    /// scanner duplicates no names. A creation streams continuously, so its <c>.part</c> mtime follows the bytes and a
    /// 10-minute window can never interrupt one; a crashed creator's survivor is same-day reclaimable instead of waiting
    /// for a retention pass that a disabled schedule never runs. Live through a settings directory switch: the source
    /// is read per pass. The root is the side-effect-free effective path (#412) — an unavailable directory simply
    /// contributes no debris rows, it is never created by the scan.</summary>
    public TempFilesSource BackupPartTempFiles => TempFilesSource.TopLevelFiles(
        "backup-part", "crashed backup writes", EffectiveDirectoryPath, "*" + PartSuffix, TimeSpan.FromMinutes(10));

    public BackupConfig Config
    {
        get
        {
            lock (_gate)
            {
                return SnapshotConfigLocked();
            }
        }
    }

    /// <summary>true while a backup run is in progress (the UI disables "Create now" on it).</summary>
    public bool Running => Volatile.Read(ref _creating) != 0;

    // ---- config ----------------------------------------------------------------------------

    /// <summary>Partial config update: nulls keep the current values. Throws ArgumentException out of range
    /// (intervalHours 1..8760, keep 1..100, directory must be absolute when non-empty, and — spec #315 — the
    /// resulting dir may not be the data dir or one of its parents; spec #638 — encryption.iterations may not
    /// fall below <see cref="EncryptedBackupArchive.MinIterations"/>) — the API maps it to 400. Every check runs
    /// before anything is applied, so a rejection leaves backups.json unchanged. Saving a NON-EMPTY directory
    /// CREATES it and writes the <c>.idnet-backup-dir</c> marker (#412) — the one path that ever creates a
    /// configured dir; a dir that cannot be created is rejected the same 400 way, and archives already in the
    /// new dir are adopted by the reconcile that follows.</summary>
    public BackupConfig UpdateConfig(bool? enabled = null, int? intervalHours = null, int? keep = null, string? directory = null, BackupEncryptionPatch? encryption = null)
    {
        if (intervalHours is int i && i is < MinIntervalHours or > MaxIntervalHours)
        {
            throw new ArgumentException($"intervalHours must be {MinIntervalHours}..{MaxIntervalHours}, got {i}");
        }

        if (keep is int k && k is < MinKeep or > MaxKeep)
        {
            throw new ArgumentException($"keep must be {MinKeep}..{MaxKeep}, got {k}");
        }

        // spec #638: the KDF iteration floor is pinned — a weaker derivation than the OWASP 2023
        // PBKDF2-HMAC-SHA256 baseline is refused before anything is applied (the 400 leaves the store untouched).
        if (encryption is { Iterations: int ei } && ei < EncryptedBackupArchive.MinIterations)
        {
            throw new ArgumentException($"encryption.iterations must be >= {EncryptedBackupArchive.MinIterations} (the OWASP 2023 PBKDF2-HMAC-SHA256 floor), got {ei}");
        }

        if (directory is { Length: > 0 } d && !Path.IsPathRooted(d.Trim()))
        {
            throw new ArgumentException("'directory' must be an absolute path (or empty for the data-dir default)");
        }

        string? newDir = null;
        if (directory is not null)
        {
            newDir = directory.Trim();
            var wanted = newDir.Length == 0 ? DefaultDirectoryPath() : Path.GetFullPath(newDir);
            if (DirectoryOverlap.CheckBackupDir(_dataDir, wanted) is { } overlap)
            {
                throw new ArgumentException($"'directory' rejected: {overlap}");
            }
        }

        lock (_gate)
        {
            var previous = EffectiveDirectoryPathLocked(); // the dir being left behind — the "stay behind" log names it (#412)

            if (newDir is { Length: > 0 })
            {
                // #412: saving the directory creates it — the failure path is a plain 400, before anything is applied.
                try { Directory.CreateDirectory(Path.GetFullPath(newDir)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
                {
                    throw new ArgumentException($"'directory' rejected: {ex.Message}");
                }
            }

            if (enabled is bool e)
            {
                _file.Enabled = e;
            }

            if (intervalHours is int ih)
            {
                _file.IntervalHours = ih;
            }

            if (keep is int kp)
            {
                _file.Keep = kp;
            }

            if (encryption is not null)
            {
                _file.Encryption ??= new EncryptionRow(); // a hand-edited manifest's "encryption": null — the default row stands in
                if (encryption.Enabled is bool ee)
                {
                    _file.Encryption.Enabled = ee;
                }

                if (encryption.Iterations is int it)
                {
                    _file.Encryption.Iterations = it;
                }
            }

            if (newDir is not null)
            {
                _file.Directory = newDir;
                if (newDir.Length > 0)
                {
                    WriteMarkerLocked(Path.GetFullPath(newDir));
                }

                // The new dir is available by construction: archives already in it are adopted, rows whose archive is
                // not there drop out (the archives stay where they are — the Info line below names them).
                ReconcileLocked();
                var left = CountArchivesIn(previous);
                if (left > 0 && !string.Equals(previous, EffectiveDirectoryPathLocked(), StringComparison.Ordinal))
                {
                    Log(LogLevel.Info, $"{left} archive(s) stay behind in {previous} — they are not listed, downloaded or pruned from here on");
                }
            }

            _file.Entries = [.. _entries];
            PersistLocked();
            return SnapshotConfigLocked();
        }
    }

    // ---- create / list / delete ------------------------------------------------------------

    /// <summary>Snapshot the data dir into <c>&lt;dir&gt;/idnet-backup-&lt;stamp&gt;.tar.gz</c> (0600, atomic
    /// .part+rename), record it, apply retention. Single-flight: a second call while one runs throws
    /// InvalidOperationException (the API maps it to 409). The run itself is <see cref="CreateCoreAsync"/>
    /// (virtual, so tests can gate it deterministically) with the slot held for its whole duration.
    /// Spec #638: <paramref name="passphrase"/> is the create request's optional passphrase — it rides the
    /// single-flight slot into the run; when encryption is enabled and the request carries none, the
    /// <see cref="PassphraseEnvVar"/> seam answers; with neither, the run refuses with
    /// <see cref="BackupPassphraseRequiredException"/> before any write. The scheduled path passes no
    /// passphrase and lives on the env seam.</summary>
    public async Task<BackupInfo> CreateAsync(CancellationToken ct = default, string? passphrase = null)
    {
        if (Interlocked.Exchange(ref _creating, 1) != 0)
        {
            throw new InvalidOperationException("a backup is already running");
        }

        _runPassphrase = passphrase; // set under the slot — CreateNow reads it while no other run can
        BackupResult result = new(false, null, "cancelled");
        try
        {
            var info = await CreateCoreAsync(ct).ConfigureAwait(false);
            Log(LogLevel.Info, $"created {info.FileName} ({info.SizeBytes} bytes)");
            result = new BackupResult(true, info.FileName, null);
            lock (_gate) { _consecutiveFailures = 0; } // any completed backup — scheduled or manual — resumes the plain interval schedule (spec #278)
            return info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log(LogLevel.Error, $"backup failed: {ex.Message}");
            result = new BackupResult(false, null, ex.Message);
            throw;
        }
        finally
        {
            _runPassphrase = null; // cleared before the slot is released — the Completed handler may start the next run
            Interlocked.Exchange(ref _creating, 0);
            if (!ct.IsCancellationRequested)
            {
                Completed?.Invoke(result); // the web UI bridges this to the SSE `backup` event (shutdown: no event)
            }
        }
    }

    /// <summary>The actual snapshot run — virtual so tests can gate it (the single-flight slot stays held by
    /// <see cref="CreateAsync"/> for its whole duration, which is what the 409 path observes).</summary>
    protected virtual Task<BackupInfo> CreateCoreAsync(CancellationToken ct) => Task.Run(() => CreateNow(), ct);

    /// <summary>The directory scan joined with the manifest (files gone from disk are not listed). While the
    /// effective dir is unavailable (#412) the kept index is not offered — its downloads would only 404 — and the
    /// <see cref="DirectoryProblem"/> notice carries the reason.</summary>
    public IReadOnlyList<BackupInfo> List()
    {
        lock (_gate)
        {
            if (DirectoryProblemLocked() is not null)
            {
                return [];
            }

            var dir = EffectiveDirectoryLocked();
            return _entries.Where(e => File.Exists(Path.Combine(dir, e.FileName)))
                           .OrderByDescending(e => e.CreatedAtUtc)
                           .Select(e => e.Info).ToArray();
        }
    }

    /// <summary>The exact manifest entry for <paramref name="fileName"/> (no traversal), or null when unknown.
    /// The download endpoint resolves through it, so a path-shaped name can never reach the file system.</summary>
    public BackupInfo? Find(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(".."))
        {
            return null;
        }

        lock (_gate)
        {
            var e = _entries.FirstOrDefault(x => x.FileName == fileName);
            return e is not null && File.Exists(Path.Combine(EffectiveDirectoryPathLocked(), fileName)) ? e.Info : null;
        }
    }

    /// <summary>Delete one manifest entry (exact fileName — no traversal). False when unknown.</summary>
    public bool Delete(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(".."))
        {
            return false;
        }

        lock (_gate)
        {
            var i = _entries.FindIndex(e => e.FileName == fileName);
            if (i < 0)
            {
                return false;
            }

            var e = _entries[i];
            _entries.RemoveAt(i);
            var path = Path.Combine(EffectiveDirectoryPathLocked(), fileName);
            try { File.Delete(path); } catch { /* already gone; the manifest row is what matters */ }
            PersistLocked();
            return true;
        }
    }

    // ---- scheduler -------------------------------------------------------------------------

    /// <summary>The background loop: while enabled, run a backup at every interval boundary (a fresh
    /// install with no archives backs up immediately); while disabled, sleep and re-read the config.
    /// A failed run is logged and the loop continues (the next interval retries).</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var now = _clock().UtcDateTime;
            bool due;
            TimeSpan wait;
            lock (_gate)
            {
                ValidateConfigLocked();
                var next = NextRunLocked(now);
                due = _file.Enabled && next <= now;
                wait = due ? TimeSpan.Zero
                    : _file.Enabled ? next - now
                    : TimeSpan.FromSeconds(SchedulerIdleSeconds);
            }
            try { await _delay(wait, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (!due)
            {
                continue; // the clock or the config moved while waiting — recompute
            }

            lock (_gate) { _lastAttemptUtc = _clock().UtcDateTime; } // the backoff basis: measured at the attempt, not at the due boundary

            try { await CreateAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log(LogLevel.Warn, $"scheduled run failed: {ex.Message}");
                lock (_gate) { _consecutiveFailures++; } // the next due pass backs off from this attempt (spec #278)
            }
        }
    }

    // ---- internals (callers hold _gate unless noted) ----------------------------------------

    private static BackupConfig SnapshotConfigLocked(StoredFile f) => new(f.Enabled, f.IntervalHours, f.Keep, f.Directory, new BackupEncryptionConfig(f.Encryption.Enabled, f.Encryption.Iterations));

    private BackupConfig SnapshotConfigLocked() => SnapshotConfigLocked(_file);

    private string DefaultDirectoryPath() => Path.Combine(_dataDir, "backups");

    private string EffectiveDirectoryPathLocked() =>
        string.IsNullOrEmpty(_file.Directory) ? DefaultDirectoryPath() : Path.GetFullPath(_file.Directory);

    /// <summary>Creates ONLY the default <c>&lt;data&gt;/backups</c> on demand (#412) — a configured directory that
    /// is missing is an availability problem, not something the service silently recreates (on the root filesystem,
    /// when the backup disk is the one that is not mounted).</summary>
    private string EffectiveDirectoryLocked()
    {
        var d = EffectiveDirectoryPathLocked();
        if (string.IsNullOrEmpty(_file.Directory))
        {
            Directory.CreateDirectory(d);
        }

        return d;
    }

    /// <summary>#412: null while the effective backup dir is usable; otherwise the operator text of what is wrong and
    /// what to do. The default <c>&lt;data&gt;/backups</c> is always available. A configured dir is available when it
    /// exists AND carries the <see cref="DirMarkerName"/> marker (written when the directory is saved, and at load for
    /// a pre-marker dir that already holds an indexed archive or an empty index — see <see cref="AdoptDirectoryLocked"/>).
    /// An unmounted mount point carries neither the archives nor the marker, so it reads unavailable and the kept index
    /// survives until the disk is back.</summary>
    private string? DirectoryProblemLocked()
    {
        if (string.IsNullOrEmpty(_file.Directory))
        {
            return null;
        }

        var dir = EffectiveDirectoryPathLocked();
        if (!Directory.Exists(dir))
        {
            return $"{dir} does not exist — mount the disk, or save the directory again to create it";
        }

        if (!File.Exists(Path.Combine(dir, DirMarkerName)) && _entries.Count > 0)
        {
            return $"{dir} is missing the {DirMarkerName} marker — the {_entries.Count} indexed archive(s) are not adopted from it: check the disk is mounted and writable, or save the directory again to adopt the dir";
        }

        return null;
    }

    /// <summary>#412 upgrade rule: a configured dir without the marker is adopted as the service's own — the marker is
    /// written — when it already holds an indexed archive (the real disk, pre-marker) or the index is empty (nothing
    /// to lose on a stale mount point). A dir that exists without the marker AND without any indexed archive stays
    /// unavailable: <see cref="DirectoryProblemLocked"/> says so, and the operator re-saves the directory to adopt it.</summary>
    private void AdoptDirectoryLocked()
    {
        if (string.IsNullOrEmpty(_file.Directory))
        {
            return;
        }

        var dir = EffectiveDirectoryPathLocked();
        if (!Directory.Exists(dir) || File.Exists(Path.Combine(dir, DirMarkerName)))
        {
            return;
        }

        if (_entries.Count == 0 || _entries.Any(e => File.Exists(Path.Combine(dir, e.FileName))))
        {
            WriteMarkerLocked(dir); // best effort: a marker that cannot be written leaves the dir unadopted — the notice guides the operator
        }
    }

    private void WriteMarkerLocked(string dir)
    {
        try
        {
            File.WriteAllText(Path.Combine(dir, DirMarkerName),
                $"Marks this directory as an idnet backup dir. The server refuses to write backups while it is missing (#412).\n");
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warn, $"could not write the {DirMarkerName} marker in {dir}: {ex.Message} — the dir stays unadopted until the marker exists: it reads unavailable while the index is non-empty, and stays usable but unmarked while the index is empty");
        }
    }

    /// <summary>The run-time half of the spec #315 directory rules: a bad dir persisted before the API checked it fails the
    /// run with <see cref="BackupDirectoryRejectedException"/> — <c>POST /api/backups</c> answers 409 with the message — before
    /// any archive or <c>.part</c> file is written. Called only from <see cref="CreateNow"/>.</summary>
    private void ValidateDirectoryLocked()
    {
        if (DirectoryOverlap.CheckBackupDir(_dataDir, EffectiveDirectoryPathLocked()) is { } overlap)
        {
            throw new BackupDirectoryRejectedException($"backup dir rejected: {overlap}");
        }
    }

    /// <summary>#412: the run-time availability gate — a configured dir that is missing or unmarked (an unmounted
    /// disk) refuses the run with <see cref="BackupDirectoryRejectedException"/> before any write, so the existing
    /// 409 mapping (<c>POST /api/backups</c>) and the scheduler's Warn + #278 backoff carry it unchanged.</summary>
    private void ValidateAvailableLocked()
    {
        if (DirectoryProblemLocked() is { } problem)
        {
            throw new BackupDirectoryRejectedException($"backup dir unavailable: {problem}");
        }
    }

    private void ValidateConfigLocked()
    {
        if (_file.IntervalHours is < MinIntervalHours or > MaxIntervalHours)
        {
            throw new InvalidDataException($"backups file: intervalHours {_file.IntervalHours} out of range {MinIntervalHours}..{MaxIntervalHours}");
        }

        if (_file.Keep is < MinKeep or > MaxKeep)
        {
            throw new InvalidDataException($"backups file: keep {_file.Keep} out of range {MinKeep}..{MaxKeep}");
        }
    }

    /// <summary>The load-tolerant half of the config bounds (#412): an out-of-range intervalHours/keep resets to its
    /// default with one Warn each, instead of the old InvalidDataException that took the server down at every boot.
    /// Spec #638 extends the same rule to the encryption block: a missing/null block reads the default row (off),
    /// and an iteration count below the floor resets to the floor with one Warn — never a startup failure.
    /// The throwing <see cref="ValidateConfigLocked"/> stays on the run paths (CreateNow, the scheduler), where the
    /// live config is in range by construction.</summary>
    private void NormalizeConfigLocked()
    {
        if (_file.IntervalHours is < MinIntervalHours or > MaxIntervalHours)
        {
            Log(LogLevel.Warn, $"backups file: intervalHours {_file.IntervalHours} out of range {MinIntervalHours}..{MaxIntervalHours} — default {DefaultIntervalHours} in effect");
            _file.IntervalHours = DefaultIntervalHours;
        }

        if (_file.Keep is < MinKeep or > MaxKeep)
        {
            Log(LogLevel.Warn, $"backups file: keep {_file.Keep} out of range {MinKeep}..{MaxKeep} — default {DefaultKeep} in effect");
            _file.Keep = DefaultKeep;
        }

        if (_file.Encryption is null)
        {
            _file.Encryption = new EncryptionRow(); // a manifest predating spec #638, or a hand-edited "encryption": null
        }
        else if (_file.Encryption.Iterations < EncryptedBackupArchive.MinIterations)
        {
            Log(LogLevel.Warn, $"backups file: encryption.iterations {_file.Encryption.Iterations} below the {EncryptedBackupArchive.MinIterations} floor — default {DefaultEncryptionIterations} in effect");
            _file.Encryption.Iterations = DefaultEncryptionIterations;
        }
    }

    /// <summary>Next run = the newest archive's time + the interval; no archives yet = now. While scheduled runs keep
    /// failing (spec #278) the next attempt is pushed to <c>last attempt + min(interval, floor * 2^failures)</c> — the
    /// documented "a failed run … the next interval retries" promise, but bounded: no entry has ever succeeded precisely
    /// when no schedule exists, and the pre-backoff pass would land due again with zero wait.</summary>
    private DateTimeOffset NextRunLocked(DateTimeOffset now)
    {
        var scheduled = _entries.Count == 0
            ? now
            : _entries.Max(e => new DateTimeOffset(e.CreatedAtUtc, TimeSpan.Zero)).AddHours(_file.IntervalHours);

        if (_consecutiveFailures > 0 && _lastAttemptUtc is { } last)
        {
            var backoffSeconds = Math.Min(_file.IntervalHours * 3600.0, FailureBackoffFloorSeconds * Math.Pow(2, Math.Min(_consecutiveFailures - 1, 30)));
            var retryAt = new DateTimeOffset(last, TimeSpan.Zero) + TimeSpan.FromSeconds(backoffSeconds);
            return retryAt > scheduled ? retryAt : scheduled;
        }

        return scheduled;
    }

    private BackupInfo CreateNow()
    {
        string dir, fileName;
        bool encrypted;
        int iterations = 0;
        string? passphrase = null;
        lock (_gate)
        {
            ValidateConfigLocked();
            ValidateDirectoryLocked();
            ValidateAvailableLocked(); // #412: an unavailable dir refuses the run BEFORE any archive or .part is written
            dir = EffectiveDirectoryLocked();
            encrypted = _file.Encryption.Enabled; // spec #638: opt-in — off by default, the plaintext path below is byte-for-byte today's
            if (encrypted)
            {
                iterations = _file.Encryption.Iterations;
                passphrase = _runPassphrase ?? _passphraseProvider(); // the request's field wins; the env seam answers a scheduled or bodyless run
                if (string.IsNullOrEmpty(passphrase))
                {
                    // never silently write a plaintext archive while the operator opted in — refuse before any write
                    throw new BackupPassphraseRequiredException(
                        $"backup encryption is enabled but no passphrase was supplied — send one with the create request (the web UI's passphrase field) or set {PassphraseEnvVar} (env only, never argv); an archive is never written unencrypted while encryption is on");
                }
            }

            fileName = UniqueNameLocked(_clock().UtcDateTime, encrypted);
        }
        // the .part file is <name>.tar.gz[.idnetenc].part (never a final-looking name); rename publishes it atomically
        var part = Path.Combine(dir, fileName + PartSuffix);
        try
        {
            long size;
            string sha;
            CreateArchive(dir, fileName, part, encrypted, passphrase, iterations, out size, out sha);
            File.Move(part, Path.Combine(dir, fileName), overwrite: false); // the .part was born 0600 (#211) — the rename keeps the mode
            var created = _clock().UtcDateTime;
            var info = new BackupInfo(fileName, created, size, sha, encrypted);
            lock (_gate)
            {
                _entries.RemoveAll(e => e.FileName == fileName); // #412: a reconcile that raced this run (a directory re-save mid-run) already adopted the just-renamed archive — the add site drops the same-FileName row first, never a duplicate (double listing; retention would delete the shared file under a second row)
                _entries.Add(new EntryRow { FileName = fileName, CreatedAtUtc = created, SizeBytes = size, Sha256 = sha, Encrypted = encrypted });
                ApplyRetentionLocked();
                PersistLocked();
            }
            return info;
        }
        finally
        {
            try { if (File.Exists(part)) { File.Delete(part); } } catch { /* already renamed or gone */ }
        }
    }

    private string UniqueNameLocked(DateTimeOffset now, bool encrypted)
    {
        // spec #638: the extension carries the format — a sealed archive is <stamp>.tar.gz.idnetenc, a plaintext one <stamp>.tar.gz
        var suffix = encrypted ? ".tar.gz" + EncryptedBackupArchive.FileSuffix : ".tar.gz";
        for (int k = 0; k < 1000; k++)
        {
            var name = $"{DefaultFileNamePrefix}{now.AddSeconds(k):yyyy.MM.dd-HHmmss}{suffix}";
            if (!File.Exists(Path.Combine(EffectiveDirectoryLocked(), name)))
            {
                return name;
            }
        }
        throw new InvalidOperationException("could not allocate a free backup file name (1000 consecutive seconds taken)");
    }

    /// <summary>Walk the data dir (all directories + files, minus the backup dir, *.tmp, the root-level
    /// excluded names in <see cref="RootExcludedNames"/> and the root-level excluded subtrees in
    /// <see cref="RootExcludedDirs"/>) and write the ustar archive into
    /// <paramref name="part"/>. Directory entries precede
    /// files. SHA-256 is computed over the archive bytes as they are written — the CIPHERTEXT bytes when
    /// <paramref name="encrypted"/> (spec #638: the sealed writer sits between the gzip stream and the hash
    /// tee, so the manifest hash stays the file's actual hash). The plaintext path is byte-for-byte today's.</summary>
    private void CreateArchive(string dir, string fileName, string part, bool encrypted, string? passphrase, int iterations, out long size, out string sha)
    {
        var root = _dataDir;
        var isBackupPath = (string p) =>
        {
            var full = Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        };

        // True for an entry whose FIRST path segment under the data dir is an excluded root dir — so the dir itself AND
        // everything below it drop out (tls/cert.pem, tls/key.pem, …). Only the root counts: Path.GetRelativePath of a
        // nested "sub/tls/x" starts with "sub", which is not one of ours.
        var inExcludedDir = (string p) =>
        {
            var rel = Path.GetRelativePath(root, p).Replace('\\', '/');
            var slash = rel.IndexOf('/');
            var first = slash < 0 ? rel : rel[..slash];
            return Array.IndexOf(RootExcludedDirs, first) >= 0;
        };
        // The root security.json carries the base32 TOTP secret: a downloadable archive containing it
        // would be a full 2FA bypass (audit finding #4), so it never gets archived. A restore therefore
        // comes up with 2FA off — re-enroll via the UI or --web-totp-reset. Likewise the root idnet.db*
        // files are the live WAL SQLite store — unarchivable while hot, and logs/metrics are not
        // credentials, so a restore comes up with empty logs/metrics. Only exact data-dir-root entries
        // are skipped; nested dirs may keep files of those names (not ours).
        var directories = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                                   .Where(d => !isBackupPath(d) && !inExcludedDir(d)).ToArray();
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                             .Where(f => !isBackupPath(f) && !inExcludedDir(f) && !f.EndsWith(TmpSuffix, StringComparison.OrdinalIgnoreCase))
                             .Where(f => Array.IndexOf(RootExcludedNames, Path.GetRelativePath(root, f)) < 0)
                             .ToArray();

        using var shaAlg = SHA256.Create();
        // the part stream must be closed (buffer flushed to disk) before the size/hash are read below
        try { File.Delete(part); } catch (Exception) { /* fresh name, or already gone */ } // a stale tmp keeps its mode — the writer creates new instead
        using (var partFs = new FileStream(part, PartStreamOptions()))
        using (var tee = new TeeHashStream(partFs, shaAlg))
        {
            // spec #638: an encrypted run seals everything the gzip stream writes — header, fixed-size
            // ChaCha20-Poly1305 chunks (AAD = chunk index) and the authenticated end marker. The writer never
            // disposes the tee (the using chain below owns it, the gzip leaveOpen convention), and a null enc
            // on the plaintext path makes the using a no-op — today's stream stack, unchanged.
            EncryptedBackupWriter? enc = encrypted ? EncryptedBackupArchive.CreateWriter(tee, passphrase!, iterations) : null;
            using (enc)
            using (var gz = new GZipStream((Stream?)enc ?? tee, CompressionLevel.Optimal, leaveOpen: true)) // the archive is tar.gz
            {
                foreach (var d in directories)
                {
                    var rel = Path.GetRelativePath(root, d).Replace('\\', '/');
                    TarGz.WriteHeader(gz, rel + "/", directory: true, 0, new DateTimeOffset(File.GetLastWriteTimeUtc(d)).ToUnixTimeSeconds(), mode: ReadMode(d)); // #277: the real directory mode, not a fixed 0755
                }
                foreach (var f in files)
                {
                    var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                    var fi = new FileInfo(f);
                    var mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
                    using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
                    TarGz.WriteFileEntry(gz, rel, fi.Length, mtime, src, mode: ReadMode(f) ?? (IsRootSecret(rel) ? ServiceFiles.Secret0600 : LegacyFile0644)); // #277: mode fidelity — a 0600 secret stays 0600 through backup+restore
                }
                // end blocks: the same convention WriteTar uses (two zero blocks)
                var zeros = new byte[512];
                gz.Write(zeros, 0, 512);
                gz.Write(zeros, 0, 512);
            }
        }
        size = new FileInfo(part).Length;
        sha = Convert.ToHexString(shaAlg.Hash!).ToLowerInvariant(); // the final hash block was fed in TeeHashStream.Dispose
    }

    private void ApplyRetentionLocked()
    {
        var keep = _file.Keep;
        var excess = _entries.Count - keep;
        if (excess <= 0)
        {
            return;
        }

        var doomed = _entries.OrderBy(e => e.CreatedAtUtc).Take(excess).ToArray(); // oldest first
        foreach (var e in doomed)
        {
            _entries.Remove(e);
            try { File.Delete(Path.Combine(EffectiveDirectoryLocked(), e.FileName)); } catch { /* already gone */ }
        }
    }

    /// <summary>Reconcile the index against the effective dir (#412): runs ONLY while the dir is available — drop
    /// rows whose archive is missing (today's rule), then adopt regular files named
    /// <c>idnet-backup-yyyy.MM.dd-HHmmss.tar.gz</c> (or the spec #638 sealed <c>…tar.gz.idnetenc</c>) that the index
    /// lacks (a restore of an older backups.json), with their REAL size and streamed SHA-256 and the UTC stamp read
    /// from the name — the name's suffix records the format in the manifest. Unavailable → rows untouched and
    /// one Warn: an unmounted disk's archives drop out of nothing, and the index survives to be listed again once the
    /// disk is back. An enumeration that fails anyway (a marked dir without read permission, a disk failing
    /// mid-enumeration) warns once and skips adoption — the rows are kept either way, so neither the load nor a
    /// settings save ever throws it. Returns the number of archives adopted.</summary>
    private int ReconcileLocked()
    {
        if (DirectoryProblemLocked() is { } problem)
        {
            Log(LogLevel.Warn, $"backup dir unavailable: {problem} — the index is kept as-is and backups are refused until it is back");
            return 0;
        }

        var dir = EffectiveDirectoryLocked();
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (!File.Exists(Path.Combine(dir, _entries[i].FileName)))
            {
                _entries.RemoveAt(i);
            }
        }

        var indexed = new HashSet<string>(_entries.Select(e => e.FileName), StringComparer.Ordinal);
        var adopted = 0;
        try
        {
            foreach (var path in ArchiveSearchPatterns.SelectMany(pattern => Directory.EnumerateFiles(dir, pattern))) // #678: the shared patterns — sealed archives are adopted like plaintext ones, the name's suffix records the format
            {
                var name = Path.GetFileName(path);
                if (indexed.Contains(name) || !TryArchiveStamp(name, out var createdUtc, out var encrypted))
                {
                    continue; // indexed already, or a name that is not an archive stamp — leave it alone
                }

                try
                {
                    var fi = new FileInfo(path);
                    _entries.Add(new EntryRow { FileName = name, CreatedAtUtc = createdUtc, SizeBytes = fi.Length, Sha256 = StreamedSha256(path), Encrypted = encrypted });
                    adopted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log(LogLevel.Warn, $"could not index the unlisted archive {name}: {ex.Message} — it stays unlisted until it is readable");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log(LogLevel.Warn, $"could not enumerate {dir} for unlisted archives: {ex.Message} — adoption is skipped, the index is kept as-is");
        }

        if (adopted > 0)
        {
            Log(LogLevel.Info, $"adopted {adopted} unlisted archive(s) from {dir}");
        }

        return adopted;
    }

    /// <summary>#412: the archive name's UTC stamp — <c>idnet-backup-yyyy.MM.dd-HHmmss.tar.gz</c>, or the
    /// spec #638 sealed shape <c>idnet-backup-yyyy.MM.dd-HHmmss.tar.gz.idnetenc</c> — or false when the
    /// name is not a finished archive (a <c>.part</c> survivor, a stray file). <paramref name="encrypted"/>
    /// reports which format the name carries (the manifest records it per archive). The stamp is UTC because
    /// every name the service writes is (<c>UniqueNameLocked</c> stamps <c>_clock().UtcDateTime</c>).</summary>
    private static bool TryArchiveStamp(string fileName, out DateTime createdUtc, out bool encrypted)
    {
        createdUtc = default;
        encrypted = false;
        if (!fileName.StartsWith(DefaultFileNamePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = fileName[DefaultFileNamePrefix.Length..];
        var sealedSuffix = ".tar.gz" + EncryptedBackupArchive.FileSuffix;
        if (rest.EndsWith(sealedSuffix, StringComparison.Ordinal))
        {
            encrypted = true;
            rest = rest[..^sealedSuffix.Length];
        }
        else if (rest.EndsWith(".tar.gz", StringComparison.Ordinal))
        {
            rest = rest[..^".tar.gz".Length];
        }
        else
        {
            return false;
        }

        // AdjustToUniversal|AssumeUniversal: the stamp is UTC by construction, and the pair keeps the result Kind=Utc
        // at the parsed wall time — AssumeUniversal alone would hand back the LOCAL time of that instant.
        return DateTime.TryParseExact(rest, "yyyy.MM.dd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out createdUtc);
    }

    private static string StreamedSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>The archive count left in a directory that is no longer the effective one (#412) — the Info line names
    /// them; the archives stay where they are (moving them between dirs is out of scope). A dir that cannot be read
    /// counts zero — the count is a courtesy, never a failure.</summary>
    private static int CountArchivesIn(string dir)
    {
        try
        {
            return ArchiveSearchPatterns.Sum(pattern => Directory.EnumerateFiles(dir, pattern).Count()); // #678: the shared patterns — sealed archives count like plaintext ones
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>#412: move an unreadable manifest aside (the SettingsStore pattern) — best effort, overwriting a stale
    /// .corrupt from an earlier boot, so forensics survive and the next save can never overwrite the evidence.</summary>
    private void TryPreserveCorruptManifest()
    {
        try
        {
            File.Move(_manifest, _manifest + CorruptManifestSuffix, overwrite: true);
        }
        catch (Exception) { /* unwritable directory or vanished file — defaults stand either way */ }
    }

    /// <summary>#412: the load-time manifest rewrite is best effort — a disk problem here warns and the in-memory
    /// config stands until the next save; it never bricks startup.</summary>
    private void TryPersistOnLoad()
    {
        try
        {
            PersistLocked();
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warn, $"could not write {ManifestName}: {ex.Message} — the in-memory config stands until the next save");
        }
    }

    /// <summary>The <c>.part</c> archive carries <c>web-token</c> and <c>server-key.json</c> — it must be BORN 0600, from the first
    /// byte of the stream (#211), not chmod'd after the build (the old guard was IsLinux||IsMacOS: skipped Android and left a
    /// crash-time credential dump readable). Same creation options as <see cref="ServiceFiles.WriteSecretFile"/>, applied to a
    /// streaming <see cref="FileStream"/>; the <c>!IsWindows()</c> guard keeps them off the one platform without mode bits.</summary>
    internal static FileStreamOptions PartStreamOptions()
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 1 << 16, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // 0600: a credential dump
        }

        return options;
    }

    private void PersistLocked()
    {
        _file.Entries = [.. _entries];
        // #211: born 0600 via the secret writer — same as every other file in the data dir
        ServiceFiles.WriteSecretFile(_manifest, JsonSerializer.Serialize(_file, Json) + "\n");
    }

    private void Log(LogLevel level, string message)
    {
        if (_log is not null)
        {
            _log(level, $"[backup] {message}");
        }
    }

    /// <summary>Copies every write to the inner stream AND feeds the hash (the archive's SHA-256 in one pass).</summary>
    private sealed class TeeHashStream(Stream inner, HashAlgorithm hash) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            hash.TransformBlock(buffer, offset, count, null!, 0);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            }

            base.Dispose(disposing);
        }
    }
}
