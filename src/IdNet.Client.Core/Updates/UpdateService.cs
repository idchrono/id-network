using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using IdNet.Core;
using IdNet.Core.Protocol;
using IdNet.Core.Updates;

namespace IdNet.Client.Updates;

/// <summary>The client-side update brain (plan client-auto-update): fed by the authenticated-channel announcement a live
/// session receives at registration, or — when no session feeds offers — by the public manifest.json fetched off-mesh via
/// <see cref="CheckOffMeshAsync"/> (plan #28), it decides whether THIS machine has an offer and runs the verified download
/// pipeline. Trust model is dual-source: while a mesh session feeds offers, a download is verified against the hash from
/// that AUTHENTICATED announcement alone (never the public manifest.json); an offer landed off-mesh carries instead the hash
/// of the manifest fetched over CA-validated TLS from the server-stamped public origin — there TLS replaces the channel trust
/// (user decision, plan #28). Either way the offer carries its own hash: a swapped artifact is caught by the check below and
/// aborted with the staged file deleted. OS-neutral: install + restart live in a later task's
/// <c>IClientPlatform</c> member; this service only stages verified artifacts.</summary>
public sealed class UpdateService
{
    /// <summary>The state machine (plan client-auto-update): UpToDate | UpdateAvailable(version, sha256, url) | Error(msg).</summary>
    public enum Status { UpToDate, UpdateAvailable, Error }

    /// <summary>An offer for THIS machine: the version stamp to move to, its SHA-256 (the ONLY hash a download may be verified against — from the authenticated announcement while mesh-fed, from the TLS-fetched manifest when landed off-mesh), and where to fetch it.</summary>
    public sealed record Available(string Version, string Sha256, string Url);

    private readonly object _gate = new();
    private readonly string _currentVersion;
    private Status _status = Status.UpToDate;
    private Available? _available;   // the last known offer — survives an Error so a failed run can be retried without a fresh announcement
    private string? _error;          // human-readable message while in Error state
    private string? _latestVersion;  // newest stamp announced by a live session (monotonic) — the "server latest" for the UI
    private string? _stagedFile;     // last verified staged artifact path, consumed by the install step
    private string? _downloadsUrl;   // off-mesh source root stamped into the profile at mint time (ends in /downloads/); null = not configured → checks use the serverHost fallback leg (plan #28 task 04)
    private string? _serverHost;     // the server host name paired with _downloadsUrl for the best-effort fallback manifest leg

    /// <param name="currentVersion">The build stamp announcements are compared against (<see cref="AppVersion.Current"/> by default). Tests pin a known value so the newer/equal/older matrix is deterministic.</param>
    public UpdateService(string? currentVersion = null) => _currentVersion = string.IsNullOrWhiteSpace(currentVersion) ? AppVersion.Current : currentVersion;

    /// <summary>This client's build stamp — what an announcement must be strictly NEWER than to trigger anything.</summary>
    public string CurrentVersion => _currentVersion;

    /// <summary>The newest version announced by a live session so far (null until one arrives, cleared on reset) — the "server latest" for the UI layer.</summary>
    public string? LatestVersion { get { lock (_gate) { return _latestVersion; } } }

    /// <summary>The current state: UpToDate | UpdateAvailable | Error. Read any time.</summary>
    public Status State { get { lock (_gate) { return _status; } } }

    /// <summary>The offer behind an UpdateAvailable (kept visible through a failed run so it can be retried): version + announcement sha256 + download url. Null when no offer is known.</summary>
    public Available? Update { get { lock (_gate) { return _available; } } }

    /// <summary>The error message while in Error state — null otherwise.</summary>
    public string? Error { get { lock (_gate) { return _error; } } }

    /// <summary>The last verified staged artifact (after a successful download), or null. The install step consumes it and the process restarts, so nothing else does.</summary>
    public string? StagedFile { get { lock (_gate) { return _stagedFile; } } }

    /// <summary>Bytes received in the current/last download run — optional progress surface for the UI (plan client-auto-update).</summary>
    public long DownloadedBytes { get; private set; }

    /// <summary>Raised when the observable snapshot (<see cref="State"/> / <see cref="Update"/> / <see cref="Error"/>) actually
    /// changes — plan update-push-on-publish task 03: the web SSE stream pushes an "update" frame from it so the Updates card
    /// refetches without waiting for its poll. Fires OUTSIDE <c>_gate</c>, on whichever thread performed the change; a no-op
    /// (content-equal announcement, equal-stamp landing over an unchanged snapshot, repeated null/reset) is silent —
    /// the same discipline as MeshNode.SetUpdate.</summary>
    public event Action? StateChanged;

    /// <summary>The auto-enable hook (plan client-auto-update, task 11): DesktopApp wires this to the EFFECTIVE autoUpdate value
    /// (explicit CLI flag > env IDNET_AUTO_UPDATE > update-settings.json). Task 12's unattended path consults it before applying an
    /// offer without user action; unwired/null reads as OFF — nothing is ever applied automatically by default.</summary>
    internal Func<bool>? AutoUpdateEnabled { get; set; }

    /// <summary>The auto-enable decision read: true only when a hook stands AND answers on. False with no hook wired.</summary>
    public bool IsAutoUpdateOn => AutoUpdateEnabled?.Invoke() == true;

    /// <summary>The install + restart step of the unattended path (plan client-auto-update task 12): DesktopApp wires this to its
    /// composed apply (mark one-shot reconnect → <c>Engine.Platform.InstallSelfUpdateAsync</c>). Null = nothing can be installed —
    /// an auto run then stops in Error state with a clear message instead of dying. Tests inject a recorder so CI never replaces a
    /// binary or restarts anything.</summary>
    internal Func<string, Task<string?>>? Installer { get; set; }

    private bool _autoRunning; // one unattended pipeline at a time — repeated announcements while one runs must not stack downloads

    // Test seams (house style, cf. Engine's internal seams): production keeps the real detection / the OS temp dir.

    /// <summary>Scripts which platform key this machine reports as — tests exercise every RID without running on that OS.</summary>
    internal Func<string?>? RidProvider { get; set; }

    /// <summary>The off-mesh manifest fetch seam (<see cref="CheckOffMeshAsync"/>): given a manifest URL, return its JSON text or null on ANY failure (HTTP error, TLS failure, timeout). Unset = the production bounded-HTTPS-GET default.</summary>
    internal Func<string, Task<string?>>? ManifestFetcher { get; set; }

    // Where tests stage downloads so cleanup assertions are deterministic against a known dir instead of the shared OS temp.
    internal string? TempDirectory { get; set; }

    /// <summary>Budget for one download run (connect + full body). A stalled stream must not hang the UI button forever.</summary>
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Budget for one off-mesh manifest fetch: a small document over the public internet — short and explicit (cf. ClientConfig.FetchAsync), a check fired from a timer must never linger on a dead origin.</summary>
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(15);

    // ---- RID selection: how this machine maps onto an announcement's artifact map -------------------------------

    /// <summary>The platform key of THIS machine in an announcement's artifact map — derived from OS + arch (plan client-auto-update): linux-x64 | linux-arm64 | osx-arm64 | win-x64. Null when this machine has no published desktop artifact (macOS builds are arm64-only, Windows is x64-only) — such a client silently stays up-to-date.</summary>
    public static string? RidForThisMachine()
    {
        var arch = RuntimeInformation.OSArchitecture;
        if (OperatingSystem.IsLinux())
        {
            return arch switch { Architecture.X64 => "linux-x64", Architecture.Arm64 => "linux-arm64", _ => null }; // no other Linux artifact is published — never guess one
        }

        if (OperatingSystem.IsMacOS())
        {
            return arch == Architecture.Arm64 ? "osx-arm64" : null;   // osx-arm64 is the only published macOS build (scripts/build.sh)
        }

        if (OperatingSystem.IsWindows())
        {
            return arch == Architecture.X64 ? "win-x64" : null;     // win-x64 is the only published Windows build
        }

        return null;
    }

    /// <summary>The fixed file name a RID's artifact is published under — the deploy layout contract shared with scripts/build.sh + deploy-server.sh (plan client-auto-update): idnet-client-linux-x64 / -linux-arm64 / -mac / -win.exe. The announcement carries hashes only, so this table decides what to fetch; keep it in sync when a platform lands (phase 3 adds "android" → idnet-android.apk).</summary>
    public static string FileNameForRid(string rid) => rid switch
    {
        "linux-x64" => "idnet-client-linux-x64",
        "linux-arm64" => "idnet-client-linux-arm64",
        "osx-arm64" => "idnet-client-mac",
        "win-x64" => "idnet-client-win.exe",
        _ => throw new ArgumentException($"no client artifact is published for platform '{rid}'"),
    };

    /// <summary>Where a RID's artifact of a version lives on the server: BaseUrl (already ends in /downloads/) + stamp dir + fixed file name.</summary>
    public static string BuildDownloadUrl(string baseUrl, string version, string rid) => $"{baseUrl.TrimEnd('/')}/{version}/{FileNameForRid(rid)}";

    // ---- state machine ------------------------------------------------------------------------------------------

    /// <summary>Feeds the state machine with an announcement from a live session (the engine forwards MeshNode.UpdateChanged). Null = the server no longer publishes artifacts — same as a reset. Only STRICTLY-newer stamps trigger an offer; equal/older stamps and missing-RID announcements leave the service silently up-to-date. Announcements always overwrite whatever offer stands — they are the trusted feed and never suppressed.</summary>
    public void OnAnnouncement(UpdateAnnouncement? announcement)
    {
        if (announcement is null)
        {
            Reset(); // downloads switched off mid-session — no offer stands; repeated nulls over an idle service stay silent via Reset()'s dedup
            return;
        }

        var rid = (RidProvider ?? RidForThisMachine)(); // test seam — null in production, so this is the real OS + arch detection
        string? sha256 = rid is not null && announcement.Artifacts.TryGetValue(rid, out var h) ? h : null;
        if (sha256 is null || AppVersion.Compare(announcement.Version, CurrentVersion) <= 0)
        {
            ClearToUpToDate(announcement.Version); // no artifact for this RID, or the stamp is equal/older: silently up-to-date — no error, no log noise
            return;
        }

        LandOffer(announcement.Version, sha256!, BuildDownloadUrl(announcement.BaseUrl, announcement.Version, rid!), respectStandingOffer: false);
    }

    /// <summary>The shared landing core both offer sources funnel through (plan #28 task 04): swap in the new offer — invalidating any previously staged artifact — move "server latest", raise StateChanged on a real snapshot change and kick the unattended auto-apply, all outside <c>_gate</c>. When <paramref name="respectStandingOffer"/> is set (off-mesh manifest offers only), a strictly-newer offer already standing suppresses the landing entirely — see <see cref="CheckOffMeshAsync"/>.</summary>
    private void LandOffer(string version, string sha256, string url, bool respectStandingOffer)
    {
        bool changed = false;
        lock (_gate)
        {
            if (respectStandingOffer && _available is { } standing && AppVersion.Compare(standing.Version, version) > 0)
            {
                return; // a live-session announcement holds a strictly-newer offer — an off-mesh manifest must not clobber it ("keep the newer"); announcements themselves never pass this flag
            }

            var before = SnapshotLocked();
            NoteLatestLocked(version, ref _latestVersion); // the UI's "server latest" tracks what was offered even when nothing applies to this machine
            if (_stagedFile is { } stale) // an offer that no longer stands invalidates any previously staged artifact (a different version, or a rollback) — never leave it behind
            {
                try { File.Delete(stale); } catch { /* best effort */ }
            }

            _status = Status.UpdateAvailable;
            _available = new Available(version, sha256, url);
            _error = null;
            _stagedFile = null;
            AppLog.Info($"update available: v{version} (this client is v{CurrentVersion})");
            changed = !before.Equals(SnapshotLocked()); // a content-equal repeat lands on the same snapshot — silent, cf. MeshNode.SetUpdate's dedup
        }

        if (changed) { StateChanged?.Invoke(); } // outside _gate: subscribers push SSE frames and must never run under the service lock

        // Task 12: an offer just landed and auto-update may be ON — kick the unattended pipeline OUTSIDE the lock. OFF (the default) reads as a no-op here, so state simply stays UpdateAvailable for the manual button.
        TryStartAutoApply();
    }

    /// <summary>The announcement half of landing: nothing this announcement says applies to THIS machine, so any standing offer (and staged artifact) is invalidated back to UpToDate — while "server latest" still tracks what was announced.</summary>
    private void ClearToUpToDate(string version)
    {
        bool changed;
        lock (_gate)
        {
            var before = SnapshotLocked();
            NoteLatestLocked(version, ref _latestVersion); // the UI's "server latest" tracks what was announced even when nothing applies to this machine
            if (_stagedFile is { } stale) // an offer that no longer stands invalidates any previously staged artifact (a different version, or a rollback) — never leave it behind
            {
                try { File.Delete(stale); } catch { /* best effort */ }
            }

            _status = Status.UpToDate;
            _available = null;
            _error = null;
            changed = !before.Equals(SnapshotLocked());
        }

        if (changed) { StateChanged?.Invoke(); } // outside _gate, cf. OnAnnouncement
    }

    // ---- off-mesh check (plan #28): offers without a mesh session -------------------------------------------------

    /// <summary>Wires the off-mesh update source (plan #28 task 04; DesktopApp calls this from the profile's server-stamped
    /// fields). <paramref name="downloadsUrl"/> is the public downloads root (<c>…/downloads/</c>) stamped at config mint time;
    /// when null/blank, checks fall back best-effort to the well-known manifest path under <paramref name="serverHost"/>.
    /// Pure wiring input — it never touches the state machine by itself.</summary>
    public void SetOffMeshSource(string? downloadsUrl, string serverHost)
    {
        lock (_gate)
        {
            _downloadsUrl = string.IsNullOrWhiteSpace(downloadsUrl) ? null : downloadsUrl.Trim();
            _serverHost = string.IsNullOrWhiteSpace(serverHost) ? null : serverHost.Trim();
        }
    }

    /// <summary>The currently wired off-mesh source (<see cref="SetOffMeshSource"/>, blank-normalized as stored). Platform flows that run
    /// their own check instead of this service's RID-based one (Android's APK flow via <c>DesktopApp.OffMeshChecker</c>, plan #28 task 06)
    /// read the live values back here — DesktopApp keeps them pointed at the active/imported profile, so there is ONE source of truth.</summary>
    public string? OffMeshDownloadsUrl { get { lock (_gate) { return _downloadsUrl; } } }

    /// <summary>The currently wired fallback server host (<see cref="SetOffMeshSource"/>) — see <see cref="OffMeshDownloadsUrl"/>.</summary>
    public string? OffMeshServerHost { get { lock (_gate) { return _serverHost; } } }

    /// <summary>The off-mesh update check (plan #28 task 04): fetches the public manifest.json from the configured source and lands
    /// THIS machine's offer through the very same semantics as <see cref="OnAnnouncement"/> — strictly-newer stamp + an artifact for
    /// our RID → UpdateAvailable with the manifest's own sha256/url (+ the auto-apply kick); anything else leaves the service exactly
    /// as it was. Silence IS the contract: unreachable origin, TLS failure, malformed JSON, no artifact for this platform or an
    /// equal/older stamp produce at most a debug log and NEVER Error state — a client checking on a timer must not see noise when its
    /// downloads origin is down. Resolution: the profile-stamped <c>downloadsUrl</c> wins; only when none stands configured does the
    /// best-effort fallback leg (<c>https://{serverHost}/downloads/manifest.json</c>) get its one attempt. A landed manifest offer never
    /// clobbers a strictly-newer announcement-backed offer standing from a live session ("keep the newer"); announcements themselves
    /// still overwrite freely. Caller cancellation propagates as OperationCanceledException.</summary>
    public async Task CheckOffMeshAsync(CancellationToken ct = default)
    {
        string? downloadsUrl, serverHost;
        lock (_gate) { downloadsUrl = _downloadsUrl; serverHost = _serverHost; }

        // The stamped root wins; without one, the well-known path under the server host (best effort — plan #28). One URL per check: a failed EXPLICIT source must not fall through to the guess.
        var manifestBase = !string.IsNullOrWhiteSpace(downloadsUrl) ? downloadsUrl!.TrimEnd('/')
                       : !string.IsNullOrWhiteSpace(serverHost) ? $"https://{serverHost!.Trim()}/downloads"
                       : null;
        if (manifestBase is null)
        {
            AppLog.Debug("update(off-mesh): no downloads source configured — nothing to check");
            return;
        }

        Func<string, Task<string?>> fetch = ManifestFetcher ?? (url => FetchManifestAsync(url, ct)); // test seam; production default is the bounded HTTPS GET below
        string? json;
        try
        {
            json = await fetch($"{manifestBase}/manifest.json").ConfigureAwait(false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            json = null; // whatever the seam or the wire threw — TLS failure, DNS, timeout: the silence rule treats it as "no manifest", never Error
            AppLog.Debug($"update(off-mesh): fetching {manifestBase}/manifest.json failed — {e.Message}");
        }

        if (json is null)
        {
            AppLog.Debug($"update(off-mesh): no manifest reachable at {manifestBase}/manifest.json — staying up-to-date");
            return;
        }

        var rid = (RidProvider ?? RidForThisMachine)(); // same detection + seam as the announcement path
        if (rid is null)
        {
            return; // this machine publishes no artifact — silently up-to-date, cf. OnAnnouncement
        }

        var offer = UpdateOffers.SelectOffer(json, manifestBase, rid, CurrentVersion); // malformed document included: selection degrades to null across that whole surface
        if (offer is null)
        {
            AppLog.Debug($"update(off-mesh): nothing to offer for '{rid}' from {manifestBase} (malformed, no artifact, or not newer than v{CurrentVersion})");
            return;
        }

        LandOffer(offer.Version, offer.Sha256, offer.Url, respectStandingOffer: true); // identical landing: staged-file invalidation, snapshot-dedup StateChanged, auto-apply kick
    }

    /// <summary>The production default behind <see cref="ManifestFetcher"/>: a bounded HTTPS GET with an explicit short timeout
    /// (cf. ClientConfig.FetchAsync's pattern). HTTPS-only by design — off-mesh, CA-validated TLS is what carries the trust for the
    /// hash we verify against, so a cleartext URL is refused outright rather than fetched. Every failure (non-success status, TLS
    /// failure, timeout) answers null and lets the caller apply its silence rule; only genuine caller cancellation propagates.</summary>
    private static async Task<string?> FetchManifestAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return null; // never fetch update-trust material over cleartext
        }

        try
        {
            using var client = new HttpClient { Timeout = ManifestTimeout };
            var res = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            using (res)
            {
                return res.IsSuccessStatusCode ? await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : null; // 404/5xx from whatever stands at that path: no manifest, stay silent
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            AppLog.Debug($"update(off-mesh): GET {url} failed — {e.Message}");
            return null; // TLS/DNS/connect failure — exactly the silent-UpToDate case the check's contract is built around
        }
    }

    /// <summary>The task-12 trigger: when auto-update is ON and an offer stands (state UpdateAvailable), run the full pipeline
    /// UNATTENDED — download → verify → install/restart through <see cref="Installer"/> — no user action. Every step logs to AppLog;
    /// any failure lands in Error state + log WITHOUT touching the tunnel/session or exiting. One run at a time: while one is in
    /// flight (or none applies) this is a silent no-op, so repeated announcements never stack pipelines. Called on every offer-landing
    /// announcement and when the web toggle flips auto-update ON over a live offer.</summary>
    public void TryStartAutoApply()
    {
        if (!IsAutoUpdateOn)
        {
            return; // OFF everywhere by default: nothing ever runs unattended — an UpdateAvailable state just waits for the button
        }

        lock (_gate)
        {
            if (_autoRunning || _status != Status.UpdateAvailable || _available is null)
            {
                return; // already running, or there is no live offer to apply (UpToDate / Error without a retryable offer landing right now)
            }

            _autoRunning = true;
        }

        _ = Task.Run(RunUnattendedAsync); // fire-and-forget: the announcement/control thread must never block on a download + install
    }

    private async Task RunUnattendedAsync() // one unattended pipeline run — every failure path ends in Error state + log, never an exit and never a tunnel teardown
    {
        try
        {
            var offer = Update;
            AppLog.Info($"update(auto): applying v{offer?.Version} — download started from {offer?.Url}"); // step 1: the run begins (bytes/hash-ok are logged by DownloadAsync itself)

            var staged = await DownloadAsync().ConfigureAwait(false); // streams + verifies against the offer's own hash (announcement- or manifest-sourced); a mismatch aborts, deletes the temp file and sets Error with the reason already logged
            if (staged is null)
            {
                return; // failure: state is Error with an actionable message — tunnel/session untouched, no exit; the offer survives for a retry on the next announcement/reconnect
            }

            var installer = Installer;
            if (installer is null)
            {
                FailWith("auto-update: no platform install step is wired into this process — apply the update manually"); // staged artifact deleted by SetErrorLocked; nothing to restart through (only exotic hosts without a platform reach here)
                return;
            }

            AppLog.Info($"update(auto): installing over {SelfInstall.CurrentExecutablePath() ?? "<unknown executable>"} via the platform installer"); // step 3: install target — the runner inside each platform logs its exact restart command as it triggers it
            var err = await installer(staged).ConfigureAwait(false);   // null = installed + restart triggered (the service manager / re-exec brings the new binary up; in tests a recorder stands in and nothing exits)
            if (err is not null)
            {
                FailWith($"auto-update: install failed — {err}"); // step 4a: actionable error, state Error + log only — no exit, tunnel untouched
                return;
            }

            AppLog.Info($"update(auto): installed v{Update?.Version} — restart triggered, this instance hands over to the new binary now"); // success normally never returns here in production: the process is on its way out via service manager / re-exec
        }
        catch (Exception e) // an unattended run must NEVER take the tunnel down with it — log and settle into Error state instead
        {
            FailWith($"auto-update failed: {e.Message}");
        }
        finally
        {
            lock (_gate) { _autoRunning = false; } // free the slot so a later announcement (or toggle) can retry after a failure
        }
    }

    /// <summary>Session ended / disconnected — no stale offer may survive an idle client. Back to the initial state.</summary>
    public void Reset()
    {
        bool changed;
        lock (_gate)
        {
            var before = SnapshotLocked();
            ResetLocked();
            changed = !before.Equals(SnapshotLocked()); // a reset from an already-idle service is silent — only real transitions notify
        }

        if (changed) { StateChanged?.Invoke(); } // outside _gate, cf. OnAnnouncement
    }

    private (Status Status, Available? Offer, string? Error) SnapshotLocked() => (_status, _available, _error); // caller holds _gate — the observable surface StateChanged dedups on (Available is a record: content equality, so re-announcing an identical offer never counts as a change)

    private static void NoteLatestLocked(string version, ref string? latest) // caller holds _gate
    {
        if (latest is null || AppVersion.Compare(version, latest) > 0)
        {
            latest = version; // monotonic: a rollback announcement must not move "latest" backwards within this process's view
        }
    }

    private void ResetLocked() // caller holds _gate
    {
        if (_stagedFile is { } staged)
        {
            try { File.Delete(staged); } catch { /* best effort */ }
        }

        _status = Status.UpToDate;
        _available = null;
        _error = null;
        _latestVersion = null;
        _stagedFile = null;
    }

    private bool SetErrorLocked(string message) // caller holds _gate — the offer itself stays in _available so a failed run can be retried; returns whether the observable snapshot changed (the caller raises StateChanged OUTSIDE the gate via FailWith's pattern)
    {
        var before = SnapshotLocked();
        if (_stagedFile is { } staged)
        {
            try { File.Delete(staged); } catch { /* best effort */ }
        }

        _status = Status.Error;
        _error = message;
        _stagedFile = null; // a failed run leaves nothing usable on disk
        AppLog.Error($"update: {message}");
        return !before.Equals(SnapshotLocked()); // the same error twice in a row is silent — only new content notifies (plan update-push-on-publish task 03)
    }

    private void FailWith(string message) // every failure path of the download / auto-apply pipelines funnels here: set Error state, then raise StateChanged OUTSIDE _gate so SSE subscribers never run under the lock
    {
        bool changed;
        lock (_gate) { changed = SetErrorLocked(message); }
        if (changed) { StateChanged?.Invoke(); }
    }

    // ---- download pipeline --------------------------------------------------------------------------------------

    /// <summary>Downloads the current offer and verifies it against the hash the OFFER itself carries — the authenticated
    /// announcement's while mesh-fed, the TLS-fetched manifest's when the offer landed off-mesh (never a hash taken from anywhere
    /// else): HTTP GET streamed to a temp file while incrementally hashing SHA-256. Returns the staged temp path on success — state stays
    /// UpdateAvailable, with <see cref="StagedFile"/> set for the install step; null on failure, with the Error state carrying
    /// why (a hash mismatch aborts and deletes the temp file). A caller cancellation propagates as OperationCanceledException.</summary>
    public async Task<string?> DownloadAsync(CancellationToken ct = default)
    {
        Available? target;
        lock (_gate) { target = _available; } // retryable from Error state: the offer outlives a failed run
        if (target is null)
        {
            FailWith("no update available — nothing to download");
            return null;
        }

        var tempPath = Path.Combine(TempDirectory ?? Path.GetTempPath(), $"idnet-update-{target.Version}-{Guid.NewGuid():N}");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct); // one wall-clock budget for connect + full body — HttpClient.Timeout does not reliably bound streaming reads, so a stalled stream is bounded here instead (cf. ClientConfig.FetchAsync's explicit timeout)
        budget.CancelAfter(DownloadTimeout);

        var succeeded = false;
        try
        {
            using var client = new HttpClient { Timeout = DownloadTimeout }; // same wall-clock budget as the linked token (which starts first and wins the race deterministically) — cf. ClientConfig.FetchAsync's bounded client; .NET rejects Zero here, so no "infinite" second clock
            HttpResponseMessage res;
            try
            {
                res = await client.GetAsync(target.Url!, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
            { throw new TimeoutException($"downloading the update timed out after {(int)DownloadTimeout.TotalMinutes} min from {target.Url!}"); }

            using (res)
            {
                if (!res.IsSuccessStatusCode)
                {
                    FailWith($"download failed: HTTP {(int)res.StatusCode} from {target.Url} — try again, or download manually from the server's /downloads page");
                    return null;
                }

                DownloadedBytes = 0; // optional progress surface (plan client-auto-update): bytes received so far in this run
                using var sha256 = SHA256.Create();
                await using var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var stream = await res.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
                await using var body = stream;
                var buffer = new byte[81_920];
                int read; long total = 0;
                while ((read = await body.ReadAsync(buffer.AsMemory(), budget.Token).ConfigureAwait(false)) > 0)
                {
                    sha256.TransformBlock(buffer, 0, read, null, 0); // hash incrementally — the artifact is verified as it lands, never after the fact
                    await file.WriteAsync(buffer.AsMemory(0, read), budget.Token).ConfigureAwait(false);
                    total += read;
                    DownloadedBytes = total;
                }

                sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                var actual = Convert.ToHexString(sha256.Hash!).ToLowerInvariant(); // the ONLY hash this run is verified against: the one carried by the offer — authenticated announcement while mesh-fed, TLS-fetched manifest when off-mesh
                if (!string.Equals(actual, target.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    FailWith($"download failed: sha256 mismatch — expected {target.Sha256} (from the update offer) but got {actual}; the file was discarded. Try again, or download manually from the server's /downloads page");
                    return null; // finally deletes tempPath below — an unverified artifact must not survive on disk
                }

                var recovered = false; // did this run clear a previous Error? the card's error line must go away without waiting for its poll (plan update-push-on-publish task 03)
                lock (_gate)
                {
                    _stagedFile = tempPath;
                    if (_status == Status.Error)
                    {
                        _status = Status.UpdateAvailable; // a successful run clears the previous failure — the offer is live again, now with a verified artifact staged
                        _error = null;
                        recovered = true;
                    }
                }

                if (recovered) { StateChanged?.Invoke(); } // outside _gate: the SSE "update" frame carries the cleared state

                AppLog.Info($"update: downloaded + hash-verified v{target.Version} ({total:N0} bytes, sha256 ok) -> staged at {tempPath}");
                succeeded = true;
                return tempPath;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        { FailWith($"download timed out after {(int)DownloadTimeout.TotalMinutes} min from {target.Url!}"); return null; } // a stalled stream is not "cancelled by the user" — surface it as an error, never hang
        catch (Exception e) when (!ct.IsCancellationRequested)
        { FailWith($"download failed: {e.Message} — try again, or download manually from the server's /downloads page"); return null; } // network/IO failure mid-download: a visible error beats an unobserved fault in the UI button flow (a caller cancellation still propagates as OperationCanceledException)
        finally
        {
            if (!succeeded)
            {
                try { File.Delete(tempPath); } catch { /* not created yet, or already gone */ } // every failure path — HTTP error, timeout, mismatch, IO fault, cancellation — leaves no partial artifact behind
            }
        }
    }
}
