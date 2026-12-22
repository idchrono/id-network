using System.Net.Http;
using System.Runtime.InteropServices;
using IdNet.Core;
using IdNet.Core.Logging;
using IdNet.Core.Updates;

namespace IdNet.Server.Updates;

/// <summary>The outcome of ONE server update check (spec #461, the client's #301 model): when it ran, which outcome it ended in
/// (<see cref="ServerUpdateService.OutcomeOk"/> … <see cref="ServerUpdateService.OutcomeRejected"/>) and a human-readable
/// detail — the root cause of a failed fetch (#203), the newest applicable version for <c>not-newer</c>, the missing platform
/// for <c>no-artifact</c>, the offered version for <c>ok</c>; null where the state line already explains it.</summary>
public sealed record ServerUpdateCheck(DateTimeOffset AtUtc, string Outcome, string? Detail);

/// <summary>The wire snapshot of <c>GET /api/server/update</c> (spec #461): the running build, the newest stamp the feed
/// publishes, the state (<c>up-to-date|update-available|updating|error</c>), the offered version, the error, the last check,
/// and whether this process can install an update itself (with the first failing condition when it cannot).</summary>
public sealed record ServerUpdateSnapshot(string CurrentVersion, string? LatestVersion, string State, string? Version, string? Error,
    ServerUpdateCheck? LastCheck, bool CanInstall, string? InstallUnavailable);

/// <summary>What <see cref="ServerUpdateService.ApplyAsync"/> answered: the HTTP status the route maps it to (202, 409 or 502),
/// the snapshot after the attempt and, for a refusal or a failure, the reason.</summary>
public sealed record ServerUpdateApplyResult(int Status, ServerUpdateSnapshot Snapshot, string? Error);

/// <summary>The server's own self-update (spec #461), modelled on the clients' <c>UpdateService</c>: it checks the official
/// update feed (<see cref="UpdateFeeds.OfficialRoot"/>) for this server's artifact (<c>server-linux-x64</c> /
/// <c>server-linux-arm64</c>), verifies the manifest against the built-in release key (fail-closed, the #210 rule) and records
/// the check outcome with the client's #301 meanings. On the admin's press (<see cref="ApplyAsync"/>) it streams the offered
/// artifact into <c>&lt;data&gt;</c>, verifies its SHA-256 against the manifest, renames it over the running binary
/// (<see cref="SelfReplace.ReplaceExecutable"/> — <c>&lt;path&gt;.new</c> → 0755 → rename) and asks the host for its orderly
/// shutdown; systemd's <c>Restart=always</c> then starts the new binary. No <c>systemctl</c> call is made: under
/// <c>CapabilityBoundingSet=CAP_NET_ADMIN</c> a D-Bus restart may be refused, while exiting needs no privilege. Manual only —
/// a server restart reconnects every client, so a human picks the moment. Checks run at start, every ~6 h and on demand,
/// never stacking; one apply runs at a time.</summary>
public sealed class ServerUpdateService : IDisposable
{
    public const string StateUpToDate = "up-to-date";
    public const string StateUpdateAvailable = "update-available";
    public const string StateUpdating = "updating";
    public const string StateError = "error";

    /// <summary>Outcome: an offer landed — detail is the offered version.</summary>
    public const string OutcomeOk = "ok";

    /// <summary>Outcome: the feed answered nothing usable — the fetch failed (detail = the root cause, #203), answered no
    /// document, or served a malformed one.</summary>
    public const string OutcomeUnreachable = "unreachable";

    /// <summary>Outcome: the feed publishes no build for this server's platform (detail names it).</summary>
    public const string OutcomeNoArtifact = "no-artifact";

    /// <summary>Outcome: the newest build for this platform is not newer than the running one — detail is that version.</summary>
    public const string OutcomeNotNewer = "not-newer";

    /// <summary>Outcome: the signature gate (or the manifest size cap) rejected the manifest — the wording lives in the error.</summary>
    public const string OutcomeRejected = "rejected";

    /// <summary>The prefix of the temp file an update streams into, inside the data dir.</summary>
    public const string ArtifactPrefix = "idnet-server-update-";

    /// <summary>Where an operator fetches the binary by hand — the fallback every install error names.</summary>
    public const string ManualFallback = "the latest release's idnet-server-linux-x64 asset (https://github.com/idchrono/id-network/releases/latest)";

    private static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly string _dataDir;
    private readonly string _currentVersion;
    private readonly Action<LogLevel, string>? _log;
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private readonly CancellationTokenSource _loopCts = new();

    private UpdateOffer? _offer;           // the standing offer (null = none)
    private string? _latestVersion;        // the newest stamp the feed publishes (monotonic until a check names a newer one)
    private string? _error;                // the reason while in error state
    private bool _updating;                // set once the binary was replaced — the process is on its way out
    private ServerUpdateCheck? _lastCheck; // the last check's outcome (null until one ran)
    private Task<ServerUpdateSnapshot>? _inflightCheck; // single-flight: an overlapping trigger joins the running check
    private (bool CanInstall, string? Reason)? _installability; // computed once on first read; re-probed at apply time

    /// <param name="dataDir">The server's data dir — the update artifact is streamed there (same filesystem as nothing in
    /// particular; the replace copies it next to the binary first).</param>
    /// <param name="currentVersion">The running build stamp (<see cref="AppVersion.Current"/> by default; tests pin one).</param>
    /// <param name="log">The leveled server log (offers, starts, failures and the restart land at Info/Warn).</param>
    public ServerUpdateService(string dataDir, string? currentVersion = null, Action<LogLevel, string>? log = null)
    {
        _dataDir = dataDir;
        _currentVersion = string.IsNullOrWhiteSpace(currentVersion) ? AppVersion.Current : currentVersion;
        _log = log;
        SweepStagedArtifacts(); // before any download can run: a run killed mid-download left its temp file behind
    }

    /// <summary>Deletes the <c>&lt;data&gt;/idnet-server-update-*</c> files a killed or crashed run left behind (an apply
    /// deletes its own on every path it survives) — best effort, one log line per file, so they never pile up or ride
    /// in a backup.</summary>
    private void SweepStagedArtifacts()
    {
        try
        {
            if (!Directory.Exists(_dataDir))
            {
                return;
            }

            foreach (var leftover in Directory.EnumerateFiles(_dataDir, ArtifactPrefix + "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    File.Delete(leftover);
                    Log(LogLevel.Info, $"[update] removed the leftover update download {Path.GetFileName(leftover)}");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log(LogLevel.Warn, $"[update] could not remove the leftover update download {Path.GetFileName(leftover)}: {e.Message}");
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log(LogLevel.Warn, $"[update] could not sweep leftover update downloads in {_dataDir}: {e.Message}");
        }
    }

    /// <summary>Raised (outside the lock) after the observable state changed — the <c>server-update</c> SSE record.</summary>
    public event Action? Changed;

    // ---- seams (tests; production keeps the defaults) ------------------------------------------------------------------

    /// <summary>The orderly shutdown the host runs after a replace (Program.cs: the SIGINT/SIGTERM cancellation). Null = nothing
    /// is shut down (the binary is still replaced — tests observe the order through this seam).</summary>
    public Action? RequestShutdown { get; init; }

    /// <summary>The pause between answering the run request and asking for the shutdown, so the 202 reaches the browser.</summary>
    internal TimeSpan ShutdownDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>This server's platform key in the feed (null = no published server build for this host).</summary>
    internal Func<string?> PlatformKeyProvider { get; set; } = () => PlatformKeyFor(RuntimeInformation.OSArchitecture);

    /// <summary>The manifest fetch: URL → JSON, null on any failure (the reason goes to the callback). Unset = the shared bounded GET.</summary>
    internal Func<string, CancellationToken, Action<string>, Task<string?>>? ManifestFetcher { get; set; }

    /// <summary>The HTTP handler the artifact download uses (null = the default handler).</summary>
    internal HttpMessageHandler? DownloadHandler { get; set; }

    /// <summary>Whether the process runs as uid 0 (production: <see cref="Environment.IsPrivilegedProcess"/>, i.e. euid 0 on Unix).</summary>
    internal Func<bool> IsRootProbe { get; set; } = () => Environment.IsPrivilegedProcess;

    /// <summary>The account name the "not root" reason names.</summary>
    internal Func<string> UserNameProvider { get; set; } = () => Environment.UserName;

    /// <summary>systemd's <c>INVOCATION_ID</c> (set for every unit it starts) — null when not started by systemd.</summary>
    internal Func<string?> InvocationIdProvider { get; set; } = () => Environment.GetEnvironmentVariable("INVOCATION_ID");

    /// <summary>The running binary (production: <see cref="Environment.ProcessPath"/>).</summary>
    internal Func<string?> ExecutablePathProvider { get; set; } = () => Environment.ProcessPath;

    /// <summary>The write probe for the binary's directory: true when a probe file can be created and deleted there.</summary>
    internal Func<string, bool> DirectoryWritableProbe { get; set; } = ProbeWritable;

    // ---- platform ----------------------------------------------------------------------------------------------------

    /// <summary>The feed's platform key for this server's architecture: <c>server-linux-x64</c> / <c>server-linux-arm64</c>;
    /// anything else has no server build (null → <c>no-artifact</c>).</summary>
    public static string? PlatformKeyFor(Architecture arch) => arch switch
    {
        Architecture.X64 => "server-linux-x64",
        Architecture.Arm64 => "server-linux-arm64",
        _ => null,
    };

    // ---- snapshot ----------------------------------------------------------------------------------------------------

    /// <summary>The current state in the wire shape of <c>GET /api/server/update</c>.</summary>
    public ServerUpdateSnapshot Snapshot()
    {
        var (canInstall, reason) = Installability();
        lock (_gate)
        {
            return SnapshotLocked(canInstall, reason);
        }
    }

    private ServerUpdateSnapshot SnapshotLocked(bool canInstall, string? reason) => new(
        _currentVersion,
        _latestVersion,
        _updating ? StateUpdating : _error is not null ? StateError : _offer is not null ? StateUpdateAvailable : StateUpToDate,
        _offer?.Version,
        _error,
        _lastCheck,
        canInstall,
        canInstall ? null : reason);

    private (bool CanInstall, string? Reason) Installability()
    {
        lock (_gate)
        {
            if (_installability is { } known)
            {
                return known;
            }
        }

        var probed = ProbeInstallability();
        lock (_gate)
        {
            _installability ??= probed;
            return _installability.Value;
        }
    }

    /// <summary>The three conditions of an in-place install, in order: uid 0, started by systemd (<c>INVOCATION_ID</c>), and a
    /// writable binary directory. The first failing one is the reason the card shows.</summary>
    internal (bool CanInstall, string? Reason) ProbeInstallability()
    {
        if (!IsRootProbe())
        {
            return (false, $"the service runs as `{UserNameProvider()}` — re-run `install-service --force` with your install flags (it now runs as root by default) to enable updates from this page");
        }

        if (string.IsNullOrEmpty(InvocationIdProvider()))
        {
            return (false, "the server was not started by systemd (INVOCATION_ID is unset) — updates from this page need the installed service; update this host with INSTALL.md's server command");
        }

        var exe = ExecutablePathProvider();
        var dir = exe is null ? null : Path.GetDirectoryName(exe);
        if (string.IsNullOrEmpty(dir))
        {
            return (false, "cannot determine this process's executable path — update this host with INSTALL.md's server command");
        }

        if (!DirectoryWritableProbe(dir))
        {
            return (false, $"the binary's directory {dir} is not writable by this process — re-run `install-service --force` with your install flags (its unit allows writing there) to enable updates from this page");
        }

        return (true, null);
    }

    private static bool ProbeWritable(string dir)
    {
        var probe = Path.Combine(dir, $".idnet-server-write-probe-{Guid.NewGuid():N}");
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }

            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            try { File.Delete(probe); } catch { /* never created */ }
            return false;
        }
    }

    // ---- checks ------------------------------------------------------------------------------------------------------

    /// <summary>Starts the periodic checks: one now, then every <paramref name="interval"/> (default ~6 h) until the token or
    /// <see cref="Dispose"/> stops them. A check never stacks on a running one.</summary>
    public void Start(CancellationToken ct, TimeSpan? interval = null)
    {
        var every = interval ?? DefaultInterval;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _loopCts.Token);
        _ = Task.Run(async () =>
        {
            try
            {
                while (!linked.Token.IsCancellationRequested)
                {
                    try
                    {
                        await CheckAsync(linked.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (linked.Token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        Log(LogLevel.Warn, $"[update] check aborted: {e.Message}"); // the loop outlives any single check
                    }

                    await Task.Delay(every, linked.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // stopped
            }
            finally
            {
                linked.Dispose();
            }
        });
    }

    /// <summary>One check of the official feed (single-flight: a call while one runs awaits that one and answers its result).
    /// Records the outcome; lands an offer, clears it, or lands an error per the outcome. Never throws for feed failures —
    /// only a caller cancellation propagates.</summary>
    public Task<ServerUpdateSnapshot> CheckAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_inflightCheck is { IsCompleted: false } running)
            {
                return running; // never stack: the overlapping trigger is answered by the check already running
            }

            var started = RunCheckAsync(ct);
            _inflightCheck = started;
            return started;
        }
    }

    private async Task<ServerUpdateSnapshot> RunCheckAsync(CancellationToken ct)
    {
        await Task.Yield(); // leave the caller's lock before any work runs
        var manifestBase = UpdateFeeds.OfficialRoot.TrimEnd('/');
        var manifestUrl = $"{manifestBase}/manifest.json";
        string? failure = null;
        string? json;
        try
        {
            json = ManifestFetcher is { } fetch
                ? await fetch(manifestUrl, ct, reason => failure = reason).ConfigureAwait(false)
                : await UpdateHttp.FetchManifestAsync(manifestUrl, ct, reason => failure = reason, m => Log(LogLevel.Debug, m)).ConfigureAwait(false);
        }
        catch (ManifestTooLargeException e) when (!ct.IsCancellationRequested)
        {
            return Reject(e.Message); // spec #278: an over-cap body is an invalid manifest, not silence
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return Record(OutcomeUnreachable, UpdateHttp.WhyFailed(e));
        }

        if (json is null)
        {
            return Record(OutcomeUnreachable, failure ?? $"no usable manifest at {manifestUrl}");
        }

        DownloadsManifest manifest;
        try
        {
            manifest = DownloadsManifest.Parse(json);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException)
        {
            return Record(OutcomeUnreachable, $"the manifest at {manifestUrl} is malformed — {e.Message}");
        }

        var newest = manifest.Versions.Where(v => v is not null && !string.IsNullOrWhiteSpace(v.Version)).Select(v => v.Version).MaxBy(v => v, StringComparer.Ordinal);
        if (newest is not null)
        {
            lock (_gate)
            {
                if (_latestVersion is null || AppVersion.Compare(newest, _latestVersion) > 0)
                {
                    _latestVersion = newest;
                }
            }
        }

        var platform = PlatformKeyProvider();
        if (platform is null)
        {
            return Settle(OutcomeNoArtifact, $"no server build is published for this host's architecture ({RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()})");
        }

        var offer = UpdateOffers.SelectOffer(manifest, manifestBase, platform, _currentVersion);
        if (offer is null)
        {
            var newestForPlatform = UpdateOffers.NewestForPlatform(manifest, manifestBase, platform);
            return newestForPlatform is null
                ? Settle(OutcomeNoArtifact, $"the official feed publishes no server build for {platform}")
                : Settle(OutcomeNotNewer, newestForPlatform.Version);
        }

        // The #210 signature rule against the built-in release key, no announcement — fail closed (spec #461: the one trust anchor).
        if (UpdateOffers.VerifyOffer(manifest, offer, manifestBase, platform, announcement: null, UpdateFeeds.ReleasePublicKeyHex) is { } rejection)
        {
            return Reject(rejection);
        }

        bool newOffer;
        lock (_gate)
        {
            newOffer = !_updating && (_offer is null || _offer.Version != offer.Version || !string.Equals(_offer.Sha256, offer.Sha256, StringComparison.OrdinalIgnoreCase));
            if (!_updating) // on the way out nothing moves any more — the check only records its outcome
            {
                _offer = offer;
                _error = null;
            }
        }

        if (newOffer)
        {
            Log(LogLevel.Info, $"[update] server update available: v{offer.Version} (this server is v{_currentVersion}) — install it from the web ui's Server updates card");
        }

        return Record(OutcomeOk, offer.Version);
    }

    /// <summary>A definitive "nothing to install" answer (no-artifact / not-newer): the standing offer and error go, the outcome is recorded.</summary>
    private ServerUpdateSnapshot Settle(string outcome, string? detail)
    {
        lock (_gate)
        {
            if (!_updating)
            {
                _offer = null;
                _error = null;
            }
        }

        return Record(outcome, detail);
    }

    /// <summary>The verification gate (or the size cap) rejected the manifest: error state naming why, no offer.</summary>
    private ServerUpdateSnapshot Reject(string message)
    {
        lock (_gate)
        {
            if (!_updating)
            {
                _offer = null;
                _error = message;
            }
        }

        Log(LogLevel.Warn, $"[update] {message}");
        return Record(OutcomeRejected, null);
    }

    private ServerUpdateSnapshot Record(string outcome, string? detail)
    {
        var (canInstall, reason) = Installability();
        ServerUpdateSnapshot snapshot;
        lock (_gate)
        {
            _lastCheck = new ServerUpdateCheck(DateTimeOffset.UtcNow, outcome, detail);
            snapshot = SnapshotLocked(canInstall, reason);
        }

        Changed?.Invoke();
        return snapshot;
    }

    // ---- apply -------------------------------------------------------------------------------------------------------

    /// <summary>Installs the standing offer: refuses (409) with no offer, while another run holds the gate, or when this process
    /// cannot install; otherwise streams the artifact to <c>&lt;data&gt;/idnet-server-update-&lt;version&gt;-&lt;guid&gt;</c>, verifies
    /// its SHA-256, replaces the running binary atomically, enters <c>updating</c>, schedules the orderly shutdown and answers
    /// 202. A download, hash or replace failure leaves the installed binary untouched, deletes the temp file, lands
    /// <c>error</c> with the root cause and answers 502.</summary>
    public async Task<ServerUpdateApplyResult> ApplyAsync(CancellationToken ct = default)
    {
        if (!_applyGate.Wait(0))
        {
            return Refuse("an update is already being applied");
        }

        var keepGate = false;
        try
        {
            UpdateOffer? offer;
            bool updating;
            lock (_gate)
            {
                updating = _updating;
                offer = _offer;
            }

            if (updating)
            {
                return Refuse("an update is already being applied");
            }

            if (offer is null)
            {
                return Refuse("no server update available");
            }

            var probed = ProbeInstallability(); // re-probed per run: the write probe is the one condition that can change
            lock (_gate)
            {
                _installability = probed;
            }

            if (!probed.CanInstall)
            {
                return Refuse(probed.Reason!);
            }

            var exe = ExecutablePathProvider()!;
            Directory.CreateDirectory(_dataDir);
            var staged = Path.Combine(_dataDir, $"{ArtifactPrefix}{offer.Version}-{Guid.NewGuid():N}");
            Log(LogLevel.Info, $"[update] installing v{offer.Version}: downloading {offer.Url}");
            try
            {
                string? failure;
                using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    budget.CancelAfter(DownloadTimeout);
                    try
                    {
                        var result = await UpdateHttp.DownloadVerifiedAsync(offer.Url, staged, offer.Sha256, offer.Size, DownloadTimeout, ct, budget.Token, handler: DownloadHandler).ConfigureAwait(false);
                        failure = result.Outcome switch
                        {
                            DownloadOutcome.Ok => null,
                            DownloadOutcome.HttpError => $"download failed: HTTP {result.HttpStatus} from {offer.Url}",
                            DownloadOutcome.TooLarge => $"download aborted: the artifact at {offer.Url} exceeded its manifest-declared size of {offer.Size:N0} bytes by more than the {BoundedRead.ArtifactMarginBytes / (1024 * 1024)} MiB margin",
                            _ => $"download failed: sha256 mismatch — expected {offer.Sha256} (from the signed manifest) but got {result.ActualSha256}; the file was discarded",
                        };
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
                    {
                        failure = $"download timed out after {(int)DownloadTimeout.TotalMinutes} min from {offer.Url}";
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        failure = $"download failed: {UpdateHttp.WhyFailed(e)} from {offer.Url}";
                    }
                }

                failure ??= SelfReplace.ReplaceExecutable(staged, exe, ManualFallback); // <path>.new → 0755 → rename: atomic, the old binary stays on any failure
                if (failure is not null)
                {
                    lock (_gate)
                    {
                        _error = $"{failure} — the installed server was not changed";
                    }

                    Log(LogLevel.Warn, $"[update] v{offer.Version} not installed: {failure}");
                    Changed?.Invoke();
                    return new ServerUpdateApplyResult(502, Snapshot(), $"{failure} — the installed server was not changed");
                }
            }
            finally
            {
                try { File.Delete(staged); } catch { /* never created, or already gone */ } // deleted on every path — after a replace the copy lives at the binary
            }

            ServerUpdateSnapshot snapshot;
            lock (_gate)
            {
                _updating = true;
                _error = null;
                snapshot = SnapshotLocked(true, null);
            }

            keepGate = true; // the process is on its way out — no second run may start
            Log(LogLevel.Info, $"[update] installed v{offer.Version} over {exe} — shutting down in order; systemd restarts the new binary");
            Changed?.Invoke();
            ScheduleShutdown();
            return new ServerUpdateApplyResult(202, snapshot, null);
        }
        finally
        {
            if (!keepGate)
            {
                _applyGate.Release();
            }
        }
    }

    private void ScheduleShutdown()
    {
        var shutdown = RequestShutdown;
        if (shutdown is null)
        {
            return;
        }

        var delay = ShutdownDelay;
        _ = Task.Run(async () =>
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay).ConfigureAwait(false); // let the 202 reach the browser first
            }

            shutdown();
        });
    }

    private ServerUpdateApplyResult Refuse(string reason)
    {
        Log(LogLevel.Info, $"[update] install refused: {reason}");
        return new ServerUpdateApplyResult(409, Snapshot(), reason);
    }

    private void Log(LogLevel level, string message) => _log?.Invoke(level, message);

    public void Dispose()
    {
        try { _loopCts.Cancel(); } catch (ObjectDisposedException) { /* already disposed */ }
    }
}
