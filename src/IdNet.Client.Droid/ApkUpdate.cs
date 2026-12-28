using System.Security.Cryptography;
using IdNet.Core.Protocol;
using IdNet.Core.Updates;

namespace IdNet.Client.Droid;

/// <summary>Pure (Android-free) half of the Android APK update flow — plan client-auto-update task 13. The Droid app hosts the shared
/// DesktopApp via AppHost and DOES reference IdNet.Client.Core, but this file deliberately stays free of any Android type so it compiles
/// into the host test project too (tests/IdNet.Client.Droid.Tests links this file): offer selection for the "android" platform key from the selected
/// update source's manifest.json — the only origin of new versions (plan #38; a registration announcement is never an offer) — the
/// announcement hash cross-check for that offer, SHA-256 verification of a downloaded artifact against THE hash the offer carries, and the
/// PackageInstaller session result mapping. Real-device glue lives in UpdateFlow.cs / ApkInstaller.cs / MainActivity.</summary>
public static class ApkUpdate
{
    /// <summary>This platform's key in an announcement's artifact map (plan client-auto-update: linux-x64 | … | android).</summary>
    public const string PlatformKey = "android";

    /// <summary>The fixed file name the Android APK is published under — deploy-layout contract shared with scripts/build.sh
    /// (<c>artifacts/idnet-client-android.apk</c>) and the official GitHub feed's release assets (the manifest's absolute <c>url</c>, else <c>&lt;BaseUrl&gt;/&lt;version&gt;/idnet-client-android.apk</c>).</summary>
    public const string ApkFileName = "idnet-client-android.apk";

    /// <summary><c>PackageInstaller.EXTRA_STATUS</c> / <c>EXTRA_STATUS_MESSAGE</c> / <c>Intent.EXTRA_INTENT</c> as literals — the session result
    /// broadcast carries these, and the pure status mapping below must be assertable on the host where no Android binding exists.</summary>
    public const string ExtraStatus = "android.content.pm.extra.STATUS";
    public const string ExtraStatusMessage = "android.content.pm.extra.STATUS_MESSAGE";
    public const string ExtraIntent = "android.intent.extra.INTENT";

    /// <summary><c>PackageInstaller.STATUS_PENDING_USER_ACTION</c>: the result carries a confirmation activity in <see cref="ExtraIntent"/> to launch.</summary>
    public const int StatusPendingUserAction = -1;

    /// <summary><c>PackageInstaller.STATUS_SUCCESS</c>: installed (in practice our process is killed for the replace before this arrives).</summary>
    public const int StatusSuccess = 0;

    /// <summary><c>PackageInstaller.STATUS_FAILURE_ABORTED</c>: the user declined the system dialog — not an error worth a red line.</summary>
    public const int StatusFailureAborted = 3;

    /// <summary>An offer for THIS app: version stamp, the SHA-256 the selected source's manifest publishes for it (the only hash a download
    /// may be verified against), where to fetch the APK, and — since spec #278 — the artifact's manifest-declared size in bytes
    /// (0 = unknown → no download cap). Mirrors UpdateService.Available on desktop.</summary>
    public sealed record Offer(string Version, string Sha256, string Url, long Size = 0);

    /// <summary>Maps a session result to the user-facing failure text, or null when it is not a failure (pending user action, success, the user's own
    /// cancel). The system's STATUS_MESSAGE is appended verbatim — it names the exact reason (e.g. the signing-key conflict of a differently-signed build).</summary>
    public static string? DescribeInstallFailure(int status, string? message)
    {
        var reason = status switch
        {
            StatusPendingUserAction or StatusSuccess or StatusFailureAborted => null,
            1 => "install failed",                                                               // STATUS_FAILURE
            2 => "install blocked by the system",                                                // STATUS_FAILURE_BLOCKED
            4 => "the APK is invalid or corrupt",                                                // STATUS_FAILURE_INVALID
            5 => "conflicts with the installed app — usually a different signing key; uninstalling idnet deletes this device's profile, so reinstalling needs a new join link from your server", // STATUS_FAILURE_CONFLICT
            6 => "not enough storage",                                                           // STATUS_FAILURE_STORAGE
            7 => "the APK is incompatible with this device",                                     // STATUS_FAILURE_INCOMPATIBLE
            _ => $"install failed (status {status})",
        };

        return reason is null ? null : string.IsNullOrWhiteSpace(message) ? reason : $"{reason}: {message}";
    }

    /// <summary>Picks THIS app's offer out of the selected update source's fetched manifest.json text (plan #28 task 06, plan #38): a
    /// missing/empty/malformed document, no "android" artifact in the offered release, an equal/older stamp (only a STRICTLY newer one is
    /// offered) or a blank download root all answer null (silently up-to-date), and it NEVER throws across that surface. Delegates to Core's
    /// shared <see cref="UpdateOffers.SelectOffer(string?, string?, string, string)"/> with platform key <see cref="PlatformKey"/> so version
    /// comparison and release resolution can not drift from desktop's. The manifest names each release's files explicitly —
    /// <c>{manifestBase}/{version}/{file}</c> is honored as published.</summary>
    public static Offer? SelectOfferFromManifest(string? manifestJson, string? manifestBaseUrl, string currentVersion)
    {
        var offer = UpdateOffers.SelectOffer(manifestJson, manifestBaseUrl, PlatformKey, currentVersion); // malformed JSON included: selection degrades to null across that whole surface
        return offer is null ? null : new Offer(offer.Version, offer.Sha256, offer.Url, offer.Size);
    }

    /// <summary>The announcement hash cross-check for an offer taken from <paramref name="sourceUrl"/> (plan #38, shared with desktop through
    /// <see cref="UpdateOffers.AnnouncedHashConflict"/>): when the connected server's last announcement vouches for exactly that root and the
    /// offer's version and carries an "android" hash that differs from the manifest's, the announced hash is returned and the offer must be
    /// rejected; null = no conflict (agreeing hash, another root, another version, or no announcement / no android entry).</summary>
    public static string? AnnouncedHashConflict(UpdateAnnouncement? announcement, string? sourceUrl, Offer offer) =>
        UpdateOffers.AnnouncedHashConflict(announcement, sourceUrl, PlatformKey, new UpdateOffer(offer.Version, offer.Sha256, offer.Url));

    /// <summary>Spec #210: the full trust gate for an offer already selected from <paramref name="manifestJson"/> — the SAME shared decision
    /// desktop runs (<see cref="UpdateOffers.VerifyOffer(DownloadsManifest, UpdateOffer, string, string, UpdateAnnouncement?, string?)"/>),
    /// mirrored for the android artifact: when the connected server's announcement vouches for exactly this root it must not contradict the
    /// offer (version or hash → reject); when it vouches for nothing here, the manifest's own signature must verify against
    /// <paramref name="pinnedKeyHex"/> (the built-in release key); with neither vouch the offer is rejected — no release key to verify it. Null = vouched, may land.
    /// A corrupt document (selection can never have produced an offer from one) rejects defensively — an unparseable manifest is never trusted.</summary>
    public static string? VerifyOffer(string? manifestJson, string? manifestBaseUrl, Offer offer, UpdateAnnouncement? announcement, string? pinnedKeyHex)
    {
        DownloadsManifest manifest;
        try
        {
            manifest = DownloadsManifest.Parse(manifestJson ?? "");
        }
        catch (Exception)
        {
            return $"update v{offer.Version} rejected: the manifest at {manifestBaseUrl}/manifest.json is corrupt — the source may have been tampered with; nothing was downloaded";
        }

        return UpdateOffers.VerifyOffer(manifest, new UpdateOffer(offer.Version, offer.Sha256, offer.Url), manifestBaseUrl ?? "", PlatformKey, announcement, pinnedKeyHex);
    }

    /// <summary>Streams <paramref name="data"/> through SHA-256 and compares (case-insensitive) against the expected hex digest. True = verified,
    /// false = mismatch or malformed expectation — a caller that got false must discard the artifact. The ONLY accepted hash is the one carried by
    /// the update offer being applied — the selected source's manifest's (plan #38). This check is what makes swapping bytes on the
    /// unauthenticated download URL detectable.</summary>
    public static bool Sha256Matches(Stream data, string expectedSha256Hex)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256Hex))
        {
            return false; // nothing to verify against — treat as mismatch, never as "ok"
        }

        var actual = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        return string.Equals(actual, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
