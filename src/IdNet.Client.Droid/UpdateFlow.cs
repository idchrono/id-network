using Android.Content;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using IdNet.Core;
using IdNet.Core.Protocol;

namespace IdNet.Client.Droid;

/// <summary>The Android update flow (plan client-auto-update task 13): process-wide state for the APK offer that a live session's
/// registration announcement carries. "Auto" on Android = PRE-DOWNLOAD while connected + a persistent install prompt — the system
/// confirmation dialog is never auto-confirmed and no silent install exists: apply ends in an ACTION_INSTALL_PACKAGE intent whose URI
/// <see cref="IdnetUpdateProvider"/> serves to the installer, user taps through. Pure decisions (offer selection, hash verification,
/// intent inputs) live in <see cref="ApkUpdate"/> so they run on the host test runner; this class is the Android glue + download.</summary>
public static class UpdateFlow
{
    private const int DownloadTimeoutMinutes = 10; // same wall-clock budget as desktop's UpdateService.DownloadAsync

    private static readonly object Gate = new();
    private static ApkUpdate.Offer? _offer;          // the live offer for THIS app (null = none / up-to-date)
    private static string? _stagedApkPath;           // verified APK in the app files dir, ready to hand to the installer
    private static string? _error;                   // last failure message — visible until a retry succeeds or the offer changes
    private static string? _dismissedVersion;        // user dismissed this version's prompt: re-offer every OTHER version, stay quiet on this one (until process restart)
    private static bool _downloading;                // one download at a time — repeated announcements must not stack pipelines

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

    /// <summary>Feeds the flow with a registration announcement (MeshNode.UpdateChanged — control thread; also seeded once after connect).
    /// A superseded or withdrawn offer deletes any staged APK for the old version and clears error/dismissal state that no longer applies.
    /// An unchanged repeat (reconnect repeating the same announcement) is fully transparent: a staged APK survives it.</summary>
    public static void OnAnnouncement(UpdateAnnouncement? announcement)
    {
        var offer = ApkUpdate.SelectOffer(announcement, AppVersion.Current); // null = no android entry / not newer → silently up-to-date

        lock (Gate)
        {
            if (SameOfferLocked(offer))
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
            AppLog.Add(offer is null ? "update: no android artifact offered (or this build is current)" : $"update: server offers v{offer.Version} — pre-downloading");
        }

        Changed?.Invoke(); // marshal happens in the UI subscriber — fire outside the lock

        if (ShouldDownload())
        {
            EnsureDownloading();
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

    /// <summary>Builds the install intent for the staged APK: content:// URI on IdnetUpdateProvider's authority + package-archive MIME +
    /// FLAG_GRANT_READ_URI_PERMISSION so the system installer can read our non-exported provider. Null when nothing is verified and staged —
    /// an unverified artifact must NEVER reach an install intent. The user still confirms in the system dialog; this only opens it.</summary>
    public static Intent? BuildInstallIntent()
    {
        string? staged;
        lock (Gate)
        {
            staged = _stagedApkPath;
        }

        if (staged is null || !File.Exists(staged))
        {
            AppLog.Add("update: install requested but no verified APK is staged — ignoring"); // defensive: the UI only offers Install when StagedApkPath is set
            return null;
        }

        IdnetUpdateProvider.File = staged; // point the provider at exactly this file before the intent goes out (it resolves by name, lazily instantiated in our process)
        var spec = ApkUpdate.ForInstall(Path.GetFileName(staged));
        var intent = new Intent(spec.Action, Android.Net.Uri.Parse(spec.UriString))!;
        intent.SetDataAndType(Android.Net.Uri.Parse(spec.UriString), spec.MimeType); // INSTALL_PACKAGE accepts content:// directly (API 22+)
        intent.AddFlags((Android.Content.ActivityFlags)spec.Flags);                   // grant the installer temporary read access to the URI
        AppLog.Add($"update: launching system installer for {Path.GetFileName(staged)} — waiting for user confirmation");
        return intent;
    }

    private static bool ShouldDownload()
    {
        lock (Gate)
        {
            return _offer is not null && _stagedApkPath is null && !_downloading && _dismissedVersion != _offer.Version; // a dismissed version stays quiet — no background work behind the user's back either
        }
    }

    private static bool SameOfferLocked(ApkUpdate.Offer? offer) => // caller holds Gate (reference equality on an already-live instance counts: OnAnnouncement is the only producer)
        _offer is not null && (ReferenceEquals(_offer, offer) || (_offer.Version == offer?.Version && string.Equals(_offer.Sha256, offer?.Sha256, StringComparison.OrdinalIgnoreCase)));

    private static void DeleteStagedLocked() // caller holds Gate — every path that drops an offer also drops its artifact
    {
        if (_stagedApkPath is { } p)
        {
            try { File.Delete(p); } catch { /* best effort */ }
            _stagedApkPath = null;
        }
    }

    private static async Task RunDownloadAsync() // one pipeline run: GET → app files dir → verify against the ANNOUNCEMENT hash → stage or discard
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
                await body.CopyToAsync(file).ConfigureAwait(false); // APKs are tens of MB — a full read into memory is not the move on a phone
            }

            bool ok;
            try
            {
                await using var verify = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                ok = ApkUpdate.Sha256Matches(verify, offer.Sha256); // THE check: bytes on disk vs the hash from the AUTHENTICATED announcement — a MITM swapping files on BaseUrl dies here
            }
            catch (Exception ex) { Fail($"could not read back the download for verification: {ex.Message}"); return; }

            if (!ok)
            {
                try { File.Delete(path); } catch { /* best effort */ } // an unverified artifact must NOT survive on disk, let alone reach an install intent
                Fail("sha256 mismatch — the downloaded APK does not match the announcement hash and was discarded. Retry later or reinstall from the server's downloads page");
                return;
            }

            lock (Gate)
            {
                _stagedApkPath = path; // verified: only now is it installable
                _error = null;         // a successful run clears any previous failure message
            }

            AppLog.Add($"update: v{offer.Version} downloaded + hash-verified — staged at {path}; install prompt ready");
        }
        catch (Exception ex) // network/IO fault mid-download: visible error, offer kept for retry — never an unobserved task fault
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* not created yet */ }
            Fail($"download failed: {ex.GetBaseException().Message}"); // the inner socket error ("Connection refused", "timed out") is what tells a closed port from a routing problem
        }
        finally
        {
            Finish();
        }
    }

    /// <summary>Connects the download socket outside the VPN: resolve, protect, then connect. A failed protect is logged, not fatal — with no live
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
                    AppLog.Add($"update: could not protect the download socket to {address} — it may loop into the tunnel");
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
        lock (Gate) { _error = message; } // the offer itself stays — a failed run is retryable without a fresh announcement
        AppLog.Add($"update: {message}");
    }

    private static void Finish()
    {
        lock (Gate) { _downloading = false; }
        Changed?.Invoke();
    }
}
