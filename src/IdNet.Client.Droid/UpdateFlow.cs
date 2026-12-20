using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using IdNet.Core;
using IdNet.Core.Protocol;
using IdNet.Core.Updates;

namespace IdNet.Client.Droid;

/// <summary>The Android update flow (plan client-auto-update task 13): process-wide state for the APK offer, fed ONLY by the selected update
/// source's manifest.json (plan #38) — checked by DesktopApp's shared trigger loop through its OffMeshChecker seam; a registration announcement
/// is never an offer here (DesktopApp records it, upserts the server's source and wakes that loop). "Auto" on Android = PRE-DOWNLOAD + a persistent install prompt — the system
/// confirmation dialog is never auto-confirmed and no silent install exists: apply ends in a PackageInstaller session (<see cref="ApkInstaller"/>)
/// whose system dialog the user taps through. Pure decisions (offer selection, hash verification,
/// intent inputs) live in <see cref="ApkUpdate"/> so they run on the host test runner; this class is the Android glue + download.</summary>
public static class UpdateFlow
{
    private const int DownloadTimeoutMinutes = 10; // same wall-clock budget as desktop's UpdateService.DownloadAsync
    private const int ManifestTimeoutSeconds = 15; // one small document over the public internet — same budget as desktop's UpdateService.ManifestTimeout

    private static readonly object Gate = new();
    private static ApkUpdate.Offer? _offer;          // the live offer for THIS app (null = none / up-to-date)
    private static string? _offerSource;             // the source root _offer (or a rejection _error) came from — a different selected source drops both
    private static string? _stagedApkPath;           // verified APK in the app files dir, ready to hand to the installer
    private static string? _error;                   // last failure message — visible until a retry succeeds or the offer changes
    private static string? _dismissedVersion;        // user dismissed this version's prompt: re-offer every OTHER version, stay quiet on this one (until process restart)
    private static bool _downloading;                // one download at a time — repeated checks must not stack pipelines

    /// <summary>VpnService.protect for the download socket, installed by IdNetVpnService on connect. Full tunnel routes 0.0.0.0/0 into our own
    /// tun and Android has no server escape route (desktop installs one), so an unprotected GET to http://&lt;server-ip&gt;:&lt;dl-port&gt; would loop
    /// into the tunnel and die as "Connection failure" — protecting the socket sends it out the physical network like the control link.</summary>
    public static Func<Socket, bool>? ProtectSocket { get; set; }

    /// <summary>Raised after any state change, from whichever thread changed it (control thread / download task) — UI subscribers marshal.</summary>
    public static event Action? Changed;

    public sealed record Snapshot(ApkUpdate.Offer? Offer, string? StagedApkPath, string? Error, bool Downloading, bool Dismissed);

    /// <summary>The whole state in one lock-consistent read for the UI (and tests of the pure parts use ApkUpdate directly).</summary>
    public static Snapshot Current()
    {
        lock (Gate)
        {
            return new Snapshot(_offer, _stagedApkPath, _error, _downloading, _offer is not null && _dismissedVersion == _offer.Version);
        }
    }

    /// <summary>The landing core (mirroring UpdateService.LandOffer): swap in the new offer from <paramref name="source"/> — invalidating any
    /// staged artifact — raise Changed and kick the pre-download, all outside <c>Gate</c>. A null offer withdraws the standing one. An unchanged
    /// repeat (same version + hash from the same source) is fully transparent: a staged APK survives it.</summary>
    private static void LandOffer(ApkUpdate.Offer? offer, string? source)
    {
        lock (Gate)
        {
            if (SameOfferLocked(offer) && _offerSource == source)
            {
                return; // same version + hash as the live offer — nothing moved, keep staged file and error state for the retry flow
            }

            DeleteStagedLocked(); // a different or withdrawn offer invalidates whatever was staged for the old one — never leave it behind
            _error = null;
            if (offer is not null && offer.Version != _dismissedVersion)
            {
                _dismissedVersion = null; // a NEW version earns a fresh prompt even if its predecessor was dismissed
            }

            _offer = offer;
            _offerSource = offer is null ? null : source;
            AppLog.Info(offer is null ? "update: standing offer / error dropped — the update source it came from is no longer selected" : $"update: {source} offers v{offer.Version} — pre-downloading");
        }

        Changed?.Invoke(); // marshal happens in the UI subscriber — fire outside the lock

        if (ShouldDownload())
        {
            EnsureDownloading();
        }
    }

    /// <summary>The update check (plan #38), driven by DesktopApp's shared trigger loop via its OffMeshChecker seam — at start, periodically,
    /// right after an announcement and whenever the selection moves, never stacking (the loop owns those rules). Fetches
    /// <c>{source}/manifest.json</c> from the selected source only (no selection = no fetch), selects THIS app's offer from it
    /// (<see cref="ApkUpdate.SelectOfferFromManifest"/>, strictly newer only) and puts it through the shared trust gate
    /// (<see cref="ApkUpdate.VerifyOffer"/> — spec #210, desktop's own decision): a vouching announcement must not contradict it, an
    /// unannounced root needs the manifest signed by the key that root resolves to — the built-in release key for the official feed,
    /// the profile's <paramref name="pinnedKeyHex"/> otherwise (spec #378's <see cref="UpdateFeeds.PinFor"/> wrap) — and neither vouch
    /// rejects fail-closed —
    /// a rejection drops the standing offer and the staged APK (nothing reaches the installer). An offer from a
    /// source that is no longer selected is withdrawn first. Silence IS the contract otherwise: unreachable source, TLS failure, malformed JSON,
    /// no android artifact or an equal/older stamp leave the flow exactly as it was, debug-logged at most.</summary>
    public static async Task CheckAsync(string? selectedSource, UpdateAnnouncement? announcement, string? pinnedKeyHex)
    {
        var manifestBase = string.IsNullOrWhiteSpace(selectedSource) ? null : selectedSource.Trim().TrimEnd('/');
        bool foreignOffer;
        lock (Gate)
        {
            foreignOffer = (_offer is not null || _error is not null) && _offerSource != manifestBase;
        }

        if (foreignOffer)
        {
            LandOffer(null, null); // the standing offer / error belonged to the previously selected source (cf. desktop's Reset on a selection change)
        }

        if (manifestBase is null)
        {
            AppLog.Debug("update: no update source selected — nothing to check");
            return;
        }

        var url = $"{manifestBase}/manifest.json";
        string? json;
        try
        {
            json = await (ManifestFetcher ?? FetchManifestAsync)(url).ConfigureAwait(false);
        }
        catch (ManifestTooLargeException e) // spec #278: an over-cap body is not the documented silence — it is an invalid manifest, and the error names the cap
        {
            RejectOffer(manifestBase, e.Message);
            return;
        }
        catch (Exception e) // whatever the seam or the wire threw — TLS, DNS, timeout: silence rule, never Error state from a timer-fired check
        {
            json = null;
            AppLog.Debug($"update: fetching {url} failed — {e.Message}");
        }

        if (json is null)
        {
            AppLog.Debug($"update: no manifest reachable at {url} — offer left as it was");
            return;
        }

        var offer = ApkUpdate.SelectOfferFromManifest(json, manifestBase, AppVersion.Current); // malformed document included: selection degrades to null across that whole surface
        if (offer is null)
        {
            AppLog.Debug($"update: nothing to offer for android from {manifestBase} (malformed, no artifact, or not newer than v{AppVersion.Current})");
            return;
        }

        if (ApkUpdate.VerifyOffer(json, manifestBase, offer, announcement, UpdateFeeds.PinFor(manifestBase, pinnedKeyHex)) is { } rejection) // spec #378: the official feed verifies against the built-in release key, every other root against the profile pin — the #210 layers themselves unchanged
        {
            RejectOffer(manifestBase, rejection); // spec #210: the shared gate already names the mismatch / signature failure / "connect first" in full
            return;
        }

        LandOffer(offer, manifestBase); // staged-file discipline, Changed, pre-download kick
    }

    /// <summary>The cross-check verdict (plan #38, mirroring UpdateService.RejectOffer): the selected source's manifest contradicts the connected
    /// server's authenticated announcement, so its offer is not landed — the error names the mismatch, and any standing offer + staged APK are
    /// dropped too (they came from the same now-distrusted source), so nothing can reach the installer. A later check whose manifest agrees again
    /// lands its offer normally.</summary>
    private static void RejectOffer(string source, string message)
    {
        lock (Gate)
        {
            DeleteStagedLocked();
            _offer = null;
            _offerSource = source; // the error belongs to this source — selecting another one clears it
            _error = message;
        }

        AppLog.Error($"update: {message}");
        Changed?.Invoke();
    }

    /// <summary>Test seam mirroring UpdateService.ManifestFetcher (house style): URL in, manifest JSON or null on ANY failure out. Unset = the
    /// production bounded http(s) GET default below.</summary>
    internal static Func<string, Task<string?>>? ManifestFetcher { get; set; }

    /// <summary>The production default behind <see cref="ManifestFetcher"/> (mirror of UpdateService.FetchManifestAsync): a bounded GET with an
    /// explicit short timeout over the same protect()-able socket path as the APK download. Plan #38 accepts cleartext sources too (the Updates
    /// card marks them as not protected by TLS; the app already allows cleartext — AndroidManifest usesCleartextTraffic — for the server's
    /// http downloads endpoint); any other scheme is refused. Every failure answers null; only genuine cancellation propagates.</summary>
    private static async Task<string?> FetchManifestAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        try
        {
            using var handler = new SocketsHttpHandler { UseProxy = false, ConnectCallback = ConnectDirectAsync }; // managed socket + protect(): survives even if a tunnel still stands at check time
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(ManifestTimeoutSeconds) };
            using var res = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return null; // 404/5xx from whatever stands at that path: no manifest, stay silent
            }

            if (res.Content.Headers.ContentLength > BoundedRead.ManifestCapBytes)
            {
                throw new ManifestTooLargeException(BoundedRead.ManifestCapBytes); // the header already admits it — do not read a single byte (spec #278)
            }

            // Spec #278: the shared chunk-wise bounded reader — a body longer than the cap aborts at the limit instead of
            // being materialized; the too-large signal propagates (the check reports it), every other failure stays silent.
            return await BoundedRead.ReadUtf8CappedAsync(
                await res.Content.ReadAsStreamAsync().ConfigureAwait(false), BoundedRead.ManifestCapBytes).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not ManifestTooLargeException)
        {
            AppLog.Debug($"update: GET {url} failed — {e.Message}");
            return null; // TLS/DNS/connect failure — exactly the silent-UpToDate case the check's contract is built around
        }
    }

    /// <summary>Starts the APK download unless one is already running, an artifact is staged, or no offer stands. Called automatically on a fresh
    /// offer ("pre-download while connected") and again from MainActivity on resume so a failed run retries when the user looks at it.</summary>
    public static void EnsureDownloading()
    {
        lock (Gate)
        {
            if (_downloading || _stagedApkPath is not null || _offer is null || _dismissedVersion == _offer.Version)
            {
                return; // dismissed version: no background download behind the user's back either — until a NEWER offer arrives
            }

            _downloading = true;
        }

        Changed?.Invoke(); // surface "preparing update…" immediately — the button label follows this flag
        _ = Task.Run(RunDownloadAsync); // fire-and-forget: nothing in the UI or control path may block on a download
    }

    /// <summary>Dismisses THIS version's install prompt (persistent re-offer contract: quiet until installed, superseded by a newer offer, or process restart).</summary>
    public static void Dismiss()
    {
        lock (Gate)
        {
            if (_offer is null)
            {
                return;
            }

            _dismissedVersion = _offer.Version;
        }

        Changed?.Invoke();
    }

    /// <summary>The verified, staged APK to hand to <see cref="ApkInstaller"/>, or null when nothing is verified and staged — an unverified artifact
    /// must NEVER reach the installer. The user still confirms in the system dialog; this only names the file.</summary>
    public static string? StagedApkForInstall()
    {
        string? staged;
        lock (Gate)
        {
            staged = _stagedApkPath;
        }

        if (staged is null || !File.Exists(staged))
        {
            AppLog.Warn("update: install requested but no verified APK is staged — ignoring"); // defensive: the UI only offers Install when StagedApkPath is set
            return null;
        }

        return staged;
    }

    /// <summary>Records an install outcome from <see cref="ApkInstaller"/> / <see cref="InstallResultReceiver"/>: a failure message shows in the update
    /// row (the button becomes Retry, which reinstalls the still-staged APK); null clears a previous one.</summary>
    public static void ReportInstall(string? error)
    {
        lock (Gate)
        {
            _error = error;
        }

        if (error is not null)
        {
            AppLog.Error($"update: {error}");
        }

        Changed?.Invoke();
    }

    private static bool ShouldDownload()
    {
        lock (Gate)
        {
            return _offer is not null && _stagedApkPath is null && !_downloading && _dismissedVersion != _offer.Version; // a dismissed version stays quiet — no background work behind the user's back either
        }
    }

    private static bool SameOfferLocked(ApkUpdate.Offer? offer) => // caller holds Gate
        _offer is not null && (ReferenceEquals(_offer, offer) || (_offer.Version == offer?.Version && string.Equals(_offer.Sha256, offer?.Sha256, StringComparison.OrdinalIgnoreCase)));

    private static void DeleteStagedLocked() // caller holds Gate — every path that drops an offer also drops its artifact
    {
        if (_stagedApkPath is { } p)
        {
            try { File.Delete(p); } catch { /* best effort */ }
            _stagedApkPath = null;
        }
    }

    private static async Task RunDownloadAsync() // one pipeline run: GET → app files dir → verify against the offer's hash → stage or discard
    {
        var offer = Current().Offer;
        if (offer is null)
        {
            Finish(); return; // raced with a withdrawal — nothing to fetch
        }

        var dirFile = global::Android.App.Application.Context.FilesDir!; // the app's internal files dir: no storage permission needed, invisible to other apps, and readable by our own ContentProvider
        Directory.CreateDirectory(dirFile.Path!);                        // exists in practice — belt against a first-run edge
        var path = Path.Combine(dirFile.Path!, $"idnet-update-{offer.Version}.apk");

        try
        {
            // SocketsHttpHandler instead of the default AndroidMessageHandler: only a managed socket can be protect()-ed out of our own tunnel
            using var handler = new SocketsHttpHandler { UseProxy = false, ConnectCallback = ConnectDirectAsync };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(DownloadTimeoutMinutes) }; // house-style bounded client (cf. UpdateService.DownloadAsync / ClientConfig.FetchAsync)
            using var res = await client.GetAsync(offer.Url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                Fail($"download failed: HTTP {(int)res.StatusCode} from {offer.Url}"); // offer survives — the UI's retry (or resume) runs it again
                return;
            }

            await using (var body = await res.Content.ReadAsStreamAsync().ConfigureAwait(false))
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                // Spec #278: the offer's manifest-declared Size + a 1 MiB margin bounds the stream (mirror of desktop's
                // DownloadAsync cap) — a lying drip cannot grow the APK without limit before the hash check ever runs.
                var cap = offer.Size > 0 ? offer.Size + BoundedRead.ArtifactMarginBytes : (long?)null;
                var buf = new byte[81_920];
                long total = 0;
                int n;
                while ((n = await body.ReadAsync(buf).ConfigureAwait(false)) > 0) // APKs are tens of MB — a full read into memory is not the move on a phone
                {
                    await file.WriteAsync(buf.AsMemory(0, n)).ConfigureAwait(false);
                    total += n;
                    if (cap is { } c && total > c)
                    {
                        throw new InvalidDataException($"the APK at {offer.Url} exceeded its manifest-declared size of {offer.Size:N0} bytes by more than the {BoundedRead.ArtifactMarginBytes / (1024 * 1024)} MiB margin (got {total:N0} bytes) — the rest was not read"); // the outer catch discards the partial artifact
                    }
                }
            }

            bool ok;
            try
            {
                await using var verify = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                ok = ApkUpdate.Sha256Matches(verify, offer.Sha256); // THE check: bytes on disk vs the hash THIS offer carries (the selected source's manifest) — a MITM swapping files on the download URL dies here
            }
            catch (Exception ex) { Fail($"could not read back the download for verification: {ex.Message}"); return; }

            if (!ok)
            {
                try { File.Delete(path); } catch { /* best effort */ } // an unverified artifact must NOT survive on disk, let alone reach an install intent
                Fail("sha256 mismatch — the downloaded APK does not match the update offer's hash and was discarded. Retry later or reinstall from the server's downloads page");
                return;
            }

            bool current;
            lock (Gate)
            {
                current = ReferenceEquals(_offer, offer); // the offer may have been withdrawn, superseded or rejected while it downloaded
                if (current)
                {
                    _stagedApkPath = path; // verified: only now is it installable
                    _error = null;         // a successful run clears any previous failure message
                }
            }

            if (!current)
            {
                try { File.Delete(path); } catch { /* best effort */ } // never stage an artifact for an offer that no longer stands
                AppLog.Info($"update: v{offer.Version} downloaded, but its offer no longer stands — discarded");
                return;
            }

            AppLog.Info($"update: v{offer.Version} downloaded + hash-verified — staged at {path}; install prompt ready");
        }
        catch (Exception ex) // network/IO fault mid-download: visible error, offer kept for retry — never an unobserved task fault
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { /* not created yet */ }
            Fail($"download failed: {ex.GetBaseException().Message}"); // the inner socket error ("Connection refused", "timed out") is what tells a closed port from a routing problem
        }
        finally
        {
            Finish();
        }
    }

    /// <summary>Connects the download socket outside the tunnel: resolve, protect, then connect. A failed protect is logged, not fatal — with no live
    /// session there is no tunnel to escape and the socket is direct anyway.</summary>
    private static async ValueTask<Stream> ConnectDirectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var ep = context.DnsEndPoint;
        IPAddress[] addresses = IPAddress.TryParse(ep.Host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(ep.Host, ct).ConfigureAwait(false);
        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                if (ProtectSocket is { } protect && !protect(socket))
                {
                    AppLog.Warn($"update: could not protect the download socket to {address} — it may loop into the tunnel");
                }

                await socket.ConnectAsync(new IPEndPoint(address, ep.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                socket.Dispose();
                last = ex; // try the next address
            }
        }

        throw last ?? new SocketException((int)SocketError.HostNotFound);
    }

    private static void Fail(string message)
    {
        lock (Gate) { _error = message; } // the offer itself stays — a failed run is retryable without a fresh check
        AppLog.Error($"update: {message}");
    }

    private static void Finish()
    {
        lock (Gate) { _downloading = false; }
        Changed?.Invoke();
    }
}
